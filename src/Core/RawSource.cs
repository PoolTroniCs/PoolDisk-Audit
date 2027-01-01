using System.Buffers.Binary;

namespace PoolDiskAudit.Core;

/// <summary>Leitura de um disco inteiro em qualquer posição. Não existe caminho de gravação aqui.</summary>
public abstract class RawSource
{
    public const int MaxRead = 4 << 20, Align = 4096;
    private const int WindowSize = 256 << 10;
    private readonly byte[] _window = new byte[WindowSize];
    private readonly HashSet<long> _dead = [];
    private long _windowAt = -1, _hurtAt = -1; private int _windowLength; private bool _windowBad;

    public abstract long Size { get; }
    /// <summary>É um HD, que responde área vazia sem ler o prato.</summary>
    public virtual bool Platter => false;
    /// <summary>Tenta cada pedacinho de um trecho ruim. Na busca fica desligado, senão um disco ruim levaria dias.</summary>
    public bool Patient { get; set; }
    /// <summary>Disco nas últimas ou cópia incompleta: não sai lendo pontos sorteados só pra dar diagnóstico.</summary>
    public bool Careful { get; protected init; }
    /// <summary>Posição e tamanho sempre alinhados. Devolve 0 ou o erro do Windows.</summary>
    protected abstract int ReadAligned(long at, Span<byte> data);

    /// <summary>Lê e devolve quantos bytes não deu pra ler. O que falta fica em zeros.</summary>
    public int Read(long at, Span<byte> data)
    {
        if (at < 0) { data.Clear(); return data.Length; }
        var bad = 0;
        while (data.Length > 0)
        {
            if (at >= Size) { data.Clear(); return bad + data.Length; }
            if (at % Align == 0 && data.Length >= 1 << 20)
            {
                var direct = (int)Math.Min(Math.Min(data.Length / Align * Align, MaxRead), Size - at);
                bad += Piece(at, data[..direct]);
                at += direct; data = data[direct..];
                continue;
            }
            if (_windowAt < 0 || at < _windowAt || at >= _windowAt + _windowLength)
            {
                // Perto de um trecho ruim, lê só o pedacinho pedido: o vizinho estragado não pode levar junto o que está bom.
                var hurt = _hurtAt >= 0 && at >= _hurtAt && at < _hurtAt + WindowSize;
                if (!hurt) _hurtAt = -1;
                _windowAt = at / Align * Align;
                _windowLength = (int)Math.Min(hurt ? Align : WindowSize, Size - _windowAt);
                _windowBad = Block(_windowAt, _window.AsSpan(0, _windowLength));
                if (_windowBad && _windowLength > Align)
                {
                    _hurtAt = _windowAt; _windowLength = (int)Math.Min(Align, Size - _windowAt);
                    _windowBad = Block(_windowAt, _window.AsSpan(0, _windowLength));
                }
            }
            var skip = (int)(at - _windowAt);
            var n = Math.Min(data.Length, _windowLength - skip);
            _window.AsSpan(skip, n).CopyTo(data);
            if (_windowBad) bad += n;
            at += n; data = data[n..];
        }
        return bad;
    }

    /// <summary>Esquece o que falhou, pra tentar de novo.</summary>
    protected void Forget() { _dead.Clear(); _windowAt = _hurtAt = -1; }

    /// <summary>Leitura pequena que só serve se vier inteira.</summary>
    public bool Get(long at, Span<byte> data) => at >= 0 && at + data.Length <= Size && Read(at, data) == 0;

    /// <summary>Lê de uma vez só. Devolve verdadeiro se não leu, e aí fica tudo em zeros.</summary>
    private bool Block(long at, Span<byte> data)
    {
        // Pedacinho que já falhou não é tentado de novo: cada tentativa trava o disco e pode piorar ele.
        for (var i = 0; i < data.Length && _dead.Count > 0; i += Align) if (_dead.Contains(at + i)) { data.Clear(); return true; }
        var error = ReadAligned(at, data);
        if (error == 0) return false;
        if (data.Length <= Align && _dead.Count < 1_000_000) _dead.Add(at);
        if (Native.IsDisconnected(error)) throw new AppException("O disco desconectou. Confira o cabo ou o adaptador e tente de novo. Nada foi gravado nele.");
        data.Clear(); return true;
    }

    private int Piece(long at, Span<byte> data)
    {
        if (!Block(at, data)) return 0;
        if (data.Length <= Align) return data.Length;
        var step = data.Length > 64 << 10 ? 64 << 10 : Align;
        int bad = 0, row = 0;
        for (var i = 0; i < data.Length; i += step)
        {
            if (row >= 3 && !Patient) { data[i..].Clear(); return bad + data.Length - i; }
            var part = data.Slice(i, Math.Min(step, data.Length - i)); var lost = Piece(at + i, part);
            bad += lost; row = lost == part.Length ? row + 1 : 0;
        }
        return bad;
    }

    internal static ushort U16(ReadOnlySpan<byte> d, int i) => BinaryPrimitives.ReadUInt16LittleEndian(d[i..]);
    internal static uint U32(ReadOnlySpan<byte> d, int i) => BinaryPrimitives.ReadUInt32LittleEndian(d[i..]);
    internal static long I64(ReadOnlySpan<byte> d, int i) => BinaryPrimitives.ReadInt64LittleEndian(d[i..]);
}

#if DEBUG
/// <summary>Só pra teste: um arquivo no lugar do disco.</summary>
internal sealed class ImageSource(string path, CancellationToken ct) : RawSource, IDisposable
{
    private readonly FileStream _file = File.OpenRead(path);
    public override long Size => _file.Length;
    protected override int ReadAligned(long at, Span<byte> data) { ct.ThrowIfCancellationRequested(); _file.Position = at; _file.ReadExactly(data); return 0; }
    public void Dispose() => _file.Dispose();
}

/// <summary>Só pra teste: um arquivo que falha, trava e cai em pontos marcados, na linha "erro posição" de um .txt ao lado.</summary>
internal sealed class FakeFragile(string path) : IFragile
{
    private readonly FileStream _file = File.OpenRead(path);
    private readonly (int Error, long At)[] _bad = [.. File.ReadAllLines(path + ".txt").Select(l => l.Split(' ')).Select(p => (int.Parse(p[0]), long.Parse(p[1])))];
    public int Read(long at, Span<byte> data)
    {
        foreach (var (error, spot) in _bad) if (spot >= at && spot < at + data.Length) { File.AppendAllText(path + ".log", $"{error} {at} {data.Length}\n"); return error; }
        _file.Position = at; _file.ReadExactly(data); return 0;
    }
    public bool Return() => !File.Exists(path + ".morto");
    public void Dispose() => _file.Dispose();
}
#endif

/// <summary>Um disco de verdade, aberto só pra leitura. Se cair, espera o mesmo disco voltar.</summary>
internal sealed class SturdyDisk(DiskInfo disk, CancellationToken ct, int timeout = 15) : IFragile
{
    private Microsoft.Win32.SafeHandles.SafeFileHandle _disk = DiskTester.OpenDisk(disk);
    private readonly RawIo _io = new(ct, timeout);

    public int Read(long at, Span<byte> data)
    {
        ct.ThrowIfCancellationRequested();
        var error = _io.Transfer(_disk, at, data.Length, out _);
        ct.ThrowIfCancellationRequested();
        if (error == 0) _io.Data[..data.Length].CopyTo(data);
        return error;
    }

    /// <summary>Confere modelo e serial. Sem serial não dá pra ter certeza de que é o mesmo, então desiste.</summary>
    public bool Return()
    {
        if (disk.Serial.Length == 0) return false;
        _disk.Dispose();
        for (var clock = System.Diagnostics.Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < 60;)
        {
            if (ct.WaitHandle.WaitOne(1500)) ct.ThrowIfCancellationRequested();
            try
            {
                if (DiskDetector.List().FirstOrDefault(d => RescueState.TargetOf(d) == RescueState.TargetOf(disk) && d.Size == disk.Size) is not { } back) continue;
                _disk = DiskTester.OpenDisk(back); return true;
            }
            catch (System.ComponentModel.Win32Exception) { } // ainda está voltando
        }
        return false;
    }
    public void Dispose() { _io.Dispose(); _disk.Dispose(); }
}

internal sealed class DiskSource(DiskInfo disk, CancellationToken ct) : RawSource, IDisposable
{
    private readonly SturdyDisk _disk = new(disk, ct); private int _falls;
    public override long Size => disk.Size;
    public override bool Platter => disk.Kind == DiskKind.Hdd;
    protected override int ReadAligned(long at, Span<byte> data)
    {
        var error = _disk.Read(at, data);
        // Disco morrendo cai num trecho ruim e volta sozinho: trata o trecho como perdido e segue.
        return Native.IsDisconnected(error) && ++_falls <= 40 && _disk.Return() ? 23 : error; // 23: não deu pra ler
    }
    public void Dispose() => _disk.Dispose();
}
