using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace PoolDiskAudit.Core;

/// <summary>Acesso ao disco inteiro. Separado pra dar pra simular nos testes automáticos.</summary>
public interface IRawDisk
{
    /// <summary>É um HD, que responde área vazia sem ler o prato.</summary>
    bool Platter => false;
    long Size { get; }
    /// <summary>Devolvem 0 ou o código de erro do Windows.</summary>
    int WriteZeros(long offset, int count);
    int Read(long offset, int count, out bool allZero);
    /// <summary>Garante que o que foi gravado saiu do cache do disco.</summary>
    void Flush() { }
    /// <summary>Avisa o disco que a área não tem mais nada útil. Nem todo disco aceita.</summary>
    bool Trim(long offset, long length) => false;
    /// <summary>Começo e fim de cada partição que existia.</summary>
    IReadOnlyList<(long Start, long Length)> Partitions => [];
}

/// <summary>
/// Grava zeros no disco inteiro, do primeiro ao último setor. Isso some com dados, partições e com a
/// cópia da tabela de partições que fica no final. O SMART não muda.
/// </summary>
public static class Eraser
{
    private const int Block = RawIo.Size, Piece = Block / 16, MaxErrors = 64;
    private const long Edge = 16L << 20, Margin = 64L << 20;
    private const int SaveEvery = 30;
    private static int _running;

    /// <summary>Um disco sendo apagado por vez, contando o destino de um resgate.</summary>
    internal static IDisposable Alone() => Interlocked.Exchange(ref _running, 1) == 1
        ? throw new AppException("Já tem um disco sendo apagado ou recebendo um resgate. É um por vez.") : new Turn();
    private sealed class Turn : IDisposable { public void Dispose() => Interlocked.Exchange(ref _running, 0); }

    /// <summary>
    /// Tudo que precisa ser verdade antes de apagar. Continuar não pede confirmação de novo: ela já foi dada quando
    /// esse zeramento começou, e o CheckResume recusa se o disco foi usado depois.
    /// </summary>
    public static void Check(DiskInfo disk, bool confirmed, EraseMode mode = EraseMode.Completo)
    {
        if (mode != EraseMode.Continuar && !confirmed) throw new AppException("Falta confirmar que quer apagar esse disco.");
        if (disk.IsSystem) throw new AppException("Esse é o disco do Windows. Ele nunca pode ser apagado por aqui.");
        foreach (var folder in new[] { AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) })
            if (folder.Length > 1 && folder[1] == ':' && disk.Letters.Contains(folder[..1].ToUpperInvariant()))
                throw new AppException("O app ou os seus Documentos estão nesse disco. Não vou apagar.");
    }

    public static EraseResult RunOnDisk(DiskInfo disk, bool confirmed, bool fullCheck, Action<Live> report, CancellationToken ct,
        EraseMode mode = EraseMode.Completo, EraseState? state = null, Action<EraseState>? save = null, HeatPause? rest = null)
    {
        using var load = new LoadWatch(disk);
        var pace = new Pace(load) { Spots = state?.Slow ?? [] };
        var result = OnDisk(disk, confirmed, fullCheck, l => report(mode == EraseMode.Rapido ? l : pace.Tell(l)), ct, mode, state, save, rest, pace);
        if (result.Pace is { } p) (p.Resets, p.Mates) = (load.Resets(), load.Mates);
        return result;
    }

    private static EraseResult OnDisk(DiskInfo disk, bool confirmed, bool fullCheck, Action<Live> report, CancellationToken ct,
        EraseMode mode, EraseState? state, Action<EraseState>? save, HeatPause? rest, Pace pace)
    {
        Check(disk, confirmed, mode);
        if (mode == EraseMode.Continuar && state is null) throw new AppException("Não achei onde esse disco parou. Comece do zero.");
        using var alone = Alone();
        try
        {
            using var raw = new PhysicalDisk(disk);
            if (mode == EraseMode.Continuar) CheckResume(raw, state!); // antes de mexer em qualquer coisa
            raw.Prepare(disk);
            return mode switch
            {
                EraseMode.Rapido => RunQuick(raw, report, ct),
                EraseMode.Continuar => Run(raw, fullCheck, l => report(l with { Phase = 2 }), ct, state, save, rest, pace), // o estágio 1 já foi
                _ => RunStages(raw, fullCheck, report, ct, save, rest, pace)
            };
        }
        catch (Win32Exception e) when (e.NativeErrorCode == Native.ErrorAccessDenied)
        {
            throw new AppException("O Windows não deixou gravar no disco. Abra o app como administrador e feche programas que usam esse disco.");
        }
        catch (Win32Exception e) { throw new AppException($"Não consegui preparar o disco ({e.Message})."); }
    }

    /// <summary>Só continua se o disco está como ficou. Qualquer uso depois da parada cria uma tabela de partições nas pontas.</summary>
    public static void CheckResume(IRawDisk disk, EraseState state)
    {
        const string used = "Esse disco foi usado depois que o zeramento parou, então continuar deixaria dado pra trás. Comece do zero.";
        if (disk.Size != state.Size) throw new AppException("O tamanho do disco mudou desde a parada (pode ser o adaptador). Comece do zero.");
        var edge = Math.Min(Edge, disk.Size);
        foreach (var start in new[] { 0, disk.Size - edge })
            for (long at = 0; at < edge; at += Block)
                if (disk.Read(start + at, (int)Math.Min(Block, edge - at), out var zero) != 0 || !zero) throw new AppException(used);
        if (state.WriteErrors > 0) return; // trechos com defeito podem não ter zerado
        var blocks = (state.Checking ? disk.Size : state.Done) / Piece;
        for (var i = 0; i < 200 && blocks > 0; i++)
            if (disk.Read(Random.Shared.NextInt64(blocks) * Piece, Piece, out var zero) == 0 && !zero) throw new AppException(used);
    }

    private static void Alive(int error)
    {
        if (Native.IsDisconnected(error)) throw new AppException("O disco desconectou no meio do apagamento. Ele ficou apagado só em parte. Ligue de novo e clique em Apagar disco inteiro: se der pra continuar, eu mostro.");
    }

    // Se um bloco falhar, tenta em pedaços menores pra apagar tudo que der.
    private static void Wipe(IRawDisk disk, EraseResult result, long offset, int count, CancellationToken ct)
    {
        var error = disk.WriteZeros(offset, count);
        if (error == 0 || ct.IsCancellationRequested) return;
        Alive(error);
        for (var at = 0; at < count && result.WriteErrors < MaxErrors && !ct.IsCancellationRequested; at += Piece)
        {
            error = disk.WriteZeros(offset + at, Math.Min(Piece, count - at));
            Alive(error);
            if (error != 0 && !ct.IsCancellationRequested) { result.WriteErrors++; Weak(result, offset + at); }
        }
    }

    private static void Weak(EraseResult r, long at) { if (r.WeakAt.Count < 256 && !r.WeakAt.Contains(at)) r.WeakAt.Add(at); }

    private static void WipeEdges(IRawDisk disk, EraseResult result, CancellationToken ct)
    {
        var edge = Math.Min(Edge, disk.Size);
        for (long at = 0; at < edge && !ct.IsCancellationRequested; at += Block) Wipe(disk, result, at, (int)Math.Min(Block, edge - at), ct);
        for (var at = disk.Size - edge; at < disk.Size && !ct.IsCancellationRequested; at += Block) Wipe(disk, result, at, (int)Math.Min(Block, disk.Size - at), ct);
    }

    /// <summary>
    /// Completo em 2 estágios: o rápido primeiro, pra partições e pontos espalhados sumirem logo, e depois zeros no disco inteiro.
    /// Um erro no estágio 1 não encerra: quem dá o resultado é o estágio 2, que passa por tudo de novo.
    /// </summary>
    public static EraseResult RunStages(IRawDisk disk, bool fullCheck, Action<Live> report, CancellationToken ct, Action<EraseState>? save = null, HeatPause? rest = null, Pace? pace = null)
    {
        var first = RunQuick(disk, l => report(l with { Phase = 1 }), ct);
        return first.Stopped ? first : Run(disk, fullCheck, l => report(l with { Phase = 2 }), ct, null, save, rest, pace);
    }

    public static EraseResult Run(IRawDisk disk, bool fullCheck, Action<Live> report, CancellationToken ct, EraseState? state = null, Action<EraseState>? save = null, HeatPause? rest = null, Pace? pace = null)
    {
        state ??= new EraseState { Size = disk.Size };
        fullCheck |= state.Checking;
        if (state.WriteTrace is not { Valid: true }) state.WriteTrace = new();
        if (state.ReadTrace is not { Valid: true }) state.ReadTrace = new();
        var tell = report; report = l => { (l.Stage == "Zerando" ? state.WriteTrace : state.ReadTrace).Add(l); tell(l); };
        state.FullCheck = fullCheck;
        if (state.WriteMap is not { Valid: true } || state.WriteMap.Size != disk.Size) state.WriteMap = new() { Size = disk.Size };
        if (state.ReadMap is not { Valid: true } || state.ReadMap.Size != disk.Size) state.ReadMap = new() { Size = disk.Size };
        pace?.Use(state.WriteMap);
        var result = new EraseResult
        {
            Size = disk.Size, FullCheck = fullCheck, WriteErrors = state.WriteErrors, ReadErrors = state.ReadErrors, NotZero = state.NotZero, WeakAt = [.. state.WeakAt],
            Erased = state.Checking ? disk.Size : state.Done, WriteMin = state.WriteMin, WriteMax = state.WriteMax
        };
        var (writeBefore, readBefore) = (state.WriteSeconds, state.ReadSeconds);
        var saved = Stopwatch.GetTimestamp();
        void Save(long done)
        {
            state.Done = done; state.WeakAt = [.. result.WeakAt]; if (pace is not null) state.Slow = [.. pace.Spots];
            (state.WriteErrors, state.ReadErrors, state.NotZero) = (result.WriteErrors, result.ReadErrors, result.NotZero);
            (state.WriteMin, state.WriteMax) = (result.WriteMin, result.WriteMax);
            save?.Invoke(state);
            saved = Stopwatch.GetTimestamp();
        }
        bool Time() => Stopwatch.GetElapsedTime(saved).TotalSeconds >= SaveEvery;

        var share = fullCheck ? 50 : 95;
        if (!state.Checking)
        {
            // As pontas primeiro: é onde ficam a tabela de partições e a cópia dela. Se parar no meio, elas já foram.
            WipeEdges(disk, result, ct);
            // Ao continuar, volta um pouco: os últimos MB podiam estar só no cache do disco.
            var from = Math.Max(0, state.Done - Margin) / Block * Block;
            var writing = new Meter(report, "Zerando", disk.Size, 0, share, fullCheck ? disk.Size : 0, from) { Before = writeBefore };
            void Measure()
            {
                state.WriteSeconds = writeBefore + writing.Seconds;
                if (writing.Max == 0) return;
                result.WriteMin = result.WriteMin == 0 ? writing.Min : Math.Min(result.WriteMin, writing.Min);
                result.WriteMax = Math.Max(result.WriteMax, writing.Max);
            }
            for (var at = from; at < disk.Size && !ct.IsCancellationRequested && result.WriteErrors < MaxErrors; at += Block)
            {
                // Pausa por calor: guarda o ponto antes, pra não perder nada se desligarem o PC no meio.
                if (rest is not null) writing.Skip(rest.Wait(ct, () => { if (save is not null && result.Erased > 0) { disk.Flush(); Measure(); Save(result.Erased); } }));
                if (ct.IsCancellationRequested) break;
                var count = (int)Math.Min(Block, disk.Size - at);
                var (clock, errors) = (Stopwatch.GetTimestamp(), result.WriteErrors);
                Wipe(disk, result, at, count, ct);
                if (ct.IsCancellationRequested) break;
                if (errors == result.WriteErrors) pace?.See(at, count, Stopwatch.GetElapsedTime(clock).TotalMilliseconds);
                result.Erased = Math.Max(result.Erased, at + count);
                writing.Tick(at + count);
                if (save is not null && Time()) { disk.Flush(); Measure(); Save(result.Erased); }
            }
            Measure();
            result.WriteMbps = result.Erased / 1e6 / Math.Max(.001, state.WriteSeconds);
            if (save is not null) disk.Flush();
            if (ct.IsCancellationRequested) { result.Stopped = true; if (result.Erased > 0) Save(result.Erased); return result; }
            state.Checking = fullCheck && result.Erased == disk.Size;
            Save(state.Checking ? 0 : result.Erased);
        }
        else result.WriteMbps = disk.Size / 1e6 / Math.Max(.001, writeBefore);

        pace?.Restart(); pace?.Use(fullCheck ? state.ReadMap : null);
        var blocks = (disk.Size + Block - 1) / Block;
        var samples = fullCheck ? blocks : Math.Min(blocks, 1000);
        var first = state.Checking ? state.Done / Block : 0;
        result.Checked = first;
        var reading = new Meter(report, "Conferindo", samples * Block, share, 100 - share, 0, first * Block) { Before = readBefore, Platter = disk.Platter };
        for (var i = first; i < samples && result.ReadErrors < MaxErrors; i++)
        {
            if (rest is not null) { var place = Math.Min(i * Block, disk.Size); reading.Skip(rest.Wait(ct, () => { if (state.Checking) Save(place); })); }
            // Na conferência rápida, um ponto sorteado por fatia, sempre incluindo as duas pontas.
            var block = fullCheck || i == 0 ? i : i == samples - 1 ? blocks - 1 : (long)((i + Random.Shared.NextDouble()) * blocks / samples);
            var offset = block * Block;
            var length = (int)Math.Min(Block, disk.Size - offset); var began = Stopwatch.GetTimestamp();
            var error = disk.Read(offset, length, out var zero);
            if (error == 0) pace?.See(offset, length, Stopwatch.GetElapsedTime(began).TotalMilliseconds);
            state.ReadSeconds = readBefore + reading.Seconds;
            if (ct.IsCancellationRequested)
            {
                result.Stopped = true;
                if (state.Checking) Save(offset);
                return result;
            }
            Alive(error);
            if (error != 0) result.ReadErrors++; else if (!zero) result.NotZero++;
            if (error != 0 || !zero) Weak(result, offset);
            result.Checked++;
            reading.Tick((i + 1) * Block);
            if (state.Checking && Time()) Save(Math.Min(offset + Block, disk.Size));
        }
        if (pace is not null)
        {
            // Volta nos lentos lendo e gravando zeros de novo: a área já está apagada, então não perde nada.
            result.Pace = pace.Finish((at, count) =>
            {
                var t = Stopwatch.GetTimestamp(); if (disk.Read(at, count, out _) != 0) return null;
                var read = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                t = Stopwatch.GetTimestamp(); if (disk.WriteZeros(at, count) != 0) return null;
                disk.Flush(); return Math.Max(read, Stopwatch.GetElapsedTime(t).TotalMilliseconds);
            }, ct);
            foreach (var at in result.Pace.ConfirmedAt) Weak(result, at);
        }
        if (fullCheck) result.ReadMbps = result.Checked * Block / 1e6 / Math.Max(.001, readBefore + reading.Seconds);
        result.Curve = state.WriteTrace.Shrink(TwoWay.Slices);
        result.Passed = result is { WriteErrors: 0, ReadErrors: 0, NotZero: 0 } && result.Erased == disk.Size;
        return result;
    }

    /// <summary>
    /// Leva segundos: pede pro disco descartar tudo (TRIM, quando existe), zera as pontas, o começo e o fim de cada
    /// partição e 512 pontos espalhados. Depois sorteia pontos e mede quanto voltou zerado, sem prometer mais que isso.
    /// </summary>
    public static EraseResult RunQuick(IRawDisk disk, Action<Live> report, CancellationToken ct)
    {
        const int spots = 512, spot = 1 << 20, checks = 400;
        const long range = 4L << 30;
        var result = new EraseResult { Size = disk.Size, Quick = true };
        EraseResult Stop() { result.Stopped = true; return result; }

        var parts = disk.Partitions;
        WipeEdges(disk, result, ct);
        for (long at = 0; at < disk.Size && !ct.IsCancellationRequested; at += range)
            if (!disk.Trim(at, Math.Min(range, disk.Size - at))) break;
        // Grava de novo depois do TRIM: em alguns SSDs, a área descartada pode devolver qualquer coisa.
        WipeEdges(disk, result, ct);

        var places = new List<(long At, int Count)>();
        foreach (var (start, length) in parts)
            for (long at = 0; at < Math.Min(Edge, length); at += Block)
            {
                places.Add((start + at, Block));
                places.Add((start + length - Math.Min(Edge, length) + at, Block));
            }
        for (long i = 0; i < spots; i++) places.Add(((long)((i + .5) / spots * disk.Size) / 4096 * 4096, spot));
        var writing = new Meter(report, "Zerando", places.Sum(p => (long)p.Count), 0, 70);
        foreach (var (at, count) in places)
        {
            if (ct.IsCancellationRequested) return Stop();
            if (result.WriteErrors >= MaxErrors) break;
            if (at >= 0 && at < disk.Size) Wipe(disk, result, at, (int)Math.Min(count, disk.Size - at), ct);
            result.Erased += count;
            writing.Tick(result.Erased);
        }
        disk.Flush();
        if (ct.IsCancellationRequested) return Stop();

        var edge = Math.Min(Edge, disk.Size);
        foreach (var start in new[] { 0, disk.Size - edge })
            for (long at = 0; at < edge; at += Block)
            {
                var error = disk.Read(start + at, (int)Math.Min(Block, edge - at), out var zero);
                Alive(error);
                if (error != 0) result.ReadErrors++; else if (!zero) result.NotZero++;
            }
        var clean = 0;
        var reading = new Meter(report, "Conferindo", checks * (long)Piece, 70, 30) { Platter = disk.Platter };
        for (var i = 0; i < checks; i++)
        {
            if (ct.IsCancellationRequested) return Stop();
            var error = disk.Read(Random.Shared.NextInt64(Math.Max(1, disk.Size / Piece)) * Piece, (int)Math.Min(Piece, disk.Size), out var zero);
            Alive(error);
            if (error == 0 && zero) clean++;
            result.Checked++;
            reading.Tick((i + 1L) * Piece);
        }
        result.ZeroPercent = 100.0 * clean / checks;
        result.Passed = result is { WriteErrors: 0, ReadErrors: 0, NotZero: 0 };
        return result;
    }

    internal sealed class PhysicalDisk : IRawDisk, IQuickDisk, IDisposable
    {
        private const uint Lock = 0x90018, Dismount = 0x90020, DeleteLayout = 0x7C100, UpdateProperties = 0x70140,
            GetLayout = 0x70050, ManageDataSet = 0x2D9404, SetAttributes = 0x7C0F4;
        private readonly List<SafeFileHandle> _volumes = [];
        private readonly SafeFileHandle _disk;
        private readonly RawIo _io;

        public long Size { get; }
        public IReadOnlyList<(long Start, long Length)> Partitions { get; private set; } = [];

        public bool Platter { get; }

        public PhysicalDisk(DiskInfo disk)
        {
            Platter = disk.Kind == DiskKind.Hdd;
            Size = disk.Size;
            _disk = Native.Open($@"\\.\PhysicalDrive{disk.Number}", Native.GenericRead | Native.GenericWrite, flags: Native.NoBuffering);
            try { DiskDetector.Same(_disk, disk, true); } catch { _disk.Dispose(); throw; }
            _io = new RawIo(CancellationToken.None, 60); // HD SMR pode pausar bastante enquanto se organiza
        }

        /// <summary>Trava as partições e remove a tabela. A partir daqui o disco já mudou.</summary>
        /// <param name="wipe">Falso só pra continuar um resgate: a tabela que está lá já é a copiada.</param>
        public void Prepare(DiskInfo disk, bool wipe = true)
        {
            foreach (var (path, disks) in DiskDetector.Volumes().Where(v => v.Disks.Contains(disk.Number)))
            {
                if (disks.Length > 1) throw new AppException("Uma partição desse disco também usa outro disco. Não vou apagar.");
                var volume = Native.Open(path, Native.GenericRead | Native.GenericWrite);
                _volumes.Add(volume);
                if (disk.Flash) Native.FlushFileBuffers(volume); // pendrive lento demora pra gravar o que ficou na memória do Windows
                var tries = 0;
                while (Native.Ioctl(volume, Lock, [], 0) is null)
                {
                    if (++tries == (disk.Flash ? 75 : 15)) throw new AppException("Tem algum programa usando esse disco. Feche as janelas e arquivos dele e tente de novo.");
                    Thread.Sleep(200);
                }
            }
            if (Native.Ioctl(_disk, GetLayout, [], 48 + 144 * 128) is { } layout)
                Partitions = Enumerable.Range(0, Math.Clamp(BitConverter.ToInt32(layout, 4), 0, 128)).Select(i => 48 + 144 * i)
                    .Select(at => (Start: BitConverter.ToInt64(layout, at + 8), Length: BitConverter.ToInt64(layout, at + 16)))
                    .Where(x => x.Start >= 0 && x.Length > 0 && x.Start + x.Length <= Size).ToList();
            // Só desmonta depois de conseguir travar todas; até aqui nada mudou no disco.
            foreach (var v in _volumes) Native.Ioctl(v, Dismount, [], 0);
            if (wipe) Native.Ioctl(_disk, DeleteLayout, [], 0);
            Native.Ioctl(_disk, UpdateProperties, [], 0);
        }

        /// <summary>O disco diz que não aceita gravação.</summary>
        public bool ReadOnly => Native.Ioctl(_disk, 0x70024, [], 0) is null && System.Runtime.InteropServices.Marshal.GetLastPInvokeError() == 19;
        private readonly long _born = Stopwatch.GetTimestamp();
        double IQuickDisk.Clock => Stopwatch.GetElapsedTime(_born).TotalSeconds;
        int IQuickDisk.Read(long at, int count, out double ms) => _io.Transfer(_disk, at, count, out ms);
        int IQuickDisk.Write(long at, int count, out double ms) => _io.Transfer(_disk, at, count, out ms, true);

        public void Flush() => Native.FlushFileBuffers(_disk);
        public int FlushAll() => Native.FlushFileBuffers(_disk) ? 0 : System.Runtime.InteropServices.Marshal.GetLastPInvokeError();

        public int SectorSize => Native.SectorSize(_disk);
        public Span<byte> Data => _io.Data;
        public int Write(long offset, int count) => _io.Transfer(_disk, offset, count, out _, true);
        public int ReadHash(long offset, int count, out ulong hash)
        {
            var error = _io.Transfer(_disk, offset, count, out _);
            hash = StabilityTester.Hash(_io.Data[..count]);
            return error;
        }

        /// <summary>Resgate parado no meio: deixa o disco fora do Windows, que gravaria nele ao montar.</summary>
        public bool StayOffline { get; set; }

        /// <summary>Tira ou devolve o disco pro Windows. Pendrive não aceita, e aí fica como está.</summary>
        public void SetOffline(bool off)
        {
            var input = new byte[40]; // SET_DISK_ATTRIBUTES
            input[0] = 40; input[4] = 1; // vale também depois de reiniciar
            input[8] = off ? (byte)1 : (byte)0; input[16] = 3; // fora do ar e somente leitura
            Native.Ioctl(_disk, SetAttributes, input, 0);
            Native.Ioctl(_disk, UpdateProperties, [], 0);
        }

        public bool Trim(long offset, long length)
        {
            var input = new byte[48]; // DEVICE_MANAGE_DATA_SET_ATTRIBUTES com uma faixa
            BitConverter.TryWriteBytes(input.AsSpan(0), 28);
            BitConverter.TryWriteBytes(input.AsSpan(4), 1); // DeviceDsmAction_Trim
            BitConverter.TryWriteBytes(input.AsSpan(8), 0x80000000u); // não pertence a nenhum sistema de arquivos
            BitConverter.TryWriteBytes(input.AsSpan(20), 32);
            BitConverter.TryWriteBytes(input.AsSpan(24), 16);
            BitConverter.TryWriteBytes(input.AsSpan(32), offset);
            BitConverter.TryWriteBytes(input.AsSpan(40), length);
            return Native.Ioctl(_disk, ManageDataSet, input, 0) is not null;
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
            if (!StayOffline) SetOffline(false);
            Native.Ioctl(_disk, UpdateProperties, [], 0);
            _io.Dispose();
            foreach (var v in _volumes) v.Dispose();
            _disk.Dispose();
        }
    }
}
