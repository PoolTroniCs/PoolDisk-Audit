namespace PoolDiskAudit.Core;

/// <summary>Lê o disco do primeiro ao último setor. Nunca grava: o disco é aberto só pra leitura.</summary>
public static class ReadTester
{
    public const int Cells = 400;
    private const int Block = RawIo.Size, Piece = Block / 64, MaxBad = 64;

    /// <param name="read">Lê (posição, tamanho) e devolve o erro do Windows, ou 0, e quanto demorou em ms.</param>
    /// <param name="cell">Avisa cada pedaço do mapa que terminou: ok, slow, bad ou skip (vazio, sem leitura de verdade).</param>
    public static ReadResult Run(long size, DiskKind kind, Func<long, int, (int Error, double Ms)> read, Action<Live> report, Action<int, string> cell,
        CancellationToken ct, HeatPause? rest = null, Pace? pace = null, HalfRead? state = null, Action<HalfRead>? save = null, Func<int, bool>? blank = null)
    {
        var result = new ReadResult { Size = size };
        if (state?.Fits(size) != true) state = new() { Size = size, Trace = new(), Speeds = new() { Size = size }, Map = new string('-', Cells) };
        else (result.SkippedBytes, result.Bad, result.BadAt, result.Slow, result.Read) = (state.SkippedBytes, state.Bad, [.. state.BadAt], state.Slow, state.Done);
        var map = state.Map.ToCharArray(); var first = state.Done;
        for (var i = 0; i < Cells; i++) if (map[i] != '-') cell(i, map[i] switch { 'x' => "bad", 'l' => "slow", 'v' => "skip", _ => "ok" });
        var slowMs = kind == DiskKind.Hdd ? 1000 : 500;
        var trace = state.Trace!; var earlier = state.Seconds;
        var meter = new Meter(l => { trace.Add(l); report(l); }, "Lendo tudo", size, 0, 100, 0, first) { Before = earlier, Platter = kind == DiskKind.Hdd, BeforeHollowBytes = state.HollowBytes, BeforeHollowSeconds = state.HollowSeconds };
        var (hollowBytes, hollowSeconds) = (state.HollowBytes, state.HollowSeconds);
        var saved = System.Diagnostics.Stopwatch.GetTimestamp();
        void Save() { if (save is not null && state.Done > 0) { state.When = DateTime.Now; save(state); } saved = System.Diagnostics.Stopwatch.GetTimestamp(); }
        if (state.Speeds is { } speeds) speeds.Platter = kind == DiskKind.Hdd;
        pace?.Use(state.Speeds); var usual = new Queue<double>(state.Usual);
        var (current, cellMs, cellBytes, cellBad, cellSlow) = ((int)((double)first / size * Cells), 0d, 0L, false, false); var cellBlank = blank is not null;

        void Close()
        {
            if (cellBytes == 0) return;
            // Rápido demais pra ter saído do prato: a área está vazia e ele respondeu direto.
            var skip = kind == DiskKind.Hdd && !cellBad && cellBytes / 1e6 / Math.Max(1e-6, cellMs / 1000) > (cellBlank ? FullAudit.HollowBlank : FullAudit.HollowAny);
            if (skip) result.SkippedBytes += cellBytes;
            // Um pedaço inteiro com menos da metade da velocidade dos anteriores também é lento, mesmo sem nenhuma travada longa.
            var rate = cellBytes / Math.Max(1e-3, cellMs);
            if (!skip && !cellBad)
            {
                if (usual.Count >= 5 && rate < .5 * usual.Order().ElementAt(usual.Count / 2) && pace?.Tell(new("", 0, 0, 0, 0, 0, 0)).Crowded != true) cellSlow = true;
                else { usual.Enqueue(rate); if (usual.Count > 40) usual.Dequeue(); }
            }
            var tone = cellBad ? "bad" : cellSlow ? "slow" : skip ? "skip" : "ok";
            map[current] = tone switch { "bad" => 'x', "slow" => 'l', "skip" => 'v', _ => 'o' };
            cell(current, tone);
        }
        // Só no fim de cada pedaço: assim, continuar nunca conta o mesmo defeito duas vezes.
        void Mark(long at)
        {
            (state.Done, state.Map, state.SkippedBytes, state.Bad, state.BadAt, state.Slow, state.Seconds) = (at, new string(map), result.SkippedBytes, result.Bad, [.. result.BadAt], result.Slow, earlier + meter.Seconds);
            if (meter.Max > 0) (state.Min, state.Max) = (state.Min == 0 ? meter.Min : Math.Min(state.Min, meter.Min), Math.Max(state.Max, meter.Max));
            state.Usual = [.. usual]; (state.HollowBytes, state.HollowSeconds) = (hollowBytes + meter.HollowBytes, hollowSeconds + meter.HollowSeconds);
            if (pace is not null) state.Spots = [.. pace.Spots];
            if (System.Diagnostics.Stopwatch.GetElapsedTime(saved).TotalSeconds >= 30) Save();
        }

        for (var at = first; at < size && result.Bad < MaxBad; at += Block)
        {
            if (rest is not null) meter.Skip(rest.Wait(ct, Save));
            if (ct.IsCancellationRequested) { result.Stopped = true; break; }
            var index = (int)((double)at / size * Cells);
            if (index != current) { Close(); Mark(at); (current, cellMs, cellBytes, cellBad, cellSlow) = (index, 0, 0, false, false); cellBlank = blank is not null; }

            var count = (int)Math.Min(Block, size - at);
            var (error, ms) = read(at, count);
            if (ct.IsCancellationRequested) { result.Stopped = true; break; }
            if (Native.IsDisconnected(error)) Save(); // caiu: na volta, continua daqui
            Alive(error);
            if (error != 0)
            {
                // Acha em quais pedacinhos está o defeito, sem culpar o bloco todo.
                var before = result.Bad;
                for (var p = 0; p < count && result.Bad < MaxBad && !ct.IsCancellationRequested; p += Piece)
                {
                    var (again, _) = read(at + p, Math.Min(Piece, count - p));
                    if (ct.IsCancellationRequested) break;
                    if (Native.IsDisconnected(again)) Save();
                    Alive(again);
                    if (again == 0) continue;
                    result.Bad++;
                    if (result.BadAt.Count < MaxBad) result.BadAt.Add(at + p);
                }
                if (ct.IsCancellationRequested) { result.Stopped = true; break; }
                if (result.Bad > before) cellBad = true; else { result.Slow++; cellSlow = true; } // leu na segunda vez: é aviso, não defeito
            }
            else if (ms > slowMs) { result.Slow++; cellSlow = true; }
            if (error == 0) pace?.See(at, count, ms);
            cellMs += ms; cellBytes += count; var zero = blank is not null && error == 0 && blank(count); cellBlank &= zero; if (blank is not null) meter.Saw(zero);
            result.Read = at + count;
            meter.Tick(at + count);
        }
        if (result.Stopped) Save(); else Close();
        result.Curve = trace.Shrink(TwoWay.Slices);
        result.Mbps = meter.Average; result.Min = state.Min == 0 ? meter.Min : meter.Max == 0 ? state.Min : Math.Min(state.Min, meter.Min); result.Max = Math.Max(state.Max, meter.Max);
        if (pace is not null && !result.Stopped)
        {
            // A leitura da volta ignora o cache: já passou o disco inteiro depois daquele ponto.
            var last = Math.Max(0, result.Read - (256L << 20));
            result.Pace = pace.Finish((at, count) => { if (at >= last) read(0, count); var (e, ms) = read(at, count); return e == 0 ? ms : null; }, ct);
        }
        else if (pace is not null) result.Pace = pace.Finish(null, ct); // parou: só conta o que já viu
        result.StoppedEarly = !result.Stopped && result.Read < size;
        result.Map = new string(map);
        return result;
    }

    private static void Alive(int error)
    {
        if (Native.IsDisconnected(error)) throw new AppException("O disco desconectou no meio do teste. Confira o cabo ou o adaptador.");
    }

    public static ReadResult RunOnDisk(DiskInfo disk, Action<Live> report, Action<int, string> cell, CancellationToken ct, HeatPause? rest = null, HalfRead? state = null, Action<HalfRead>? save = null)
    {
        using var handle = DiskTester.OpenDisk(disk);
        using var io = new RawIo(ct);
        using var load = new LoadWatch(disk);
        if (state?.Fits(disk.Size) != true) state = null;
        var pace = new Pace(load) { Spots = state?.Spots ?? [] };
        var result = Run(disk.Size, disk.Kind, (at, count) => (io.Transfer(handle, at, count, out var ms), ms), l => report(pace.Tell(l)), cell, ct, rest, pace, state, save, count => !io.Data[..count].ContainsAnyExcept((byte)0));
        if (result.Pace is { } p) (p.Resets, p.Mates) = (load.Resets(), load.Mates);
        return result;
    }
}
