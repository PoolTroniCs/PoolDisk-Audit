using System.ComponentModel;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace PoolDiskAudit.Core;

/// <summary>Leitura e gravação cruas, separadas pra dar pra simular queda de luz nos testes. Devolvem 0 ou o erro do Windows.</summary>
public interface IBlocks
{
    Span<byte> Data { get; }
    int Read(long at, int count);
    int Write(long at, int count);
    int Flush();
}

/// <summary>Tudo que precisa pra terminar, ou desfazer, uma partição que ficou no meio do caminho.</summary>
public sealed class MoveState
{
    public string Disk { get; set; } = "";
    public DateTime When { get; set; } = DateTime.Now;
    public long From { get; set; }
    public long To { get; set; }
    public long Length { get; set; }
    public string Name { get; set; } = "";
    public string Letter { get; set; } = "";
    /// <summary>A linha dela na tabela de partições: enquanto anda, ela sai da tabela, pra o Windows não abrir uma partição pela metade.</summary>
    public byte[] Entry { get; set; } = [];
    /// <summary>Um bit por MB: se tem arquivo ali.</summary>
    public byte[] Map { get; set; } = [];
    /// <summary>O que ainda faltava do plano.</summary>
    public List<PartStep> Then { get; set; } = [];
}

/// <summary>
/// Diário da mudança. O andamento fica em dois lugares fixos, gravados um de cada vez e direto no disco:
/// se a luz cair no meio de um, o outro ainda vale.
/// </summary>
public sealed class MoveStore(string folder)
{
    private const int Slot = 4096;
    private string At(string disk, string kind) => Path.Combine(folder, HistoryStore.Clean(disk) + kind);

    public bool Has(string disk) => File.Exists(At(disk, ".json"));

    public void Begin(MoveState s, ulong[] sums)
    {
        Directory.CreateDirectory(folder);
        var bytes = new byte[sums.Length * 8]; Buffer.BlockCopy(sums, 0, bytes, 0, bytes.Length);
        Put(At(s.Disk, ".sum"), bytes); Put(At(s.Disk, ".pos"), new byte[2 * Slot]);
        Put(At(s.Disk, ".tmp"), JsonSerializer.SerializeToUtf8Bytes(s, AppJson.Options));
        Native.MoveNow(At(s.Disk, ".tmp"), At(s.Disk, ".json")); // só existe mudança depois que este aparece
        static void Put(string path, byte[] data) { using var f = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough); f.Write(data); f.Flush(true); }
    }

    /// <summary>O que está parado nesse disco. Se a tabela já tem a partição, a queda foi antes de começar ou depois de terminar, e o diário sai.</summary>
    public object? Pending(DiskInfo disk, DiskLayout now)
    {
        var key = RescueState.TargetOf(disk); if (!Has(key) || Load(key) is not { } x) return null;
        if (Mover.Settled(now, x.State)) { Delete(key); return null; }
        var n = Mover.Units(x.State.Length); return new { name = x.State.Name, length = x.State.Length, when = x.State.When, back = x.Back, pct = 100.0 * (x.Back ? n - x.Done : x.Done) / n };
    }

    public (MoveState State, ulong[] Sums, long Done, bool Back)? Load(string disk)
    {
        try
        {
            if (!Has(disk) || JsonSerializer.Deserialize<MoveState>(File.ReadAllText(At(disk, ".json")), AppJson.Options) is not { Length: > 0 } s) return null;
            var raw = File.ReadAllBytes(At(disk, ".sum")); var sums = new ulong[raw.Length / 8]; Buffer.BlockCopy(raw, 0, sums, 0, sums.Length * 8);
            var (_, done, back) = Last(File.ReadAllBytes(At(disk, ".pos"))); return (s, sums, done, back);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void Save(string disk, long done, bool back)
    {
        // Antivírus, indexador ou sincronização podem segurar o arquivo por um instante: tenta de novo antes de parar uma mudança de horas.
        FileStream Open()
        {
            for (var tries = 0; ; tries++)
                try { return new FileStream(At(disk, ".pos"), FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough); }
                catch (IOException e) when (e is not FileNotFoundException and not DirectoryNotFoundException)
                {
                    if (tries >= 50) throw new AppException("Outro programa está segurando o diário da mudança. Nada se perdeu: feche antivírus ou sincronização da pasta Documentos e clique em Continuar.");
                    Thread.Sleep(100);
                }
        }
        using var f = Open();
        var all = new byte[2 * Slot]; f.ReadExactly(all); var seq = Last(all).Seq + 1;
        var one = new byte[Slot]; BitConverter.TryWriteBytes(one.AsSpan(0), seq); BitConverter.TryWriteBytes(one.AsSpan(8), done); one[16] = back ? (byte)1 : (byte)0;
        BitConverter.TryWriteBytes(one.AsSpan(24), StabilityTester.Hash(one.AsSpan(0, 24)));
        f.Position = seq % 2 * Slot; f.Write(one); f.Flush(true);
    }

    private static (long Seq, long Done, bool Back) Last(byte[] all)
    {
        var best = (Seq: 0L, Done: 0L, Back: false);
        for (var i = 0; i < 2 && all.Length >= (i + 1) * Slot; i++)
        {
            var one = all.AsSpan(i * Slot, Slot); var seq = BitConverter.ToInt64(one);
            if (seq > best.Seq && BitConverter.ToUInt64(one[24..]) == StabilityTester.Hash(one[..24])) best = (seq, BitConverter.ToInt64(one[8..]), one[16] == 1);
        }
        return best;
    }

    public void Delete(string disk) { foreach (var kind in new[] { ".json", ".pos", ".sum", ".tmp" }) try { File.Delete(At(disk, kind)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
}

/// <summary>
/// Leva uma partição pra outro lugar do mesmo disco. O lugar novo pode ficar em cima do velho, então anda em lotes nunca maiores
/// que a distância: grava o lote, lê de volta, anota no diário, e só então o lote seguinte pode passar por cima do original.
/// </summary>
public static class Mover
{
    public const int Unit = 1 << 20;
    private const int Batch = 128;
    private static bool Bit(byte[] map, long u) => (map[u >> 3] & (1 << (int)(u & 7))) != 0;
    public static long Units(long length, int unit = Unit) => (length + unit - 1) / unit;

    /// <summary>Lê tudo que tem arquivo antes de começar. Um pedaço que não lê, descoberto no meio, deixaria a partição partida em duas.</summary>
    public static ulong[]? Scan(IBlocks io, long from, long length, byte[] map, Action<long, long> tick, CancellationToken ct, int unit = Unit)
    {
        var n = Units(length, unit); var sums = new ulong[n]; var total = Count(map, n); var seen = 0L;
        for (long u = 0; u < n;)
        {
            if (ct.IsCancellationRequested) return null;
            if (!Bit(map, u)) { u++; continue; }
            var run = Run(map, n, u, 1, n, io.Data.Length / unit); var bytes = Bytes(length, u, run, unit);
            if (io.Read(from + u * unit, bytes) is var e and not 0) throw new AppException(Native.IsDisconnected(e) ? "O disco desconectou. Não mexi em nada." : "Não mexi em nada: um pedaço dela não lê. Use Copiar pra outro disco antes de mexer nesse disco.");
            Sum(io.Data[..bytes], sums, u, unit); u += run; tick(seen += run, total);
        }
        return sums;
    }

    /// <returns>Falso se pediram pra parar. O diário já diz de onde continuar.</returns>
    public static bool Go(IBlocks io, long from, long to, long length, byte[] map, ulong[] sums, long done, Action<long> save, Action<long, long> tick, CancellationToken ct, int unit = Unit)
    {
        var n = Units(length, unit); var left = to < from; var step = (int)Math.Min(Math.Abs(to - from) / unit, Batch);
        if (step < 1) throw new AppException("Essa mudança é pequena demais.");
        var total = Count(map, n); var seen = 0L; for (long i = 0; i < done; i++) if (Bit(map, left ? i : n - 1 - i)) seen++;
        while (done < n)
        {
            if (ct.IsCancellationRequested) return false;
            var end = Math.Min(n, done + step); var (lo, hi) = left ? (done, end) : (n - end, n - done); // unidades deste lote
            var used = 0; for (var u = lo; u < hi; u++) if (Bit(map, u)) used++;
            if (used > 0)
            {
                for (var tries = 0; ; tries++)
                {
                    var bad = false;
                    foreach (var (u, run) in Runs(map, lo, hi, left, io.Data.Length / unit))
                    {
                        if (ct.IsCancellationRequested) return false; // o original deste lote ainda está inteiro
                        var bytes = Bytes(length, u, run, unit); Must(Again(() => io.Read(from + u * unit, bytes)), "ler");
                        if (!Same(io.Data[..bytes], sums, u, unit)) throw new AppException("O que está no disco não é mais o que eu li no começo: alguma coisa gravou nele. Parei pra não estragar.");
                        Must(Again(() => io.Write(to + u * unit, bytes)), "gravar");
                    }
                    Must(io.Flush(), "gravar");
                    foreach (var (u, run) in Runs(map, lo, hi, true, io.Data.Length / unit))
                    {
                        var bytes = Bytes(length, u, run, unit); io.Data[..bytes].Clear(); Must(Again(() => io.Read(to + u * unit, bytes)), "conferir");
                        if (!Same(io.Data[..bytes], sums, u, unit)) { bad = true; break; }
                    }
                    if (!bad) break;
                    if (tries == 2) throw new AppException("O lugar novo não guarda o que eu gravo: o disco pode estar ruim. O original desse pedaço continua inteiro.");
                }
                save(end); tick(seen += used, total);
            }
            done = end;
        }
        save(n); return true;
    }

    /// <summary>Trechos seguidos com arquivo, na ordem em que podem ser copiados sem passar por cima do que falta.</summary>
    private static List<(long U, int Run)> Runs(byte[] map, long lo, long hi, bool ascending, int max)
    {
        var list = new List<(long, int)>();
        for (var u = lo; u < hi;) { if (!Bit(map, u)) { u++; continue; } var run = Run(map, hi, u, 1, hi, max); list.Add((u, run)); u += run; }
        if (!ascending) list.Reverse(); return list;
    }
    private static int Run(byte[] map, long n, long u, int run, long hi, int max) { while (run < max && u + run < Math.Min(n, hi) && Bit(map, u + run)) run++; return run; }
    private static int Bytes(long length, long u, int run, int unit) => (int)(Math.Min(length, (u + run) * unit) - u * unit);
    private static long Count(byte[] map, long n) { var c = 0L; for (long u = 0; u < n; u++) if (Bit(map, u)) c++; return Math.Max(1, c); }
    private static void Sum(Span<byte> data, ulong[] sums, long u, int unit) { for (var at = 0; at < data.Length; at += unit) sums[u++] = StabilityTester.Hash(data.Slice(at, Math.Min(unit, data.Length - at))); }
    private static bool Same(Span<byte> data, ulong[] sums, long u, int unit) { for (var at = 0; at < data.Length; at += unit) if (sums[u++] != StabilityTester.Hash(data.Slice(at, Math.Min(unit, data.Length - at)))) return false; return true; }
    private static int Again(Func<int> work) { var e = 0; for (var i = 0; i < 3; i++) if ((e = work()) == 0 || Native.IsDisconnected(e)) break; return e; }
    private static void Must(int error, string what)
    {
        if (error != 0) throw new AppException(Native.IsDisconnected(error) ? "O disco desconectou no meio. Ligue de novo e continue: nada se perdeu." : $"O disco deu erro ao {what}. Parei antes de passar por cima de qualquer arquivo.");
    }

    /// <summary>Confere uma amostra do que já foi levado, antes de continuar depois de uma queda.</summary>
    public static bool Holds(IBlocks io, long to, long length, bool left, byte[] map, ulong[] sums, long done, int unit = Unit)
    {
        var n = Units(length, unit); var list = new List<long>();
        for (long i = 0; i < done; i++) if ((left ? i : n - 1 - i) is var u && u > 0 && u < n - 1 && Bit(map, u)) list.Add(u); // as pontas podem já ter recebido o endereço novo
        foreach (var u in list.Count <= 30 ? list : [.. Random.Shared.GetItems(list.ToArray(), 30)])
        {
            var bytes = Bytes(length, u, 1, unit); if (io.Read(to + u * unit, bytes) != 0 || !Same(io.Data[..bytes], sums, u, unit)) return false;
        }
        return true;
    }

    // ---- no disco de verdade ----

    /// <summary>Falso: parou no meio, e o diário ficou guardado.</summary>
    public static bool Move(DiskInfo disk, PartInfo part, long to, List<PartStep> then, MoveStore store, Action<Live> report, CancellationToken ct)
    {
        var key = RescueState.TargetOf(disk); if (store.Has(key)) throw new AppException("Já tem uma partição desse disco no meio da mudança. Termine ela primeiro.");
        using var io = new RawBlocks(disk, true);
        var shape = Shape.Of(io, part.Start, part.Length) ?? throw new AppException("não reconheci o formato dela (pode ser BitLocker). Não mexi.");
        using (var volume = LockedVolume.Take(disk, part.Start))
        {
            var map = shape.Used(volume.Handle, part.Length);
            var meter = new Meter(report, "Lendo tudo antes de mexer", part.Length, 0, 25);
            var sums = Scan(io, part.Start, part.Length, map, (d, t) => meter.Tick(d * Unit), ct) ?? throw new AppException("você parou antes de eu mexer nela.");
            var table = DiskTable.Read(io.Handle); var entry = DiskTable.Entry(table, part.Start) ?? throw new AppException("a tabela mudou. Não mexi.");
            store.Begin(new() { Disk = key, From = part.Start, To = to, Length = part.Length, Name = PartitionRunner.Name(part), Letter = part.Letter, Entry = entry, Map = map, Then = then }, sums);
            try { volume.Dismount(); DiskTable.Write(io.Handle, DiskTable.Without(table, part.Start)); }
            catch { store.Delete(key); throw; }
        }
        return Finish(disk, io, store, report, ct);
    }

    public static bool Resume(DiskInfo disk, MoveStore store, bool back, Action<Live> report, CancellationToken ct)
    {
        var key = RescueState.TargetOf(disk); var x = store.Load(key) ?? throw new AppException("Não achei o diário dessa mudança.");
        if (back != x.Back && x.Done < Units(x.State.Length)) store.Save(key, Units(x.State.Length) - x.Done, back); // voltar é a mesma mudança ao contrário
        using var io = new RawBlocks(disk, true); return Finish(disk, io, store, report, ct);
    }

    private static bool Finish(DiskInfo disk, RawBlocks io, MoveStore store, Action<Live> report, CancellationToken ct)
    {
        var key = RescueState.TargetOf(disk); var (s, sums, done, back) = store.Load(key) ?? throw new AppException("Não consegui ler o diário da mudança.");
        var (from, to) = back ? (s.To, s.From) : (s.From, s.To);
        var table = DiskTable.Read(io.Handle);
        if (DiskTable.Overlaps(table, Math.Min(from, to), Math.Max(from, to) + s.Length)) throw new AppException("Alguém criou outra partição no lugar dela. Não mexi: apague a partição nova antes de continuar.");
        if (!Holds(io, to, s.Length, to < from, s.Map, sums, done)) throw new AppException("O que eu já tinha levado mudou no disco. Parei pra não estragar mais. Use Recuperar arquivos.");
        var units = Units(s.Length); var start = 0L; for (long i = 0; i < done; i++) if (Bit(s.Map, to < from ? i : units - 1 - i)) start++;
        var total = Count(s.Map, units) * Unit;
        var meter = new Meter(report, back ? "Voltando pro lugar de antes" : "Levando pro lugar novo", total, 25, 75, 0, start * Unit);
        if (!Go(io, from, to, s.Length, s.Map, sums, done, d => store.Save(key, d, back), (d, _) => meter.Tick(d * Unit), ct)) return false;
        Shape.Of(io, to, s.Length)?.Address(io, to, s.Length);
        if (io.Flush() != 0) throw new AppException("O disco deu erro no final. Clique em Continuar.");
        DiskTable.Write(io.Handle, DiskTable.With(DiskTable.Read(io.Handle), DiskTable.At(s.Entry, to)));
        store.Delete(key); return true;
    }

    /// <summary>A tabela ainda tem a partição: a queda foi antes de começar, ou depois de terminar.</summary>
    public static bool Settled(DiskLayout d, MoveState s) => d.Parts.Exists(p => p.Length == s.Length && (p.Start == s.From || p.Start == s.To));
}

/// <summary>O disco inteiro, sem cache. Só grava fora das partições montadas: o Windows recusa o resto.</summary>
public sealed class RawBlocks : IBlocks, IDisposable
{
    private readonly RawIo _io = new(CancellationToken.None, 60);
    public SafeFileHandle Handle { get; }
    public int Sector { get; }
    public RawBlocks(DiskInfo disk, bool write)
    {
        try { Handle = Native.Open($@"\\.\PhysicalDrive{disk.Number}", Native.GenericRead | (write ? Native.GenericWrite : 0), flags: Native.NoBuffering); }
        catch (Win32Exception e) { _io.Dispose(); throw new AppException(e.NativeErrorCode == Native.ErrorAccessDenied ? "o Windows não deixou abrir o disco. Abra o app como administrador." : $"não consegui abrir o disco ({e.Message})."); }
        try { DiskDetector.Same(Handle, disk, write); } catch { _io.Dispose(); Handle.Dispose(); throw; }
        Sector = Math.Max(512, Native.SectorSize(Handle));
    }
    public Span<byte> Data => _io.Data;
    public int Read(long at, int count) => _io.Transfer(Handle, at, count, out _);
    public int Write(long at, int count) => _io.Transfer(Handle, at, count, out _, true);
    public int Flush() => Native.FlushFileBuffers(Handle) ? 0 : System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
    public void Dispose() { _io.Dispose(); Handle.Dispose(); }
}

/// <summary>Segura a partição parada enquanto é copiada: ninguém abre nem grava nela.</summary>
public sealed class LockedVolume(SafeFileHandle handle) : IDisposable
{
    public SafeFileHandle Handle => handle;
    public static LockedVolume Take(DiskInfo disk, long start)
    {
        var path = Partitions.VolumeAt(disk.Number, start) ?? throw new AppException("o Windows não mostra essa partição. Leia o disco de novo.");
        SafeFileHandle h;
        try { h = Native.Open(path, Native.GenericRead | Native.GenericWrite); } catch (Win32Exception e) { throw new AppException($"não consegui abrir a partição ({e.Message})."); }
        Native.FlushFileBuffers(h);
        for (var tries = 0; Native.Ioctl(h, 0x90018, [], 0) is null; tries++)
        {
            if (tries == 25) { h.Dispose(); throw new AppException("tem programa usando ela. Feche as janelas e os arquivos dela e tente de novo."); }
            Thread.Sleep(200);
        }
        return new(h);
    }
    public void Dismount() { if (Native.Ioctl(handle, 0x90020, [], 0) is null) throw new AppException("o Windows não soltou a partição. Não mexi."); }
    public void Dispose() => handle.Dispose();
}

/// <summary>O que o começo da partição conta: o formato e onde ficam os arquivos.</summary>
public sealed record Shape(string System, long Cluster, long DataAt, long Clusters)
{
    public static Shape? Of(IBlocks io, long start, long length) => io.Read(start, 4096) != 0 ? null : Of(io.Data[..4096], length);
    public static Shape? Of(ReadOnlySpan<byte> b, long length)
    {
        long U16(ReadOnlySpan<byte> x, int at) => BitConverter.ToUInt16(x[at..]); long U32(ReadOnlySpan<byte> x, int at) => BitConverter.ToUInt32(x[at..]);
        if (b[510] != 0x55 || b[511] != 0xAA) return null;
        long sector = U16(b, 11), per = b[13]; Shape? s = null;
        if (b.Slice(3, 8).SequenceEqual("NTFS    "u8)) { if (per > 128) per = 1L << (int)(256 - per); s = new("NTFS", sector * per, 0, per == 0 ? 0 : BitConverter.ToInt64(b[40..]) / per); }
        else if (b.Slice(3, 8).SequenceEqual("EXFAT   "u8) && b[108] is >= 9 and <= 12) { sector = 1L << b[108]; s = new("exFAT", sector << b[109], U32(b, 88) * sector, U32(b, 92)); }
        else if (b.Slice(82, 5).SequenceEqual("FAT32"u8) && per > 0) { var data = U16(b, 14) + b[16] * U32(b, 36); s = new("FAT32", sector * per, data * sector, (U32(b, 32) - data) / per); }
        return s is { Cluster: >= 512, Clusters: > 0 } && s.DataAt >= 0 && s.DataAt + s.Clusters * s.Cluster <= length ? s : null;
    }

    /// <summary>Um bit por MB com arquivo. Na dúvida, marca tudo.</summary>
    public byte[] Used(SafeFileHandle volume, long length)
    {
        var answer = Native.Ioctl(volume, 0x9006F, new byte[8], (int)Math.Min(int.MaxValue - 64, 16 + Clusters / 8 + 65536));
        return answer is null || BitConverter.ToInt64(answer, 0) != 0 || BitConverter.ToInt64(answer, 8) is var n && (n < Clusters - 8 || n > Clusters + 8) ? All(length) : Used(answer.AsSpan(16), Math.Min(Clusters, BitConverter.ToInt64(answer, 8)), length);
    }
    public byte[] Used(ReadOnlySpan<byte> bits, long clusters, long length)
    {
        var n = Mover.Units(length); var map = new byte[(n + 7) / 8]; void Mark(long from, long to) { for (var u = from / Mover.Unit; u <= Math.Min(n - 1, (to - 1) / Mover.Unit); u++) map[u >> 3] |= (byte)(1 << (int)(u & 7)); }
        Mark(0, DataAt + 1); Mark(DataAt + clusters * Cluster, length); // o começo, e o final, que guarda a cópia do setor inicial
        Mark(length - 1, length);
        for (long i = 0; i < clusters; i++)
        {
            if ((i & 7) == 0 && bits[(int)(i >> 3)] == 0) { i += 7; continue; }
            if ((bits[(int)(i >> 3)] & (1 << (int)(i & 7))) != 0) Mark(DataAt + i * Cluster, DataAt + (i + 1) * Cluster);
        }
        return map;
    }
    public static byte[] All(long length) { var n = Mover.Units(length); var map = new byte[(n + 7) / 8]; Array.Fill(map, (byte)0xFF); return map; }

    /// <summary>NTFS e FAT32 anotam em que ponto do disco começam. O exFAT também, mas o Windows não usa.</summary>
    public void Address(IBlocks io, long start, long length)
    {
        if (System == "exFAT") return;
        foreach (var at in System == "NTFS" ? new[] { 0, length - 4096 } : [0])
        {
            if (io.Read(start + at, 4096) != 0) continue; var data = io.Data[..4096];
            var sector = 0L; for (var i = 0; i < 4096; i += 512) if (System == "NTFS" ? data.Slice(i + 3, 8).SequenceEqual("NTFS    "u8) : data.Slice(i + 82, 5).SequenceEqual("FAT32"u8))
            { sector = BitConverter.ToUInt16(data[(i + 11)..]); if (sector < 512) continue; BitConverter.TryWriteBytes(data[(i + 28)..], (uint)Math.Min(uint.MaxValue, start / sector)); }
            if (sector > 0) io.Write(start + at, 4096);
        }
    }
}

/// <summary>A tabela de partições, do jeito que o Windows entrega e recebe.</summary>
public static class DiskTable
{
    private const int Head = 48, Row = 144; private const uint Get = 0x70050, Set = 0x7C054, Create = 0x7C058, Refresh = 0x70140;
    private static bool Gpt(byte[] t) => BitConverter.ToInt32(t, 0) == 1;
    private static int Count(byte[] t) => Math.Min(BitConverter.ToInt32(t, 4), (t.Length - Head) / Row);
    private static bool Real(byte[] t, int i) => BitConverter.ToInt64(t, Head + Row * i + 16) > 0 && (Gpt(t) || t[Head + Row * i + 32] != 0);
    private static long Start(byte[] t, int i) => BitConverter.ToInt64(t, Head + Row * i + 8);

    public static byte[] Read(SafeFileHandle disk) => Native.Ioctl(disk, Get, [], Head + Row * 132) is { } t ? t[..(Head + Row * Count(t))] : throw new AppException("Não consegui ler a tabela de partições.");
    public static void Write(SafeFileHandle disk, byte[] t)
    {
        if (Native.Ioctl(disk, Set, t, 0) is null) throw new AppException($"o Windows não aceitou a tabela nova (erro {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}).");
        Native.Ioctl(disk, Refresh, [], 0);
    }
    public static void New(SafeFileHandle disk, bool gpt)
    {
        var x = new byte[24]; x[0] = gpt ? (byte)1 : (byte)0; (gpt ? Guid.NewGuid().ToByteArray() : BitConverter.GetBytes(Random.Shared.Next(1, int.MaxValue))).CopyTo(x, 4); if (gpt) x[20] = 128;
        if (Native.Ioctl(disk, Create, x, 0) is null) throw new AppException("o Windows não conseguiu criar a tabela no destino.");
        Native.Ioctl(disk, Refresh, [], 0);
    }

    public static List<byte[]> Rows(byte[] t) => [.. Enumerable.Range(0, Count(t)).Where(i => Real(t, i)).Select(i => t.AsSpan(Head + Row * i, Row).ToArray())];
    public static byte[]? Entry(byte[] t, long start) => Rows(t).Find(r => BitConverter.ToInt64(r, 8) == start);
    public static byte[] At(byte[] row, long start) { var r = row.ToArray(); BitConverter.TryWriteBytes(r.AsSpan(8), start); return r; }
    public static bool Overlaps(byte[] t, long from, long to) => Rows(t).Exists(r => BitConverter.ToInt64(r, 8) < to && BitConverter.ToInt64(r, 8) + BitConverter.ToInt64(r, 16) > from);

    public static byte[] Without(byte[] t, long start)
    {
        if (Gpt(t)) return Pack(t, Rows(t).Where(r => BitConverter.ToInt64(r, 8) != start));
        var x = t.ToArray(); // no MBR a posição na tabela importa: só esvazia a linha
        for (var i = 0; i < Count(x); i++) if (Real(x, i) && Start(x, i) == start) { x.AsSpan(Head + Row * i, Row).Clear(); x[Head + Row * i + 28] = 1; }
        return x;
    }
    public static byte[] With(byte[] t, byte[] row)
    {
        var r = row.ToArray(); r[28] = 1; BitConverter.TryWriteBytes(r.AsSpan(24), 0);
        if (Gpt(t)) return Pack(t, [.. Rows(t), r]);
        var x = new byte[Math.Max(t.Length, Head + Row * 4)]; t.CopyTo(x, 0); BitConverter.TryWriteBytes(x.AsSpan(4), (x.Length - Head) / Row);
        for (var i = 0; i < 4; i++) if (!Real(x, i)) { r.CopyTo(x, Head + Row * i); return x; }
        throw new AppException("MBR só aceita 4 partições.");
    }
    private static byte[] Pack(byte[] t, IEnumerable<byte[]> rows)
    {
        var list = rows.OrderBy(r => BitConverter.ToInt64(r, 8)).ToList(); var x = new byte[Head + Row * Math.Max(1, list.Count)]; t.AsSpan(0, Head).CopyTo(x); BitConverter.TryWriteBytes(x.AsSpan(4), list.Count);
        for (var i = 0; i < list.Count; i++) list[i].CopyTo(x, Head + Row * i); return x;
    }

    /// <summary>A mesma partição numa tabela de outro tipo ou de outro disco: com identidade própria, pra o Windows não confundir as duas.</summary>
    public static byte[] Twin(byte[] row, bool gpt, string system, long start)
    {
        var was = BitConverter.ToInt32(row, 0) == 1; var r = At(row, start); BitConverter.TryWriteBytes(r.AsSpan(0), gpt ? 1 : 0);
        if (gpt && !was) { var tux = system == "ext4" || row[32] == 0x83; r.AsSpan(32).Clear(); new Guid(tux ? "0fc63daf-8483-4772-8e79-3d69d8477de4" : "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7").ToByteArray().CopyTo(r, 32); }
        if (!gpt) { var type = was ? system == "FAT32" ? (byte)0x0C : row.AsSpan(32, 16).SequenceEqual(new Guid("0fc63daf-8483-4772-8e79-3d69d8477de4").ToByteArray()) ? (byte)0x83 : (byte)7 : row[32]; r.AsSpan(32).Clear(); r[32] = type; r[34] = 1; BitConverter.TryWriteBytes(r.AsSpan(36), (uint)Math.Min(uint.MaxValue, start / 512)); }
        if (gpt) Guid.NewGuid().ToByteArray().CopyTo(r, 48);
        return r;
    }
}
