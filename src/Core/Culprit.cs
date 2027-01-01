namespace PoolDiskAudit.Core;

/// <summary>De quem é a culpa das travadas: do disco ou da ligação dele com o PC (cabo, porta, energia).</summary>
public sealed class CulpritResult
{
    /// <summary>"disco", "ligacao" ou vazio quando ainda não dá pra dizer.</summary>
    public string Who { get; set; } = "";
    /// <summary>"suspeito", "provavel" ou "confirmado". Só confirma depois da troca, nunca com um teste só.</summary>
    public string Sure { get; set; } = "suspeito";
    public List<string> Disk { get; set; } = [];
    public List<string> Link { get; set; } = [];
    public string Next { get; set; } = "";
    /// <summary>Outro disco que passou limpo perto da data: a tela sugere ele na pergunta da troca.</summary>
    public string? Witness { get; set; }
    /// <summary>Ainda vale perguntar se a pessoa já trocou os cabos.</summary>
    public bool Ask { get; set; }
}

/// <summary>Junta os diagnósticos do disco com os de outros discos no mesmo lugar. Uma falha sozinha nunca separa cabo de disco: só a troca separa.</summary>
public static class Culprit
{
    public const string Trade = "Desligue o PC, ligue esse disco com outro cabo de dados, outra porta e outro cabo de energia, e repita o Teste rápido. Se tiver um disco bom, teste ele no lugar antigo.";

    public static bool Failed(QuickResult q) => q.Disconnected || q.Errors > 0 || q.Mismatches > 0 || q.CrcAdded > 0 || q.Stalls >= 3;

    public static CulpritResult? Of(Report now, IEnumerable<Report> past, IEnumerable<Report> others)
    {
        var all = past.Where(r => r.When < now.When && now.When - r.When < TimeSpan.FromDays(30)).Append(now).OrderBy(r => r.When).ToList();
        var tests = all.Where(r => r.Quick is not null).ToList(); var bad = tests.Where(r => Failed(r.Quick!)).ToList();
        if (bad.Count == 0) return null;
        var rest = others.Where(r => r.Quick is not null).ToList();
        var c = new CulpritResult(); var first = bad[0]; var last = bad[^1];
        static string Day(Report r) => r.When.ToString("dd/MM HH:mm");
        static bool SamePort(Report a, Report b) => a.Disk.Port is { } p && p == b.Disk.Port;
        static bool OtherPort(Report a, Report b) => a.Disk.Port is { } p && b.Disk.Port is { } q && p != q;

        var after = tests.Where(r => r.When > last.When).ToList();
        if (after.Count > 0) // depois da falha, só passou limpo
        {
            var changed = after.Any(r => OtherPort(r, last)) || all.Any(r => r.Swapped == true && r.When >= after[0].When);
            c.Who = changed ? "ligacao" : ""; c.Sure = changed && after.Count >= 2 ? "provavel" : "suspeito"; c.Ask = !changed;
            c.Link.Add($"Falhou em {Day(last)} e depois passou {(after.Count == 1 ? "1 vez" : after.Count + " vezes")}{(changed ? ", ligado em outro lugar" : "")}.");
            c.Disk.Add("Defeito que vai e volta também pode sumir por um tempo e voltar.");
            c.Next = after.Count >= 2 ? "Troque o cabo antigo e use com cópia de segurança por uns dias antes de confiar." : "Repita o Teste rápido de 10 minutos: passar uma vez só não prova que sarou.";
            return c;
        }

        // A troca que a pessoa contou vale pros testes que já existiam naquela hora.
        var told = all.Any(r => r.Swapped == true && bad.Count(b => b.When <= r.When) >= 2);
        var port = bad.Any(b => OtherPort(b, first)); var moved = told || port;
        var near = rest.Where(r => r.Quick is { Clean: true } tested && (tested.Ran >= 240 || tested is { Parts: not null, Regions: BlockCheck.Parts }) && bad.Any(b => (r.When - b.When).Duration() < TimeSpan.FromDays(7))).ToList();
        var good = near.Find(r => bad.Any(b => SamePort(b, r))); var goodTold = all.Any(r => r.GoodThere == true && r.When >= first.When);
        var sick = rest.Find(r => Failed(r.Quick!) && bad.Any(b => SamePort(b, r) && (r.When - b.When).Duration() < TimeSpan.FromDays(7)));
        c.Witness = (good ?? near.MaxBy(r => r.When)) is { } seen ? seen.Smart?.Model ?? seen.Disk.Model : null;

        var q = last.Quick!; var here = q.Again > 0 && q.Again >= q.Gone; var crc = bad.Any(b => b.Quick!.CrcAdded > 0);
        if (told) c.Disk.Add($"Falhou em {bad.Count} testes, mesmo com cabo de dados, porta e energia trocados.");
        else if (port) c.Disk.Add($"Falhou em {bad.Count} testes, em portas diferentes do PC.");
        if (good is not null || goodTold) c.Disk.Add($"Outro disco{(c.Witness is { } w ? $" ({w})" : "")} passou limpo no lugar onde este falhou.");
        if (here) c.Disk.Add("As falhas se repetem nos mesmos pontos do disco.");
        if (q.CrcAdded == 0 && last.Smart?.CrcErrors is 0) c.Disk.Add("Nenhum erro de comunicação no SMART, que costuma subir quando é o cabo.");
        if (crc) c.Link.Add("Subiram os erros de comunicação, que costumam ser do cabo.");
        if (sick is not null) c.Link.Add($"Outro disco ({sick.Smart?.Model ?? sick.Disk.Model}) também falhou nesse mesmo lugar.");
        if (!moved) c.Link.Add("Só foi testado com uma ligação: cabo, porta e energia ainda não foram descartados.");
        else if (!told) c.Link.Add("A porta mudou, mas não sei se o cabo de energia também.");

        var proof = good is not null || goodTold;
        if (sick is not null && !moved || crc && !moved) (c.Who, c.Sure) = ("ligacao", sick is not null ? "provavel" : "suspeito");
        else if (told && proof && !crc && sick is null) (c.Who, c.Sure) = ("disco", "confirmado");
        else if (moved || proof || here) (c.Who, c.Sure) = ("disco", "provavel");
        c.Ask = !told || !proof;
        c.Next = c.Sure == "confirmado" ? "Não precisa testar mais. Salve o que for importante e aposente esse disco."
            : c.Who == "disco" && told ? "Pra confirmar, teste um disco bom no lugar onde este falhava." : c.Who == "disco" && proof && !moved ? "Pra confirmar, ligue este com outro cabo, outra porta e outra energia, e repita o Teste rápido." : Trade;
        return c;
    }
}
