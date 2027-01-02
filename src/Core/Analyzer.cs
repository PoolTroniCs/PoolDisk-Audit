namespace PoolDiskAudit.Core;

public static class Analyzer
{
    /// <summary>Análise completa: SMART, superfície e velocidade de leitura. Nunca grava no disco.</summary>
    public static async Task<Report> RunAsync(string id, Action<object> send, CancellationToken ct)
    {
        var disk = DiskDetector.Require(id);
        void Stage(string stage, double pct) => send(new { type = "progress", id, stage, pct });

        Stage("Lendo a saúde do disco", 3);
        var notes = new List<string>();
        var smart = disk.Flash ? null : await SmartReader.ReadAsync(disk, ct);
        var kind = disk.Flash ? disk.Kind : smart is { Kind: not DiskKind.Desconhecido } ? smart.Kind : disk.Kind;

        SurfaceResult? surface = null;
        List<SpeedPoint> speed = []; SpeedScore? score = null; var lost = new SortedSet<int>(); var dropped = false;
        await Task.Factory.StartNew(() =>
        {
            try
            {
                Stage("Testando a superfície", 15);
                surface = DiskTester.Surface(disk, kind, (i, total, state) =>
                    send(new { type = "surface", id, index = i, total, state, pct = 15 + 55.0 * (i + 1) / total }), ct);
                if (surface.Bad >= 2) { notes.Add("Pulei o teste de velocidade pra não forçar um disco com falha de leitura."); return; }
                Stage("Medindo a velocidade", 72);
                using var load = new LoadWatch(disk);
                List<SpeedPoint> Read() => DiskTester.ReadSpeed(disk, p => send(new { type = "speed", id, p.Position, p.Mbps, hollow = !p.Real(kind), pct = 72 + p.Position * 0.25 }), ct, load, at => lost.Add(at));
                load.Look(); speed = Read(); var busy = load.Look().Busy;
                score = SpeedGrade.Grade(kind, disk.Bus, smart, disk.Size, speed, busy);
                if (score is { Points: null or < 80 } or { Dips.Count: > 0 })
                {
                    // Lento de primeira pode ser só um momento ruim do PC: mede de novo e fica com o melhor de cada região.
                    Stage("Ficou lento: medindo de novo", 72); load.Look();
                    var again = Read(); busy = load.Look().Busy;
                    speed = [.. speed.Select(p => again.Find(a => a.Position == p.Position) is { } a && (a.Real(kind) == p.Real(kind) ? a.Mbps > p.Mbps : a.Real(kind)) ? a : p)];
                    score = SpeedGrade.Grade(kind, disk.Bus, smart, disk.Size, speed, busy);
                }
            }
            catch (AppException e) { notes.Add(e.Message); dropped = e.Message == DiskTester.Dropped; }
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        ct.ThrowIfCancellationRequested();
        if (disk.Bus == "USB" && !disk.Flash)
            notes.Add(speed.Count > 0 && speed.Max(p => p.Mbps) < 45
                ? "Velocidade típica de USB 2.0: o limite parece ser a porta ou o adaptador, não o disco."
                : "Ligado por USB: o adaptador pode limitar a velocidade.");
        if (kind == DiskKind.Hdd && speed.Any(p => !p.Real(kind)))
            notes.Add("Nas áreas vazias o HD responde sem ler o prato, então lá não dá pra medir a velocidade. Só aparecem os valores das partes que ele leu de verdade.");
        if (smart is not null && surface is null) notes.Insert(0, "O veredito usa só o SMART, porque a superfície não foi testada.");
        return new Report { Disk = disk with { Kind = kind }, Smart = smart, Surface = surface, Speed = speed, SpeedScore = score, SpeedLost = [.. lost], Dropped = dropped, Notes = notes, Verdict = VerdictEngine.Evaluate(smart, surface, kind, speedLost: lost.Count, dropped: dropped), Protected = disk.Bus is "USB" or "SD" ? FlashFormatter.WhyLocked(disk) : null };
    }
}
