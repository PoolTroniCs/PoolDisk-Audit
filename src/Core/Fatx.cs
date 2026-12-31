using System.Buffers.Binary;
using System.Text;

namespace PoolDiskAudit.Core;

/// <summary>FATX do Xbox 360. Os números vêm ao contrário do PC.</summary>
public sealed class Fatx : AlienVolume
{
    private readonly int _cluster, _wide; private readonly long _data; private readonly uint _root, _last; private bool _checked; private uint _hint = 1;
    private const int Entry = 64;
    private sealed record Row(string Name, bool Folder, uint First, long Size, DateTime? When, long At);

    private static uint U32(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt32BigEndian(b[o..]);
    private Fatx(Ledger l, int cluster, uint root) : base(l)
    {
        // A tabela tem um lugar a mais que os blocos: o zero, reservado. Sem ele, em alguns tamanhos tudo sairia 4 KB fora do lugar.
        _cluster = cluster; _root = root; var count = l.Length / cluster + 1; _wide = count >= 0xFFF0 ? 4 : 2; _data = 4096 + (count * _wide + 4095) / 4096 * 4096; _last = (uint)((l.Length - _data) / cluster);
    }
    public static Fatx? Open(Ledger l)
    {
        if (l.Length < 1 << 20) return null; var h = l.Read(0, 16); if (!h.AsSpan(0, 4).SequenceEqual("XTAF"u8)) return null;
        var spc = U32(h, 8); if (spc is 0 or > 1024 || !uint.IsPow2(spc)) return null; var v = new Fatx(l, (int)spc * 512, U32(h, 12));
        try { if (v._root == 0 || v._root > v._last) return null; v.Rows(v._root).Take(1).ToList(); return v; } catch (AppException) { return null; }
    }
    /// <summary>Uma partição vazia, do jeito que o console deixa.</summary>
    public static void Format(Ledger l, int cluster)
    {
        var h = new byte[4096]; h.AsSpan().Fill(0xFF); "XTAF"u8.CopyTo(h); BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(4), (uint)Random.Shared.Next()); BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(8), (uint)cluster / 512); BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(12), 1);
        var v = new Fatx(l, cluster, 1); for (long at = 4096; at < v._data; at += 4096) l.Write(at, new byte[4096]); v.Set(0, 0xFFFFFFF8); v.Set(1, 0xFFFFFFFF); var blank = new byte[cluster]; blank.AsSpan().Fill(0xFF); l.Write(v.At(1), blank); l.Write(0, h); l.Commit();
    }

    public override string System => "Xbox 360";
    private long At(uint c) => c == 0 || c > _last ? throw Broken() : _data + (long)(c - 1) * _cluster;
    private static AppException Broken() => new("A lista de arquivos do Xbox está estragada nesse ponto.");
    private uint Next(uint c) { if (c > _last) throw Broken(); var b = L.Read(4096 + (long)c * _wide, _wide); return _wide == 4 ? U32(b, 0) : BinaryPrimitives.ReadUInt16BigEndian(b) is var x && x >= 0xFFF0 ? 0xFFFF0000u | x : x; }
    private void Set(uint c, uint v) { var b = new byte[_wide]; if (_wide == 4) BinaryPrimitives.WriteUInt32BigEndian(b, v); else BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)v); L.Write(4096 + (long)c * _wide, b); }
    private static bool End(uint c) => c >= 0xFFFFFFF8;
    private List<uint> Chain(uint c) { var list = new List<uint>(); while (!End(c)) { if (c == 0 || c > _last || list.Count > _last) throw Broken(); list.Add(c); c = Next(c); } return list; }

    private IEnumerable<Row> Rows(uint folder)
    {
        foreach (var c in Chain(folder))
        {
            var b = L.Read(At(c), _cluster);
            for (var o = 0; o < _cluster; o += Entry)
            {
                int n = b[o]; if (n is 0 or 0xFF) yield break; if (n == 0xE5) continue; if (n > 42) throw Broken();
                for (var k = 0; k < n; k++) if (b[o + 2 + k] is < 32 or > 126) throw Broken();
                yield return new(Encoding.ASCII.GetString(b, o + 2, n), (b[o + 1] & 0x10) != 0, U32(b, o + 44), U32(b, o + 48), Time(U32(b, o + 56)), At(c) + o);
            }
        }
    }
    private static DateTime? Time(uint t) { try { return new DateTime(1980 + (int)(t >> 25), (int)(t >> 21 & 15), (int)(t >> 16 & 31), (int)(t >> 11 & 31), (int)(t >> 5 & 63), (int)(t & 31) * 2); } catch (ArgumentOutOfRangeException) { return null; } }
    private static uint Time(DateTime t) { t = t.Year < 1980 ? new(1980, 1, 1) : t; return (uint)(t.Year - 1980 << 25 | t.Month << 21 | t.Day << 16 | t.Hour << 11 | t.Minute << 5 | t.Second / 2); }
    private Row? Find(string path)
    {
        Row? at = null; foreach (var name in Split(path)) { if (at is { Folder: false }) throw new AppException("Isso não é uma pasta."); at = Rows(at?.First ?? _root).FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? throw new AppException($"Não achei \"{name}\". Abra a pasta de novo."); }
        return at;
    }
    private uint FolderAt(string path) => Find(path) is { } r ? r.Folder ? r.First : throw new AppException("Isso não é uma pasta.") : _root;
    public override List<AlienItem> List(string path) => [.. Rows(FolderAt(path)).Select(r => new AlienItem(r.Name, r.Folder, r.Folder ? 0 : r.Size, r.When))];

    public override void CopyOut(string path, Stream to, Action<int> tick, CancellationToken ct)
    {
        var r = Find(path); if (r is null or { Folder: true }) throw new AppException("Isso não é um arquivo."); var left = r.Size; if (left == 0) return; var chain = Chain(r.First); if ((long)chain.Count * _cluster < left) throw new AppException("Esse arquivo está incompleto no Xbox.");
        foreach (var (at, bytes) in Runs(chain)) for (long done = 0; done < bytes && left > 0;) { ct.ThrowIfCancellationRequested(); var n = (int)Math.Min(RawIo.Size, bytes - done); var real = (int)Math.Min(n, left); to.Write(L.Direct(at + done, n)[..real]); done += n; left -= real; tick(real); }
    }
    private IEnumerable<(long At, long Bytes)> Runs(List<uint> chain) { for (var i = 0; i < chain.Count;) { var n = 1; while (i + n < chain.Count && chain[i + n] == chain[i] + n) n++; yield return (At(chain[i]), (long)n * _cluster); i += n; } }

    /// <summary>Antes da primeira gravação, confere se cada arquivo bate com o tamanho dele. Se eu tivesse lido a tabela errado, isso acusaria.</summary>
    private void Trust()
    {
        if (_checked) return; var seen = new HashSet<uint>(); void Own(uint first, long size, bool folder) { if (first == 0 && size == 0 && !folder) return; var c = Chain(first); if (!folder && c.Count != (size + _cluster - 1) / _cluster && !(size == 0 && c.Count == 1)) throw Broken(); foreach (var x in c) if (!seen.Add(x)) throw Broken(); }
        try { Own(_root, 0, true); var todo = new Stack<uint>([_root]); while (todo.TryPop(out var f)) foreach (var r in Rows(f)) { Own(r.First, r.Size, r.Folder); if (r.Folder) todo.Push(r.First); }
            // Muito espaço ocupado que não é de arquivo nenhum: sinal de que não estou vendo os arquivos
            long lost = 0; for (uint c = 1; c <= _last;) { var b = L.Read(4096 + (long)c * _wide, (int)Math.Min(4096, (_last - c + 1L) * _wide)); for (var o = 0; o < b.Length; o += _wide, c++) if (b.AsSpan(o, _wide).IndexOfAnyExcept((byte)0) >= 0 && !seen.Contains(c)) lost++; if (lost > seen.Count) throw Broken(); } }
        catch (AppException) { ReadOnly = "A lista de arquivos desse Xbox não fecha com o que está gravado. Pra não estragar, aqui só dá pra ler."; throw new AppException(ReadOnly); }
        _checked = true;
    }
    private List<uint> Take(long count)
    {
        var got = new List<uint>(); if (count > _last) throw new AppException("Não tem espaço livre suficiente nesse disco."); var c = _hint; for (uint n = 0; n < _last && got.Count < count; n++, c = c >= _last ? 1 : c + 1) if (Next(c) == 0) got.Add(c);
        if (got.Count < count) throw new AppException("Não tem espaço livre suficiente nesse disco."); Link(got); if (got.Count > 0) _hint = got[^1]; return got;
    }
    private void Link(List<uint> chain) { for (var i = 0; i < chain.Count; i++) Set(chain[i], i + 1 < chain.Count ? chain[i + 1] : 0xFFFFFFFF); }

    public override string? WhyName(string name) => name.Length == 0 || name is "." or ".." ? "Escreva um nome." : name.Length > 42 ? "No Xbox o nome vai até 42 letras." : name.Any(c => c is < ' ' or > '~' || "<>=?:;\"*+,/\\|".Contains(c)) ? "O Xbox não aceita acento nem esses símbolos no nome." : null;
    private void Room(uint folder, string name) { if (WhyName(name) is { } why) throw new AppException(why); if (Rows(folder).Any(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new AppException($"Já existe \"{name}\" nessa pasta."); }
    private void Enter(uint folder, string name, bool isFolder, uint first, long size, DateTime when)
    {
        var e = new byte[Entry]; e.AsSpan(2, 42).Fill(0xFF); e[0] = (byte)name.Length; e[1] = isFolder ? (byte)0x10 : (byte)0; Encoding.ASCII.GetBytes(name).CopyTo(e, 2); BinaryPrimitives.WriteUInt32BigEndian(e.AsSpan(44), first); BinaryPrimitives.WriteUInt32BigEndian(e.AsSpan(48), (uint)size); foreach (var o in new[] { 52, 56, 60 }) BinaryPrimitives.WriteUInt32BigEndian(e.AsSpan(o), Time(when));
        var chain = Chain(folder);
        foreach (var c in chain) for (var o = 0; o < _cluster; o += Entry) { var n = L.Read(At(c) + o, 1)[0]; if (n is not (0 or 0xFF or 0xE5)) continue; L.Write(At(c) + o, e); return; } // depois do último, o resto já está marcado como fim
        var more = Take(1)[0]; Set(chain[^1], more); var b = new byte[_cluster]; b.AsSpan().Fill(0xFF); e.CopyTo(b, 0); L.Write(At(more), b);
    }
    public override void CopyIn(string folder, string name, Stream from, long length, DateTime when, Action<int> tick, CancellationToken ct) => Change(() =>
    {
        Trust(); var at = FolderAt(folder); Room(at, name); if (length > uint.MaxValue) throw new AppException("No Xbox 360 cada arquivo vai até 4 GB."); var chain = Take((length + _cluster - 1) / _cluster);
        Pour(from, length, Runs(chain), 512, tick, ct); Enter(at, name, false, chain.Count > 0 ? chain[0] : 0, length, when);
    });
    public override void MakeFolder(string folder, string name) => Change(() => { Trust(); var at = FolderAt(folder); Room(at, name); var c = Take(1)[0]; var b = new byte[_cluster]; b.AsSpan().Fill(0xFF); L.Write(At(c), b); Enter(at, name, true, c, 0, DateTime.Now); });
    public override void Remove(string path) => Change(() => { Trust(); var r = Find(path) ?? throw new AppException("Escolha um arquivo ou uma pasta."); if (r.Folder && Rows(r.First).Any()) throw new AppException("A pasta não está vazia."); if (r.First != 0) foreach (var c in Chain(r.First)) Set(c, 0); L.Write(r.At, [0xE5]); });
    public override void Rename(string path, string name) => Change(() => { Trust(); var (folder, _) = Cut(path); var r = Find(path)!; Room(FolderAt(folder), name); var e = new byte[42]; e.AsSpan().Fill(0xFF); Encoding.ASCII.GetBytes(name).CopyTo(e, 0); L.Write(r.At, [(byte)name.Length]); L.Write(r.At + 2, e); });
}
