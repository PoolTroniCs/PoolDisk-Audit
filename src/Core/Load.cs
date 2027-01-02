using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PoolDiskAudit.Core;

/// <summary>Quem mais estava usando o disco e o processador num intervalo.</summary>
public readonly record struct LoadState(double OtherMbps, double OtherOps, double Cpu)
{
    /// <summary>Num HD, poucas leituras de outro programa já derrubam a velocidade, porque a cabeça fica indo e voltando.</summary>
    public bool Busy => OtherMbps > 2 || OtherOps > 15 || Cpu > .92;
}

public interface ILoad
{
    /// <summary>Conta o que o próprio app leu ou gravou.</summary>
    void Ours(long bytes);
    /// <summary>O que aconteceu desde a última olhada.</summary>
    LoadState Look();
}

/// <summary>
/// Usa os contadores que o Windows já mantém por disco. Não manda nenhum comando pro disco: serve até com ele travado.
/// </summary>
public sealed partial class LoadWatch : ILoad, IDisposable
{
    private const uint Performance = 0x70020, ScsiAddress = 0x41018;
    private readonly SafeFileHandle? _disk;
    private long _bytes, _ops, _ours, _oursOps, _time = Stopwatch.GetTimestamp(); private ulong _idle, _busy;
    private readonly DateTime _since = DateTime.Now; private readonly int? _port;
    /// <summary>Outros discos na mesma controladora, vistos no começo do trabalho.</summary>
    public List<string> Mates { get; } = [];

    public LoadWatch(DiskInfo disk)
    {
        try { _disk = Open(disk.Number); } catch (Win32Exception) { return; } // sem os contadores, só não sabe dizer
        (_bytes, _ops) = Counters(); (_idle, _busy) = Processor(); _port = Port(_disk);
        if (_port is null) return;
        foreach (var other in DiskDetector.List().Where(d => d.Number != disk.Number))
            try { using var h = Open(other.Number); if (Port(h) == _port) Mates.Add(other.Model); } catch (Win32Exception) { }
    }

    private static SafeFileHandle Open(int number) => Native.Open($@"\\.\PhysicalDrive{number}", 0);
    private static int? Port(SafeFileHandle h) => Native.Ioctl(h, ScsiAddress, [], 8)?[4];

    private (long Bytes, long Ops) Counters() => _disk is not null && Native.Ioctl(_disk, Performance, [], 88) is { } p
        ? (BitConverter.ToInt64(p, 0) + BitConverter.ToInt64(p, 8), BitConverter.ToUInt32(p, 40) + (long)BitConverter.ToUInt32(p, 44)) : (0, 0);

    private static (ulong Idle, ulong All) Processor() => GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel + user) : (0, 0);

    public void Ours(long bytes) { _ours += bytes; _oursOps++; }

    public LoadState Look()
    {
        var seconds = Math.Max(.001, Stopwatch.GetElapsedTime(_time).TotalSeconds); _time = Stopwatch.GetTimestamp();
        var (bytes, ops) = Counters(); var (idle, all) = Processor();
        var state = new LoadState(Math.Max(0, bytes - _bytes - _ours) / 1e6 / seconds, Math.Max(0, ops - _ops - _oursOps) / seconds, all > _busy ? 1 - (double)(idle - _idle) / (all - _busy) : 0);
        (_bytes, _ops, _idle, _busy, _ours, _oursOps) = (bytes, ops, idle, all, 0, 0);
        return state;
    }

    /// <summary>Quantas vezes o Windows precisou destravar a controladora desse disco desde o começo do trabalho.</summary>
    public int Resets()
    {
        if (_port is null) return 0;
        try
        {
            var query = new EventLogQuery("System", PathType.LogName, $"*[System[(EventID=129) and TimeCreated[@SystemTime>='{_since.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.fffZ}']]]");
            using var reader = new EventLogReader(query); var count = 0;
            for (var i = 0; i < 2000 && reader.ReadEvent() is { } e; i++) using (e) if (e.Properties.Any(p => p.Value is string s && s.EndsWith("RaidPort" + _port, StringComparison.OrdinalIgnoreCase))) count++;
            return count;
        }
        catch (Exception e) when (e is EventLogException or UnauthorizedAccessException) { return 0; }
    }

    public void Dispose() => _disk?.Dispose();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
}

/// <summary>Um lugar do disco que demorou bem mais que os vizinhos.</summary>
public sealed class SlowSpot
{
    public long At { get; set; }
    public int Count { get; set; }
    public double Ms { get; set; }
    /// <summary>Quanto um pedaço desse tamanho estava levando ali perto.</summary>
    public double Normal { get; set; }
    /// <summary>Outro programa usava o disco, ou o processador estava no talo.</summary>
    public bool Busy { get; set; }
    /// <summary>Na volta: verdadeiro se continuou lento, falso se foi passageiro, nulo se não deu pra repetir.</summary>
    public bool? Again { get; set; }
}

/// <summary>Resumo dos engasgos de um trabalho longo.</summary>
public sealed class PaceResult
{
    public int Slow { get; set; }
    /// <summary>Lentos de novo no mesmo lugar: é o disco.</summary>
    public int Confirmed { get; set; }
    public int Passed { get; set; }
    /// <summary>Passageiros que bateram com outro programa usando o disco ou com o processador cheio.</summary>
    public int Busy { get; set; }
    /// <summary>Vezes que o Windows precisou destravar a controladora.</summary>
    public int Resets { get; set; }
    public List<string> Mates { get; set; } = [];
    public List<long> ConfirmedAt { get; set; } = [];
    /// <summary>Travadas longas com o PC livre.</summary>
    public int Hangs { get; set; }
    /// <summary>Regiões onde os engasgos se juntaram com o PC livre, mesmo que na volta tenham respondido bem.</summary>
    public List<SlowZone> Zones { get; set; } = [];
    /// <summary>Trechos compridos bem mais lentos que os vizinhos.</summary>
    public List<SlowArea> Areas { get; set; } = [];
}

/// <summary>Um trecho do disco com vários engasgos, em bytes.</summary>
public sealed record SlowZone(long From, long To, int Count);

/// <summary>
/// Separa disco lento de PC congestionado. Marca cada engasgo, anota quem mais usava o disco naquela hora e, no final,
/// volta no mesmo lugar: se repetir é o disco, se não repetir foi passageiro.
/// </summary>
public sealed class Pace(ILoad? load = null)
{
    private const int Window = 32, Enough = 8, Most = 400, Retest = 60; private const double Floor = 300, Times = 4; private const long Near = 16L << 20;
    private readonly Queue<double> _recent = []; private bool _busy; private int _row; private long _last = -1, _looked = Stopwatch.GetTimestamp();
    public List<SlowSpot> Spots { get; init; } = [];

    public Live Tell(Live l) => l with { Crowded = _busy, Slow = Spots.Count, SlowBusy = Spots.Count(s => s.Busy), Hangs = Hangs, Areas = _maps.Sum(m => m.Found) };
    private readonly List<SpeedMap> _maps = []; private SpeedMap? _map;
    /// <summary>Daqui pra frente, anota a velocidade neste mapa. Nulo quando os pontos são sorteados.</summary>
    public void Use(SpeedMap? map) { _map = map; if (map is not null) _maps.Add(map); }
    private int Hangs => Spots.Count(s => !s.Busy && s.Ms >= Knock.HangMs);

    /// <summary>Junta engasgos vizinhos. Com o PC ocupado não conta, e poucos soltos não formam região.</summary>
    public static List<SlowZone> Group(IEnumerable<SlowSpot> spots)
    {
        const long near = 4L << 30; const int least = 5;
        var zones = new List<SlowZone>();
        foreach (var s in spots.Where(s => !s.Busy).OrderBy(s => s.At))
            if (zones.Count > 0 && s.At - zones[^1].To < near) zones[^1] = zones[^1] with { To = s.At + s.Count, Count = zones[^1].Count + 1 };
            else zones.Add(new(s.At, s.At + s.Count, 1));
        return [.. zones.Where(z => z.Count >= least)];
    }

    /// <summary>Mudou de gravar pra ler: o normal é outro.</summary>
    public void Restart() { _recent.Clear(); _row = 0; }

    public void See(long at, int count, double ms)
    {
        load?.Ours(count);
        if (count < 1 << 20) return;
        var each = ms / count; var known = _recent.Count >= Enough; var normal = known ? _recent.Order().ElementAt(_recent.Count / 2) : 0;
        var slow = known && ms > Floor && each > Times * normal;
        Mark(at, count, ms, slow);
        // Se ficou lento e assim continua, vira o novo normal: é uma área mais lenta, não uma fila de defeitos.
        if (slow && ++_row > 12) { _recent.Clear(); _row = 0; _recent.Enqueue(each); _last = at; return; }
        if (!slow) { _recent.Enqueue(each); if (_recent.Count > Window) _recent.Dequeue(); }
        if (!slow) { _row = 0; if (Stopwatch.GetElapsedTime(_looked).TotalSeconds >= 1) { _busy = load?.Look().Busy ?? false; _looked = Stopwatch.GetTimestamp(); } return; }
        // O mapa pode ter acabado de olhar: olhar de novo logo em seguida não veria mais nada.
        var busy = _busy = _known ? _busy : load?.Look().Busy ?? false; _known = false; _looked = Stopwatch.GetTimestamp();
        if (Spots.Count > 0 && Spots[^1] is { Again: null } last && at >= last.At && at - _last < Near) { _last = at; last.Busy |= busy; if (ms > last.Ms) (last.At, last.Count, last.Ms, last.Normal) = (at, count, ms, normal * count); return; }
        _last = at;
        if (Spots.Count < Most) Spots.Add(new() { At = at, Count = count, Ms = ms, Normal = normal * count, Busy = busy });
    }

    // Num pedaço lento, olha na hora se tinha alguém disputando: a última olhada pode ter até um segundo.
    private void Mark(long at, int count, double ms, bool slow)
    {
        if (_map is null) return;
        if (slow) { _busy = load?.Look().Busy ?? false; _looked = Stopwatch.GetTimestamp(); _known = true; }
        _map.Add(at, count, ms, _busy);
    }
    private bool _known;

    /// <summary>Volta em cada trecho lento, em 8 pontos espalhados, e vê se continua devagar.</summary>
    private List<SlowArea> Recheck(Func<long, int, double?>? again, CancellationToken ct)
    {
        const int points = 8, most = 20; var clock = Stopwatch.StartNew(); var all = _maps.SelectMany(m => m.Areas()).OrderBy(a => a.From).ToList();
        foreach (var a in all.OrderBy(a => a.Mbps / a.Normal).Take(again is null ? 0 : most))
        {
            if (ct.IsCancellationRequested || clock.Elapsed.TotalSeconds > 60) break;
            // O trecho entrou aqui por ler a menos da metade dos vizinhos. Na volta, só "respondeu bem" se chegar perto do normal deles,
            // com uma folga pra ir e voltar entre os pontos. O piso fixo de antes deixava passar HD a 35 MB/s e SSD a 100.
            var normalMs = RawIo.Size / 1e3 / a.Normal; var limit = 1.7 * normalMs + Math.Min(20, normalMs); double total = 0; var failed = false; load?.Look();
            for (var i = 0; i < points && !failed && !ct.IsCancellationRequested; i++)
            {
                var at = (a.From + (a.To - a.From - RawIo.Size) / points * i) / RawIo.Size * RawIo.Size;
                if (again!(at, RawIo.Size) is { } ms) total += ms; else failed = true;
            }
            if (ct.IsCancellationRequested) break;
            a.Again = failed ? true : total <= points * limit ? false : load?.Look().Busy == true ? null : true;
        }
        return all;
    }

    /// <summary>Volta nos lugares lentos. O teste devolve quantos ms levou, ou nulo se deu erro.</summary>
    public PaceResult Finish(Func<long, int, double?>? again, CancellationToken ct, double budget = 90)
    {
        var clock = Stopwatch.StartNew();
        // Os piores primeiro, caso o tempo acabe.
        foreach (var s in Spots.Where(s => s.Again is null).OrderByDescending(s => s.Ms).Take(again is null ? 0 : Retest).ToList())
        {
            if (ct.IsCancellationRequested || clock.Elapsed.TotalSeconds > budget) break;
            var ms = again!(s.At, s.Count); if (ct.IsCancellationRequested) break;
            if (ms is null) s.Again = true;
            else if (ms <= Math.Max(Floor, 3 * s.Normal)) s.Again = false;
            else { load?.Look(); ms = again(s.At, s.Count); var calm = !(load?.Look().Busy ?? false) || ms is null; s.Again = ms is null || ms > Math.Max(Floor, 3 * s.Normal) ? calm ? true : null : false; }
        }
        var sure = Spots.Where(s => s.Again == true).ToList(); var gone = Spots.Where(s => s.Again == false).ToList();
        return new() { Slow = Spots.Count, Confirmed = sure.Count, Passed = gone.Count, Busy = gone.Count(s => s.Busy), ConfirmedAt = [.. sure.Select(s => s.At).Order().Take(100)], Hangs = Hangs, Zones = Group(Spots), Areas = Recheck(again, ct) };
    }
}
