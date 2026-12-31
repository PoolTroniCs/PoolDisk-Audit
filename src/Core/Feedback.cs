using System.Text;
using System.Text.RegularExpressions;

namespace PoolDiskAudit.Core;

/// <summary>Monta o texto que o usuário vê antes de enviar. Nada sai do PC por aqui.</summary>
public static partial class Feedback
{
    public const string NewIssue = "https://github.com/PoolTroniCs/PoolDisk-Audit/issues/new";

    public static (string Title, string Body) Build(string version, DiskInfo? disk, Report? report, string? error, string? says)
    {
        var model = report?.Smart?.Model ?? disk?.Model;
        string[] secrets = [disk?.Serial ?? "", report?.Disk.Serial ?? "", report?.Smart?.Serial ?? ""]; // limpa antes de cortar: metade de um serial passaria
        var text = new StringBuilder();
        text.AppendLine($"**App:** {version}  ").AppendLine($"**Windows:** {Environment.OSVersion.Version}  ");
        if (disk is not null) text.AppendLine($"**Disco:** {model}, {disk.Size / 1e9:0} GB, {report?.Disk.Kind ?? disk.Kind}, {disk.Bus}  ");
        if (report?.Smart?.Firmware is { } fw) text.AppendLine($"**Firmware:** {fw}  ");
        if (says is null && error is not null) text.AppendLine().AppendLine("### Erro").AppendLine("```").AppendLine(Cut(Clean(error, secrets), 1800)).AppendLine("```");
        if (report is not null)
        {
            var v = report.Verdict;
            text.AppendLine().AppendLine("### Resultado").AppendLine($"App disse: **{v.Level}**, nota {v.Score?.ToString() ?? "sem nota"}  ");
            if (says is not null) text.AppendLine($"Pra mim é: **{says}**  ");
            foreach (var r in v.Reasons) text.AppendLine($"- {r.Title}");
            if (report.Surface is { } s) text.AppendLine($"- Superfície: {s.Tested}/{s.Planned} pontos, {s.Bad} falhas, {s.Slow} lentos");
            if (report.Thermal is { } h) text.AppendLine($"- Temperatura trabalhando: {h.Min} a {h.Max} °C, limite {h.Limit} °C");
            if (report.Capacity is { } c) text.AppendLine($"- Capacidade: {c.GoodBytes / 1e9:0} de {c.TestedBytes / 1e9:0} GB conferidos");
            if (says is not null && report.Smart is { Attributes.Count: > 0 } smart)
            {
                text.AppendLine().AppendLine("### SMART (id nome = bruto, valor/pior/limite)").AppendLine("```");
                var attributes = string.Join('\n', smart.Attributes.Select(a => a.Id > 0 ? $"{a.Id} {a.Name} = {a.Raw}, {a.Value}/{a.Worst}/{a.Threshold}" : $"{a.Name} = {a.Raw}"));
                text.AppendLine(Cut(Clean(attributes, secrets), 2500)).AppendLine("```");
            }
        }
        var title = says is not null ? $"[Veredito] {model}: app disse {report?.Verdict.Level}, é {says}" : $"[Erro] {Short((error ?? "sem detalhes").Split('\n')[0].Trim())}";
        return (Clean(title, secrets), Clean(text.ToString().Trim(), secrets));
    }

    /// <summary>Tira serial, caminhos, nome do usuário e nome do PC.</summary>
    public static string Clean(string text, params string[] secrets)
    {
        foreach (var s in secrets.Where(s => s.Trim().Length >= 3)) text = text.Replace(s.Trim(), "[serial]", StringComparison.OrdinalIgnoreCase);
        text = Paths().Replace(text, "[caminho]");
        foreach (var name in new[] { Environment.UserName, Environment.MachineName }.Where(n => n.Length >= 3))
            text = Regex.Replace(text, $@"(?<!\w){Regex.Escape(name)}(?!\w)", "[oculto]", RegexOptions.IgnoreCase);
        return text;
    }

    /// <summary>Endereço do GitHub já preenchido, ou null se o texto não couber.</summary>
    public static string? Url(string title, string body)
    {
        var url = $"{NewIssue}?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(body)}";
        return url.Length <= 7800 ? url : null;
    }

    private static string Short(string line) => line.Length <= 90 ? line : line[..89] + "…";
    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max] + "\n(cortado)";

    [GeneratedRegex(@"(?:\b[A-Za-z]:[\\/]|\\\\(?![.?]\\))[^\r\n""'<>|*?]*")] private static partial Regex Paths();
}
