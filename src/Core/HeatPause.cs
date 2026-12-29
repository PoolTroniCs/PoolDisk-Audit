using System.Diagnostics;

namespace PoolDiskAudit.Core;

/// <summary>
/// Segura um trabalho longo quando o disco chega na temperatura crítica e solta quando esfria.
/// Se a leitura sumir durante a pausa, continua parado: sem saber a temperatura, quem decide é o usuário.
/// </summary>
public sealed class HeatPause(int limit, Action<bool> changed)
{
    private const int Relief = 5;
    private readonly ManualResetEventSlim _go = new(true);
    private readonly Lock _lock = new();
    private bool _ignored;

    public int PauseAt => limit + ThermalWatch.CriticalMargin;
    public int ResumeAt => limit - Relief;
    public int Pauses { get; private set; }
    public double Seconds { get; private set; }

    public void See(int? c)
    {
        lock (_lock)
        {
            if (c is not { } now) return;
            if (now <= ResumeAt) { _ignored = false; Release(); }
            else if (now >= PauseAt && !_ignored && _go.IsSet) { _go.Reset(); Pauses++; changed(true); }
        }
    }

    /// <summary>O usuário mandou seguir quente mesmo. Só volta a pausar depois que esfriar e esquentar de novo.</summary>
    public void Force() { lock (_lock) { if (_go.IsSet) return; _ignored = true; Release(); } }

    private void Release() { if (_go.IsSet) return; _go.Set(); changed(false); }

    /// <summary>Chamado entre um bloco e outro. Devolve quantos segundos ficou parado.</summary>
    public double Wait(CancellationToken ct, Action? pausing = null)
    {
        if (_go.IsSet) return 0;
        var start = Stopwatch.GetTimestamp();
        pausing?.Invoke();
        try { _go.Wait(ct); } catch (OperationCanceledException) { } // quem chamou já confere a parada
        var time = Stopwatch.GetElapsedTime(start).TotalSeconds;
        Seconds += time;
        return time;
    }
}
