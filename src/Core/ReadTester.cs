namespace PoolDiskAudit.Core;

/// <summary>Lê o disco do primeiro ao último setor. Nunca grava: o disco é aberto só pra leitura.</summary>
public static class ReadTester
{
    public const int Cells = 400;
    private const int Block = RawIo.Size, Piece = Block / 64, MaxBad = 64;

    /// <param name="read">Lê (posição, tamanho) e devolve o erro do Windows, ou 0, e quanto demorou em ms.</param>
    /// <param name="cell">Avisa cada pedaço do mapa que terminou: ok, slow, bad ou skip (vazio, sem leitura de verdade).</param>
    public static ReadResult Run(long size, DiskKind kind, Func<long, int, (int Error, double Ms)> read, Action<Live> report, Action<int, string> cell,
        CancellationToken ct, HeatPause? rest = null, Pace? pace = null)
    {
        var result = new ReadResult { Size = size };
        var map = Enumerable.Repeat('-', Cells).ToArray();
        var slowMs = kind == DiskKind.Hdd ? 1000 : 500;
        var trace = new SpeedTrace();
        var meter = new Meter(l => { trace.Add(l); report(l); }, "Lendo tudo", size, 0, 100);
        pace?.Use(new() { Size = size }); var usual = new Queue<double>();
        var (current, cellMs, cellBytes, cellBad, cellSlow) = (0, 0d, 0L, false, false);

        void Close()
        {
            if (cellBytes == 0) return;
            // Nenhum HD lê o prato a mais de 300 MB/s: a área está vazia e ele respondeu direto.
            var skip = kind == DiskKind.Hdd && !cellBad && cellBytes / 1e6 / Math.Max(1e-6, cellMs / 1000) > 300;
            if (skip) result.SkippedBytes += cellBytes;
            // Um pedaço inteiro com menos da metade da velocidade dos anteriores também é lento, mesmo sem nenhuma travada longa.
            var rate = cellBytes / Math.Max(1e-3, cellMs);
            if (!skip && !cellBad)
            {
                if (usual.Count >= 5 && rate < .5 * usual.Order().ElementAt(usual.Count / 2) && pace?.Tell(new("", 0, 0, 0, 0, 0, 0)).Crowded != true) cellSlow = true;
                else { usual.Enqueue(rate); if (usual.Count > 40) usual.Dequeue(); }
            }
            var state = cellBad ? "bad" : cellSlow ? "slow" : skip ? "skip" : "ok";
            map[current] = state switch { "bad" => 'x', "slow" => 'l', "skip" => 'v', _ => 'o' };
            cell(current, state);
        }

        for (long at = 0; at < size && result.Bad < MaxBad; at += Block)
        {
            if (rest is not null) meter.Skip(rest.Wait(ct));
            if (ct.IsCancellationRequested) { result.Stopped = true; break; }
            var index = (int)((double)at / size * Cells);
            if (index != current) { Close(); (current, cellMs, cellBytes, cellBad, cellSlow) = (index, 0, 0, false, false); }

            var count = (int)Math.Min(Block, size - at);
            var (error, ms) = read(at, count);
            if (ct.IsCancellationRequested) { result.Stopped = true; break; }
            Alive(error);
            if (error != 0)
            {
                // Acha em quais pedacinhos está o defeito, sem culpar o bloco todo.
                var before = result.Bad;
                for (var p = 0; p < count && result.Bad < MaxBad && !ct.IsCancellationRequested; p += Piece)
                {
                    var (again, _) = read(at + p, Math.Min(Piece, count - p));
                    if (ct.IsCancellationRequested) break;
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
            cellMs += ms; cellBytes += count;
            result.Read = at + count;
            meter.Tick(at + count);
        }
        Close();
        result.Curve = trace.Shrink(TwoWay.Slices);
        result.Mbps = meter.Average; result.Min = meter.Min; result.Max = meter.Max;
        if (pace is not null)
        {
            // A leitura da volta ignora o cache: já passou o disco inteiro depois daquele ponto.
            var last = Math.Max(0, result.Read - (256L << 20));
            result.Pace = pace.Finish((at, count) => { if (at >= last) read(0, count); var (e, ms) = read(at, count); return e == 0 ? ms : null; }, ct);
        }
        result.StoppedEarly = !result.Stopped && result.Read < size;
        result.Map = new string(map);
        return result;
    }

    private static void Alive(int error)
    {
        if (Native.IsDisconnected(error)) throw new AppException("O disco desconectou no meio do teste. Confira o cabo ou o adaptador.");
    }

    public static ReadResult RunOnDisk(DiskInfo disk, Action<Live> report, Action<int, string> cell, CancellationToken ct, HeatPause? rest = null)
    {
        using var handle = DiskTester.OpenDisk(disk);
        using var io = new RawIo(ct);
        using var load = new LoadWatch(disk);
        var pace = new Pace(load);
        var result = Run(disk.Size, disk.Kind, (at, count) => (io.Transfer(handle, at, count, out var ms), ms), l => report(pace.Tell(l)), cell, ct, rest, pace);
        if (result.Pace is { } p) (p.Resets, p.Mates) = (load.Resets(), load.Mates);
        return result;
    }
}
