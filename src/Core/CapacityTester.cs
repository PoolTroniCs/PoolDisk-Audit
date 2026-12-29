using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PoolDiskAudit.Core;

/// <summary>Onde o teste grava. Separado pra dar pra simular discos falsos nos testes automáticos.</summary>
public interface IBlockStore
{
    int BlockSize { get; }
    long Blocks { get; }
    /// <summary>Devolvem 0 ou o código de erro do Windows.</summary>
    int Write(long index, ReadOnlySpan<byte> data);
    int Read(long index, Span<byte> data);
}

/// <summary>
/// Descobre se o disco guarda mesmo o que promete: enche o espaço livre com dados únicos e lê tudo de volta.
/// Um disco falso devolve dados errados quando passa do tamanho real.
/// </summary>
public static class CapacityTester
{
    private const int DiskFull = 112, MaxErrors = 5;

    public static CapacityResult Run(IBlockStore store, Action<string, double> report, CancellationToken ct, int checkEvery = 256)
    {
        var pattern = new byte[store.BlockSize];
        var read = new byte[store.BlockSize];
        Random.Shared.NextBytes(pattern);
        var seed = Random.Shared.NextInt64();
        var result = new CapacityResult();
        long written = 0, total = store.Blocks;

        // Cada pedaço de 512 bytes leva uma marca que só existe naquela posição.
        void Stamp(long index)
        {
            for (var at = 0; at < pattern.Length; at += 512)
                MemoryMarshal.Write(pattern.AsSpan(at), seed ^ (index * pattern.Length + at));
        }
        bool? Matches(long index) // null = erro de leitura
        {
            var error = store.Read(index, read);
            ct.ThrowIfCancellationRequested();
            if (Native.IsDisconnected(error)) throw new AppException("O disco desconectou no meio do teste. Confira o cabo ou o adaptador.");
            if (error != 0) return null;
            Stamp(index);
            return read.AsSpan().SequenceEqual(pattern);
        }

        var clock = Stopwatch.StartNew();
        var said = -1.0;
        void Tell(string what, long done, long all, double from)
        {
            if (clock.Elapsed.TotalSeconds - said < .4) return;
            said = clock.Elapsed.TotalSeconds;
            var speed = done / Math.Max(.001, said);
            var left = TimeSpan.FromSeconds((all - done) / speed);
            var time = left.TotalHours >= 1 ? $"{(int)left.TotalHours} h {left.Minutes} min" : left.TotalMinutes >= 1 ? $"{(int)left.TotalMinutes} min" : "menos de 1 min";
            report($"{what} a {speed * store.BlockSize / 1e6:0} MB/s, falta {time} nesta parte", from + 50.0 * done / all);
        }

        while (written < total && result.Errors < MaxErrors)
        {
            ct.ThrowIfCancellationRequested();
            Stamp(written);
            var error = store.Write(written, pattern);
            ct.ThrowIfCancellationRequested();
            if (error == DiskFull) break;
            if (Native.IsDisconnected(error)) throw new AppException("O disco desconectou no meio do teste. Confira o cabo ou o adaptador.");
            if (error != 0) result.Errors++;
            written++;
            Tell("Gravando", written, total, 0);

            // Confere uma amostra no caminho: num disco falso, não precisa esperar encher tudo.
            if (written % checkEvery == 0)
            {
                long[] sample = [0, written - 1, .. Enumerable.Range(0, 6).Select(_ => Random.Shared.NextInt64(written))];
                if (sample.Any(i => Matches(i) == false)) { result.StoppedEarly = true; break; }
            }
        }
        result.WriteMbps = written * (double)store.BlockSize / 1e6 / Math.Max(.001, clock.Elapsed.TotalSeconds);

        clock.Restart();
        said = -1;
        long good = 0, checkedBlocks = 0;
        for (long i = 0; i < written && result.Errors < MaxErrors; i++, checkedBlocks++)
        {
            ct.ThrowIfCancellationRequested();
            switch (Matches(i)) { case true: good++; break; case false: result.Wrong++; break; default: result.Errors++; break; }
            Tell("Conferindo", i + 1, written, 50);
        }
        result.TestedBytes = written * store.BlockSize;
        result.GoodBytes = good * store.BlockSize;
        result.Passed = written > 0 && good == written && result.Errors == 0;
        return result;
    }

    /// <summary>Só libera em disco praticamente vazio: num disco falso, gravar pode passar por cima do que já existe.</summary>
    public static DriveInfo Check(DiskInfo disk)
    {
        if (disk.IsSystem) throw new AppException("Esse é o disco do Windows. Não faço esse teste nele.");
        var drives = disk.Letters.Select(l => new DriveInfo(l)).Where(d => d.IsReady).ToList();
        if (drives.Count != 1) throw new AppException("Pra testar a capacidade, o disco precisa ter uma única partição, com letra no Windows.");
        var drive = drives[0];
        if (drive.TotalSize < disk.Size * 0.9) throw new AppException("A partição não ocupa o disco todo. Pode haver outra com dados, então não vou arriscar.");
        if (drive.TotalSize - drive.TotalFreeSpace > 1L << 30) throw new AppException("Esse disco tem arquivos. Se ele for falso, o teste pode estragar o que já existe. Copie tudo, formate e tente de novo.");
        if (drive.AvailableFreeSpace < 2L << 30) throw new AppException("O disco é pequeno demais pra esse teste.");
        return drive;
    }

    public static CapacityResult RunOnDisk(DiskInfo disk, Action<string, double> report, CancellationToken ct)
    {
        var drive = Check(disk);
        using var store = new FileStore(drive.Name, drive.AvailableFreeSpace - (64L << 20), ct);
        return Run(store, report, ct);
    }

    /// <summary>Arquivos temporários de 1 GB que somem sozinhos ao fechar, mesmo se o app cair.</summary>
    public sealed class FileStore(string folder, long bytes, CancellationToken ct) : IBlockStore, IDisposable
    {
        private const int PerFile = 256;
        private readonly string _id = Guid.NewGuid().ToString("N");
        private readonly List<SafeFileHandle> _files = [];
        private readonly RawIo _io = new(ct, 60);

        public int BlockSize => RawIo.Size;
        public long Blocks => bytes / RawIo.Size;

        public int Write(long index, ReadOnlySpan<byte> data)
        {
            var file = (int)(index / PerFile);
            if (file == _files.Count)
                try
                {
                    _files.Add(Native.Open(Path.Combine(folder, $"~PoolDiskAudit-{_id}-{file}.tmp"), Native.GenericRead | Native.GenericWrite,
                        Native.CreateNew, Native.NoBuffering | Native.DeleteOnClose));
                }
                catch (Win32Exception e) when (e.NativeErrorCode == DiskFull) { return DiskFull; }
                catch (Win32Exception e) { throw new AppException($"Não consegui criar o arquivo de teste ({e.Message})."); }
            data.CopyTo(_io.Data);
            return _io.Transfer(_files[file], index % PerFile * RawIo.Size, RawIo.Size, out _, true);
        }

        public int Read(long index, Span<byte> data)
        {
            var error = _io.Transfer(_files[(int)(index / PerFile)], index % PerFile * RawIo.Size, RawIo.Size, out _);
            if (error == 0) _io.Data.CopyTo(data);
            return error;
        }

        public void Dispose()
        {
            _io.Dispose();
            foreach (var f in _files) f.Dispose();
        }
    }
}
