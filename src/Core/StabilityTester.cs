using System.Diagnostics;

namespace PoolDiskAudit.Core;

/// <summary>
/// Lê pontos aleatórios sem parar por alguns minutos, pra pegar cabo, porta ou adaptador com mau contato. Nunca grava.
/// </summary>
public static class StabilityTester
{
    private const int Big = 1 << 20, Small = 64 << 10, MaxFailures = 20;

    /// <param name="read">Lê (posição, tamanho) e devolve o erro do Windows, ou 0, o tempo em ms e um resumo do conteúdo.</param>
    /// <param name="clock">Segundos desde o começo. Separado pra dar pra simular.</param>
    public static StabilityResult Run(long size, DiskKind kind, double seconds, Func<long, int, (int Error, double Ms, ulong Hash)> read, Action<Live> report,
        Action<int, string> cell, Func<double> clock, CancellationToken ct, HeatPause? rest = null)
    {
        var result = new StabilityResult { Seconds = seconds };
        var hangMs = kind == DiskKind.Hdd ? 3000 : 1000;
        var states = new Dictionary<int, string>();
        void Paint(long at, string state)
        {
            var index = (int)Math.Min(399, (double)at / size * 400);
            if (states.GetValueOrDefault(index) is { } old && (old == state || old != "ok")) return; // um problema não é coberto por um bom
            states[index] = state;
            cell(index, state);
        }

        read(0, Small); // acorda o disco; não conta
        double start = clock(), skipped = 0, lastTime = 0, ms0 = 0, ms1 = 0, low = double.MaxValue, high = 0; long bytes = 0, fresh = 0; // ms0 e bytes: tudo; ms1 e fresh: desde o último aviso
        for (var i = 0; ; i++)
        {
            if (rest is not null) skipped += rest.Wait(ct);
            var now = clock() - start - skipped;
            result.Ran = Math.Min(now, seconds);
            if (ct.IsCancellationRequested) { result.Stopped = true; break; }
            if (now >= seconds || result.Failed >= MaxFailures) break;

            var count = (int)Math.Min(size, i % 2 == 0 ? Big : Small);
            var at = Random.Shared.NextInt64((size - count) / 4096 + 1) * 4096;
            var (error, ms, hash) = read(at, count);
            if (ct.IsCancellationRequested) { result.Stopped = true; break; }
            result.Reads++;
            if (Native.IsDisconnected(error)) { result.Disconnected = true; Paint(at, "bad"); break; }
            if (error != 0) { result.Failed++; Paint(at, "bad"); }
            else
            {
                // Achar a trilha e ler leva vários ms: muito menos que isso, o HD respondeu sem ler o prato.
                if (kind == DiskKind.Hdd && ms < (count > Small ? 4 : 1)) result.Instant++; else { bytes += count; fresh += count; ms0 += ms; ms1 += ms; }
                if (ms > hangMs) { result.Hangs++; result.WorstMs = Math.Max(result.WorstMs, ms); Paint(at, "slow"); } else Paint(at, "ok");
                // De vez em quando lê de novo o mesmo lugar: tem que vir igual.
                if (i % 8 == 0 && read(at, count) is { Error: 0 } second && second.Hash != hash && !ct.IsCancellationRequested)
                    // Se a terceira confirma a segunda, algum programa gravou ali. Se volta à primeira, a segunda veio trocada no caminho.
                    if (read(at, count) is { Error: 0 } third && third.Hash == hash) { result.Mismatches++; Paint(at, "bad"); }
            }
            if (now - lastTime < .5) continue;
            var speed = ms1 > 0 ? fresh / 1e3 / ms1 : 0; if (ms1 > 0) { low = Math.Min(low, speed); high = Math.Max(high, speed); }
            report(new("Testando a conexão", 100 * now / seconds, speed, ms0 > 0 ? bytes / 1e3 / ms0 : 0, (long)(now * 1000), (long)(seconds * 1000), seconds - now)
                { Reads = result.Reads, Solid = result.Instant > 0 ? result.Reads - result.Failed - result.Instant : null, Hollow = ms1 == 0 && result.Instant > 0, Low = high > 0 ? low : null, High = high > 0 ? high : null });
            (lastTime, fresh, ms1) = (now, 0, 0);
        }
        return result;
    }

    public static StabilityResult RunOnDisk(DiskInfo disk, double seconds, Action<Live> report, Action<int, string> cell, CancellationToken ct, HeatPause? rest = null)
    {
        using var handle = DiskTester.OpenDisk(disk);
        using var io = new RawIo(ct);
        var clock = Stopwatch.StartNew();
        return Run(disk.Size, disk.Kind, seconds, (at, count) =>
        {
            var error = io.Transfer(handle, at, count, out var ms);
            return (error, ms, error == 0 ? Hash(io.Data[..count]) : 0);
        }, report, cell, () => clock.Elapsed.TotalSeconds, ct, rest);
    }

    internal static ulong Hash(ReadOnlySpan<byte> data)
    {
        var h = 14695981039346656037ul;
        foreach (var x in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(data)) h = (h ^ x) * 1099511628211ul;
        return h;
    }
}
