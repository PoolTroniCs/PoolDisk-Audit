using System.ComponentModel;
using System.Diagnostics;

namespace PoolDiskAudit.Core;

/// <summary>Resultado da sobrevida: o que foi regravado e que parte do disco ficou em uso.</summary>
public sealed class ReviveResult
{
    public DateTime When { get; set; } = DateTime.Now;
    public int Treated { get; set; }
    public int Healed { get; set; }
    /// <summary>Lugares que continuaram ruins depois de regravar.</summary>
    public List<long> StillAt { get; set; } = [];
    public long Size { get; set; }
    public long Start { get; set; }
    public long Length { get; set; }
}

/// <summary>
/// Dá mais um tempo de uso a um disco com defeito, só pra coisa sem importância. Precisa de um zeramento completo com
/// conferência completa: é ele que diz onde estão os pontos ruins. Não conserta peça gasta.
/// </summary>
public static class Reviver
{
    private const int Block = RawIo.Size, Rounds = 3; private const long Mb = 1 << 20, Gb = 1L << 30; private const int MaxWeak = 64;

    public static void Check(DiskInfo disk, SmartData? s, EraseResult? last)
    {
        if (disk.IsSystem) throw new AppException("Esse é o disco do Windows. Não mexo nele.");
        if (s is null) throw new AppException("Sem a saúde (SMART) eu não sei se vale a pena. Ligue o disco direto no SATA.");
        if (s.Passed == false || (s.CriticalWarning & 0b11101) != 0 || s.Attributes.Any(a => a.FailingNow))
            throw new AppException("O próprio disco avisou que vai falhar. Sobrevida aqui seria enganação: aposente ele.");
        if (s.Spare is { } spare && s.SpareThreshold is { } min && spare <= min || s.WearPercent >= 100)
            throw new AppException("Esse SSD gastou a vida útil ou ficou sem blocos reservas. Regravar só apressa o fim.");
        if (last is null) throw new AppException("Primeiro preciso achar os pontos ruins. Rode Zerar disco no Completo, com a Conferência completa marcada.");
        if (last.WriteErrors + last.ReadErrors >= MaxWeak || last.WeakAt.Count > MaxWeak || last.Erased < last.Size)
            throw new AppException("Tem defeito demais nesse disco. Não compensa: ele falharia de novo logo.");
    }

    /// <summary>O último zeramento completo, com conferência completa, que serve de mapa dos pontos ruins.</summary>
    public static EraseResult? LastMap(IEnumerable<Report> list, long size) => list.OrderByDescending(r => r.When)
        .Select(r => r.Erase).FirstOrDefault(e => e is { Quick: false, Stopped: false, FullCheck: true } && e.Size == size);

    /// <summary>Regrava cada ponto ruim três vezes e lê de volta. Só passa se as duas últimas voltas saírem limpas e no tempo normal.</summary>
    public static ReviveResult Treat(IRawDisk disk, IEnumerable<long> weak, Action<double> report, CancellationToken ct)
    {
        var places = weak.Select(at => at / Block * Block).Distinct().Order().ToList(); var result = new ReviveResult { Size = disk.Size, Treated = places.Count };
        double Time(Func<int> work, out int error) { var t = Stopwatch.GetTimestamp(); error = work(); if (Native.IsDisconnected(error)) throw new AppException("O disco desconectou. Confira o cabo e tente de novo."); return Stopwatch.GetElapsedTime(t).TotalMilliseconds; }
        var normal = Enumerable.Range(1, 9).Select(i => Time(() => disk.Read(disk.Size / 10 * i / Block * Block, Block, out _), out _)).Order().ElementAt(4);
        for (var i = 0; i < places.Count; i++)
        {
            var (at, count, good) = (places[i], (int)Math.Min(Block, disk.Size - places[i]), 0);
            for (var round = 0; round < Rounds; round++)
            {
                ct.ThrowIfCancellationRequested();
                var write = Time(() => { var e = disk.WriteZeros(at, count); disk.Flush(); return e; }, out var error);
                disk.Read((at + disk.Size / 2) % disk.Size / Block * Block is var far && far + Block <= disk.Size ? far : 0, (int)Math.Min(Block, disk.Size), out _); // longe, pra próxima leitura não vir do cache
                var read = Time(() => disk.Read(at, count, out var zero) is var e && e != 0 ? e : zero ? 0 : -1, out var bad);
                good = error == 0 && bad == 0 && Math.Max(read, write) <= Math.Max(400, 4 * normal) ? good + 1 : 0;
                report(100.0 * (i * Rounds + round + 1) / (places.Count * Rounds));
            }
            if (good >= 2) result.Healed++; else result.StillAt.Add(at);
        }
        return result;
    }

    /// <summary>Escolhe a parte do disco que vai ser usada.</summary>
    public static (long Start, long Length) Choose(long size, DiskKind kind, IReadOnlyList<long> still)
    {
        long from = 32 * Mb, to = (size - 32 * Mb) / Mb * Mb;
        if (kind != DiskKind.Hdd)
        {
            // Num SSD o endereço não é um lugar fixo: fugir dele não adianta. O que ajuda é deixar espaço livre pra controladora.
            if (still.Count > 0) throw new AppException("Mesmo regravando, o SSD continuou falhando. Num SSD o defeito muda de lugar, então fugir dele não adianta. Aposente esse.");
            return (from, (long)((to - from) * .9) / Mb * Mb);
        }
        // Num HD o defeito costuma crescer pros vizinhos, por isso a folga dos dois lados.
        var gap = Math.Max(Gb, size / 200); (long Start, long Length) best = (0, 0); var start = from;
        foreach (var at in still.Order().Append(long.MaxValue))
        {
            var end = at == long.MaxValue ? to : Math.Min(to, (at - gap) / Mb * Mb);
            if (end - start > best.Length) best = (start, end - start);
            if (at != long.MaxValue) start = Math.Max(start, (at + Block + gap + Mb - 1) / Mb * Mb);
        }
        if (best.Length < Math.Max(8 * Gb, size / 4)) throw new AppException("Os pontos ruins estão espalhados demais: não sobra um pedaço bom que compense. Aposente esse disco.");
        return best;
    }

    /// <summary>Trata, escolhe a parte boa, cria a partição nela e devolve a letra.</summary>
    public static async Task<(ReviveResult Result, string Letter)> RunAsync(DiskInfo disk, DiskKind kind, SmartData? s, EraseResult? map, bool confirmed, Action<double> report, CancellationToken ct)
    {
        Eraser.Check(disk, confirmed); Check(disk, s, map); Preparer.Check(disk, "NTFS", false);
        if (disk.Size < 16 * Gb) throw new AppException("O disco é pequeno demais pra valer a pena.");
        ReviveResult result;
        try
        {
            result = await Task.Factory.StartNew(() =>
            {
                using var alone = Eraser.Alone();
                Preparer.RequireEmpty(disk); // se tem dado, para aqui, antes de gravar
                using var raw = new Eraser.PhysicalDisk(disk);
                raw.Prepare(disk);
                return Treat(raw, map!.WeakAt, report, ct);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (Win32Exception e) { throw new AppException($"O Windows não deixou gravar no disco ({e.Message})."); }
        (result.Start, result.Length) = Choose(disk.Size, kind, result.StillAt);
        ct.ThrowIfCancellationRequested();
        return (result, await Preparer.RunAsync(disk, "NTFS", false, "SOBREVIDA", (result.Start, result.Length)));
    }
}
