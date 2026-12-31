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
    public Rhythm? Rhythm { get; init; }
}

/// <summary>Mede a velocidade dos últimos 2 segundos e estima o que falta pelos últimos 30.</summary>
public sealed class Meter(Action<Live> report, string stage, long total, double from, double span, long bytesAfter = 0, long startAt = 0)
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly List<(double Time, long Bytes)> _points = [(0, startAt)];

    private double _skipped;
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
        Average = Before > 0 ? done / 1e6 / (Before + now) : (done - startAt) / 1e6 / Math.Max(.001, now);
        if (now - _points[^1].Time < .3) return;
        _points.Add((now, done));
        while (_points.Count > 2 && now - _points[1].Time >= 30) _points.RemoveAt(0);

        double Speed(double seconds)
        {
            var p = _points.FindLast(p => now - p.Time >= seconds);
            if (p == default) p = _points[0];
            return (done - p.Bytes) / 1e6 / Math.Max(.001, now - p.Time);
        }
        var current = Speed(2);
        if (now >= 3) // o começo oscila por causa do cache
        {
            Min = Min == 0 ? current : Math.Min(Min, current);
            Max = Math.Max(Max, current);
        }
        report(new(stage, from + span * done / total, current, Average, done, total, (total - done + bytesAfter) / 1e6 / Math.Max(.1, Speed(30))) { Clock = now });
    }
}
