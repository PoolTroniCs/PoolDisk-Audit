namespace PoolDiskAudit.Core;

/// <summary>Uma linha da comparação. Better: -1 é o primeiro, 1 é o segundo, 0 é empate ou não se compara.</summary>
public sealed record CompareRow(string Name, string A, string B, int Better);
public sealed record CompareResult(List<CompareRow> Rows, string Title, string Text, int Winner);

public static class DiskCompare
{
    public static CompareResult Run(Report a, Report b, string nameA, string nameB)
    {
        var rows = new List<CompareRow>();
        // side: 1 = maior é melhor, -1 = menor é melhor, 0 = só informa
        void Row(string name, double? x, double? y, int side, Func<double, string> show, double slack = 0)
        {
            if (x is null && y is null) return;
            var better = side == 0 || x is null || y is null || Math.Abs(x.Value - y.Value) <= slack * Math.Max(Math.Abs(x.Value), Math.Abs(y.Value)) ? 0 : x > y == side > 0 ? -1 : 1;
            rows.Add(new(name, x is null ? "–" : show(x.Value), y is null ? "–" : show(y.Value), better));
        }
        static string N(double v) => v.ToString("N0"); static string Speed(double v) => $"{v:N0} MB/s"; static string Size(double v) => v >= 1e12 ? $"{v / 1e12:0.#} TB" : $"{v / 1e9:N0} GB";
        static string Kind(Report r) => r.Disk.Kind switch { DiskKind.Hdd => "HDD", DiskKind.Ssd => "SSD", DiskKind.Nvme => "NVMe", DiskKind.Flash => "Pendrive", _ => "Não sei" };
        static double? Read(Report r) => r.Speed.Count > 0 ? r.Speed.Average(p => p.Mbps) : null;
        static double? Write(Report r) => r.WriteMbps ?? (r.Erase is { Quick: false, WriteMbps: > 0 } e ? e.WriteMbps : null);
        static double? Errors(Report r) => r.Smart is { } s && (s.ReportedErrors ?? s.MediaErrors) is not null ? (s.ReportedErrors ?? 0) + (s.MediaErrors ?? 0) : null;
        var (la, lb) = (a.Verdict.Level, b.Verdict.Level); var known = la != Level.Desconhecido && lb != Level.Desconhecido;
        static string Name(Level l) => l switch { Level.Bom => "Bom", Level.Cuidado => "Cuidado", Level.Ruim => "Ruim", _ => "Sem dados" };

        rows.Add(new("Resultado", Name(la), Name(lb), !known || la == lb ? 0 : la < lb ? -1 : 1));
        Row("Nota de saúde", a.Verdict.Score, b.Verdict.Score, 1, N);
        Row("Vida restante", a.Verdict.LifePercent, b.Verdict.LifePercent, 1, v => $"{v:0}%");
        rows.Add(new("Tipo", Kind(a), Kind(b), 0));
        Row("Tamanho", a.Disk.Size, b.Disk.Size, 1, Size, .02);
        Row("Leitura média", Read(a), Read(b), 1, Speed, .1);
        Row("Gravação", Write(a), Write(b), 1, Speed, .1);
        Row("Tempo ligado", a.Smart?.Hours, b.Smart?.Hours, -1, v => N(v) + " h", .1);
        Row("Total gravado", a.Smart?.WrittenTb, b.Smart?.WrittenTb, 0, v => $"{v:N1} TB");
        Row("Setores remapeados", a.Smart?.Reallocated, b.Smart?.Reallocated, -1, N);
        Row("Setores instáveis", a.Smart?.Pending, b.Smart?.Pending, -1, N);
        Row("Erros de leitura", Errors(a), Errors(b), -1, N);
        Row("Erros de cabo", a.Smart?.CrcErrors, b.Smart?.CrcErrors, 0, N);
        rows.Add(new("Data da análise", $"{a.When:dd/MM/yyyy}", $"{b.When:dd/MM/yyyy}", 0));

        CompareResult Say(int winner, string title, string text)
        {
            var days = Math.Abs((a.When - b.When).TotalDays);
            return new(rows, title, text + (days > 30 ? $" As análises têm {days:0} dias de diferença: analise de novo o que está mais velho." : ""), winner);
        }
        if (!known) return Say(0, "Não dá pra escolher com segurança", "Falta a saúde (SMART) de um deles. Ligue direto na SATA e analise de novo.");
        if (la == Level.Ruim && lb == Level.Ruim) return Say(0, "Nenhum dos dois", "Os dois estão em vermelho. Não guarde nada importante neles.");
        var (sa, sb) = (a.Verdict.Score ?? 0, b.Verdict.Score ?? 0);
        if (la != lb || Math.Abs(sa - sb) >= 5)
        {
            var first = la != lb ? la < lb : sa > sb; var level = first ? la : lb;
            return Say(first ? -1 : 1, $"Eu usaria o {(first ? nameA : nameB)}", $"Está mais saudável: nota {(first ? sa : sb)} contra {(first ? sb : sa)}." + (level == Level.Bom ? "" : " Mesmo assim, ele pede cuidado: mantenha backup."));
        }
        if (Read(a) is { } ra && Read(b) is { } rb && Math.Max(ra, rb) > 1.2 * Math.Min(ra, rb))
            return Say(ra > rb ? -1 : 1, $"Empate na saúde, e o {(ra > rb ? nameA : nameB)} é mais rápido", "Use o mais rápido pro Windows e jogos, e o outro pra guardar arquivos.");
        return Say(0, "Empate", Read(a) is null || Read(b) is null ? "A saúde é parecida. Falta medir a velocidade de um deles pra desempatar." : "A saúde e a velocidade são parecidas. Escolha pelo tamanho.");
    }
}
