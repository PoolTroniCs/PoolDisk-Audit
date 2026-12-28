using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PoolDiskAudit.Core;

/// <summary>Testes de leitura direto no disco e de gravação por arquivo temporário.</summary>
public static unsafe class DiskTester
{
    private const int Mb = 1 << 20, Block = 4 * Mb;
    private const int MaxErrors = 5;

    /// <summary>Lê pontos espalhados pelo disco inteiro. O callback recebe (posição, total, estado).</summary>
    public static SurfaceResult Surface(DiskInfo disk, DiskKind kind, Action<int, int, string> report, CancellationToken ct)
    {
        using var io = OpenDisk(disk, ct);
        var points = kind == DiskKind.Hdd ? 400 : 800;
        var slowMs = kind == DiskKind.Hdd ? 500 : 200;
        var result = new SurfaceResult { Planned = points };
        var clock = Stopwatch.StartNew();
        io.Transfer(0, Mb, out _); // acorda o disco; não conta no resultado

        for (var i = 0; i < points; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (result.Bad >= MaxErrors || clock.Elapsed.TotalSeconds > 90) { result.StoppedEarly = true; break; }

            // Um ponto sorteado dentro de cada fatia; o primeiro e o último ficam nas pontas do disco.
            var slice = (double)(disk.Size - Mb) / points;
            var where = i == 0 ? 0 : i == points - 1 ? disk.Size - Mb : (long)(slice * (i + Random.Shared.NextDouble()));
            var error = io.Transfer(where / Mb * Mb, Mb, out var ms);
            ct.ThrowIfCancellationRequested();
            if (Native.IsDisconnected(error)) throw new AppException("O disco desconectou no meio do teste. Confira o cabo ou o adaptador.");

            result.Tested++;
            var state = error != 0 ? "bad" : ms > slowMs ? "slow" : "ok";
            if (state == "bad") result.Bad++;
            if (state == "slow") result.Slow++;
            result.Map += state switch { "bad" => 'x', "slow" => 'l', _ => 'o' };
            report(i, points, state);
        }
        return result;
    }

    /// <summary>Velocidade de leitura sequencial em cinco regiões do disco.</summary>
    public static List<SpeedPoint> ReadSpeed(DiskInfo disk, Action<SpeedPoint> report, CancellationToken ct)
    {
        using var io = OpenDisk(disk, ct);
        var list = new List<SpeedPoint>();
        foreach (var position in new[] { 0, 25, 50, 75, 100 })
        {
            var start = (long)(Math.Max(0, disk.Size - 4096L * Mb) * (position / 100.0)) / Mb * Mb;
            if (Measure(io, start, Math.Min(start + 4096L * Mb, disk.Size), 1.2, ct) is not { } mbps) continue;
            var p = new SpeedPoint(position, mbps);
            list.Add(p);
            report(p);
        }
        return list;
    }

    /// <summary>Grava um arquivo temporário no espaço livre, que some sozinho ao fechar.</summary>
    public static double WriteSpeed(DiskInfo disk, Action<double> progress, CancellationToken ct)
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

        using var io = new RawIo(handle, ct);
        io.FillRandom();
        return Measure(io, 0, max, 8, ct, write: true, progress) ?? throw new AppException("O disco deu erro ao gravar.");
    }

    private static double? Measure(RawIo io, long start, long end, double seconds, CancellationToken ct, bool write = false, Action<double>? progress = null)
    {
        var clock = Stopwatch.StartNew();
        long done = 0;
        for (var at = start; at + Block <= end && clock.Elapsed.TotalSeconds < seconds; at += Block)
        {
            ct.ThrowIfCancellationRequested();
            var error = io.Transfer(at, Block, out _, write);
            ct.ThrowIfCancellationRequested();
            if (Native.IsDisconnected(error)) throw new AppException("O disco desconectou no meio do teste. Confira o cabo ou o adaptador.");
            if (error != 0) return null;
            done += Block;
            progress?.Invoke(Math.Max((double)done / (end - start), clock.Elapsed.TotalSeconds / seconds));
        }
        return done == 0 ? null : done / 1e6 / clock.Elapsed.TotalSeconds;
    }

    private static RawIo OpenDisk(DiskInfo disk, CancellationToken ct)
    {
        try
        {
            // Somente leitura: por aqui o app não consegue gravar no disco.
            return new RawIo(Native.Open($@"\\.\PhysicalDrive{disk.Number}", Native.GenericRead, flags: Native.NoBuffering), ct);
        }
        catch (Win32Exception e) when (e.NativeErrorCode == Native.ErrorAccessDenied)
        {
            throw new AppException("Abra o app como administrador pra testar a superfície e a velocidade.");
        }
        catch (Win32Exception e) { throw new AppException($"Não consegui abrir o disco ({e.Message})."); }
    }

    /// <summary>Leitura/gravação com vigia: um disco ruim pode travar, então cancela após 15 segundos.</summary>
    private sealed class RawIo : IDisposable
    {
        private readonly SafeFileHandle _handle;
        private readonly void* _buffer = NativeMemory.AlignedAlloc(Block, 4096);
        private readonly System.Threading.Timer _watchdog;
        private long _started;

        public RawIo(SafeFileHandle handle, CancellationToken ct)
        {
            _handle = handle;
            _watchdog = new(_ =>
            {
                var t = Interlocked.Read(ref _started);
                if (t != 0 && (ct.IsCancellationRequested || Stopwatch.GetElapsedTime(t).TotalSeconds > 15))
                    try { Native.CancelIoEx(_handle, 0); } catch (ObjectDisposedException) { }
            }, null, 250, 250);
        }

        public void FillRandom() => Random.Shared.NextBytes(new Span<byte>(_buffer, Block));

        public int Transfer(long offset, int count, out double ms, bool write = false)
        {
            var t = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref _started, t);
            var error = Native.Transfer(_handle, _buffer, count, offset, write);
            Interlocked.Exchange(ref _started, 0);
            ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            return error;
        }

        public void Dispose()
        {
            using (var stopped = new ManualResetEvent(false))
                if (_watchdog.Dispose(stopped)) stopped.WaitOne();
            _handle.Dispose();
            NativeMemory.AlignedFree(_buffer);
        }
    }
}
