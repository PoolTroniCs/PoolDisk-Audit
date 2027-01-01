namespace PoolDiskAudit.Core;

/// <summary>O que ainda dá pra achar no disco. Só guarda contagens, nunca nome nem conteúdo.</summary>
public sealed class LeftoverResult
{
    public DateTime When { get; set; } = DateTime.Now;
    /// <summary>Leu o disco inteiro. Senão, foi por amostra.</summary>
    public bool Full { get; set; }
    public long Size { get; set; }
    public long Read { get; set; }
    /// <summary>Quanto do que foi lido tem algum dado diferente de zero.</summary>
    public long Data { get; set; }
    /// <summary>Dados de teste do próprio app: aleatórios, e não são de ninguém.</summary>
    public long Test { get; set; }
    public long BadBytes { get; set; }
    public int Files { get; set; }
    public Dictionary<string, int> Groups { get; set; } = [];
    public int Partitions { get; set; }
    public bool Stopped { get; set; }
    public bool Clean => Data == 0 && BadBytes == 0 && Read > 0 && !Stopped;

    public Reason Tell()
    {
        var where = Full ? "no disco inteiro" : $"em {Read >> 16:N0} pontos sorteados";
        var list = Groups.Count == 0 ? "" : " " + string.Join(", ", Groups.OrderByDescending(g => g.Value).Select(g => $"{g.Key.ToLowerInvariant()}: {g.Value:N0}")) + ".";
        if (Clean) return new(Level.Bom, $"Restos: nenhum dado {where}", Full ? $"Só tem zeros{(Test > 0 ? " e dados de teste deste app, que não são de ninguém" : "")}. Programa de recuperação não acha nada aqui." : (Test > 0 ? "Só achei zeros e dados de teste deste app. " : "") + "É amostra: pra ter certeza, faça a verificação completa.");
        if (Data == 0) return new(Level.Cuidado, "Restos: não dá pra garantir", $"{BadBytes / 1024:N0} KB não leram, e pode ter dado antigo neles. O resto que li só tem zeros.");
        var share = 100.0 * Data / Read; var pct = share < .1 ? "menos de 0,1%" : $"{share:0.#}%";
        if (Files > 0 || Partitions > 0) return new(Level.Ruim, $"Restos: ainda dá pra recuperar arquivos",
            (Files == 0 ? "" : Full ? $"Achei {Files:N0} arquivos inteiros.{list} " : $"Achei o começo de {Files:N0} arquivos.{list} ") + $"Tem dado em {pct} do que li {where}. Pra apagar de verdade, use Apagar disco inteiro, no completo.");
        return new(Level.Cuidado, "Restos: tem dado, mas não achei arquivo inteiro", $"Tem dado em {pct} do que li {where}. Pode ser pedaço de arquivo. Pra apagar de verdade, use Apagar disco inteiro, no completo.");
    }
}

public static class Leftovers
{
    public const int Points = 2000;

    public static LeftoverResult Check(RawSource s, bool full, Action<Live> report, Action<int, string> cell, CancellationToken ct, HeatPause? rest = null)
    {
        var r = new LeftoverResult { Full = full, Size = s.Size };
        if (!full) { Carver.Sample(s, r, report, cell, ct); return r; }
        var found = Carver.Run(s, report, cell, ct, rest);
        (r.Read, r.Data, r.BadBytes, r.Files, r.Stopped) = (found.Read, found.DataBytes, found.BadBytes, found.Files.Count, found.Stopped);
        r.Test = found.TestBytes; r.Partitions = found.NtfsMft.Count + found.ExFat.Count + found.Fat32.Count;
        r.Groups = found.Files.GroupBy(f => f.Group).ToDictionary(g => g.Key, g => g.Count());
        return r;
    }

    /// <summary>O último zeramento completo que passou, com o que foi verificado depois dele. Só isso vira certificado.</summary>
    public static (Report Erased, LeftoverResult? After)? Proof(IEnumerable<Report> list)
    {
        var all = list.ToList();
        if (all.Where(Certifies).MaxBy(r => r.Erase!.When) is not { } done) return null;
        return (done, all.Select(r => r.Leftover).Where(l => l is not null && l.When > done.Erase!.When).MaxBy(l => l!.When));
    }

    public static bool Certifies(Report r) => HistoryStore.KeyOf(r) is not null && r.Erase is { Passed: true, Quick: false, Stopped: false } e && e.Size > 0 && e.Erased == e.Size;
}
