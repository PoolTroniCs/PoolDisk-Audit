using System.ComponentModel;
using System.Diagnostics;

namespace PoolDiskAudit.Core;

public enum HeatLevel { Normal, Quente, Critico }

/// <summary>Uma leitura pra tela. C nulo = o disco ou o adaptador não está informando. Alarm só vem quando piora.</summary>
public sealed record Heat(int? C, int Max, int Limit, HeatLevel Level, bool Alarm, int[] Points);

/// <summary>Resumo da temperatura num trabalho longo, guardado junto com a análise.</summary>
public sealed class ThermalResult
{
    public int Min { get; set; }
    public int Max { get; set; }
    public double Average { get; set; }
    public int Limit { get; set; }
    /// <summary>Tempo com a temperatura no limite ou acima.</summary>
    public double SecondsOver { get; set; }
    public int[] Points { get; set; } = [];
    /// <summary>Quantas vezes o app pausou pra esfriar, e por quanto tempo no total.</summary>
    public int Pauses { get; set; }
    public double PausedSeconds { get; set; }
}

/// <summary>Acompanha a temperatura enquanto o disco trabalha. Só consulta o SMART, de tempos em tempos.</summary>
public sealed class ThermalWatch(int limit, Action<Heat> report)
{
    /// <summary>Quantos graus acima do limite já é crítico.</summary>
    public const int CriticalMargin = 5;
    private const int MaxPoints = 120, CoolDown = 2;

    private readonly CancellationTokenSource _stop = new();
    private readonly List<int> _points = [];
    private Task? _loop;
    private int _min, _max, _last, _count, _perPoint = 1;
    private long _sum;
    private double _lastTime, _over;
    private HeatLevel _level;

    public ThermalResult? Result => _count == 0 ? null
        : new() { Min = _min, Max = _max, Average = (double)_sum / _count, Limit = limit, SecondsOver = _over, Points = [.. _points] };

    /// <summary>Pode chamar várias vezes: só a primeira vale.</summary>
    public void Start(Func<CancellationToken, Task<int?>> read, TimeSpan every) => _loop ??= Task.Run(() => LoopAsync(read, every));

    public async Task<ThermalResult?> StopAsync()
    {
        _stop.Cancel();
        if (_loop is not null) await _loop;
        return Result;
    }

    private async Task LoopAsync(Func<CancellationToken, Task<int?>> read, TimeSpan every)
    {
        var clock = Stopwatch.StartNew();
        var misses = 0;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                int? c = null;
                try { c = await read(_stop.Token); }
                catch (Exception e) when (e is Win32Exception or AppException or IOException or InvalidOperationException) { }
                if (_stop.IsCancellationRequested) return;
                if (c is > 0 and < 120) { misses = 0; Add(c.Value, clock.Elapsed.TotalSeconds); }
                else if (++misses == 3) // alguns adaptadores travam nisso: melhor parar de perguntar
                {
                    report(new(null, _max, limit, HeatLevel.Normal, false, [.. _points]));
                    return;
                }
                await Task.Delay(every, _stop.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Add(int c, double now)
    {
        if (_count > 0 && _last >= limit && c >= limit) _over += now - _lastTime;
        (_min, _max) = _count == 0 ? (c, c) : (Math.Min(_min, c), Math.Max(_max, c));
        (_last, _lastTime) = (c, now);
        _sum += c;
        // Cada ponto do gráfico guarda a maior leitura do trecho; quando enche, junta de dois em dois.
        if (_count++ % _perPoint == 0) _points.Add(c); else _points[^1] = Math.Max(_points[^1], c);
        if (_points.Count == MaxPoints && _count % _perPoint == 0)
        {
            for (var i = 0; i < MaxPoints / 2; i++) _points[i] = Math.Max(_points[2 * i], _points[2 * i + 1]);
            _points.RemoveRange(MaxPoints / 2, MaxPoints / 2);
            _perPoint *= 2;
        }

        // Só volta de nível quando esfria 2 graus, pra não ficar apitando em cima do limite.
        HeatLevel At(int t) => t >= limit + CriticalMargin ? HeatLevel.Critico : t >= limit ? HeatLevel.Quente : HeatLevel.Normal;
        var before = _level;
        _level = At(c) >= before ? At(c) : (HeatLevel)Math.Min((int)before, (int)At(c + CoolDown));
        report(new(c, _max, limit, _level, _level > before, [.. _points]));
    }
}
