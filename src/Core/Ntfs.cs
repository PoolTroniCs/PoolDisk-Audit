using System.Text;
using static PoolDiskAudit.Core.RawSource;

namespace PoolDiskAudit.Core;

/// <summary>
/// Lê a lista de arquivos do NTFS direto do disco, sem o Windows. Serve quando o começo da partição estragou:
/// usa a cópia do setor de início ou, sem ela, a própria tabela de arquivos (MFT).
/// </summary>
public sealed class Ntfs
{
    internal readonly record struct Run(long Vcn, long Lcn, long Count);
    private sealed class Entry : IContent
    {
        public required Ntfs Volume; public string? Name; public int Space = 9; public long Parent; public int ParentSeq, Seq, Unit;
        public bool Folder, InUse, HasData, Encrypted, Packed; public long Size, Ready; public DateTime? When; public byte[]? Resident; public List<Run> Runs = [];
        public long Start => Resident is null && Runs.Count > 0 && Runs[0] is { Vcn: 0, Lcn: >= 0 } r ? Volume.Start + r.Lcn * Volume.Cluster : -1;
        public long CopyTo(RawSource s, Sink w, CancellationToken ct) => Volume.Copy(this, s, w, ct);
        // Arquivo apagado ainda tem o endereço, mas o lugar pode já ser de outro. Se o começo não combina com o tipo do nome, avisa em vez de salvar como bom.
        public string? Doubt(RawSource s, string name) => DoubtOf(s, name, InUse, Size, Resident is not null, Unit, Start);
    }
    internal static string? DoubtOf(RawSource s, string name, bool inUse, long size, bool resident, int unit, long start) => !inUse && size > 0 && !resident && unit == 0 && start >= 0 && Recoverer.Looks(s, start, name) == false ? Recoverer.Taken : null;

    public long Start { get; private init; }
    public int Cluster { get; private init; }
    private int RecordSize { get; init; }
    private List<Run> _mft = [];
    /// <summary>Como consegui abrir, pra explicar no diagnóstico.</summary>
    public string How { get; private set; } = "";
    public int Broken { get; private set; }

    public static Ntfs? Open(RawSource s, long start, long length)
    {
        var boot = new byte[512];
        if (s.Get(start, boot) && FromBoot(s, boot, start) is { } main) { main.How = "inteiro"; return main; }
        // A cópia fica no último setor da partição.
        if (length > 512 && s.Get(start + length - 512, boot) && FromBoot(s, boot, start) is { } copy) { copy.How = "começo estragado, usei a cópia do final"; return copy; }
        // Sem nenhum dos dois: procura a MFT nos lugares padrão da formatação do Windows.
        for (var cluster = 512; cluster <= 65536; cluster *= 2)
            foreach (var lcn in new long[] { 0xC0000, 2, 4, 16 })
                if (FromMft(s, start + lcn * cluster, start) is { } found) return found;
        return null;
    }

    private static Ntfs? FromBoot(RawSource s, byte[] b, long start)
    {
        if (!b.AsSpan(3, 8).SequenceEqual("NTFS    "u8)) return null;
        int sector = U16(b, 11), per = b[13] <= 128 ? b[13] : 1 << (256 - b[13]), record = (sbyte)b[64] > 0 ? (sbyte)b[64] * per * sector : 1 << -(sbyte)b[64];
        if (sector is not (512 or 1024 or 2048 or 4096) || per == 0 || record is < 512 or > 65536) return null;
        var v = new Ntfs { Start = start, Cluster = sector * per, RecordSize = record };
        foreach (var lcn in new[] { I64(b, 48), I64(b, 56) }) // a MFT e o espelho dela
            if (v.ReadRecord(s, start + lcn * v.Cluster) is { } r && v.Parse(r) is { HasData: true, Runs.Count: > 0 } mft) { v._mft = mft.Runs; return v; }
        return null;
    }

    /// <summary>Abre a partir do registro 0 da MFT. Sem saber o começo da partição, ele sai da conta.</summary>
    public static Ntfs? FromMft(RawSource s, long at, long? start = null)
    {
        Span<byte> head = stackalloc byte[48];
        if (!s.Get(at, head) || !head[..4].SequenceEqual("FILE"u8)) return null;
        var record = (int)U32(head, 28);
        if (record is not (1024 or 2048 or 4096)) return null;
        var probe = new Ntfs { RecordSize = record, Cluster = 1 };
        if (probe.ReadRecord(s, at) is not { } raw || probe.Parse(raw) is not { Name: "$MFT", Runs.Count: > 0 } mft) return null;
        var cluster = ClusterOf(raw);
        if (cluster is < 512 or > 2 << 20 || (cluster & (cluster - 1)) != 0) return null;
        var v = new Ntfs { Start = start ?? at - mft.Runs[0].Lcn * cluster, Cluster = (int)cluster, RecordSize = record, _mft = mft.Runs };
        // O registro 5 é a pasta principal. Isso também descarta o espelho, que só tem os 4 primeiros.
        if (v.Start < 0 || v.ReadRecord(s, v.Start + mft.Runs[0].Lcn * cluster + 5L * record) is not { } root || v.Parse(root) is not { Name: ".", Folder: true }) return null;
        v.How = "começo estragado, montei pela tabela de arquivos";
        return v;
    }

    internal static long ClusterOf(byte[] r)
    {
        for (int at = U16(r, 20); at + 64 <= r.Length && U32(r, at) != 0xFFFFFFFF;)
        {
            if (U32(r, at) == 0x80 && r[at + 8] == 1) return I64(r, at + 40) / Math.Max(1, I64(r, at + 24) + 1);
            var n = (int)U32(r, at + 4); if (n < 16 || n > r.Length - at) break; at += n;
        }
        return 0;
    }

    private byte[]? ReadRecord(RawSource s, long at)
    {
        var r = new byte[RecordSize];
        return s.Get(at, r) && Fix(r) ? r : null;
    }

    /// <summary>O NTFS troca os 2 últimos bytes de cada setor por um número de controle. Confere e devolve os originais.</summary>
    private static bool Fix(Span<byte> r)
    {
        if (!r[..4].SequenceEqual("FILE"u8)) return false;
        int at = U16(r, 4), n = U16(r, 6);
        if (n < 2 || (n - 1) * 512 > r.Length || at + n * 2 > 510) return false;
        for (var i = 1; i < n; i++)
        {
            var end = r.Slice(i * 512 - 2, 2);
            if (!end.SequenceEqual(r.Slice(at, 2))) return false;
            r.Slice(at + i * 2, 2).CopyTo(end);
        }
        return true;
    }

    private Entry? Parse(ReadOnlySpan<byte> r)
    {
        var e = new Entry { Volume = this, Seq = U16(r, 16), InUse = (r[22] & 1) != 0, Folder = (r[22] & 2) != 0 };
        for (int at = U16(r, 20); at >= 24 && at + 24 <= r.Length && U32(r, at) != 0xFFFFFFFF;)
        {
            var size = (int)Math.Min(U32(r, at + 4), int.MaxValue);
            if (size < 24 || size > r.Length - at) break; // "at + size" estourava com tamanho estragado e derrubava a listagem inteira
            var a = r.Slice(at, size); at += size;
            var type = U32(a, 0);
            if (a[8] == 0)
            {
                int n = (int)Math.Min(U32(a, 16), int.MaxValue), from = U16(a, 20);
                if (from + (long)n > size) continue;
                var v = a.Slice(from, n);
                if (type == 0x10 && n >= 16) e.When = Time(I64(v, 8));
                else if (type == 0x30 && n >= 66 && 66 + v[64] * 2 <= n && (v[65] == 2 ? 5 : 1) is var space && space < e.Space) // 2 é o nome curto do DOS
                    (e.Name, e.Space, e.Parent, e.ParentSeq) = (Encoding.Unicode.GetString(v.Slice(66, v[64] * 2)), space, I64(v, 0) & 0xFFFFFFFFFFFF, U16(v, 6));
                else if (type == 0x80 && a[9] == 0) (e.HasData, e.Resident, e.Size, e.Ready) = (true, v.ToArray(), n, n);
                else if (type == 0xC0 && n >= 4 && U32(v, 0) == 0x80000017) e.Packed = true;
            }
            else if (type == 0x80 && a[9] == 0 && size >= 64)
            {
                e.HasData = true;
                if ((U16(a, 12) & 0x4000) != 0) e.Encrypted = true;
                var vcn = I64(a, 16);
                if (vcn == 0) { e.Size = I64(a, 48); e.Ready = I64(a, 56); e.Unit = (U16(a, 12) & 0xFF) != 0 ? U16(a, 34) : 0; }
                Runs(a[Math.Min(size, (int)U16(a, 32))..], vcn, e.Runs);
            }
        }
        return e;
    }

    private static void Runs(ReadOnlySpan<byte> d, long vcn, List<Run> list)
    {
        long lcn = 0;
        for (var i = 0; i < d.Length && d[i] != 0;)
        {
            int n = d[i] & 15, m = d[i] >> 4; i++;
            if (n is 0 or > 8 || m > 8 || i + n + m > d.Length) return;
            long count = 0, move = 0;
            for (var k = 0; k < n; k++) count |= (long)d[i + k] << (8 * k);
            for (var k = 0; k < m; k++) move |= (long)d[i + n + k] << (8 * k);
            if (m is > 0 and < 8 && (d[i + n + m - 1] & 0x80) != 0) move |= -1L << (8 * m);
            i += n + m;
            if (count <= 0 || count > 1L << 40) return;
            if (m > 0) lcn += move;
            list.Add(new(vcn, m == 0 ? -1 : lcn, count));
            vcn += count;
        }
    }

    private static DateTime? Time(long t) => t is > 0 and < 2650467743990000000 ? DateTime.FromFileTime(t) : null;

    public (int Files, int Folders) Load(RawSource s, RecoverTree tree, int root, Action<double> progress, CancellationToken ct)
    {
        var entries = new Dictionary<long, Entry>();
        var extra = new List<(long Base, Entry Part)>();
        var chunk = new byte[4 << 20];
        long number = 0; var patient = s.Patient; var clock = System.Diagnostics.Stopwatch.StartNew();
        // A lista de trechos da MFT pode crescer durante a leitura: a continuação dela fica nela mesma.
        for (var i = 0; i < _mft.Count; i++)
        {
            var run = _mft[i];
            number = run.Vcn * Cluster / RecordSize;
            if (run.Lcn < 0) continue;
            for (long at = 0, all = run.Count * Cluster; at < all; at += chunk.Length)
            {
                ct.ThrowIfCancellationRequested();
                var n = (int)Math.Min(chunk.Length, all - at);
                // Cada pedacinho da lista vale vários arquivos: insiste nela, mas sem passar horas num disco que trava.
                s.Patient = patient || clock.Elapsed.TotalMinutes < 5;
                Broken += s.Read(Start + run.Lcn * Cluster + at, chunk.AsSpan(0, n)) / RecordSize;
                for (var p = 0; p + RecordSize <= n; p += RecordSize, number++)
                {
                    var r = chunk.AsSpan(p, RecordSize);
                    if (!r[..4].SequenceEqual("FILE"u8)) continue;
                    if (!Fix(r)) { Broken++; continue; }
                    var link = I64(r, 32); var owner = link & 0xFFFFFFFFFFFF; // a continuação da própria lista aponta pro registro 0, mas com número de uso: só zero inteiro é registro principal
                    if (Parse(r) is not { } e) continue;
                    if (link == 0) { entries[number] = e; continue; }
                    if (owner == number || !e.InUse) continue;
                    extra.Add((owner, e));
                }
                progress(Math.Min(99, 100.0 * (run.Vcn * Cluster + at) / Math.Max(1, _mft.Sum(x => x.Count) * Cluster)));
            }
            if (i == _mft.Count - 1)
                foreach (var part in extra.Where(x => x.Base == 0).SelectMany(x => x.Part.Runs).OrderBy(x => x.Vcn))
                    if (part.Vcn >= _mft[^1].Vcn + _mft[^1].Count) _mft.Add(part);
        }
        s.Patient = patient;
        foreach (var (owner, part) in extra)
        {
            if (!entries.TryGetValue(owner, out var e)) continue;
            if (part.Name is not null && part.Space < e.Space) (e.Name, e.Space, e.Parent, e.ParentSeq) = (part.Name, part.Space, part.Parent, part.ParentSeq);
            if (!part.HasData) continue;
            e.HasData = true; e.Encrypted |= part.Encrypted;
            if (part.Size > 0 || part.Resident is not null) (e.Size, e.Ready, e.Unit, e.Resident) = (part.Size, part.Ready, part.Unit, part.Resident);
            e.Runs.AddRange(part.Runs);
        }

        var nodes = new Dictionary<long, int> { [5] = root };
        int? lost = null; int files = 0, folders = 0;
        int Lost() => lost ??= tree.Add(root, "Sem pasta (a original sumiu)", true);
        int FolderOf(Entry e)
        {
            // Sobe até uma pasta que já está na árvore e desce criando as que faltam.
            var chain = new List<(long Number, Entry Folder)>(); var child = e;
            while (true)
            {
                if (child.Parent < 24 && child.Parent != 5) return -1; // pasta interna do NTFS
                if (nodes.TryGetValue(child.Parent, out var known)) { if (child.Parent != 5 && !Match(entries[child.Parent], child)) known = Lost(); return Build(known); }
                if (!entries.TryGetValue(child.Parent, out var up) || !up.Folder || up.Name is null || !Match(up, child) || chain.Count > 200 || chain.Exists(c => c.Number == child.Parent)) return Build(Lost());
                chain.Add((child.Parent, up)); child = up;
            }
            int Build(int at)
            {
                for (var i = chain.Count - 1; i >= 0; i--) { at = nodes[chain[i].Number] = tree.Add(at, chain[i].Folder.Name!, true, 0, chain[i].Folder.When, !chain[i].Folder.InUse); folders++; }
                return at;
            }
        }
        foreach (var (n, e) in entries)
        {
            if (e.Name is null || n < 24 && n != 5 || n == 5) continue; // os primeiros são do próprio NTFS
            ct.ThrowIfCancellationRequested();
            if (e.Folder) { if (!nodes.ContainsKey(n)) { var parent = FolderOf(e); if (parent >= 0 && nodes.TryAdd(n, 0)) { nodes[n] = tree.Add(parent, e.Name, true, 0, e.When, !e.InUse); folders++; } } continue; }
            if (!e.HasData || e.Size < 0) continue;
            e.Runs.Sort((a, b) => a.Vcn.CompareTo(b.Vcn));
            var home = FolderOf(e); if (home < 0) continue;
            tree.Add(home, e.Name, false, e.Size, e.When, !e.InUse, e, e.Size > s.Size ? "Registro estragado, com tamanho impossível" : e.Encrypted ? "Criptografado pelo Windows (EFS)" : e.Packed ? "Arquivo de sistema compactado pelo Windows" : null);
            files++;
        }
        return (files, folders);
    }

    // Ao apagar uma pasta, o Windows soma 1 no número dela.
    private static bool Match(Entry folder, Entry child) => child.ParentSeq == folder.Seq || !folder.InUse && folder.Seq == (ushort)(child.ParentSeq + 1);

    private long Copy(Entry e, RawSource s, Sink write, CancellationToken ct)
    {
        if (e.Resident is not null) { write(e.Resident); return 0; }
        var buffer = new byte[Math.Max(1 << 20, e.Unit > 0 ? Cluster << e.Unit : 0)];
        long bad = 0, done = 0, ready = Math.Min(e.Ready, e.Size);
        var step = e.Unit > 0 ? (long)Cluster << e.Unit : Math.Max(Cluster, buffer.Length / Cluster * Cluster);
        while (done < e.Size)
        {
            ct.ThrowIfCancellationRequested();
            var n = (int)Math.Min(step, e.Size - done);
            var data = buffer.AsSpan(0, n);
            if (done >= ready) data.Clear();
            else if (e.Unit > 0) bad += Unpack(e, s, done / Cluster, data);
            else bad += Fill(e, s, done, data);
            if (done < ready && done + n > ready) data[(int)(ready - done)..].Clear();
            write(data);
            done += n;
        }
        return bad;
    }

    private long Fill(Entry e, RawSource s, long from, Span<byte> data)
    {
        long bad = 0;
        while (data.Length > 0)
        {
            var i = Find(e.Runs, from / Cluster);
            int n;
            if (i < 0)
            {
                // Faltou a informação de onde está esse pedaço.
                var next = ~i < e.Runs.Count ? e.Runs[~i].Vcn * Cluster - from : long.MaxValue;
                n = (int)Math.Min(data.Length, next); data[..n].Clear(); bad += n;
            }
            else
            {
                var r = e.Runs[i]; n = (int)Math.Min(data.Length, (r.Vcn + r.Count) * Cluster - from);
                if (r.Lcn < 0) data[..n].Clear(); else bad += s.Read(Start + r.Lcn * Cluster + from - r.Vcn * Cluster, data[..n]);
            }
            from += n; data = data[n..];
        }
        return bad;
    }

    private static int Find(List<Run> runs, long vcn)
    {
        int low = 0, high = runs.Count - 1;
        while (low <= high) { var m = (low + high) / 2; if (vcn < runs[m].Vcn) high = m - 1; else if (vcn >= runs[m].Vcn + runs[m].Count) low = m + 1; else return m; }
        return ~low;
    }

    private long Unpack(Entry e, RawSource s, long vcn, Span<byte> data)
    {
        int unit = 1 << e.Unit, used = 0;
        for (; used < unit; used++) { var i = Find(e.Runs, vcn + used); if (i >= 0 && e.Runs[i].Lcn < 0) break; if (i < 0) break; }
        if (used == 0) { var hole = Find(e.Runs, vcn) < 0; data.Clear(); return hole ? data.Length : 0; }
        if (used == unit) return Fill(e, s, vcn * Cluster, data);
        var raw = new byte[used * Cluster]; var bad = Fill(e, s, vcn * Cluster, raw);
        var full = new byte[unit * Cluster];
        if (!Lznt1(raw, full)) bad = Math.Max(bad, data.Length);
        full.AsSpan(0, data.Length).CopyTo(data);
        return bad;
    }

    /// <summary>Descompacta o formato que o NTFS usa em "Compactar conteúdo".</summary>
    internal static bool Lznt1(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int i = 0, o = 0;
        while (i + 2 <= src.Length && o < dst.Length)
        {
            var head = U16(src, i); if (head == 0) return true;
            i += 2; var end = i + (head & 0xFFF) + 1; if (end > src.Length) return false;
            var begin = o;
            if ((head & 0x8000) == 0) { var n = Math.Min(end - i, dst.Length - o); src.Slice(i, n).CopyTo(dst[o..]); o += n; i = end; continue; }
            while (i < end)
            {
                int flags = src[i++];
                for (var bit = 0; bit < 8 && i < end; bit++, flags >>= 1)
                {
                    if ((flags & 1) == 0) { if (o >= dst.Length) return false; dst[o++] = src[i++]; continue; }
                    if (i + 2 > end) return false;
                    var token = U16(src, i); i += 2;
                    int shift = 12; for (var at = o - begin - 1; at >= 16; at >>= 1) shift--;
                    int back = (token >> shift) + 1, length = (token & ((1 << shift) - 1)) + 3;
                    if (back > o - begin || o + length > dst.Length) return false;
                    for (; length > 0; length--, o++) dst[o] = dst[o - back];
                }
            }
            o = Math.Min(dst.Length, begin + 4096);
        }
        return true;
    }
}
