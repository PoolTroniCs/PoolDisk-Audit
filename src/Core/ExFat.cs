using System.Text;
using static PoolDiskAudit.Core.RawSource;

namespace PoolDiskAudit.Core;

/// <summary>Lê a lista de arquivos do exFAT direto do disco, usando a cópia do começo se o original estragou.</summary>
public sealed class ExFat
{
    private sealed record Item(ExFat Volume, uint First, bool Straight, long Size, long Ready, bool Gone) : IContent
    {
        public long Start => Volume.Valid(First) ? Volume.At(First) : -1;
        public string? Doubt(RawSource s, string name) => Gone && Size > 0 ? Volume.Reused(s, this) ? Recoverer.Taken : Recoverer.Looks(s, Start, name) == true ? null : Recoverer.Guess : null;
        public long CopyTo(RawSource s, Sink w, CancellationToken ct) => Volume.Copy(this, s, w, ct);
    }
    private long Fat { get; init; }
    private long Heap { get; init; }
    private uint Clusters { get; init; }
    private uint Root { get; init; }
    private int Cluster { get; init; }
    public long Length { get; private init; }
    public string How { get; private init; } = "";

    public static ExFat? Open(RawSource s, long start)
    {
        var b = new byte[512];
        foreach (var (at, how) in new[] { (0L, "inteiro"), (12 * 512, "começo estragado, usei a cópia"), (12 * 4096, "começo estragado, usei a cópia") })
        {
            if (!s.Get(start + at, b) || !b.AsSpan(3, 8).SequenceEqual("EXFAT   "u8) || b[108] is < 9 or > 12 || b[109] > 25 - b[108]) continue;
            var sector = 1 << b[108];
            var v = new ExFat { Fat = start + (long)U32(b, 80) * sector, Heap = start + (long)U32(b, 88) * sector, Clusters = U32(b, 92), Root = U32(b, 96), Cluster = sector << b[109], Length = I64(b, 72) * sector, How = how };
            if (v.Valid(v.Root) && v.Heap < s.Size && v.HasBitmap(s)) return v;
        }
        return null;
    }

    /// <summary>A pasta principal sempre tem o mapa de espaço logo no começo. Sem ele, a posição está errada.</summary>
    private bool HasBitmap(RawSource s)
    {
        var d = new byte[512]; if (!s.Get(At(Root), d)) return false;
        for (var i = 0; i < d.Length; i += 32) if (d[i] == 0x81) { _used = U32(d, i + 20); return true; }
        return false;
    }

    private uint _used; // onde fica o mapa de espaço usado
    private bool Reused(RawSource s, Item f)
    {
        if (!Valid(_used)) return true; var d = new byte[1 << 16];
        for (long c = f.First - 2L, end = c + (f.Size + Cluster - 1) / Cluster; c < end;)
        {
            if (c >= Clusters) return true; var n = (int)Math.Min(d.Length * 8L - 8, end - c); if (!s.Get(At(_used) + c / 8, d.AsSpan(0, (int)((c % 8 + n + 7) / 8)))) return true;
            for (var i = 0; i < n; i++) if ((d[(c % 8 + i) / 8] >> (int)((c + i) % 8) & 1) != 0) return true; c += n;
        }
        return false;
    }

    private bool Valid(uint c) => c >= 2 && c < Clusters + 2L;
    private long At(uint c) => Heap + (c - 2L) * Cluster;

    /// <summary>Próximo cluster. Zero quando acaba ou a tabela está estragada.</summary>
    private uint Next(RawSource s, uint c, bool straight)
    {
        if (straight) return Valid(c + 1) ? c + 1 : 0;
        Span<byte> d = stackalloc byte[4];
        return s.Get(Fat + c * 4L, d) && U32(d, 0) is var n && Valid(n) ? n : 0;
    }

    public (int Files, int Folders) Load(RawSource s, RecoverTree tree, int root, Action<double> progress, CancellationToken ct)
    {
        int files = 0, folders = 0; var seen = new HashSet<uint>(); long found = 0;
        var todo = new Queue<(uint First, bool Straight, long Size, int Node)>([(Root, false, 256L << 20, root)]);
        while (todo.TryDequeue(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(dir.First)) continue;
            var data = new MemoryStream(); var part = new byte[Cluster]; var visited = new HashSet<uint>();
            for (var c = dir.First; c != 0 && data.Length < Math.Min(dir.Size, 256L << 20) && visited.Add(c); c = Next(s, c, dir.Straight))
            {
                s.Read(At(c), part); data.Write(part);
                if (part[^32] == 0) break; // 0 marca o fim da pasta
            }
            var d = data.GetBuffer().AsSpan(0, (int)data.Length);
            for (var i = 0; i + 96 <= d.Length && d[i] != 0; i += 32)
            {
                if ((d[i] & 0x7F) != 5) continue;
                var gone = d[i] == 5; int more = d[i + 1];
                if (more is < 2 or > 18 || i + 32 * (more + 1) > d.Length || (d[i + 32] & 0x7F) != 0x40) continue;
                var stream = d.Slice(i + 32, 32); int length = stream[3]; var name = new StringBuilder();
                for (var k = 2; k <= more && name.Length < length; k++) if ((d[i + 32 * k] & 0x7F) == 0x41) name.Append(Encoding.Unicode.GetString(d.Slice(i + 32 * k + 2, 30)));
                if (name.Length < length || length == 0) continue;
                name.Length = length;
                uint first = U32(stream, 20); long size = I64(stream, 24); var straight = (stream[1] & 2) != 0 || gone;
                if (size < 0 || size > Clusters * (long)Cluster || size > 0 && !Valid(first)) continue;
                var when = Date(U32(d, i + 12));
                if ((U16(d, i + 4) & 16) != 0)
                {
                    var node = tree.Add(dir.Node, name.ToString(), true, 0, when, gone); folders++;
                    if (!gone && size > 0) todo.Enqueue((first, straight, size, node));
                }
                else { tree.Add(dir.Node, name.ToString(), false, size, when, gone, new Item(this, first, straight, size, Math.Clamp(I64(stream, 8), 0, size), gone)); files++; found += size; }
                i += 32 * more;
            }
            progress(Math.Min(99, 100.0 * found / Math.Max(1, Clusters * (long)Cluster)));
        }
        return (files, folders);
    }

    private static DateTime? Date(uint t)
    {
        try { return new DateTime(1980 + (int)(t >> 25), (int)(t >> 21 & 15), (int)(t >> 16 & 31), (int)(t >> 11 & 31), (int)(t >> 5 & 63), (int)(t & 31) * 2); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private long Copy(Item f, RawSource s, Sink write, CancellationToken ct)
    {
        var buffer = new byte[Math.Max(Cluster, 1 << 20)]; long bad = 0, done = 0; var c = f.First;
        while (done < f.Size)
        {
            ct.ThrowIfCancellationRequested();
            // Junta clusters vizinhos numa leitura só.
            uint first = c; var n = 0;
            while (c != 0 && n < buffer.Length && done + n < f.Size && c == first + n / Cluster) { n += Cluster; c = Next(s, c, f.Straight); }
            var lost = n == 0; if (lost) n = buffer.Length; // a corrente quebrou
            n = (int)Math.Min(n, f.Size - done);
            var data = buffer.AsSpan(0, n);
            if (lost) { data.Clear(); bad += n; }
            else if (done >= f.Ready) data.Clear();
            else { bad += s.Read(At(first), data); if (done + n > f.Ready) data[(int)(f.Ready - done)..].Clear(); }
            write(data); done += n;
        }
        return bad;
    }
}
