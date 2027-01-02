using System.Globalization;

namespace PoolDiskAudit.Core;

/// <summary>Nota de velocidade: o que mediu contra o que um disco desse tipo costuma fazer.</summary>
public sealed class SpeedScore
{
    /// <summary>De 0 a 100. Nulo quando a medida não serve pra julgar o disco.</summary>
    public int? Points { get; set; }
    public double Mbps { get; set; }
    public double Expected { get; set; }
    /// <summary>Outro programa usava o disco, ou o processador estava cheio, durante a medida.</summary>
    public bool Busy { get; set; }
    /// <summary>Ligado por USB e abaixo do esperado: pode ser o adaptador.</summary>
    public bool Adapter { get; set; }
    /// <summary>Lugares do disco (em %) bem mais lentos que os vizinhos, mesmo medindo de novo.</summary>
    public List<int> Dips { get; set; } = [];
    /// <summary>A melhor velocidade que esse mesmo disco já teve aqui.</summary>
    public double? Best { get; set; }
    public DateTime? BestWhen { get; set; }
    /// <summary>A nota contando também a gravação e as travadas. Nulo quando não muda nada.</summary>
    /// <summary>No HD, quando o começo do disco não deu medida: em que lugar (%) mediu e quanto deu ali. Mbps é a conta do que isso equivale no começo.</summary>
    public int? MeasuredAt { get; set; }
    public double? Measured { get; set; }
    public int? Overall { get; set; }
    public string? Why { get; set; }
}

public static class SpeedGrade
{
    // O HD perde velocidade do começo pro final do disco. Isto traz cada região pro equivalente do começo.
    internal static readonly Dictionary<int, double> Curve = new() { [0] = 1, [25] = .93, [50] = .82, [75] = .67, [100] = .48 };

    /// <summary>Um número só por disco. No HD, ignora o que ele respondeu sem ler o prato.</summary>
    public static double? Measure(DiskKind kind, IReadOnlyList<SpeedPoint> points)
    {
        if (kind == DiskKind.Hdd) return points.Where(p => p.Real(kind) && Curve.ContainsKey(p.Position)).OrderBy(p => p.Position).Select(p => (double?)(p.Mbps / Curve[p.Position])).FirstOrDefault();
        return points.Count == 0 ? null : points.Select(p => p.Mbps).Order().ElementAt(points.Count / 2);
    }

    /// <summary>Referência modesta de propósito: disco velho e saudável não pode perder ponto por não ser topo de linha.</summary>
    public static double Expected(DiskKind kind, SmartData? s, long size)
    {
        var link = double.TryParse(s?.LinkSpeed?.Split(' ')[0], CultureInfo.InvariantCulture, out var gb) && gb is > 0 and <= 12 ? gb * 90 : 540;
        return kind switch
        {
            DiskKind.Nvme => 1500,
            DiskKind.Hdd => Math.Min(link, (s?.Rpm >= 7200 ? 130 : 100) * (size < 600e9 ? .65 : 1)),
            _ => Math.Min(450, link)
        };
    }

    public static List<int> Dips(DiskKind kind, IReadOnlyList<SpeedPoint> points)
    {
        var list = points.Where(p => p.Real(kind)).OrderBy(p => p.Position).ToList(); var dips = new List<int>();
        for (var i = 1; i + 1 < list.Count; i++) if (list[i].Mbps < .6 * Math.Min(list[i - 1].Mbps, list[i + 1].Mbps)) dips.Add(list[i].Position);
        return dips;
    }

    public static SpeedScore? Grade(DiskKind kind, string bus, SmartData? s, long size, IReadOnlyList<SpeedPoint> points, bool busy)
    {
        if (kind is DiskKind.Desconhecido or DiskKind.Flash || Measure(kind, points) is not { } mbps) return null;
        var expected = Expected(kind, s, size); var score = (int)Math.Clamp(Math.Round(100 * mbps / expected), 0, 100);
        var adapter = bus == "USB" && score < 80;
        var used = kind == DiskKind.Hdd ? points.Where(p => p.Real(kind) && Curve.ContainsKey(p.Position)).OrderBy(p => p.Position).FirstOrDefault() : null;
        return new() { Points = adapter || busy && score < 80 ? null : score, Mbps = mbps, Expected = expected, Busy = busy, Adapter = adapter, Dips = busy ? [] : Dips(kind, points), MeasuredAt = used is { Position: > 0 } ? used.Position : null, Measured = used is { Position: > 0 } ? used.Mbps : null };
    }

    /// <summary>Ler rápido em 5 pontos não basta: se ele trava ou grava devagar, a velocidade de verdade é outra.</summary>
    public static void Settle(SpeedScore? score, QuickResult? quick, TwoWayResult? both)
    {
        if (score is null) return;
        (score.Overall, score.Why) = (null, null);
        if (score.Points is not { } points) return;
        var now = points; var why = new List<string>();
        if (both is { Busy: false, Slow: "gravacao" or "leitura" } b && b.Percent < now) { now = (int)b.Percent; why.Add(b.Slow == "gravacao" ? $"grava a só {b.Percent}% da velocidade de leitura" : $"no disco inteiro, lê a só {b.Percent}% da velocidade de gravação"); }
        if (quick is { Disconnected: true } or { Stalls: >= 3 })
        {
            var awful = quick.Disconnected || quick.Stalls >= 10 || quick.WorstMs >= 10_000;
            now = Math.Min(now, awful ? 10 : 40); why.Add(quick.Disconnected ? "sumiu no meio do diagnóstico" : $"travou {quick.Stalls} vezes no diagnóstico, e a pior durou {quick.WorstMs / 1000:0.#} s");
        }
        if (quick is { SlowParts: > 0 and var few }) { now = Math.Min(now, few >= 4 ? 40 : 70); why.Add(few == 1 ? "1 trecho do disco é bem mais lento que o resto" : $"{few} trechos do disco são bem mais lentos que o resto"); }
        if (quick is { WriteLags: true, ReadMbps: > 0 } && both?.Slow != "gravacao") { now = Math.Min(now, (int)(100 * quick.WriteMbps / quick.ReadMbps)); why.Add($"grava a só {100 * quick.WriteMbps / quick.ReadMbps:0}% da velocidade de leitura"); }
        if (now < points) (score.Overall, score.Why) = (now, string.Join(", e ", why));
    }

    /// <summary>O último diagnóstico rápido do disco. Se achou problema, vale até outro diagnóstico passar limpo: analisar de novo não apaga.</summary>
    public static (QuickResult? Result, DateTime? When) LastQuick(Report now, IEnumerable<Report> past)
    {
        if (now.Quick is not null) return (now.Quick, null);
        var last = past.Where(r => r.Quick is not null && r.When < now.When && now.When - r.When < TimeSpan.FromDays(VerdictEngine.ProofDays)).MaxBy(r => r.When);
        return last?.Quick is { Clean: false } ? (last.Quick, last.When) : (null, null);
    }

    /// <summary>Compara o disco com ele mesmo, na mesma ligação.</summary>
    public static void Against(Report now, IEnumerable<Report> past)
    {
        if (now.SpeedScore is not { } score) return;
        var best = past.Where(r => r.When < now.When && r.Disk.Bus == now.Disk.Bus && r.Disk.Kind == now.Disk.Kind && r.Smart?.LinkSpeed == now.Smart?.LinkSpeed)
            .Select(r => (r.When, Mbps: Measure(r.Disk.Kind, r.Speed))).Where(x => x.Mbps is not null).OrderByDescending(x => x.Mbps).FirstOrDefault();
        if (best.Mbps is not null) (score.Best, score.BestWhen) = (best.Mbps, best.When);
    }
}
