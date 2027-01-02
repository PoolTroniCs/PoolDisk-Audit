using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace PoolDiskAudit.Core;

/// <summary>Testes de leitura direto no disco e de gravação por arquivo temporário.</summary>
public static class DiskTester
{
    private const int Mb = 1 << 20, Block = RawIo.Size;
    private const int MaxErrors = 5;
    /// <summary>O disco sumiu do Windows no meio. Quem chama compara com esse texto pra pôr a queda no veredito.</summary>
    public const string Dropped = "O disco desconectou no meio do teste. Confira o cabo ou o adaptador.";

    /// <summary>Lê pontos espalhados pelo disco inteiro. O callback recebe (posição, total, estado).</summary>
    public static SurfaceResult Surface(DiskInfo disk, DiskKind kind, Action<int, int, string> report, CancellationToken ct)
    {
        using var handle = OpenDisk(disk);
        using var io = new RawIo(ct);
        var points = kind == DiskKind.Hdd ? 400 : 800;
        var slowMs = kind == DiskKind.Hdd ? 500 : 200;
        var result = new SurfaceResult { Planned = points };
        var clock = Stopwatch.StartNew();
        io.Transfer(handle, 0, Mb, out _); // acorda o disco; não conta no resultado

        for (var i = 0; i < points; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (result.Bad >= MaxErrors || clock.Elapsed.TotalSeconds > 90) { result.StoppedEarly = true; break; }

            // Um ponto sorteado dentro de cada fatia; o primeiro e o último ficam nas pontas do disco.
            var slice = (double)(disk.Size - Mb) / points;
            var where = i == 0 ? 0 : i == points - 1 ? disk.Size - Mb : (long)(slice * (i + Random.Shared.NextDouble()));
            var error = io.Transfer(handle, where / Mb * Mb, Mb, out var ms);
            ct.ThrowIfCancellationRequested();
            if (Native.IsDisconnected(error)) throw new AppException(Dropped);

            result.Tested++;
            var state = error != 0 ? "bad" : ms > slowMs ? "slow" : "ok";
            if (state == "bad") result.Bad++;
            if (state == "slow") result.Slow++;
            // Buscar a trilha e ler 1 MB leva uns 10 ms; bem menos que isso, o HD respondeu sem ler.
            if (kind == DiskKind.Hdd && error == 0 && ms < 4) result.Instant++;
            result.Map += state switch { "bad" => 'x', "slow" => 'l', _ => 'o' };
            report(i, points, state);
        }
        return result;
    }

    /// <summary>Velocidade de leitura sequencial em cinco regiões do disco.</summary>
    /// <param name="failed">Recebe a região (0 a 100) que deu erro ou não respondeu: isso é defeito, e não pode sumir calado.</param>
    public static List<SpeedPoint> ReadSpeed(DiskInfo disk, Action<SpeedPoint> report, CancellationToken ct, ILoad? load = null, Action<int>? failed = null)
    {
        using var handle = OpenDisk(disk);
        using var io = new RawIo(ct);
        var list = new List<SpeedPoint>();
        foreach (var position in new[] { 0, 25, 50, 75, 100 })
        {
            var zeros = true;
            var start = (long)(Math.Max(0, disk.Size - 4096L * Mb) * (position / 100.0)) / Mb * Mb;
            if (Measure(io, handle, start, Math.Min(start + 4096L * Mb, disk.Size), 1.2, ct, load: load, blank: () => zeros = false, broke: () => failed?.Invoke(position)) is not { } mbps) continue;
            var p = new SpeedPoint(position, mbps, FullAudit.IsHollow(disk.Kind, mbps, zeros));
            list.Add(p);
            report(p);
        }
        return list;
    }

    /// <summary>Grava um arquivo temporário no espaço livre, que some sozinho ao fechar.</summary>
    public static double WriteSpeed(DiskInfo disk, Action<Live> report, CancellationToken ct)
    {
        const long max = 2048L * Mb;
        var drive = disk.Letters.Select(l => new DriveInfo(l)).Where(d => d.IsReady)
            .OrderByDescending(d => d.AvailableFreeSpace).FirstOrDefault()
            ?? throw new AppException("Esse disco não tem partição com letra no Windows, então não dá pra testar gravação sem risco pros dados.");
        if (drive.AvailableFreeSpace < max * 2) throw new AppException("Preciso de pelo menos 4 GB livres no disco pra testar a gravação.");

        SafeFileHandle handle;
        try
        {
            handle = Native.Open($"{drive.Name}~PoolDiskAudit-{Guid.NewGuid():N}.tmp", Native.GenericRead | Native.GenericWrite,
                Native.CreateNew, Native.NoBuffering | Native.WriteThrough | Native.DeleteOnClose);
        }
        catch (Win32Exception e) { throw new AppException($"Não consegui criar o arquivo de teste em {drive.Name} ({e.Message})."); }

        using var file = handle;
        using var io = new RawIo(ct);
        Random.Shared.NextBytes(io.Data);
        return Measure(io, handle, 0, max, 8, ct, write: true, report) ?? throw new AppException("O disco deu erro ao gravar.");
    }

    private static double? Measure(RawIo io, SafeFileHandle handle, long start, long end, double seconds, CancellationToken ct, bool write = false, Action<Live>? report = null, ILoad? load = null, Action? blank = null, Action? broke = null)
    {
        var clock = Stopwatch.StartNew();
        long done = 0;
        var meter = report is null ? null : new Meter(report, "Testando a gravação", end - start, 0, 100);
        for (var at = start; at + Block <= end && clock.Elapsed.TotalSeconds < seconds; at += Block)
        {
            ct.ThrowIfCancellationRequested();
            var error = io.Transfer(handle, at, Block, out _, write);
            ct.ThrowIfCancellationRequested();
            if (Native.IsDisconnected(error)) throw new AppException(Dropped);
            if (error != 0) { broke?.Invoke(); return null; }
            if (blank is not null && io.Data[..Block].ContainsAnyExcept((byte)0)) { blank(); blank = null; } // achou dado: não é área vazia
            done += Block; load?.Ours(Block);
            meter?.Tick(done);
        }
        return done == 0 ? null : done / 1e6 / clock.Elapsed.TotalSeconds;
    }

    internal static SafeFileHandle OpenDisk(DiskInfo disk)
    {
        try
        {
            // Somente leitura: por aqui o app não consegue gravar no disco.
            return Native.Open($@"\\.\PhysicalDrive{disk.Number}", Native.GenericRead, flags: Native.NoBuffering);
        }
        catch (Win32Exception e) when (e.NativeErrorCode == Native.ErrorAccessDenied)
        {
            throw new AppException("Abra o app como administrador pra testar a superfície e a velocidade.");
        }
        catch (Win32Exception e) { throw new AppException($"Não consegui abrir o disco ({e.Message})."); }
    }
}
