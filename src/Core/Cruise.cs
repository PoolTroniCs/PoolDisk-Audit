using System.Text.RegularExpressions;

namespace PoolDiskAudit.Core;

/// <summary>A velocidade que esse disco deveria fazer em cada parte dele.</summary>
public sealed class SpeedGoal
{
    /// <summary>MB/s em 0, 25, 50, 75 e 100% do disco.</summary>
    public double[] Curve { get; init; } = [];
    /// <summary>"disco" = ele mesmo já fez; "modelo" = outro igual analisado aqui; "fabricante" = ficha oficial; "tipo" = referência modesta.</summary>
    public string Source { get; init; } = "tipo";
    /// <summary>Abaixo desta fração do esperado, avisa. Quanto mais certa a referência, mais rigoroso.</summary>
    public double Tolerance { get; init; } = .8;
    public double Top => Curve[0];

    public double At(double place) { var x = Math.Clamp(place, 0, 1) * 4; var i = Math.Min(3, (int)x); return Curve[i] + (Curve[i + 1] - Curve[i]) * (x - i); }

    // Velocidade máxima sustentada publicada pelo fabricante. Só entra modelo conferido na ficha oficial.
    private static readonly (Regex Model, double Mbps)[] Sheets =
    [
        (new(@"^ST2000DM008"), 220), (new(@"^ST(1000DM010|500DM009)"), 210), (new(@"^ST(8000DM004|4000DM004|2000DM005)"), 190), (new(@"^ST(6000DM003|3000DM007)"), 185),
        (new(@"^ST(1000VM002|2000VM003)"), 159), (new(@"^ST(1000LM048|2000LM015)"), 140), (new(@"^(WDC )?WD40EZAX"), 180),
    ];
    public static double? Sheet(string? model) => model is null ? null : Sheets.Where(s => s.Model.IsMatch(model.Trim())).Select(s => (double?)s.Mbps).FirstOrDefault();

    /// <summary>
    /// Escolhe a melhor referência. O próprio disco vem primeiro, mas se ele já chegou aqui bem abaixo do modelo, vale o modelo:
    /// senão um disco cansado viraria a régua dele mesmo.
    /// </summary>
    public static SpeedGoal? For(DiskKind kind, string bus, SmartData? smart, string? model, long size, IEnumerable<Report> own, IEnumerable<Report> twins)
    {
        if (kind is DiskKind.Desconhecido or DiskKind.Flash) return null;
        bool Fits(Report r) => r.Disk.Kind == kind && r.Disk.Bus == bus && r.Smart?.LinkSpeed == smart?.LinkSpeed && r.SpeedScore is not { Busy: true };
        var mine = Learn(kind, own.Where(Fits), "disco", .92);
        var other = Learn(kind, twins.Where(Fits), "modelo", .8);
        if (other is null && kind == DiskKind.Hdd && Sheet(model ?? smart?.Model) is { } sheet) other = new() { Curve = Bend(sheet), Source = "fabricante" };
        if (mine is not null && (other is null || mine.Top >= other.Top * other.Tolerance)) return mine;
        if (other is not null) return other;
        var usual = SpeedGrade.Expected(kind, smart, size);
        return new() { Curve = kind == DiskKind.Hdd ? Bend(usual) : [usual, usual, usual, usual, usual] };
    }

    private static double[] Bend(double top) => [.. SpeedGrade.Curve.OrderBy(x => x.Key).Select(x => top * x.Value)];

    private static SpeedGoal? Learn(DiskKind kind, IEnumerable<Report> past, string source, double tolerance)
    {
        var list = past.Where(r => r.Speed.Count > 0).ToList(); if (list.Count == 0) return null;
        // A mediana, e não o recorde: uma medida fora da curva não pode virar cobrança.
        static double Middle(IEnumerable<double> x) { var o = x.Order().ToList(); return o[o.Count / 2]; }
        if (kind != DiskKind.Hdd) { var each = list.Select(r => SpeedGrade.Measure(kind, r.Speed)!.Value).ToList(); var m = Middle(each); return new() { Curve = [m, m, m, m, m], Source = source, Tolerance = tolerance }; }
        var tops = list.SelectMany(r => r.Speed).Where(p => p.Position == 0 && p.Real(kind)).Select(p => p.Mbps).ToList(); if (tops.Count == 0) return null;
        var top = Middle(tops);
        // Área vazia que o HD responde sem ler o prato vem rápida demais: não entra na curva.
        double Place(int at) => list.SelectMany(r => r.Speed).Where(p => p.Position == at && p.Real(kind) && p.Mbps <= top * 1.06).Select(p => p.Mbps).ToList() is { Count: > 0 } real ? Middle(real) : top * SpeedGrade.Curve[at];
        return new() { Curve = [top, Place(25), Place(50), Place(75), Place(100)], Source = source, Tolerance = tolerance };
    }
}

/// <summary>O que dizer da velocidade agora.</summary>
public sealed record Rhythm(string Level, string Title, string Text, double Expected, int Percent);

/// <summary>Resumo pro relatório.</summary>
public sealed class CruiseResult
{
    public string Source { get; set; } = "";
    public double Top { get; set; }
    /// <summary>Segundos comparados, abaixo do esperado sem explicação, e abaixo com o PC ocupado.</summary>
    public double Seconds { get; set; }
    public double Below { get; set; }
    public double Crowded { get; set; }
    public int Worst { get; set; } = 100;
    public string? Tell() => Seconds < 60 || Below < .1 * Seconds ? null
        : $"Trabalhou abaixo da velocidade esperada em {100 * Below / Seconds:0}% do tempo, chegando a {Worst}% dela. Se repetir nos próximos testes, pode ser cansaço do disco ou cabo.";
}

public enum CruiseWork { Leitura, Gravacao, Zerar }

/// <summary>
/// Compara a velocidade dos últimos segundos com a esperada pra aquele ponto do disco. Só avisa de queda que dura:
/// engasgo curto é com o Pace.
/// </summary>
public sealed class Cruise(SpeedGoal goal, DiskKind kind, string bus, long size, CruiseWork work)
{
    private const double Window = 20, Enough = 15;
    private readonly Queue<(double Time, long Done, bool Crowded)> _recent = []; private string _stage = "", _level = "ok"; private double _last;
    public CruiseResult Result { get; } = new() { Source = goal.Source, Top = goal.Top };
    /// <summary>A última temperatura passou do limite.</summary>
    public volatile bool Hot;

    public Live Tell(Live l)
    {
        if (l.Phase == 1) return l;
        if (l.Stage != _stage || _recent.Count > 0 && (l.Clock < _last || l.Done < _recent.Last().Done)) { _recent.Clear(); _stage = l.Stage; _level = "ok"; _last = l.Clock; }
        var writes = work == CruiseWork.Zerar ? l.Stage == "Zerando" : work == CruiseWork.Gravacao && l.Stage != "Conferindo";
        // SSD gravando muda muito de velocidade quando o cache enche, e isso é normal: não dá pra cobrar.
        if (kind != DiskKind.Hdd && (writes || work == CruiseWork.Gravacao)) return l;
        var mapped = l.Total >= size; // pontos sorteados ou arquivo: não dá pra saber onde está no disco
        if (!mapped && work != CruiseWork.Gravacao) return l;
        _recent.Enqueue((l.Clock, l.Done, l.Crowded));
        while (_recent.Count > 2 && l.Clock - _recent.ElementAt(1).Time >= Window) _recent.Dequeue();
        var first = _recent.Peek(); var seconds = l.Clock - first.Time;
        if (seconds < Enough) { _last = l.Clock; return l; }
        var speed = (l.Done - first.Done) / 1e6 / seconds;
        var expected = mapped ? goal.At((l.Done + first.Done) / 2.0 / size) : goal.Curve[4];
        if (l.Hollow || kind == DiskKind.Hdd && speed > 1.3 * goal.At(0)) { _last = l.Clock; return l with { Rhythm = new("ok", "Área vazia: sem velocidade pra medir", "O HD responde sem ler o prato. Não serve pra julgar a velocidade.", expected, -1) }; }
        var ratio = speed / expected; var percent = (int)Math.Floor(100 * ratio);
        var limit = Math.Min(goal.Tolerance, writes ? .85 : 1) + (_level == "ok" ? 0 : .03); // só volta ao normal com folga, pra não ficar piscando
        var step = l.Clock - _last; _last = l.Clock;
        _level = ratio >= limit ? "ok" : ratio >= .6 ? "pouco" : "muito";
        var crowded = _recent.Count(x => x.Crowded) * 3 >= _recent.Count;
        if (step is > 0 and < Window)
        {
            Result.Seconds += step;
            if (_level != "ok") { if (crowded || Hot) Result.Crowded += step; else { Result.Below += step; Result.Worst = Math.Min(Result.Worst, percent); } }
        }
        return l with { Rhythm = Say(speed, expected, percent, crowded, mapped, l) };
    }

    private Rhythm Say(double speed, double expected, int percent, bool crowded, bool mapped, Live l)
    {
        var from = goal.Source switch { "disco" => "pelo que esse mesmo disco já fez", "modelo" => "por outro disco igual testado aqui", "fabricante" => "pela ficha do fabricante", _ => "pra esse tipo de disco" };
        var facts = $"{(mapped ? "Nessa parte do disco" : "Nesse trabalho")} o esperado é uns {expected:N0} MB/s, {from}. Está em {speed:N0} ({Math.Min(percent, 999)}%).";
        if (_level == "ok") return new("ok", "Velocidade normal", facts + (kind == DiskKind.Hdd && mapped && (double)l.Done / l.Total > .4 ? " Todo HD fica mais lento perto do final." : ""), expected, percent);
        if (kind == DiskKind.Hdd && l.Stage == "Zerando" && goal.Source == "disco") facts += " Esse esperado vem da leitura: num HD bom, gravar é quase igual a ler.";
        var title = _level == "pouco" ? "Um pouco abaixo do normal" : "Bem abaixo do normal";
        if (crowded) return new("pc", title + ", mas é o PC", facts + " Outro programa está usando o disco, ou o processador está cheio. Não conta contra o disco.", expected, percent);
        if (Hot) return new(_level, title, facts + " O disco está quente demais, e pode ter reduzido a velocidade pra se proteger.", expected, percent);
        if (bus == "USB") return new(_level, title, facts + " Pode ser o adaptador, o cabo ou a porta USB. Ligue no SATA pra ter certeza.", expected, percent);
        return new(_level, title, facts + (_level == "pouco" ? " Pode ser começo de cansaço, cabo ou outro programa. Se repetir em outro dia, fique de olho."
            : " Se continuar assim, pode ser área com defeito, cabo ou disco cansado. Não conclua por uma vez só."), expected, percent);
    }
}

/// <summary>O gráfico de velocidade de um trabalho que pode parar e continuar.</summary>
public sealed class SpeedTrace
{
    public const int Slices = 200;
    public double[] Sum { get; set; } = new double[Slices];
    public int[] Count { get; set; } = new int[Slices];
    public double Min { get; set; }
    public double Max { get; set; }

    public void Add(Live l)
    {
        if (l.Hollow) return; // área vazia não tem velocidade
        var i = (int)Math.Clamp(Slices * l.Done / Math.Max(1, l.Total), 0, Slices - 1);
        if (l is { Low: { } low, High: { } high }) (Min, Max) = Max == 0 ? (low, high) : (Math.Min(Min, low), Math.Max(Max, high));
        Sum[i] += l.Mbps; Count[i]++;
    }
    /// <summary>Resume em menos fatias, pra guardar no histórico.</summary>
    public double[] Shrink(int parts)
    {
        var each = Slices / parts;
        return [.. Enumerable.Range(0, parts).Select(i => { var n = Count.Skip(i * each).Take(each).Sum(); return n == 0 ? 0 : Math.Round(Sum.Skip(i * each).Take(each).Sum() / n, 1); })];
    }
    [System.Text.Json.Serialization.JsonIgnore] public bool Valid => Sum is { Length: Slices } && Count is { Length: Slices };
}
