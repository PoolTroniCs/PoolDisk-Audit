using System.Text;
using static PoolDiskAudit.Core.RawSource;

namespace PoolDiskAudit.Core;

/// <summary>Lê a lista de arquivos do FAT32 direto do disco, usando as cópias do começo e da tabela se as originais estragaram.</summary>
public sealed class Fat32
{
    private sealed record Item(Fat32 Volume, uint First, bool Gone, long Size) : IContent
    {
        public long Start => Volume.Valid(First) ? Volume.At(First) : -1;
        public string? Doubt(RawSource s, string name) => Gone && Size > 0 ? Volume.Reused(s, this) ? Recoverer.Taken : Recoverer.Looks(s, Start, name) == true ? null : Recoverer.Guess : null;
        public long CopyTo(RawSource s, Sink w, CancellationToken ct) => Volume.Copy(this, s, w, ct);
    }
    private static readonly Encoding Dos = CodePagesEncodingProvider.Instance.GetEncoding(850)!;
    private long[] Tables { get; init; } = [];
    private long Heap { get; init; }
    private uint Clusters { get; init; }
    private uint Root { get; init; }
    private int Cluster { get; init; }
    public string How { get; private init; } = "";

    public static bool IsBoot(ReadOnlySpan<byte> b) => b.Slice(82, 8).SequenceEqual("FAT32   "u8) && U16(b, 510) == 0xAA55;

    public static Fat32? Open(RawSource s, long start)
    {
        var b = new byte[512];
        foreach (var at in new[] { 0, 6 * 512, 6 * 4096 }) // a cópia fica no setor 6
        {
            if (!s.Get(start + at, b) || !IsBoot(b)) continue;
            int sector = U16(b, 11), per = b[13], tables = b[16]; long fat = start + (long)U16(b, 14) * sector, length = (long)U32(b, 36) * sector;
            if (sector is not (512 or 1024 or 2048 or 4096) || per == 0 || (per & (per - 1)) != 0 || tables is 0 or > 4 || length == 0) continue;
            var heap = fat + tables * length;
            var clusters = Math.Min(((long)U32(b, 32) * sector - (heap - start)) / (sector * per), length / 4 - 2);
            if (clusters is <= 0 or > 0x0FFFFFF0) continue;
            var v = new Fat32 { Tables = Enumerable.Range(0, tables).Select(i => fat + i * length).ToArray(), Heap = heap, Clusters = (uint)clusters, Root = U32(b, 44), Cluster = sector * per, How = at == 0 ? "inteiro" : "começo estragado, usei a cópia" };
            // A tabela começa sempre com o mesmo byte do setor de início. Sem isso, a posição está errada.
            var head = new byte[4];
            if (v.Valid(v.Root) && v.Heap < s.Size && v.Tables.Any(t => s.Get(t, head) && (U32(head, 0) & 0x0FFFFFFF) == (0x0FFFFF00u | b[21]))) return v;
        }
        return null;
    }

    private bool Valid(uint c) => c >= 2 && c < Clusters + 2L;
    private long At(uint c) => Heap + (c - 2L) * Cluster;

    /// <summary>Próximo cluster, tentando a segunda tabela se a primeira não servir. Zero quando acaba.</summary>
    private uint Next(RawSource s, uint c)
    {
        Span<byte> d = stackalloc byte[4];
        foreach (var t in Tables)
        {
            if (!s.Get(t + c * 4L, d)) continue;
            var n = U32(d, 0) & 0x0FFFFFFF;
            if (Valid(n)) return n;
            if (n >= 0x0FFFFFF8) return 0;
        }
        return 0;
    }

    public (int Files, int Folders) Load(RawSource s, RecoverTree tree, int root, Action<double> progress, CancellationToken ct)
    {
        int files = 0, folders = 0; long found = 0; var seen = new HashSet<uint>();
        var todo = new Queue<(uint First, int Node)>([(Root, root)]);
        while (todo.TryDequeue(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(dir.First)) continue;
            var data = new MemoryStream(); var part = new byte[Cluster]; var visited = new HashSet<uint>();
            for (var c = dir.First; c != 0 && data.Length < 64 << 20 && visited.Add(c); c = Next(s, c)) { s.Read(At(c), part); data.Write(part); }
            var d = data.GetBuffer().AsSpan(0, (int)data.Length); var name = new List<string>();
            for (var i = 0; i + 32 <= d.Length && d[i] != 0; i += 32)
            {
                var e = d.Slice(i, 32); var gone = e[0] == 0xE5;
                if ((e[11] & 0x3F) == 0x0F) // pedaço do nome comprido, guardado de trás pra frente
                {
                    if (!gone && (e[0] & 0x40) != 0) name.Clear();
                    name.Insert(0, Encoding.Unicode.GetString(e.Slice(1, 10)) + Encoding.Unicode.GetString(e.Slice(14, 12)) + Encoding.Unicode.GetString(e.Slice(28, 4)));
                    if (name.Count > 20) name.Clear();
                    continue;
                }
                var full = string.Concat(name).Split('\0')[0]; name.Clear();
                if ((e[11] & 8) != 0 || e[0] == '.') continue; // nome do volume, "." e ".."
                if (full.Length == 0) full = Short(e, gone);
                uint first = (uint)U16(e, 20) << 16 | U16(e, 26); long size = U32(e, 28); var when = Date(U16(e, 24), U16(e, 22));
                if ((e[11] & 16) != 0)
                {
                    if (!Valid(first)) continue;
                    var node = tree.Add(dir.Node, full, true, 0, when, gone); folders++;
                    if (!gone) todo.Enqueue((first, node));
                }
                else if (size == 0 || Valid(first) && size <= (long)Clusters * Cluster)
                { tree.Add(dir.Node, full, false, size, when, gone, new Item(this, first, gone, size)); files++; found += size; }
            }
            progress(Math.Min(99, 100.0 * found / Math.Max(1, (long)Clusters * Cluster)));
        }
        return (files, folders);
    }

    private static string Short(ReadOnlySpan<byte> e, bool gone)
    {
        var raw = e[..11].ToArray(); if (gone) raw[0] = (byte)'_'; else if (raw[0] == 5) raw[0] = 0xE5;
        string name = Dos.GetString(raw, 0, 8).TrimEnd(), ext = Dos.GetString(raw, 8, 3).TrimEnd();
        if ((e[12] & 8) != 0) name = name.ToLowerInvariant();
        if ((e[12] & 16) != 0) ext = ext.ToLowerInvariant();
        return ext.Length == 0 ? name : name + "." + ext;
    }

    private static DateTime? Date(int d, int t)
    {
        try { return new DateTime(1980 + (d >> 9), d >> 5 & 15, d & 31, t >> 11, t >> 5 & 63, (t & 31) * 2); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>Algum pedaço do lugar dele já é de outro arquivo.</summary>
    private bool Reused(RawSource s, Item f)
    {
        var d = new byte[1 << 16];
        for (long c = f.First, end = f.First + (f.Size + Cluster - 1) / Cluster; c < end;)
        {
            if (c >= Clusters + 2L) return true; var n = (int)Math.Min(d.Length / 4, end - c); if (!Tables.Any(t => s.Get(t + c * 4, d.AsSpan(0, n * 4)))) return true;
            for (var i = 0; i < n; i++) if ((U32(d, i * 4) & 0x0FFFFFFF) != 0) return true; c += n;
        }
        return false;
    }

    private long Copy(Item f, RawSource s, Sink write, CancellationToken ct)
    {
        var buffer = new byte[Math.Max(Cluster, 1 << 20)]; long bad = 0, done = 0; var c = f.First;
        while (done < f.Size)
        {
            ct.ThrowIfCancellationRequested();
            uint first = c; var n = 0; // junta clusters vizinhos numa leitura só
            while (c != 0 && n < buffer.Length && done + n < f.Size && c == first + n / Cluster)
            {
                n += Cluster;
                c = f.Gone ? Valid(c + 1) ? c + 1 : 0 : Next(s, c); // apagado perde a corrente: só dá pra supor que estava inteiro
            }
            var lost = n == 0; if (lost) n = buffer.Length;
            n = (int)Math.Min(n, f.Size - done);
            var data = buffer.AsSpan(0, n);
            if (lost) { data.Clear(); bad += n; } else bad += s.Read(At(first), data);
            write(data); done += n;
        }
        return bad;
    }
}
