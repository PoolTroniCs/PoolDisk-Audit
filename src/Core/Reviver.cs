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
    /// <summary>Soma das partições criadas.</summary>
    public long Length { get; set; }
    public int Parts { get; set; } = 1;
    /// <summary>Regiões com engasgos que ficaram de fora.</summary>
    public int Zones { get; set; }
}

/// <summary>Onde estão os problemas do disco inteiro.</summary>
public sealed class DiskMap
{
    public DateTime When { get; set; }
    public int Errors { get; set; }
    public List<long> Weak { get; set; } = [];
    public List<SlowZone> Zones { get; set; } = [];
    /// <summary>Os engasgos se espalharam tanto que não dá pra fugir deles.</summary>
    public bool Scattered { get; set; }
}

/// <summary>
/// Dá mais um tempo de uso a um disco com defeito, só pra coisa sem importância. Precisa de um zeramento completo e de
/// uma leitura do disco inteiro, que dizem onde estão os pontos ruins. Não conserta peça gasta.
/// </summary>
public static class Reviver
{
    private const int Block = RawIo.Size, Rounds = 3; private const long Mb = 1 << 20, Gb = 1L << 30; private const int MaxWeak = 64;

    public static void Check(DiskInfo disk, SmartData? s, DiskMap? map)
    {
        if (disk.IsSystem) throw new AppException("Esse é o disco do Windows. Não mexo nele.");
        if (s is null) throw new AppException("Sem a saúde (SMART) eu não sei se vale a pena. Ligue o disco direto no SATA.");
        if (s.Passed == false || (s.CriticalWarning & 0b11101) != 0 || s.Attributes.Any(a => a.FailingNow))
            throw new AppException("O próprio disco avisou que vai falhar. Sobrevida aqui seria enganação: aposente ele.");
        if (s.Spare is { } spare && s.SpareThreshold is { } min && spare <= min || s.WearPercent >= 100)
            throw new AppException("Esse SSD gastou a vida útil ou ficou sem blocos reservas. Regravar só apressa o fim.");
        if (map is null) throw new AppException("Primeiro preciso achar os pontos ruins. Rode Apagar disco inteiro no Completo, com a Conferência completa marcada.");
        if (map.Errors >= MaxWeak || map.Weak.Count > MaxWeak)
            throw new AppException("Tem defeito demais nesse disco. Não compensa: ele falharia de novo logo.");
    }

    private static IEnumerable<EraseResult> Whole(IEnumerable<Report> list, long size) => list.Select(r => r.Erase).OfType<EraseResult>()
        .Where(e => e is { Quick: false, Stopped: false } && e.Size == size && e.Erased == size).OrderByDescending(e => e.When);

    /// <summary>Já zerou tudo, mas conferiu por amostragem: falta só ler o disco inteiro.</summary>
    public static bool NeedsRead(IReadOnlyList<Report> list, long size) => MapOf(list, size) is null && Whole(list, size).Any();

    /// <summary>
    /// Mapa dos problemas. Vale o zeramento completo com conferência completa, ou o completo por amostragem mais um Teste
    /// completo feito depois, que lê o que o zeramento gravou.
    /// </summary>
    public static DiskMap? MapOf(IReadOnlyList<Report> list, long size)
    {
        foreach (var e in Whole(list, size))
        {
            var read = list.Select(r => r.FullRead).OfType<ReadResult>().Where(f => f.When > e.When && f.Size == size && f.Read == size && !f.Stopped && f.SkippedBytes * 10 <= size && f.BadAt.Count == f.Bad).MaxBy(f => f.When);
            if (!e.FullCheck && read is null) continue;
            var zones = Join([.. Zones(e.Pace), .. Zones(read?.Pace), .. read?.Pace?.Areas.Count > 0 ? [] : FromMap(read, size)]);
            // Engasgo em tudo quanto é canto não é um lugar ruim: isolar só jogaria espaço fora.
            var scattered = zones.Sum(z => z.To - z.From + 2 * Gap(size)) > size / 4;
            return new()
            {
                When = read?.When ?? e.When, Errors = e.WriteErrors + e.ReadErrors + (read?.Bad ?? 0), Scattered = scattered, Zones = scattered ? [] : zones,
                Weak = [.. e.WeakAt.Concat(read?.BadAt ?? []).Concat(read?.Pace?.ConfirmedAt ?? []).Select(at => at / Block * Block).Distinct().Order()]
            };
        }
        return null;
    }

    private static IEnumerable<SlowZone> Zones(PaceResult? p) => p is null ? [] : p.Zones.Concat(p.Areas.Select(a => new SlowZone(a.From, a.To, 1)));

    /// <summary>Os testes antigos só guardaram o desenho do disco. Serve do mesmo jeito, só que com pedaços maiores.</summary>
    private static IEnumerable<SlowZone> FromMap(ReadResult? read, long size)
    {
        for (var i = 0; i < (read?.Map.Length ?? 0); i++)
            if (read!.Map[i] == 'l') yield return new((long)((double)i / read.Map.Length * size), (long)((double)(i + 1) / read.Map.Length * size), 1);
    }

    /// <summary>Junta trechos que se encostam, pra não contar o mesmo lugar duas vezes.</summary>
    private static List<SlowZone> Join(IEnumerable<SlowZone> zones)
    {
        var list = new List<SlowZone>();
        foreach (var z in zones.OrderBy(z => z.From))
            if (list.Count > 0 && z.From <= list[^1].To) list[^1] = new(list[^1].From, Math.Max(list[^1].To, z.To), list[^1].Count + z.Count); else list.Add(z);
        return list;
    }

    // Num HD o defeito costuma crescer pros vizinhos, por isso a folga dos dois lados.
    private static long Gap(long size) => Math.Max(Gb, size / 200);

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

    /// <summary>Escolhe as partes do disco que vão ser usadas. Num HD, o que está ruim fica de fora, entre uma partição e outra.</summary>
    public static List<(long Start, long Length)> Choose(long size, DiskKind kind, IReadOnlyList<long> still, IReadOnlyList<SlowZone>? zones = null)
    {
        long from = 32 * Mb, to = (size - 32 * Mb) / Mb * Mb;
        if (kind != DiskKind.Hdd)
        {
            // Num SSD o endereço não é um lugar fixo: fugir dele não adianta. O que ajuda é deixar espaço livre pra controladora.
            if (still.Count > 0) throw new AppException("Mesmo regravando, o SSD continuou falhando. Num SSD o defeito muda de lugar, então fugir dele não adianta. Aposente esse.");
            return [(from, (long)((to - from) * .9) / Mb * Mb)];
        }
        const int most = 4; var gap = Gap(size); var start = from; var parts = new List<(long Start, long Length)>();
        void Take(long end) { if (end > start) parts.Add((start, end - start)); }
        foreach (var (a, b) in still.Select(at => (at, at + Block)).Concat((zones ?? []).Select(z => (z.From, z.To))).Order())
        {
            Take(Math.Min(to, (a - gap) / Mb * Mb));
            start = Math.Max(start, (b + gap + Mb - 1) / Mb * Mb);
        }
        Take(to);
        // Pedaço pequeno só vira uma letra a mais pra atrapalhar.
        parts = [.. parts.Where(p => p.Length >= Math.Max(8 * Gb, size / 20)).OrderByDescending(p => p.Length).Take(most).OrderBy(p => p.Start)];
        // Juntar vários pedaços só compensa se sobrar pelo menos metade do disco. Senão, precisa de um pedaço grande sozinho.
        if (parts.Sum(p => p.Length) < size / 2) parts = [.. parts.OrderByDescending(p => p.Length).Take(1)];
        if (parts.Sum(p => p.Length) < size / 4) throw new AppException("Os pontos ruins estão espalhados demais: não sobra um pedaço bom que compense. Aposente esse disco.");
        return parts;
    }

    /// <summary>Trata, escolhe a parte boa, cria a partição nela e devolve a letra.</summary>
    public static async Task<(ReviveResult Result, string Letter)> RunAsync(DiskInfo disk, DiskKind kind, SmartData? s, DiskMap? map, bool confirmed, Action<double> report, CancellationToken ct)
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
                return Treat(raw, map!.Weak, report, ct);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (Win32Exception e) { throw new AppException($"O Windows não deixou gravar no disco ({e.Message})."); }
        var zones = kind == DiskKind.Hdd ? map!.Zones : []; var parts = Choose(disk.Size, kind, result.StillAt, zones);
        (result.Start, result.Length, result.Parts, result.Zones) = (parts[0].Start, parts.Sum(p => p.Length), parts.Count, zones.Count);
        ct.ThrowIfCancellationRequested();
        return (result, await Preparer.RunAsync(disk, "NTFS", false, "SOBREVIDA", parts));
    }
}
