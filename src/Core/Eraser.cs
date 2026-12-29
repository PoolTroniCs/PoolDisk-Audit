using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace PoolDiskAudit.Core;

/// <summary>Acesso ao disco inteiro. Separado pra dar pra simular nos testes automáticos.</summary>
public interface IRawDisk
{
    long Size { get; }
    /// <summary>Devolvem 0 ou o código de erro do Windows.</summary>
    int WriteZeros(long offset, int count);
    int Read(long offset, int count, out bool allZero);
}

/// <summary>
/// Grava zeros no disco inteiro, do primeiro ao último setor. Isso some com dados, partições e com a
/// cópia da tabela de partições que fica no final. O SMART não muda.
/// </summary>
public static class Eraser
{
    public const string Word = "APAGAR";
    private const int Block = RawIo.Size, Piece = Block / 16, MaxErrors = 64;
    private const long Edge = 16L << 20;
    private static int _running;

    /// <summary>Tudo que precisa ser verdade antes de apagar.</summary>
    public static void Check(DiskInfo disk, string? word)
    {
        if (word != Word) throw new AppException($"Pra apagar, digite {Word}.");
        if (disk.IsSystem) throw new AppException("Esse é o disco do Windows. Ele nunca pode ser apagado por aqui.");
        foreach (var folder in new[] { AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) })
            if (folder.Length > 1 && folder[1] == ':' && disk.Letters.Contains(folder[..1].ToUpperInvariant()))
                throw new AppException("O app ou os seus Documentos estão nesse disco. Não vou apagar.");
    }

    public static EraseResult RunOnDisk(DiskInfo disk, string? word, bool fullCheck, Action<string, double> report, CancellationToken ct)
    {
        Check(disk, word);
        if (Interlocked.Exchange(ref _running, 1) == 1) throw new AppException("Já tem um disco sendo apagado. É um por vez.");
        try
        {
            using var raw = new PhysicalDisk(disk);
            return Run(raw, fullCheck, report, ct);
        }
        catch (Win32Exception e) when (e.NativeErrorCode == Native.ErrorAccessDenied)
        {
            throw new AppException("O Windows não deixou gravar no disco. Abra o app como administrador e feche programas que usam esse disco.");
        }
        catch (Win32Exception e) { throw new AppException($"Não consegui preparar o disco ({e.Message})."); }
        finally { Interlocked.Exchange(ref _running, 0); }
    }

    public static EraseResult Run(IRawDisk disk, bool fullCheck, Action<string, double> report, CancellationToken ct)
    {
        var result = new EraseResult { Size = disk.Size, FullCheck = fullCheck };
        var clock = Stopwatch.StartNew();
        var said = -1.0;
        void Tell(string what, long done, long all, double from, double span)
        {
            if (clock.Elapsed.TotalSeconds - said < .3) return;
            said = clock.Elapsed.TotalSeconds;
            var speed = done / Math.Max(.001, said);
            var left = TimeSpan.FromSeconds((all - done) / Math.Max(1, speed));
            var time = left.TotalHours >= 1 ? $"{(int)left.TotalHours} h {left.Minutes} min" : left.TotalMinutes >= 1 ? $"{(int)left.TotalMinutes} min" : "menos de 1 min";
            report($"{what} a {speed / 1e6:0} MB/s, falta {time} nesta parte", from + span * done / all);
        }
        void Alive(int error)
        {
            if (Native.IsDisconnected(error)) throw new AppException("O disco desconectou no meio do apagamento. Ele ficou apagado só em parte.");
        }
        // Se um bloco falhar, tenta em pedaços menores pra apagar tudo que der.
        void Wipe(long offset, int count)
        {
            var error = disk.WriteZeros(offset, count);
            if (error == 0 || ct.IsCancellationRequested) return;
            Alive(error);
            for (var at = 0; at < count && result.WriteErrors < MaxErrors && !ct.IsCancellationRequested; at += Piece)
            {
                error = disk.WriteZeros(offset + at, Math.Min(Piece, count - at));
                Alive(error);
                if (error != 0 && !ct.IsCancellationRequested) result.WriteErrors++;
            }
        }

        // As pontas primeiro: é onde ficam a tabela de partições e a cópia dela. Se parar no meio, elas já foram.
        var edge = Math.Min(Edge, disk.Size);
        for (long at = 0; at < edge && !ct.IsCancellationRequested; at += Block) Wipe(at, (int)Math.Min(Block, edge - at));
        for (var at = disk.Size - edge; at < disk.Size && !ct.IsCancellationRequested; at += Block) Wipe(at, (int)Math.Min(Block, disk.Size - at));

        var share = fullCheck ? 50 : 95;
        for (long at = 0; at < disk.Size && !ct.IsCancellationRequested && result.WriteErrors < MaxErrors; at += Block)
        {
            var count = (int)Math.Min(Block, disk.Size - at);
            Wipe(at, count);
            if (ct.IsCancellationRequested) break;
            result.Erased = at + count;
            Tell("Zerando", result.Erased, disk.Size, 0, share);
        }
        result.WriteMbps = result.Erased / 1e6 / Math.Max(.001, clock.Elapsed.TotalSeconds);
        if (ct.IsCancellationRequested) { result.Stopped = true; return result; }

        clock.Restart();
        said = -1;
        var blocks = (disk.Size + Block - 1) / Block;
        var samples = fullCheck ? blocks : Math.Min(blocks, 1000);
        for (long i = 0; i < samples && result.ReadErrors < MaxErrors; i++)
        {
            // Na conferência rápida, um ponto sorteado por fatia, sempre incluindo as duas pontas.
            var block = fullCheck || i == 0 ? i : i == samples - 1 ? blocks - 1 : (long)((i + Random.Shared.NextDouble()) * blocks / samples);
            var offset = block * Block;
            var error = disk.Read(offset, (int)Math.Min(Block, disk.Size - offset), out var zero);
            if (ct.IsCancellationRequested) { result.Stopped = true; return result; }
            Alive(error);
            if (error != 0) result.ReadErrors++; else if (!zero) result.NotZero++;
            result.Checked++;
            Tell("Conferindo", i + 1, samples, share, 100 - share);
        }
        result.Passed = result is { WriteErrors: 0, ReadErrors: 0, NotZero: 0 } && result.Erased == disk.Size;
        return result;
    }

    private sealed class PhysicalDisk : IRawDisk, IDisposable
    {
        private const uint Lock = 0x90018, Dismount = 0x90020, DeleteLayout = 0x7C100, UpdateProperties = 0x70140;
        private readonly List<SafeFileHandle> _volumes = [];
        private readonly SafeFileHandle _disk;
        private readonly RawIo _io;

        public long Size { get; }

        public PhysicalDisk(DiskInfo disk)
        {
            Size = disk.Size;
            _disk = Native.Open($@"\\.\PhysicalDrive{disk.Number}", Native.GenericRead | Native.GenericWrite, flags: Native.NoBuffering);
            _io = new RawIo(CancellationToken.None, 60); // HD SMR pode pausar bastante enquanto se organiza
            try
            {
                foreach (var (path, disks) in DiskDetector.Volumes().Where(v => v.Disks.Contains(disk.Number)))
                {
                    if (disks.Length > 1) throw new AppException("Uma partição desse disco também usa outro disco. Não vou apagar.");
                    var volume = Native.Open(path, Native.GenericRead | Native.GenericWrite);
                    _volumes.Add(volume);
                    var tries = 0;
                    while (Native.Ioctl(volume, Lock, [], 0) is null)
                    {
                        if (++tries == 15) throw new AppException("Tem algum programa usando esse disco. Feche as janelas e arquivos dele e tente de novo.");
                        Thread.Sleep(200);
                    }
                }
                // Só desmonta depois de conseguir travar todas; até aqui nada mudou no disco.
                foreach (var v in _volumes) Native.Ioctl(v, Dismount, [], 0);
                Native.Ioctl(_disk, DeleteLayout, [], 0);
                Native.Ioctl(_disk, UpdateProperties, [], 0);
            }
            catch { Dispose(); throw; }
        }

        public int WriteZeros(long offset, int count)
        {
            _io.Data[..count].Clear();
            return _io.Transfer(_disk, offset, count, out _, true);
        }

        public int Read(long offset, int count, out bool allZero)
        {
            _io.Data[..count].Fill(0xFF); // pra um retorno vazio não passar por zero
            var error = _io.Transfer(_disk, offset, count, out _);
            allZero = error == 0 && !_io.Data[..count].ContainsAnyExcept((byte)0);
            return error;
        }

        public void Dispose()
        {
            Native.FlushFileBuffers(_disk);
            Native.Ioctl(_disk, UpdateProperties, [], 0);
            _io.Dispose();
            foreach (var v in _volumes) v.Dispose();
            _disk.Dispose();
        }
    }
}
