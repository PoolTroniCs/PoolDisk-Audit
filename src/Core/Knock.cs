using System.Text.RegularExpressions;

namespace PoolDiskAudit.Core;

/// <summary>Suspeita de batida de agulha. Strong: vários sinais juntos, ou estalo ouvido mais algum sinal do disco.</summary>
public sealed record KnockResult(bool Strong, List<string> Signs);

/// <summary>
/// O app não escuta o disco. Junta o que um HD com a cabeça de leitura falhando costuma deixar: demora pra girar, erro ao
/// posicionar a cabeça, travadas longas sem ninguém disputando e queda da conexão. Quem confirma é o ouvido da pessoa.
/// </summary>
public static partial class Knock
{
    /// <summary>A partir daqui a travada é longa: o disco pode estar tentando de novo várias vezes.</summary>
    public const double HangMs = 2000;
    /// <summary>Por quanto tempo vale a resposta de quem escutou o disco.</summary>
    private const int HeardDays = 90;

    public static KnockResult? Look(Report now, IEnumerable<Report> history)
    {
        if (now.Disk.Kind != DiskKind.Hdd) return null;
        var past = history.Where(r => r.When < now.When).OrderBy(r => r.When).ToList();
        var before = past.LastOrDefault(r => r.Smart is not null)?.Smart;
        var signs = new List<string>(); var points = 0;
        void Add(int cost, string text) { points += cost; signs.Add(text); }

        if (now.Smart is { } s)
        {
            if (Raw(s, 10, "Spin") is > 0 and var spin) Add(3, $"precisou tentar de novo pra começar a girar ({spin:N0}x)");
            if (Seeks(s) is > 0 and var seek)
            {
                var grew = before is not null && Seeks(before) is { } old && seek > old;
                if (grew) Add(2, $"mais erros ao posicionar a cabeça desde a última análise (agora {seek:N0})");
                else if (seek >= 100) Add(2, $"{seek:N0} erros ao posicionar a cabeça");
            }
            if (s.Attributes.Any(a => a.Id is 7 or 10 && (a.FailingNow || a.FailedBefore))) Add(3, "o indicador mecânico passou do limite do fabricante");
            if (before is not null && Raw(s, 188, "Timeout") > Raw(before, 188, "Timeout")) Add(1, "mais comandos sem resposta desde a última análise");
        }
        var hangs = (now.Erase?.Pace?.Hangs ?? 0) + (now.FullRead?.Pace?.Hangs ?? 0) + (now.Stability?.Hangs ?? 0);
        if (hangs >= 3) Add(hangs >= 10 ? 2 : 1, $"travou {hangs} vezes por mais de 2 segundos, sem outro programa disputando");
        if (now.Stability?.Disconnected == true) Add(1, "desconectou no teste de cabo e conexão");
        if (new[] { now.Erase?.Pace, now.FullRead?.Pace }.Any(p => p is { Resets: > 0, Mates.Count: 0 })) Add(1, "o Windows precisou destravar ele, sozinho na controladora");

        var heard = now.Heard ?? past.LastOrDefault(r => r.Heard is not null && now.When - r.When < TimeSpan.FromDays(HeardDays))?.Heard;
        if (heard == true) { points += 3; signs.Insert(0, "você ouviu estalo repetido"); }
        else if (heard == false) points--; // escutou e está quieto: alivia, mas não apaga os outros sinais
        return points < 2 ? null : new(points >= 5, signs);
    }

    private static long? Raw(SmartData s, int id, string name) =>
        s.Attributes.Find(a => a.Id == id && a.Name.Contains(name, StringComparison.OrdinalIgnoreCase)) is { } a && long.TryParse(Digits().Match(a.Raw).Value, out var v) ? v : null;
    private const long TooMany = 1_000_000; // ninguém tem tanto erro assim: é a contagem de movimentos, de Seagate vendido com outra marca

    /// <summary>
    /// Erros de posicionamento. A Seagate junta dois números num só: os erros ficam na parte alta, e o resto é quantas vezes a
    /// cabeça andou. Nas outras marcas o número já é o de erros.
    /// </summary>
    internal static long? Seeks(SmartData s) => Raw(s, 7, "Seek") is not { } raw ? null
        : s.Attributes.Find(a => a.Id == 7)!.Raw.Contains('/') ? raw // "erros/movimentos", já separado
        : s.Model is { } m && (Seagate().IsMatch(m) || m.Contains("Seagate", StringComparison.OrdinalIgnoreCase)) || raw > TooMany ? raw >> 32 : raw;

    [GeneratedRegex(@"^\d+")] private static partial Regex Digits();
    [GeneratedRegex(@"^ST\d")] private static partial Regex Seagate();
}
