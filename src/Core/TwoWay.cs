namespace PoolDiskAudit.Core;

/// <summary>Leitura contra gravação do mesmo HD, as duas no disco inteiro.</summary>
public sealed class TwoWayResult
{
    public double Read { get; set; }
    public double Write { get; set; }
    /// <summary>"igual", "gravacao" ou "leitura": qual das duas está mais lenta do que devia.</summary>
    public string Slow { get; set; } = "igual";
    /// <summary>A mais lenta em % da outra.</summary>
    public int Percent { get; set; } = 100;
    /// <summary>Boa parte do trabalho foi com o PC ocupado: mostra, mas não julga.</summary>
    public bool Busy { get; set; }
    /// <summary>Trechos, em bytes, onde só uma das duas caiu. Vazio quando a versão antiga não guardou o gráfico.</summary>
    public List<SlowZone> Places { get; set; } = [];
    public DateTime ReadWhen { get; set; }
    public DateTime WriteWhen { get; set; }
}

/// <summary>
/// Num HD, a mesma cabeça lê e grava na mesma volta do prato, então as duas velocidades são quase iguais. Quando só uma cai,
/// o disco está insistindo naquela tarefa. Em SSD não vale: gravar é mais lento por natureza, por causa do cache.
/// </summary>
public static class TwoWay
{
    public const int Slices = 20; public const double Fair = .85;

    public static TwoWayResult? Of(Report now, IEnumerable<Report> past)
    {
        if (now.Disk.Kind != DiskKind.Hdd) return null;
        var size = now.Disk.Size;
        var list = past.Where(r => r.When < now.When && r.Disk.Kind == DiskKind.Hdd && r.Disk.Size == size && r.Disk.Bus == now.Disk.Bus && r.Smart?.LinkSpeed == now.Smart?.LinkSpeed && now.When - r.When < TimeSpan.FromDays(180)).Append(now).OrderByDescending(r => r.When).ToList();
        if (list.Find(r => r.Erase is { Quick: false, Stopped: false, WriteMbps: > 0 } e && e.Erased == size && e.Size == size) is not { } wrote) return null;
        var full = list.Find(r => r.FullRead is { Stopped: false, Mbps: > 0 } f && f.Read == size && f.SkippedBytes * 10 <= size);
        var quick = list.Find(r => Real(r.Speed));
        if (full is null && quick is null) return null;
        // As cinco medidas viram a média do disco inteiro pelo tempo que cada pedaço levaria.
        double At(double place) => new SpeedGoal { Curve = [.. quick!.Speed.OrderBy(p => p.Position).Select(p => p.Mbps)] }.At(place);
        double[] reads = full?.FullRead!.Curve is { Length: Slices } own ? own : quick is null ? [] : [.. Enumerable.Range(0, Slices).Select(i => At((i + .5) / Slices))];
        var result = new TwoWayResult
        {
            Write = wrote.Erase!.WriteMbps, WriteWhen = wrote.Erase.When,
            Read = full?.FullRead!.Mbps ?? Slices / reads.Sum(v => 1 / v), ReadWhen = full?.FullRead!.When ?? quick!.When,
            Busy = new[] { wrote, full }.Any(r => r?.Cruise is { Seconds: > 0 } c && c.Crowded > .25 * c.Seconds)
        };
        var ratio = result.Write / result.Read;
        result.Percent = (int)Math.Floor(100 * Math.Min(ratio, 1 / ratio));
        result.Slow = ratio < Fair ? "gravacao" : ratio > 1 / Fair ? "leitura" : "igual";
        if (wrote.Erase.Curve is { Length: Slices } writes && reads.Length == Slices)
            for (var i = 0; i < Slices; i++)
            {
                if (writes[i] <= 0 || reads[i] <= 0) continue;
                var (part, other) = result.Slow == "leitura" ? (reads[i], writes[i]) : (writes[i], reads[i]);
                if (part >= .7 * other) continue;
                long from = size / Slices * i, to = size / Slices * (i + 1);
                if (result.Places.Count > 0 && result.Places[^1].To == from) result.Places[^1] = result.Places[^1] with { To = to, Count = result.Places[^1].Count + 1 };
                else result.Places.Add(new(from, to, 1));
            }
        return result;
    }

    /// <summary>As cinco medidas vieram mesmo do prato: área vazia responde rápido demais.</summary>
    private static bool Real(List<SpeedPoint> speed) => speed.Count == 5 && speed.Find(p => p.Position == 0) is { Mbps: > 0 and <= 300 } top && speed.All(p => !p.Hollow && p.Mbps > 0 && p.Mbps <= top.Mbps * 1.06);
}
