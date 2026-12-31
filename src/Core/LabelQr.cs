using System.Globalization;
using System.Text;
using QRCoder;

namespace PoolDiskAudit.Core;

/// <summary>QR code da etiqueta. É só texto: abre em qualquer celular, sem internet, e nada fica guardado em site nenhum.</summary>
public static class LabelQr
{
    /// <summary>Curto e sem acento, pra os quadradinhos saírem grandes o bastante numa impressora térmica.</summary>
    public static string Text(Report r, string? nick)
    {
        var s = r.Smart;
        var kind = r.Disk.Kind switch { DiskKind.Hdd => "HDD", DiskKind.Ssd => "SSD", DiskKind.Nvme => "NVMe", DiskKind.Flash => "Pendrive", _ => "Disco" };
        var size = r.Disk.Size >= 1e12 ? $"{r.Disk.Size / 1e12:0.#} TB" : $"{r.Disk.Size / 1e9:0} GB";
        string?[] lines =
        [
            r.Verdict.Level == Level.Ruim ? "NAO USAR" : null, nick, $"{s?.Model ?? r.Disk.Model} {kind} {size}", $"SN {s?.Serial ?? (r.Disk.OwnSerial ? r.Disk.Serial : "nao lido")}",
            r.Audit is { } audit ? $"AUDITORIA FULL: {audit.Title}" : null,
            r.Verdict.Headline + (r.Verdict.Score is { } score ? $", nota {score}" : "") + (r.Verdict.LifePercent is { } life ? $", vida {life}%" : ""),
            s?.Hours is { } h ? $"{h} h ligado" : null, $"PoolDisk Audit {r.When:dd/MM/yyyy}"
        ];
        return Plain(string.Join('\n', lines.Where(l => !string.IsNullOrWhiteSpace(l))));
    }

    private static string Plain(string text) => new(text.Normalize(NormalizationForm.FormD)
        .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).Select(c => c is '\n' or >= ' ' and <= '~' ? c : '?').ToArray());

    /// <summary>Uma linha por fileira, 1 = preto. Já vem com a margem branca que o leitor precisa.</summary>
    public static string[] Matrix(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.L);
        return data.ModuleMatrix.Select(row => new string(row.Cast<bool>().Select(b => b ? '1' : '0').ToArray())).ToArray();
    }
}
