using System.Diagnostics;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace PoolDiskAudit.Core;

/// <summary>Resultado do diagnóstico rápido: pontos espalhados pelo disco inteiro, por poucos minutos.</summary>
public sealed class QuickResult
{
    public DateTime? When { get; set; }
    public double Seconds { get; set; }
    public double Ran { get; set; }
    /// <summary>Também gravou, ou só leu.</summary>
    public bool Wrote { get; set; }
    /// <summary>Pediu pra gravar, mas não deu: o motivo.</summary>
    public string? ReadOnlyWhy { get; set; }
    /// <summary>Quantas vezes parou numa região pra testar, e em quantas regiões diferentes.</summary>
    public int Visits { get; set; }
    public int Regions { get; set; }
    /// <summary>Em quantas paradas ele leu ou gravou mesmo no prato. Nulo em testes antigos.</summary>
    public int? RealVisits { get; set; }
    public double ReadMbps { get; set; }
    public double WriteMbps { get; set; }
    public int ReadErrors { get; set; }
    public int WriteErrors { get; set; }
    /// <summary>Gravou uma coisa e leu outra.</summary>
    public int Mismatches { get; set; }
    /// <summary>Travadas e quedas fortes com o PC livre.</summary>
    public int Stalls { get; set; }
    public int WriteStalls { get; set; }
    /// <summary>As mesmas quedas, mas com outro programa disputando: não contam contra o disco.</summary>
    public int BusyStalls { get; set; }
    public double StallSeconds { get; set; }
    /// <summary>Tudo que leu e gravou dividido pelo tempo que o disco levou, com as paradas dentro.</summary>
    public double RealMbps { get; set; }
    public double WorstMs { get; set; }
    /// <summary>Voltando no lugar das quedas: quantas continuaram ruins e quantas responderam bem.</summary>
    public int Again { get; set; }
    public int Gone { get; set; }
    public bool Disconnected { get; set; }
    /// <summary>Quanto subiram os erros de comunicação do SMART durante o teste.</summary>
    public long CrcAdded { get; set; }
    /// <summary>Já tinha prova de sobra e parou antes do tempo.</summary>
    public bool Enough { get; set; }
    public bool Stopped { get; set; }
    /// <summary>Não deu pra devolver o que estava gravado em algum ponto.</summary>
    public bool Dirty { get; set; }
    /// <summary>HD com área vazia, que ele responde sem ler o prato.</summary>
    public bool Hollow { get; set; }
    /// <summary>Os trechos de 5% do disco, com a velocidade de cada um. Nulo nos testes antigos e na auditoria, que fazem paradas curtas.</summary>
    public List<QuickPart>? Parts { get; set; }
    public long WroteBytes { get; set; }
    public long ReadBytes { get; set; }
    /// <summary>Trechos bem mais lentos que os outros, mesmo medindo de novo.</summary>
    public int SlowParts { get; set; }
    /// <summary>O HD grava a menos da metade da velocidade em que lê.</summary>
    public bool WriteLags { get; set; }
    [JsonIgnore] public int Errors => ReadErrors + WriteErrors;
    [JsonIgnore] public bool Clean => Visits > 0 && Errors == 0 && Mismatches == 0 && Stalls == 0 && CrcAdded == 0 && !Disconnected && SlowParts == 0 && !WriteLags;
}

/// <summary>Leitura e gravação cruas. Separado pra dar pra simular.</summary>
public interface IQuickDisk
{
    long Size { get; }
    /// <summary>O bloco que entra na gravação e sai da leitura.</summary>
    Span<byte> Data { get; }
    int Read(long at, int count, out double ms);
    int Write(long at, int count, out double ms);
    double Clock { get; }
    /// <summary>Espera o disco passar pro prato o que ainda está na memória dele.</summary>
    int Flush(out double ms) { ms = 0; return 0; }
}

/// <summary>
/// Passa por 100 regiões em ordem sorteada, lendo e, num disco limpo, gravando também. Tudo que grava é conferido e depois devolvido
/// como estava. Não substitui o Teste completo: serve pra achar logo um disco que trava, erra ou cai.
/// </summary>
public static class QuickCheck
{
    public const int Regions = 100, Blocks = 8, Block = RawIo.Size;
    private const int MaxErrors = 10, MaxStalls = 12, MaxMarks = 24, SsdWrites = 200;
    private const double MaxStallSeconds = 60;

    private sealed class Pending { public long At; public byte[][] Old = new byte[Blocks][]; public ulong[] Sums = new ulong[Blocks]; public bool[] Written = new bool[Blocks]; }

    public static QuickResult Run(IQuickDisk disk, DiskKind kind, double seconds, bool write, Action<Live> report, Action<int, string> cell,
        CancellationToken ct, ILoad? load = null, HeatPause? rest = null, Random? random = null)
    {
        var dice = random ?? Random.Shared; var r = new QuickResult { Seconds = seconds, Wrote = write };
        long region = disk.Size / Regions / 4096 * 4096, visit = (long)Blocks * Block;
        if (region < visit) throw new AppException("O disco é pequeno demais pra esse teste.");
        var hang = kind == DiskKind.Hdd ? 1500 : 700;
        var states = new Dictionary<int, string>(); var seen = new HashSet<int>(); var marks = new List<(long At, bool Hang)>();
        var reads = new List<double>(); var writes = new List<double>(); Pending? pending = null;
        double start = disk.Clock, skipped = 0, told = 0, latest = 0, spent = 0; long moved = 0; var wrote = 0;
        // O que aparece ao vivo: a velocidade do momento, a média, a menor e a maior saem sempre das mesmas paradas.
        double shownMs = 0, low = double.MaxValue, high = 0; long shown = 0; bool empty = false, solid = false; r.RealVisits = 0;

        void Paint(int zone, string state)
        {
            if (states.GetValueOrDefault(zone) is { } old && (old == state || old != "ok")) return;
            states[zone] = state;
            for (var i = 0; i < 4; i++) cell(zone * 4 + i, state);
        }
        double Now() => disk.Clock - start - skipped;
        bool Over() => ct.IsCancellationRequested || r.Disconnected || r.Errors >= MaxErrors || r.Mismatches >= MaxErrors || r.Stalls >= MaxStalls || r.Stalls >= 3 && r.StallSeconds >= MaxStallSeconds;
        void Tell()
        {
            var now = Now(); if (now - told < .5) return; told = now;
            report(new(write ? "Lendo e gravando" : "Lendo pontos", Math.Min(100, 100 * now / seconds), empty ? 0 : latest, shownMs > 0 ? shown / 1e3 / shownMs : 0, (long)(Math.Min(now, seconds) * 1000), (long)(seconds * 1000), Math.Max(0, seconds - now)) { Reads = r.Visits, Solid = r.Hollow ? r.RealVisits : null, Hollow = empty, Low = high > 0 ? low : null, High = high > 0 ? high : null, Slow = r.Stalls, SlowBusy = r.BusyStalls });
        }
        void Stall(long at, double ms, bool isHang, bool isWrite)
        {
            Paint((int)Math.Min(Regions - 1, at / region), "slow");
            if (load?.Look().Busy == true) { r.BusyStalls++; return; }
            r.Stalls++; if (isWrite) r.WriteStalls++;
            r.StallSeconds += ms / 1000; r.WorstMs = Math.Max(r.WorstMs, ms);
            if (marks.Count < MaxMarks) marks.Add((at, isHang));
        }
        // Um bloco: conta erro, queda e travada. Devolve falso se não deu pra usar.
        bool Step(long at, bool isWrite, out double ms)
        {
            var error = isWrite ? disk.Write(at, Block, out ms) : disk.Read(at, Block, out ms); Tell(); spent += ms; if (error == 0) moved += Block;
            if (error == 0) { if (ms > hang) Stall(at, ms, true, isWrite); return true; }
            if (Native.IsDisconnected(error)) { r.Disconnected = true; Paint((int)Math.Min(Regions - 1, at / region), "bad"); return false; }
            if (error == 995) { Stall(at, ms, true, isWrite); return false; } // não respondeu a tempo: trava, e não setor ruim
            if (isWrite) r.WriteErrors++; else r.ReadErrors++;
            Paint((int)Math.Min(Regions - 1, at / region), "bad"); return false;
        }
        // Compara com as outras regiões. O começo de um HD é até 2,5 vezes mais rápido que o final, por isso a folga.
        void Rate(List<double> all, long at, double total, int good, bool isWrite, bool hung)
        {
            if (good < Blocks || total <= 0) return;
            var mbps = visit / 1e3 / total;
            if (!isWrite && FullAudit.IsHollow(kind, mbps, mbps > FullAudit.HollowBlank && !disk.Data[..Block].ContainsAnyExcept((byte)0))) { r.Hollow = empty = true; moved -= visit; spent -= total; return; }
            (empty, solid, latest) = (false, true, mbps); shown += visit; shownMs += total; low = Math.Min(low, mbps); high = Math.Max(high, mbps);
            if (hung) return;
            if (all.Count >= 5 && !(isWrite && kind != DiskKind.Hdd) && mbps < .25 * all.Order().ElementAt(all.Count / 2)) { Stall(at, total, false, isWrite); return; }
            all.Add(mbps);
        }
        // Confere o que gravou na visita anterior e devolve o que estava lá. O disco já foi pra longe, então não vale o cache.
        void Settle()
        {
            if (pending is not { } p) return; pending = null;
            double total = 0; var good = 0; var before = r.Stalls + r.BusyStalls;
            for (var i = 0; i < Blocks && !r.Disconnected; i++)
            {
                if (!p.Written[i]) continue;
                if (!ct.IsCancellationRequested && Step(p.At + i * (long)Block, false, out var ms))
                {
                    total += ms; good++;
                    if (p.Sums[i] != 0 && StabilityTester.Hash(disk.Data[..Block]) != p.Sums[i]) { r.Mismatches++; Paint((int)Math.Min(Regions - 1, p.At / region), "bad"); }
                }
                if (r.Disconnected) break;
                // Devolver é o que mais importa: tenta 3 vezes, mesmo se você mandou parar.
                var back = 1;
                for (var t = 0; t < 3 && back != 0 && !r.Disconnected; t++)
                {
                    p.Old[i].CopyTo(disk.Data); back = disk.Write(p.At + i * (long)Block, Block, out var took); if (took > hang) Stall(p.At + i * (long)Block, took, true, true);
                    if (Native.IsDisconnected(back)) r.Disconnected = true;
                }
                if (back != 0) r.Dirty = true;
            }
            if (r.Disconnected) r.Dirty = true;
            Rate(reads, p.At, total, good, false, r.Stalls + r.BusyStalls != before);
        }

        load?.Look();
        while (Now() < seconds && !Over())
        {
            var order = Enumerable.Range(0, Regions).ToArray(); dice.Shuffle(order);
            foreach (var zone in order)
            {
                if (rest is not null) skipped += rest.Wait(ct);
                if (Now() >= seconds || Over()) break;
                load?.Look(); // começa a contar de agora: uma olhada muito antiga esconderia quem está disputando
                var at = zone * region + dice.NextInt64((region - visit) / 4096 + 1) * 4096;
                var doWrite = write && (kind == DiskKind.Hdd || wrote < SsdWrites); // em SSD, não gasta a vida útil à toa
                var next = new Pending { At = at };
                double total = 0; var good = 0; var had = r.Stalls + r.BusyStalls;
                for (var i = 0; i < Blocks && !Over(); i++)
                    if (Step(at + i * (long)Block, false, out var ms)) { total += ms; good++; if (doWrite) next.Old[i] = disk.Data[..Block].ToArray(); }
                Rate(reads, at, total, good, false, r.Stalls + r.BusyStalls != had);
                if (doWrite && good == Blocks && !Over())
                {
                    total = 0; good = 0; had = r.Stalls + r.BusyStalls; pending = next;
                    for (var i = 0; i < Blocks && !Over(); i++)
                    {
                        Fill(disk.Data[..Block], (ulong)dice.NextInt64()); next.Sums[i] = StabilityTester.Hash(disk.Data[..Block]);
                        next.Written[i] = true; // mesmo se der erro no meio, pode ter gravado uma parte: devolve também
                        if (Step(at + i * (long)Block, true, out var ms)) { total += ms; good++; }
                        else next.Sums[i] = 0;
                    }
                    Rate(writes, at, total, good, true, r.Stalls + r.BusyStalls != had); wrote++;
                    // Vai pra outra ponta do disco antes de conferir, pra ler do prato e não da memória do disco.
                    var (bytesBefore, msBefore) = (moved, spent);
                    if (!r.Disconnected && !ct.IsCancellationRequested) for (var i = 0; i < Blocks * 2 && !Over(); i++) Step((zone < Regions / 2 ? disk.Size - visit * 2 : 0) / 4096 * 4096 + i * (long)Block, false, out _);
                    if (spent > msBefore && FullAudit.IsHollow(kind, (moved - bytesBefore) / 1e3 / (spent - msBefore), false)) (moved, spent) = (bytesBefore, msBefore);
                    Settle();
                }
                if (ct.IsCancellationRequested) break;
                r.Visits++; if (solid) r.RealVisits++; solid = false; seen.Add(zone); if (!r.Disconnected) Paint(zone, "ok");
            }
        }
        r.Regions = seen.Count; r.Ran = Math.Min(Now(), seconds); r.Stopped = ct.IsCancellationRequested;
        r.Enough = !r.Stopped && !r.Disconnected && r.Ran < seconds - .5;
        r.ReadMbps = reads.Count == 0 ? 0 : reads.Average(); r.WriteMbps = writes.Count == 0 ? 0 : writes.Average();

        r.RealMbps = spent > 0 ? moved / 1e3 / spent : 0;

        // Volta nas quedas: se o lugar continua ruim, é aquele ponto do disco. Se não, é algo que vai e volta.
        var normal = reads.Count == 0 ? 100 : reads.Order().ElementAt(reads.Count / 2); var began = disk.Clock;
        foreach (var (at, wasHang) in marks)
        {
            if (ct.IsCancellationRequested || r.Disconnected || disk.Clock - began > 40) break;
            double total = 0; var bad = false; var blocks = wasHang ? 1 : Blocks;
            for (var i = 0; i < blocks && !bad; i++) { var error = disk.Read(at + i * (long)Block, Block, out var ms); total += ms; bad = error != 0; r.Disconnected |= Native.IsDisconnected(error); }
            if (load?.Look().Busy == true) continue;
            if (bad || total > (wasHang ? hang : visit / 1e3 / (.3 * normal))) r.Again++; else r.Gone++;
        }
        return r;
    }

    private static void Fill(Span<byte> data, ulong seed)
    {
        var x = seed | 1;
        foreach (ref var v in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(data)) { x ^= x << 13; x ^= x >> 7; x ^= x << 17; v = x; }
    }

    /// <summary>Só grava em disco sem letra, que não é o do Windows e com as duas pontas zeradas. Devolve o motivo quando não pode.</summary>
    public static string? WhyNotWrite(DiskInfo disk)
    {
        if (disk.IsSystem) return "é o disco do Windows";
        if (disk.Letters.Length > 0) return "o disco tem partição";
        try { Preparer.RequireEmpty(disk); return null; }
        catch (AppException) { return "o disco não está limpo, ou não deu pra conferir"; }
    }

    public static QuickResult RunOnDisk(DiskInfo disk, double seconds, bool write, Action<Live> report, Action<int, string> cell, CancellationToken ct, HeatPause? rest = null)
    {
        var why = write ? WhyNotWrite(disk) : null; if (why is not null) write = false;
        using var load = new LoadWatch(disk);
        using var raw = new Physical(disk, write, load);
        var r = Run(raw, disk.Kind, seconds, write, report, cell, ct, load, rest); r.ReadOnlyWhy = why;
        return r;
    }

    internal static Physical OpenRead(DiskInfo disk, ILoad load) => new(disk, false, load);

    internal sealed class Physical : IQuickDisk, IDisposable
    {
        private readonly SafeFileHandle _disk; private readonly RawIo _io = new(CancellationToken.None); private readonly long _start = Stopwatch.GetTimestamp(); private readonly ILoad _load;
        public Physical(DiskInfo disk, bool write, ILoad load)
        {
            (Size, _load) = (disk.Size, load);
            _disk = write ? Native.Open($@"\\.\PhysicalDrive{disk.Number}", Native.GenericRead | Native.GenericWrite, flags: Native.NoBuffering) : DiskTester.OpenDisk(disk);
            try { DiskDetector.Same(_disk, disk, write); } catch { _disk.Dispose(); _io.Dispose(); throw; }
        }
        public long Size { get; }
        public Span<byte> Data => _io.Data;
        public int Read(long at, int count, out double ms) { _load.Ours(count); return _io.Transfer(_disk, at, count, out ms); }
        public int Write(long at, int count, out double ms) { _load.Ours(count); return _io.Transfer(_disk, at, count, out ms, true); }
        public int Flush(out double ms) => _io.Flush(_disk, out ms);
        public double Clock => Stopwatch.GetElapsedTime(_start).TotalSeconds;
        public void Dispose() { Native.FlushFileBuffers(_disk); _disk.Dispose(); _io.Dispose(); }
    }
}
