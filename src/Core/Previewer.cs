using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace PoolDiskAudit.Core;

/// <summary>Tira só o texto do começo de um documento, pra mostrar antes de salvar. Não executa nada do arquivo.</summary>
public static partial class Previewer
{
    private const int MaxChars = 20_000, MaxPart = 8 << 20;
    private static readonly string[] Plain = ["txt", "csv", "log", "md", "ini", "srt", "json", "xml"], Office = ["docx", "xlsx", "pptx", "odt", "ods", "odp"];
    private static string Ext(string name) => Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
    public static bool IsText(string name) => Plain.Contains(Ext(name)) || Office.Contains(Ext(name));

    [GeneratedRegex(@"^(word/document|xl/sharedStrings|ppt/slides/slide(\d+)|content)\.xml$")] private static partial Regex Useful();

    /// <summary>Nulo se o arquivo não abre, o que costuma ser sinal de estrago.</summary>
    public static string? Text(byte[] data, string name)
    {
        var text = Office.Contains(Ext(name)) ? Zipped(data) : Decode(data);
        if (text is null) return null;
        text = text.Trim();
        return text.Length > MaxChars ? text[..MaxChars] + "\n\n(continua)" : text;
    }

    private static string? Decode(byte[] d)
    {
        var cut = Math.Min(d.Length, MaxChars * 4);
        if (d is [0xFF, 0xFE, ..]) return Encoding.Unicode.GetString(d, 2, cut / 2 * 2 - 2);
        if (d is [0xFE, 0xFF, ..]) return Encoding.BigEndianUnicode.GetString(d, 2, cut / 2 * 2 - 2);
        if (d.AsSpan(0, cut).Count((byte)0) > cut / 100) return null; // texto não tem zeros
        var from = d is [0xEF, 0xBB, 0xBF, ..] ? 3 : 0;
        var end = cut; while (end < d.Length && end > from && (d[end] & 0xC0) == 0x80) end--; // não corta uma letra no meio
        try { return new UTF8Encoding(false, true).GetString(d, from, end - from); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(d, from, end - from); }
    }

    private static string? Zipped(byte[] data)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
            var text = new StringBuilder(); var found = false;
            foreach (var part in zip.Entries.Select(e => (Entry: e, Match: Useful().Match(e.FullName))).Where(p => p.Match.Success)
                .OrderBy(p => p.Match.Groups[2].Success ? int.Parse(p.Match.Groups[2].Value.PadLeft(1, '0')[..Math.Min(6, p.Match.Groups[2].Length)]) : 0))
            {
                found = true;
                using var stream = part.Entry.Open(); // o limite é do XmlReader: o tamanho escrito no zip pode mentir
                using var xml = XmlReader.Create(stream, new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxPart });
                while (text.Length <= MaxChars && Next(xml))
                    if (xml.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace) text.Append(xml.Value);
                    else if (xml.NodeType == XmlNodeType.EndElement && xml.LocalName is "p" or "h" or "si") text.Append('\n');
                    else if (xml.NodeType == XmlNodeType.Element && xml.LocalName is "tab" or "br" or "s") text.Append(' ');
                text.Append('\n');
                if (text.Length > MaxChars) break;
            }
            return found ? text.ToString() : null;
        }
        catch (Exception e) when (e is InvalidDataException or XmlException or IOException or NotSupportedException or ArgumentException) { return null; }
        // Documento enorme passa do limite: mostra o que já leu.
        static bool Next(XmlReader x) { try { return x.Read(); } catch (XmlException) when (x.Depth > 0 && x.ReadState == ReadState.Interactive) { return false; } }
    }
}
