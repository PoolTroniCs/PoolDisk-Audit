using System.Diagnostics;

namespace PoolDiskAudit.Core;

/// <summary>Andamento de um teste longo. Mbps é a velocidade do momento; a média é desde o começo da parte atual.</summary>
public sealed record Live(string Stage, double Pct, double Mbps, double Average, long Done, long Total, double SecondsLeft)
{
    /// <summary>No zeramento completo: 1 é o rápido, 2 é o zeramento de fato. Zero quando não tem estágio.</summary>
    public int Phase { get; init; }
    /// <summary>Só na auditoria: "2 de 4".</summary>
    public string? Part { get; init; }
    /// <summary>Só no teste de cabo e conexão, que é medido em tempo: quantas leituras já fez.</summary>
    public long? Reads { get; init; }
    /// <summary>Só no resgate: bytes por onde já passou e ainda não conseguiu ler.</summary>
    public long? Missing { get; init; }
    /// <summary>Engasgos até agora, e em quantos o PC estava ocupado.</summary>
    public int? Slow { get; init; }
    public int SlowBusy { get; init; }
    /// <summary>Travadas longas sem ninguém disputando: podem ser a cabeça de leitura tentando de novo.</summary>
    public int Hangs { get; init; }
    /// <summary>Trechos compridos e lentos achados até agora.</summary>
    public int Areas { get; init; }
    /// <summary>Segundos trabalhando, sem contar as pausas.</summary>
    public double Clock { get; init; }
    /// <summary>Outro programa usa o disco agora, ou o processador está cheio.</summary>
    public bool Crowded { get; init; }
    /// <summary>O HD respondeu sem ler o prato, porque a área está vazia: não existe velocidade pra mostrar, e Mbps vem zero.</summary>
    public bool Hollow { get; init; }
    /// <summary>A mais lenta e a mais rápida, das mesmas medidas que formam a média. Nulo enquanto não mediu o bastante.</summary>
    public double? Low { get; init; }
    public double? High { get; init; }
    /// <summary>De Reads, quantas saíram mesmo do prato. Só vem quando alguma não saiu.</summary>
    public long? Solid { get; init; }
    /// <summary>Só no Teste rápido: em que ponto do disco está (0 a 1) e se é a etapa 1 ou 2.</summary>
    public double? Place { get; init; }
    public int Step { get; init; }
    public Rhythm? Rhythm { get; init; }
}

/// <summary>Mede a velocidade dos últimos 2 segundos e estima o que falta pelos últimos 30.</summary>
public sealed class Meter(Action<Live> report, string stage, long total, double from, double span, long bytesAfter = 0, long startAt = 0)
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly List<(double Time, long Bytes)> _points = [(0, startAt)];

    private readonly List<(double Time, long Bytes)> _real = [(0, 0)]; // o mesmo, só com o que o disco leu ou gravou de verdade
    private double _skipped; private bool _seen, _blank = true;

    /// <summary>É leitura num HD: acima do que o prato consegue, é área vazia respondida sem ler, e não conta na velocidade.</summary>
    public bool Platter { get; init; }
    /// <summary>Avisa se o pedaço lido veio só com zeros. Ajuda quando a porta é lenta demais pra resposta pronta passar de 300 MB/s.</summary>
    public void Saw(bool blank) { _seen = true; _blank &= blank; }
    public long HollowBytes { get; private set; }
    public double HollowSeconds { get; private set; }
    /// <summary>O mesmo, de antes de uma parada.</summary>
    public long BeforeHollowBytes { get; init; }
    public double BeforeHollowSeconds { get; init; }
    /// <summary>Segundos já trabalhados antes de uma parada, pra média contar o trabalho todo.</summary>
    public double Before { get; init; }

    /// <summary>Tempo parado de propósito não conta na velocidade.</summary>
    public void Skip(double seconds) => _skipped += seconds;

    public double Seconds { get; private set; }
    public double Average { get; private set; }
    public double Min { get; private set; }
    public double Max { get; private set; }

    public void Tick(long done) => Tick(done, Stopwatch.GetElapsedTime(_start).TotalSeconds - _skipped);

    /// <summary>bytesAfter é o que ainda vem depois desta parte, pra estimativa contar o trabalho todo.</summary>
    public void Tick(long done, double now)
    {
        Seconds = now;
        if (!Platter || _points.Count == 1) Average = Before > 0 ? done / 1e6 / (Before + now) : (done - startAt) / 1e6 / Math.Max(.001, now);
        if (now - _points[^1].Time < .3) return;
        var (beganAt, had) = _points[^1]; var pace = (done - had) / 1e6 / (now - beganAt);
        var hollow = Platter && (pace > FullAudit.HollowAny || pace > FullAudit.HollowBlank && _seen && _blank); (_seen, _blank) = (false, true);
        if (hollow) { HollowBytes += done - had; HollowSeconds += now - beganAt; }
        _points.Add((now, done));
        if (!hollow) { _real.Add((now - HollowSeconds, done - startAt - HollowBytes)); while (_real.Count > 2 && _real[^1].Time - _real[1].Time >= 30) _real.RemoveAt(0); }
        if (Platter)
        {
            var bytes = _real[^1].Bytes + (Before > 0 ? startAt - BeforeHollowBytes : 0); var time = _real[^1].Time + (Before > 0 ? Before - BeforeHollowSeconds : 0);
            Average = bytes <= 0 || time < .1 ? 0 : bytes / 1e6 / time;
        }
        while (_points.Count > 2 && now - _points[1].Time >= 30) _points.RemoveAt(0);

        static double Speed(List<(double Time, long Bytes)> list, double seconds)
        {
            var (time, bytes) = list[^1]; var i = list.FindLastIndex(p => time - p.Time >= seconds); var p = list[Math.Max(0, i)];
            return (bytes - p.Bytes) / 1e6 / Math.Max(.001, time - p.Time);
        }
        var current = hollow ? 0 : Speed(_real, 2);
        if (now >= 3 && !hollow) // o começo oscila por causa do cache
        {
            Min = Min == 0 ? current : Math.Min(Min, current);
            Max = Math.Max(Max, current);
        }
        report(new(stage, from + span * done / total, current, Average, done, total, (total - done + bytesAfter) / 1e6 / Math.Max(.1, Speed(_points, 30)))
        {
            // A média conta também os primeiros segundos: se ela passou da mais rápida, houve um momento assim.
            Clock = now, Hollow = hollow, Low = Max > 0 && Average > 0 ? Math.Min(Min, Average) : null, High = Max > 0 && Average > 0 ? Math.Max(Max, Average) : null
        });
    }
}
