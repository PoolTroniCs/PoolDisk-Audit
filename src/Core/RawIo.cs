using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PoolDiskAudit.Core;

/// <summary>Leitura/gravação com vigia: um disco ruim pode travar, então cancela depois de um tempo.</summary>
internal sealed unsafe class RawIo : IDisposable
{
    public const int Size = 4 << 20;
    private readonly void* _buffer = NativeMemory.AlignedAlloc(Size, 4096);
    private readonly System.Threading.Timer _watchdog;
    private SafeFileHandle? _handle;
    private long _started;
    /// <summary>Avisa a tela quando o disco demora pra responder: segundos de espera, ou negativo quando finalmente respondeu. Vale pra quem abrir o disco nesta thread.</summary>
    [ThreadStatic] internal static Action<double>? OnWait;
    private const double Patience = 5;
    private readonly Action<double>? _wait = OnWait; private double _told;

    public RawIo(CancellationToken ct, int timeout = 15) => _watchdog = new(_ =>
    {
        var t = Interlocked.Read(ref _started);
        if (t != 0 && _wait is not null && Stopwatch.GetElapsedTime(t).TotalSeconds is >= Patience and var waited && waited - _told >= 1) { _told = waited; _wait(waited); }
        if (t != 0 && _handle is { } h && (ct.IsCancellationRequested || Stopwatch.GetElapsedTime(t).TotalSeconds > timeout))
            try { Native.CancelIoEx(h, 0); } catch (ObjectDisposedException) { }
    }, null, 250, 250);

    public Span<byte> Data => new(_buffer, Size);

    public int Transfer(SafeFileHandle handle, long offset, int count, out double ms, bool write = false)
    {
        _handle = handle;
        var t = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref _started, t);
        var error = Native.Transfer(handle, _buffer, count, offset, write);
        Interlocked.Exchange(ref _started, 0);
        ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
        if (_wait is not null && ms >= Patience * 1000) _wait(-ms / 1000);
        _told = 0;
        return error;
    }

    /// <summary>Esvazia a memória do disco. Conta como espera, igual a uma leitura.</summary>
    public int Flush(SafeFileHandle handle, out double ms)
    {
        _handle = handle; var t = Stopwatch.GetTimestamp(); Interlocked.Exchange(ref _started, t);
        var error = Native.FlushFileBuffers(handle) ? 0 : System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
        Interlocked.Exchange(ref _started, 0); ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
        if (_wait is not null && ms >= Patience * 1000) _wait(-ms / 1000);
        _told = 0; return error;
    }

    public void Dispose()
    {
        using (var stopped = new ManualResetEvent(false))
            if (_watchdog.Dispose(stopped)) stopped.WaitOne();
        NativeMemory.AlignedFree(_buffer);
    }
}
