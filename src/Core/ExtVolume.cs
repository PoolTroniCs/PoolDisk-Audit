using System.Text;

namespace PoolDiskAudit.Core;

/// <summary>ext2, ext3 e ext4, do Linux. Lê os três; grava no ext4 que foi desligado certo.</summary>
public sealed class ExtVolume : AlienVolume
{
    private sealed class Ino(uint n, byte[] b)
    {
        public readonly uint N = n; public readonly byte[] B = b;
        public int Mode => U16(B, 0); public bool Folder => (Mode & 0xF000) == 0x4000; public bool File => (Mode & 0xF000) == 0x8000;
        public long Size { get => U32(B, 4) | (long)U32(B, 0x6C) << 32; set { P32(B, 4, value); P32(B, 0x6C, value >> 32); } }
        public uint Flags { get => U32(B, 0x20); set => P32(B, 0x20, value); }
        public int Links { get => U16(B, 0x1A); set => P16(B, 0x1A, value); }
    }
    private readonly record struct Run(long Logical, long At, int Count, bool Blank);

    private byte[] _sb = []; private int _bs, _ipg, _bpg, _isize, _dsize, _first, _groups; private long _blocks; private uint _compat, _incompat, _ro, _seed; private bool _sum, _gsum;

    private static int U16(ReadOnlySpan<byte> b, int o) => BitConverter.ToUInt16(b[o..]); private static uint U32(ReadOnlySpan<byte> b, int o) => BitConverter.ToUInt32(b[o..]);
    private static void P16(Span<byte> b, int o, long v) => BitConverter.TryWriteBytes(b[o..], (ushort)v); private static void P32(Span<byte> b, int o, long v) => BitConverter.TryWriteBytes(b[o..], (uint)v);

    private ExtVolume(Ledger l) : base(l) => Reload();
    public static ExtVolume? Open(Ledger l)
    {
        if (l.Length < 1 << 20) return null; var s = l.Read(1024, 1024); if (U16(s, 56) != 0xEF53 || U32(s, 24) > 6 || U32(s, 32) == 0 || U32(s, 40) == 0) return null;
        return new(l);
    }

    protected override void Reload()
    {
        _sb = L.Read(1024, 1024); _bs = 1024 << (int)U32(_sb, 24); _first = (int)U32(_sb, 20); _bpg = (int)U32(_sb, 32); _ipg = (int)U32(_sb, 40); _isize = U32(_sb, 76) == 0 ? 128 : U16(_sb, 88);
        (_compat, _incompat, _ro) = (U32(_sb, 92), U32(_sb, 96), U32(_sb, 100)); var wide = (_incompat & 0x80) != 0; _dsize = wide ? U16(_sb, 0xFE) : 32; _blocks = U32(_sb, 4) | (wide ? (long)U32(_sb, 0x150) << 32 : 0);
        _groups = (int)((_blocks - _first + _bpg - 1) / _bpg); (_sum, _gsum) = ((_ro & 0x400) != 0, (_ro & 0x410) != 0); _seed = (_incompat & 0x2000) != 0 ? U32(_sb, 0x270) : Crc(~0u, _sb.AsSpan(104, 16));
        if (_isize < 128 || _dsize < 32) throw new AppException("O começo desse disco do Linux está estragado.");
        if ((_incompat & ~0x3E3D7u) != 0 || (_incompat & 0x11) != 0) throw new AppException("Esse Linux usa um recurso que ainda não sei ler.");
        ReadOnly = (_incompat & 4) != 0 ? "Esse disco não foi desligado certo no Linux. Aqui só dá pra ler. Ligue ele no Linux uma vez, desligue normal e volte."
            : (U16(_sb, 58) & 3) != 1 ? "O Linux marcou que esse disco tem erros. Aqui só dá pra ler. Passe o verificador (fsck) no Linux antes."
            : (_incompat & 0x40) == 0 ? "É ext2 ou ext3, um formato antigo. Aqui só dá pra ler."
            : (_incompat & ~0x22C2u) != 0 || (_ro & ~0x47Bu) != 0 || (_compat & 0x200) != 0 || _sum && _sb[0x175] != 1 ? "Esse Linux usa um recurso que ainda não sei gravar. Aqui só dá pra ler." : null;
    }

    // Tira o "desligado certo" do superbloco enquanto a mudança não termina. O Linux e o fsck entendem que precisa verificar,
    // e este app, em outro PC, abre só pra ler.
    protected override Action<byte[]>? Guard => page =>
    {
        var sb = page.AsSpan(1024, 1024); P16(sb, 58, U16(sb, 58) & ~1);
        if (_sum) P32(sb, 0x3FC, Crc(~0u, sb[..0x3FC]));
    };

    public override string System => (_incompat & 0x40) != 0 ? "ext4" : (_compat & 4) != 0 ? "ext3" : "ext2";
    public override string Label => Encoding.UTF8.GetString(_sb, 120, 16).TrimEnd('\0');
    public override long? Free => FreeBlocks * _bs;
    private long FreeBlocks { get => U32(_sb, 12) | (_dsize >= 64 ? (long)U32(_sb, 0x158) << 32 : 0); set { P32(_sb, 12, value); if (_dsize >= 64) P32(_sb, 0x158, value >> 32); } }

    // Estrutura
    private long DescAt(int g) => (long)(_first + 1) * _bs + (long)g * _dsize;
    private byte[] Desc(int g) => g < 0 || g >= _groups ? throw Broken() : L.Read(DescAt(g), _dsize);
    private void SaveDesc(int g, byte[] d)
    {
        if (_sum) { P16(d, 0x1E, 0); P16(d, 0x1E, Crc(Crc(_seed, BitConverter.GetBytes(g)), d) & 0xFFFF); }
        else if (_gsum) { var c = Ext4.Crc(Ext4.Crc(Ext4.Crc(0xFFFF, _sb.AsSpan(104, 16)), BitConverter.GetBytes(g)), d.AsSpan(0, 0x1E)); P16(d, 0x1E, _dsize > 32 ? Ext4.Crc(c, d.AsSpan(32)) : c); }
        L.Write(DescAt(g), d);
    }
    private long Wide(byte[] d, int lo, int hi) => U32(d, lo) | (_dsize >= 64 ? (long)U32(d, hi) << 32 : 0);
    private int Count(byte[] d, int lo, int hi) => U16(d, lo) | (_dsize >= 64 ? U16(d, hi) << 16 : 0);
    private void Count(byte[] d, int lo, int hi, int v) { P16(d, lo, v); if (_dsize >= 64) P16(d, hi, v >> 16); }
    private void SaveSuper() { P32(_sb, 48, Now()); if (_sum) P32(_sb, 0x3FC, Crc(~0u, _sb.AsSpan(0, 0x3FC))); L.Write(1024, _sb); }
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static AppException Broken() => new("A estrutura desse disco do Linux está estragada nesse ponto.");

    private long InodeAt(uint n) => n == 0 ? throw Broken() : Wide(Desc((int)((n - 1) / _ipg)), 8, 0x28) * _bs + (n - 1) % _ipg * (long)_isize;
    private Ino Get(uint n) => new(n, L.Read(InodeAt(n), _isize));
    private uint SeedOf(Ino i) => Crc(Crc(_seed, BitConverter.GetBytes(i.N)), i.B.AsSpan(0x64, 4));
    private void Save(Ino i)
    {
        if (_sum)
        {
            var high = _isize > 128 && U16(i.B, 0x80) >= 4; P16(i.B, 0x7C, 0); if (high) P16(i.B, 0x82, 0);
            var c = Crc(SeedOf(i), i.B); P16(i.B, 0x7C, c); if (high) P16(i.B, 0x82, c >> 16);
        }
        L.Write(InodeAt(i.N), i.B);
    }

    /// <summary>Onde estão os pedaços do arquivo, e os blocos gastos só pra guardar essa lista.</summary>
    private (List<Run> Data, List<long> Extra) Map(Ino i)
    {
        var data = new List<Run>(); var extra = new List<long>();
        if ((i.Flags & 0x10000000) != 0) throw new AppException("Esse arquivo está guardado de um jeito que ainda não sei ler.");
        if ((i.Flags & 0x80000) != 0) Node(i.B.AsSpan(0x28, 60).ToArray(), 0);
        else
        {
            for (var k = 0; k < 12; k++) if (U32(i.B, 0x28 + 4 * k) is > 0 and var b) Add(k, b, 1, false);
            long at = 12, per = _bs / 4; for (var level = 1; level <= 3; level++) { var span = (long)Math.Pow(per, level); if (U32(i.B, 0x28 + 4 * (11 + level)) is > 0 and var b) Old(b, at, level, span / per); at += span; }
        }
        return (data, extra);
        void Add(long logical, long at, int n, bool blank)
        {
            if (at <= 0 || at + n > _blocks) throw Broken();
            if (data.Count > 0 && data[^1] is var p && p.Logical + p.Count == logical && p.At + p.Count == at && p.Blank == blank && p.Count + n <= 32768) data[^1] = p with { Count = p.Count + n }; else data.Add(new(logical, at, n, blank));
        }
        void Node(byte[] b, int deep)
        {
            if (U16(b, 0) != 0xF30A || deep > 5 || 12 + 12 * U16(b, 2) > b.Length) throw Broken();
            for (var k = 0; k < U16(b, 2); k++)
            {
                var o = 12 + 12 * k;
                if (U16(b, 6) == 0) { var n = U16(b, o + 4); Add(U32(b, o), U32(b, o + 8) | (long)U16(b, o + 6) << 32, n > 32768 ? n - 32768 : n, n > 32768); }
                else { var next = U32(b, o + 4) | (long)U16(b, o + 8) << 32; if (next <= 0 || next >= _blocks) throw Broken(); extra.Add(next); Node(L.Read(next * _bs, _bs), deep + 1); }
            }
        }
        void Old(long b, long at, int level, long step)
        {
            if (b >= _blocks) throw Broken(); extra.Add(b); var list = L.Read(b * _bs, _bs);
            for (var k = 0; k < _bs / 4; k++) if (U32(list, 4 * k) is > 0 and var x) { if (level == 1) Add(at + k, x, 1, false); else Old(x, at + k * step, level - 1, step / (_bs / 4)); }
        }
    }

    // Pastas
    private int Limit => _sum ? _bs - 12 : _bs;
    private IEnumerable<(string Name, uint N, int Type, long Block, int At, int Before)> Entries(Ino dir)
    {
        if (!dir.Folder) throw new AppException("Isso não é uma pasta.");
        foreach (var run in Map(dir).Data) for (var k = 0; k < run.Count; k++)
        {
            var b = L.Read((run.At + k) * _bs, _bs); var before = -1;
            for (var o = 0; o + 8 <= _bs;)
            {
                int size = U16(b, o + 4), n = b[o + 6]; if (size < 8 || size % 4 != 0 || o + size > _bs || n + 8 > size) throw Broken();
                if (U32(b, o) != 0) yield return (Encoding.UTF8.GetString(b, o + 8, n), U32(b, o), (_incompat & 2) != 0 ? b[o + 7] : 0, run.At + k, o, before);
                before = o; o += size;
            }
        }
    }
    private Ino Find(string path)
    {
        var at = Get(2);
        foreach (var name in Split(path)) { var e = Entries(at).FirstOrDefault(e => e.Name == name); if (e.N == 0) throw new AppException($"Não achei \"{name}\". Abra a pasta de novo."); at = Get(e.N); }
        return at;
    }
    private static DateTime? When(Ino i) { try { return DateTimeOffset.FromUnixTimeSeconds((int)U32(i.B, 16) + ((i.B.Length > 0x88 && U16(i.B, 0x80) >= 12 ? U32(i.B, 0x88) & 3L : 0) << 32)).LocalDateTime; } catch (ArgumentOutOfRangeException) { return null; } }

    public override List<AlienItem> List(string path)
    {
        var list = new List<AlienItem>();
        foreach (var e in Entries(Find(path)))
        {
            if (e.Name is "." or "..") continue; var i = Get(e.N);
            list.Add(new(e.Name, i.Folder, i.File ? i.Size : 0, When(i), i.Folder || i.File ? (i.Flags & 0x800) != 0 ? "criptografado" : null : (i.Mode & 0xF000) == 0xA000 ? "atalho do Linux" : "especial do Linux"));
        }
        return list;
    }

    public override void CopyOut(string path, Stream to, Action<int> tick, CancellationToken ct)
    {
        var i = Find(path); if (!i.File || (i.Flags & 0x800) != 0) throw new AppException("Isso não é um arquivo comum."); var size = i.Size; var at = 0L; var none = new byte[1 << 16];
        void Blank(long until) { while (at < until) { ct.ThrowIfCancellationRequested(); var n = (int)Math.Min(none.Length, until - at); to.Write(none, 0, n); at += n; tick(n); } }
        foreach (var r in Map(i).Data.OrderBy(r => r.Logical))
        {
            Blank(Math.Min(size, r.Logical * _bs)); if (r.Blank) { Blank(Math.Min(size, (r.Logical + r.Count) * _bs)); continue; }
            for (long done = 0, all = (long)r.Count * _bs; done < all && at < size;) { ct.ThrowIfCancellationRequested(); var n = (int)Math.Min(RawIo.Size, all - done); var real = (int)Math.Min(n, size - at); to.Write(L.Direct(r.At * _bs + done, n)[..real]); done += n; at += real; tick(real); }
        }
        Blank(size);
    }

    // Gravação
    private bool HasSuper(int g) { if ((_ro & 1) == 0 || g <= 1) return true; foreach (var n in new[] { 3, 5, 7 }) { var x = g; while (x % n == 0) x /= n; if (x == 1) return true; } return false; }
    private byte[] BlockBits(int g, byte[] d)
    {
        if ((U16(d, 0x12) & 2) == 0) return L.Read(Wide(d, 0, 0x20) * _bs, _bs);
        // Grupo que o Linux nunca usou: a lista ainda não existe, e é preciso montar do jeito que ele montaria.
        var b = new byte[_bs]; void Set(long n) => b[n >> 3] |= (byte)(1 << (int)(n & 7)); var from = _first + (long)g * _bpg; var size = Math.Min(_bpg, _blocks - from);
        if (HasSuper(g)) for (var n = 0; n < 1 + ((long)_groups * _dsize + _bs - 1) / _bs + U16(_sb, 0xCE); n++) Set(n);
        void Own(long at) { if (at >= from && at < from + size) Set(at - from); }
        Own(Wide(d, 0, 0x20)); Own(Wide(d, 4, 0x24)); for (long n = 0, t = Wide(d, 8, 0x28); n < ((long)_ipg * _isize + _bs - 1) / _bs; n++) Own(t + n);
        for (var n = size; n < _bs * 8; n++) Set(n); return b;
    }
    private void SaveBlockBits(int g, byte[] d, byte[] bits, int change)
    {
        P16(d, 0x12, U16(d, 0x12) & ~2); Count(d, 0x0C, 0x2C, Count(d, 0x0C, 0x2C) + change); L.Write(Wide(d, 0, 0x20) * _bs, bits);
        if (_sum) { var c = Crc(_seed, bits.AsSpan(0, _bpg / 8)); P16(d, 0x18, c); if (_dsize >= 0x3A) P16(d, 0x38, c >> 16); }
        SaveDesc(g, d); FreeBlocks += change;
    }
    private List<(long At, int Count)> Take(long count, int near)
    {
        var got = new List<(long, int)>(); if (count == 0) return got; if (FreeBlocks < count + 64) throw new AppException("Não tem espaço livre suficiente nesse disco.");
        foreach (var least in new[] { 1024, 1 })
            for (var k = 0; k < _groups && count > 0; k++)
            {
                var g = (near + k) % _groups; var d = Desc(g); if (Count(d, 0x0C, 0x2C) < Math.Min(least, count)) continue;
                var bits = BlockBits(g, d); var from = _first + (long)g * _bpg; var size = (int)Math.Min(_bpg, _blocks - from); var took = 0; bool Busy(int n) => (bits[n >> 3] & (1 << (n & 7))) != 0;
                for (var n = 0; n < size && count > 0;)
                {
                    if ((n & 7) == 0 && bits[n >> 3] == 0xFF) { n += 8; continue; }
                    if (Busy(n)) { n++; continue; }
                    var end = n; while (end < size && end - n < count && !Busy(end)) end++;
                    if (end - n >= Math.Min(least, count)) { for (var x = n; x < end; x++) bits[x >> 3] |= (byte)(1 << (x & 7)); got.Add((from + n, end - n)); took += end - n; count -= end - n; }
                    n = Math.Max(end, n + 1);
                }
                if (took > 0) SaveBlockBits(g, d, bits, -took);
            }
        return count == 0 ? got : throw new AppException("O espaço livre desse disco não bate com o que ele diz. Passe o verificador (fsck) no Linux.");
    }
    private void Give(IEnumerable<(long At, int Count)> runs)
    {
        foreach (var group in runs.SelectMany(r => { var parts = new List<(int G, int N, int Count)>(); for (var at = r.At; at < r.At + r.Count;) { var g = (int)((at - _first) / _bpg); var n = (int)((at - _first) % _bpg); var c = (int)Math.Min(r.At + r.Count - at, _bpg - n); parts.Add((g, n, c)); at += c; } return parts; }).GroupBy(p => p.G))
        {
            var d = Desc(group.Key); var bits = BlockBits(group.Key, d); var gave = 0;
            foreach (var p in group) for (var n = p.N; n < p.N + p.Count; n++) { if ((bits[n >> 3] & (1 << (n & 7))) == 0) throw Broken(); bits[n >> 3] &= (byte)~(1 << (n & 7)); gave++; }
            SaveBlockBits(group.Key, d, bits, gave);
        }
    }

    private void SaveInodeBits(int g, byte[] d, byte[] bits, int change, bool folder, int unused)
    {
        P16(d, 0x12, U16(d, 0x12) & ~1); Count(d, 0x0E, 0x2E, Count(d, 0x0E, 0x2E) + change); if (folder) Count(d, 0x10, 0x30, Count(d, 0x10, 0x30) - change);
        if (_gsum && unused >= 0) Count(d, 0x1C, 0x32, Math.Min(Count(d, 0x1C, 0x32), unused)); L.Write(Wide(d, 4, 0x24) * _bs, bits);
        if (_sum) { var c = Crc(_seed, bits.AsSpan(0, _ipg / 8)); P16(d, 0x1A, c); if (_dsize >= 0x3C) P16(d, 0x3A, c >> 16); }
        SaveDesc(g, d); P32(_sb, 16, U32(_sb, 16) + change);
    }
    private Ino NewInode(Ino parent, bool folder, DateTime when)
    {
        var near = (int)((parent.N - 1) / _ipg);
        for (var k = 0; k < _groups; k++)
        {
            var g = (near + k) % _groups; var d = Desc(g); if (Count(d, 0x0E, 0x2E) == 0) continue; byte[] bits;
            if ((U16(d, 0x12) & 1) != 0) { bits = new byte[_bs]; for (var n = _ipg; n < _bs * 8; n++) bits[n >> 3] |= (byte)(1 << (n & 7)); } else bits = L.Read(Wide(d, 4, 0x24) * _bs, _bs);
            var free = -1; for (var n = g == 0 ? (int)U32(_sb, 84) - 1 : 0; n < _ipg; n++) if ((bits[n >> 3] & (1 << (n & 7))) == 0) { free = n; break; }
            if (free < 0) continue; bits[free >> 3] |= (byte)(1 << (free & 7)); SaveInodeBits(g, d, bits, -1, folder, _ipg - free - 1);
            var i = new Ino((uint)(g * (long)_ipg + free + 1), new byte[_isize]); var now = Now(); P16(i.B, 0, folder ? 0x41ED : 0x81A4);
            foreach (var o in new[] { 2, 0x18, 0x78, 0x7A }) parent.B.AsSpan(o, 2).CopyTo(i.B.AsSpan(o)); // o mesmo dono da pasta
            P32(i.B, 8, now); P32(i.B, 12, now); P32(i.B, 16, new DateTimeOffset(when.ToUniversalTime()).ToUnixTimeSeconds()); P32(i.B, 0x64, Random.Shared.Next()); if (_isize > 128) { P16(i.B, 0x80, 32); P32(i.B, 0x90, now); }
            i.Links = folder ? 2 : 1; i.Flags = 0x80000; return i;
        }
        throw new AppException("Esse disco não aceita mais nenhum arquivo: a lista dele encheu.");
    }

    /// <summary>Escreve de novo a lista de pedaços do arquivo.</summary>
    private void SetMap(Ino i, List<(long At, int Count)> runs, List<long> old)
    {
        Give(old.Select(b => (b, 1))); var rows = new List<byte[]>(); long logical = 0, data = 0;
        foreach (var r in runs) for (var done = 0; done < r.Count;) { var n = Math.Min(32768, r.Count - done); var e = new byte[12]; P32(e, 0, logical); P16(e, 4, n); P16(e, 6, (r.At + done) >> 32); P32(e, 8, r.At + done); rows.Add(e); logical += n; done += n; data += n; }
        var root = i.B.AsSpan(0x28, 60); root.Clear(); var per = (_bs - 12) / 12; if (_sum && 12 + 12 * per + 4 > _bs) per--;
        static void Head(Span<byte> b, int n, int most, int depth) { P16(b, 0, 0xF30A); P16(b, 2, n); P16(b, 4, most); P16(b, 6, depth); }
        var depth = 0; long spent = 0;
        while (rows.Count > 4)
        {
            var up = new List<byte[]>(); if (depth == 4) throw new AppException("Esse arquivo ficaria picado demais.");
            foreach (var part in rows.Chunk(per))
            {
                var at = Take(1, (int)((i.N - 1) / _ipg))[0].At; spent++; var b = new byte[_bs]; Head(b, part.Length, per, depth); for (var k = 0; k < part.Length; k++) part[k].CopyTo(b, 12 + 12 * k);
                if (_sum) P32(b, 12 + 12 * per, Crc(SeedOf(i), b.AsSpan(0, 12 + 12 * per))); L.Write(at * _bs, b);
                var e = new byte[12]; part[0].AsSpan(0, 4).CopyTo(e); P32(e, 4, at); P16(e, 8, at >> 32); up.Add(e);
            }
            rows = up; depth++;
        }
        i.Flags |= 0x80000; // pasta antiga, do ext3, usava outro tipo de lista: sem a marca, o Linux leria a nova como se fosse a velha
        Head(root, rows.Count, 4, depth); for (var k = 0; k < rows.Count; k++) rows[k].CopyTo(root[(12 + 12 * k)..]);
        var used = (data + spent + (U32(i.B, 0x68) != 0 || U16(i.B, 0x76) != 0 ? 1 : 0)) * (_bs / 512); // conta também o bloco de permissões, se tiver
         if ((i.Flags & 0x40000) != 0) throw Broken(); P32(i.B, 0x1C, used); P16(i.B, 0x74, used >> 32);
    }

    private void SaveFolderBlock(Ino dir, long block, byte[] b)
    {
        if (_sum) { b.AsSpan(_bs - 12).Clear(); P16(b, _bs - 8, 12); b[_bs - 5] = 0xDE; P32(b, _bs - 4, Crc(SeedOf(dir), b.AsSpan(0, _bs - 12))); }
        L.Write(block * _bs, b);
    }
    private static void Row(byte[] b, int o, uint n, int size, string name, int type) { var t = Encoding.UTF8.GetBytes(name); P32(b, o, n); P16(b, o + 4, size); b[o + 6] = (byte)t.Length; b[o + 7] = (byte)type; t.CopyTo(b, o + 8); }

    /// <summary>Pasta grande tem um índice. Sem ele o Linux abre igual, só procura um pouco mais devagar.</summary>
    private void Flatten(Ino dir)
    {
        if ((dir.Flags & 0x1000) == 0) return; var map = Map(dir).Data; long At(long logical) { var r = map.Find(r => logical >= r.Logical && logical < r.Logical + r.Count); return r.Count == 0 ? throw Broken() : r.At + logical - r.Logical; }
        var top = At(0); var b = L.Read(top * _bs, _bs); int deep = b[0x1E]; if (deep > 3 || U16(b, 4) != 12) throw Broken();
        void Down(byte[] node, int o, int left) { if (left == 0) return; for (var k = 0; k < U16(node, o + 2); k++) { var at = At(U32(node, o + 8 * k + 4) & 0x0FFFFFFF); Down(L.Read(at * _bs, _bs), 8, left - 1); var blank = new byte[_bs]; P16(blank, 4, Limit); SaveFolderBlock(dir, at, blank); } }
        Down(b, 0x20, deep); b.AsSpan(24).Clear(); P16(b, 16, Limit - 12); SaveFolderBlock(dir, top, b); dir.Flags &= ~0x1000u;
    }
    private void Touch(Ino dir) { var now = Now(); P32(dir.B, 12, now); P32(dir.B, 16, now); Save(dir); }
    private void Enter(Ino dir, string name, uint n, bool folder)
    {
        Flatten(dir); var size = Encoding.UTF8.GetByteCount(name); var need = (8 + size + 3) / 4 * 4; var type = (_incompat & 2) == 0 ? 0 : folder ? 2 : 1; var (data, extra) = Map(dir);
        foreach (var r in data) for (var k = 0; k < r.Count; k++)
        {
            var b = L.Read((r.At + k) * _bs, _bs); if (_sum && !(U32(b, _bs - 12) == 0 && U16(b, _bs - 8) == 12 && b[_bs - 5] == 0xDE)) throw Broken();
            for (var o = 0; o < Limit;)
            {
                var room = U16(b, o + 4); if (room < 8 || o + room > Limit) throw Broken(); var used = U32(b, o) == 0 ? 0 : (8 + b[o + 6] + 3) / 4 * 4;
                if (room - used >= need) { if (used > 0) P16(b, o + 4, used); b.AsSpan(o + used, need).Clear(); Row(b, o + used, n, room - used, name, type); SaveFolderBlock(dir, r.At + k, b); Touch(dir); return; }
                o += room;
            }
        }
        var more = Take(1, (int)((dir.N - 1) / _ipg))[0].At; var fresh = new byte[_bs]; Row(fresh, 0, n, Limit, name, type); SaveFolderBlock(dir, more, fresh);
        var runs = data.Select(r => (r.At, r.Count)).ToList(); if (runs[^1].At + runs[^1].Count == more) runs[^1] = (runs[^1].At, runs[^1].Count + 1); else runs.Add((more, 1));
        SetMap(dir, runs, extra); dir.Size += _bs; Touch(dir);
    }
    private void Leave(Ino dir, string name)
    {
        Flatten(dir); var e = Entries(dir).FirstOrDefault(e => e.Name == name); if (e.N == 0) throw new AppException($"Não achei \"{name}\"."); var b = L.Read(e.Block * _bs, _bs);
        if (e.Before >= 0) P16(b, e.Before + 4, U16(b, e.Before + 4) + U16(b, e.At + 4)); else P32(b, e.At, 0); SaveFolderBlock(dir, e.Block, b); Touch(dir);
    }

    public override string? WhyName(string name) => name.Length == 0 || name is "." or ".." ? "Escreva um nome." : name.Contains('/') || name.Contains('\0') ? "O nome não pode ter barra." : Encoding.UTF8.GetByteCount(name) > 255 ? "O nome é grande demais." : null;
    private Ino Room(string folder, string name)
    {
        if (WhyName(name) is { } why) throw new AppException(why); var dir = Find(folder); if ((dir.Flags & 0x30) != 0) throw new AppException("O Linux protegeu essa pasta contra mudança.");
        return Entries(dir).Any(e => e.Name == name) ? throw new AppException($"Já existe \"{name}\" nessa pasta.") : dir;
    }

    public override void CopyIn(string folder, string name, Stream from, long length, DateTime when, Action<int> tick, CancellationToken ct) => Change(() =>
    {
        var dir = Room(folder, name); if (length > 16L << 40 - 1) throw new AppException("Arquivo grande demais."); var i = NewInode(dir, false, when); var runs = Take((length + _bs - 1) / _bs, (int)((i.N - 1) / _ipg));
        Pour(from, length, runs.Select(r => (r.At * _bs, (long)r.Count * _bs)), _bs, tick, ct);
        SetMap(i, runs, []); i.Size = length; Save(i); Enter(dir, name, i.N, false); SaveSuper();
    });
    public override void MakeFolder(string folder, string name) => Change(() =>
    {
        var dir = Room(folder, name); var i = NewInode(dir, true, DateTime.Now); var at = Take(1, (int)((i.N - 1) / _ipg)); var b = new byte[_bs]; var type = (_incompat & 2) == 0 ? 0 : 2; Row(b, 0, i.N, 12, ".", type); Row(b, 12, dir.N, Limit - 12, "..", type);
        SetMap(i, at, []); i.Size = _bs; Save(i); SaveFolderBlock(i, at[0].At, b); if (dir.Links != 1) dir.Links = dir.Links >= 64999 ? (_ro & 0x20) != 0 ? 1 : throw new AppException("Essa pasta já tem subpastas demais.") : dir.Links + 1;
        Enter(dir, name, i.N, true); SaveSuper();
    });
    public override void Remove(string path) => Change(() =>
    {
        var (folder, name) = Cut(path); var dir = Find(folder); var i = Find(path); if (((i.Flags | dir.Flags) & 0x30) != 0) throw new AppException("O Linux protegeu esse arquivo contra mudança.");
        if (i.Folder && Entries(i).Any(e => e.Name is not ("." or ".."))) throw new AppException("A pasta não está vazia.");
        if (i.N < U32(_sb, 84) || i.N == U32(_sb, 84) && name == "lost+found") throw new AppException("Essa pasta é do próprio Linux.");
        Leave(dir, name); if (i.Folder && dir.Links > 2) { dir.Links--; Save(dir); }
        if (!i.Folder && i.Links > 1) { i.Links--; P32(i.B, 12, Now()); Save(i); SaveSuper(); return; } // tem outro nome apontando pra ele
        var gone = new List<(long, int)>();
        if (i.Folder || i.File || (i.Mode & 0xF000) == 0xA000 && (i.Size >= 60 || (i.Flags & 0x80000) != 0)) { var (data, extra) = Map(i); gone.AddRange(data.Select(r => (r.At, r.Count))); gone.AddRange(extra.Select(b => (b, 1))); }
        var acl = U32(i.B, 0x68) | (long)U16(i.B, 0x76) << 32;
        if (acl != 0) { if (U32(L.Read(acl * _bs, 32), 4) != 1) throw new AppException("Esse arquivo divide informação com outros. Apague ele no próprio Linux."); gone.Add((acl, 1)); }
        Give(gone); var g = (int)((i.N - 1) / _ipg); var n = (int)((i.N - 1) % _ipg); var d = Desc(g); var bits = L.Read(Wide(d, 4, 0x24) * _bs, _bs); if ((bits[n >> 3] & (1 << (n & 7))) == 0) throw Broken();
        bits[n >> 3] &= (byte)~(1 << (n & 7)); SaveInodeBits(g, d, bits, 1, i.Folder, -1); var keep = i.B.AsSpan(0x64, 4).ToArray(); Array.Clear(i.B); keep.CopyTo(i.B, 0x64); P32(i.B, 0x14, Now()); if (_isize > 128) P16(i.B, 0x80, 32); Save(i); SaveSuper();
    });
    public override void Rename(string path, string name) => Change(() => { var (folder, old) = Cut(path); var i = Find(path); Room(folder, name); if (i.N == U32(_sb, 84) && old == "lost+found") throw new AppException("Essa pasta é do próprio Linux."); if (!i.Folder && !i.File) throw new AppException("Isso não é um arquivo comum."); Leave(Find(folder), old); Enter(Find(folder), name, i.N, i.Folder); SaveSuper(); });

    private static readonly uint[] Poly = [.. Enumerable.Range(0, 256).Select(n => { var c = (uint)n; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? c >> 1 ^ 0x82F63B78 : c >> 1; return c; })];
    private static uint Crc(uint c, ReadOnlySpan<byte> data) { foreach (var b in data) c = Poly[(c ^ b) & 0xFF] ^ c >> 8; return c; }
}
