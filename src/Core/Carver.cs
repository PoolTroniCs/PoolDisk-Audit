using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static PoolDiskAudit.Core.RawSource;

namespace PoolDiskAudit.Core;

public sealed record Found(string Group, string Ext, long At, long Size) : IContent
{
    [JsonIgnore] public long Start => At;
    public string? Doubt(RawSource s, string name) => Ext switch { "avi" or "wav" or "webp" => Carver.WholeRiff(s, At, Size), "7z" => Carver.WholeSeven(s, At), "mkv" or "webm" => false, _ => true } ? null : "Achei o começo certo, mas não deu pra conferir o resto: se o arquivo estava em pedaços, ele não abre inteiro";
    public long CopyTo(RawSource s, Sink write, CancellationToken ct)
    {
        var buffer = new byte[1 << 20]; long bad = 0;
        for (long done = 0; done < Size;)
        {
            ct.ThrowIfCancellationRequested();
            var n = (int)Math.Min(buffer.Length, Size - done);
            bad += s.Read(At + done, buffer.AsSpan(0, n)); write(buffer.AsSpan(0, n)); done += n;
        }
        return bad;
    }
}

/// <summary>O resultado da busca. Também serve pra guardar onde ela parou e continuar depois.</summary>
public sealed class CarveResult
{
    public long Size { get; set; }
    public DateTime When { get; set; } = DateTime.Now;
    public List<Found> Files { get; set; } = [];
    /// <summary>Partições NTFS, exFAT e FAT32 que apareceram no caminho.</summary>
    public List<long> NtfsMft { get; set; } = [];
    public List<long> ExFat { get; set; } = [];
    public List<long> Fat32 { get; set; } = [];
    public long BadBytes { get; set; }
    public long Read { get; set; }
    /// <summary>Quanto do disco tem dado diferente de zero, contado de 64 em 64 KB.</summary>
    public long DataBytes { get; set; }
    /// <summary>Dados que o próprio Teste rápido gravou: não são resto de arquivo.</summary>
    public long TestBytes { get; set; }
    /// <summary>Até onde vai o último arquivo achado: dentro dele não procura outro.</summary>
    public long Skip { get; set; }
    /// <summary>Uma letra por pedaço do desenho: o = tem dado, x = falhou, v = vazio, - = não lido.</summary>
    public string Map { get; set; } = new('-', Carver.Cells);
    [JsonIgnore] public bool Stopped { get; set; }
    [JsonIgnore] public bool Done => Size > 0 && (Read >= Size || Files.Count >= Carver.MaxFiles);
}

public sealed class ScanStore(string folder)
{
    private string PathOf(string key) => Path.Combine(folder, HistoryStore.Clean(key) + ".json");
    public void Save(string key, CarveResult state)
    {
        Directory.CreateDirectory(folder); var path = PathOf(key);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(state, AppJson.Options)); File.Move(path + ".tmp", path, true);
    }
    public CarveResult? Load(string key, long size)
    {
        try { return JsonSerializer.Deserialize<CarveResult>(File.ReadAllText(PathOf(key)), AppJson.Options) is { Read: > 0 } s && s.Size == size && s.Read <= size && s.Map.Length == Carver.Cells ? s : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
    public void Delete(string key) { try { File.Delete(PathOf(key)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
}

/// <summary>
/// Busca por tipo: lê o disco inteiro procurando o começo de arquivos conhecidos e segue a estrutura de cada um até o fim.
/// Só entra o que fecha certinho. Arquivo dividido em pedaços pelo disco normalmente não fecha, e fica de fora.
/// </summary>
public static class Carver
{
    public const int MaxFiles = 200_000, Cells = 400; private const int MinImage = 10 << 10;

    public static CarveResult Run(RawSource s, Action<Live> report, Action<int, string> cell, CancellationToken ct, HeatPause? rest = null, CarveResult? state = null, Action<CarveResult>? save = null)
    {
        var result = state ?? new CarveResult { Size = s.Size }; result.Stopped = false;
        var meter = new Meter(report, "Buscando arquivos", s.Size, 0, 100, 0, result.Read) { Platter = s.Platter };
        var resumed = result.Read; var map = result.Map.ToCharArray(); var saved = Environment.TickCount64;
        for (var i = 0; i < Cells; i++) if (map[i] != '-') cell(i, map[i] == 'x' ? "bad" : map[i] == 'o' ? "ok" : "skip");
        var block = new byte[4 << 20]; long skip = result.Skip; int current = (int)Math.Min(Cells - 1, (double)result.Read / s.Size * Cells); bool bad = map[current] == 'x', data = map[current] == 'o';
        void Mark() { map[current] = bad ? 'x' : data ? 'o' : 'v'; cell(current, bad ? "bad" : data ? "ok" : "skip"); }
        void Keep() { if (result.Read > resumed) map[current] = bad ? 'x' : data ? 'o' : 'v'; (result.Map, result.Skip, result.When) = (new(map), skip, DateTime.Now); save?.Invoke(result); saved = Environment.TickCount64; }
        // Parou no meio de um bloco: volta pro começo dele, senão os arquivos desse pedaço viriam repetidos ao continuar.
        Action undo = () => { };
        try
        {
            for (long at = result.Read; at < s.Size && result.Files.Count < MaxFiles; at += block.Length)
            {
                if (rest is not null) meter.Skip(rest.Wait(ct));
                ct.ThrowIfCancellationRequested();
                if (Environment.TickCount64 - saved > 60_000) Keep();
                var index = (int)Math.Min(Cells - 1, (double)at / s.Size * Cells);
                if (index != current) { Mark(); (current, bad, data) = (index, false, false); }
                var n = (int)Math.Min(block.Length, s.Size - at); var d = block.AsSpan(0, n);
                var (files, mft, ex, fat, had, lostSoFar, skipped, wasBad, wasData) = (result.Files.Count, result.NtfsMft.Count, result.ExFat.Count, result.Fat32.Count, result.DataBytes, result.BadBytes, skip, bad, data);
                undo = () =>
                {
                    result.Files.RemoveRange(files, result.Files.Count - files); result.NtfsMft.RemoveRange(mft, result.NtfsMft.Count - mft);
                    result.ExFat.RemoveRange(ex, result.ExFat.Count - ex); result.Fat32.RemoveRange(fat, result.Fat32.Count - fat);
                    (result.DataBytes, result.BadBytes, skip, bad, data) = (had, lostSoFar, skipped, wasBad, wasData);
                };
                var lost = s.Read(at, d); result.BadBytes += lost; bad |= lost > 0; long mine = 0;
                if (d.ContainsAnyExcept((byte)0))
                {
                    ulong ours = 0; // um bit por pedaço de 64 KB que só tem dado de teste do app
                    for (var i = 0; i < n; i += 64 << 10)
                    {
                        var piece = d.Slice(i, Math.Min(64 << 10, n - i));
                        if (BlockCheck.Ours(piece, at + i)) { ours |= 1UL << (i >> 16); mine += piece.Length; }
                        else if (piece.ContainsAnyExcept((byte)0)) { data = true; result.DataBytes += piece.Length; }
                    }
                    for (var i = 0; i + 512 <= n; i += 512)
                    {
                        if ((ours >> (i >> 16) & 1) != 0) { i += (64 << 10) - 512; continue; }
                        if (d[i] == 0 && U32(d, i) == 0 && U32(d, i + 4) == 0) continue;
                        if (d[i] == 'F' && U32(d, i) == 0x454C4946) { if (IsMft(d.Slice(i, 512))) result.NtfsMft.Add(at + i); continue; }
                        if (d[i] == 0xEB && d.Slice(i + 3, 8).SequenceEqual("EXFAT   "u8)) { result.ExFat.Add(at + i); continue; }
                        if (d[i] is 0xEB or 0xE9 && Fat32.IsBoot(d.Slice(i, 512))) { result.Fat32.Add(at + i); continue; }
                        if (at + i < skip || Sniff(d.Slice(i, 16)) is not { } kind) continue;
                        if (Measure(s, at + i, kind) is not { } f || f.At + f.Size > s.Size) continue;
                        if (f.Group == "Fotos" && f.Size < MinImage) { skip = f.At + f.Size; continue; } // miniatura e ícone
                        result.Files.Add(f); skip = f.At + f.Size;
                    }
                }
                undo = () => { }; result.TestBytes += mine; result.Read = at + n; meter.Tick(at + n);
            }
            if (result.Read > resumed) Mark(); // busca pronta reaberta não leu nada agora
        }
        catch (OperationCanceledException) { undo(); result.Stopped = true; } // o que já achou continua valendo
        Keep();
        return result;
    }

    /// <summary>Confere se os arquivos de uma busca guardada ainda estão no lugar. Se o disco foi usado, ela não serve mais.</summary>
    public static bool StillThere(RawSource s, CarveResult state)
    {
        const int look = 20; int seen = 0, good = 0; var step = Math.Max(1, state.Files.Count / look); var head = new byte[16];
        for (var i = 0; i < state.Files.Count; i += step) { seen++; var f = state.Files[i]; if (s.Get(f.At, head) && Sniff(head) is { } kind && Measure(s, f.At, kind)?.Size == f.Size) good++; }
        return good * 2 >= seen;
    }

    /// <summary>Verificação rápida: pontos espalhados, vendo se tem dado e começo de arquivo.</summary>
    public static void Sample(RawSource s, LeftoverResult r, Action<Live> report, Action<int, string> cell, CancellationToken ct)
    {
        const int size = 64 << 10; var d = new byte[size]; var points = (int)Math.Clamp(s.Size / size, 1, Leftovers.Points); var random = new Random();
        var meter = new Meter(report, "Procurando restos", (long)points * size, 0, 100) { Platter = s.Platter }; bool bad = false, data = false; var current = 0; var part = (double)s.Size / points;
        try
        {
            for (var i = 0; i < points; i++)
            {
                ct.ThrowIfCancellationRequested();
                var index = (int)((long)i * Cells / points); if (index != current) { cell(current, bad ? "bad" : data ? "ok" : "skip"); (current, bad, data) = (index, false, false); }
                // As pontas sempre entram: é onde fica a tabela de partições e a cópia dela.
                var at = i == 0 ? 0 : i == points - 1 ? s.Size - size : (long)(part * i + random.NextDouble() * Math.Max(0, part - size)); at = Math.Clamp(at, 0, Math.Max(0, s.Size - size)) / Align * Align;
                var lost = s.Read(at, d); r.BadBytes += lost; bad |= lost > 0; r.Read += size;
                if (BlockCheck.Ours(d, at)) r.Test += size;
                else if (d.AsSpan().ContainsAnyExcept((byte)0))
                {
                    data = true; r.Data += size;
                    for (var j = 0; j + 512 <= size; j += 512)
                    {
                        if (d[j] == 0 && U32(d, j) == 0 && U32(d, j + 4) == 0) continue;
                        if (d.AsSpan(j + 3, 8).SequenceEqual("NTFS    "u8) || d.AsSpan(j + 3, 8).SequenceEqual("EXFAT   "u8) || d[j] is 0xEB or 0xE9 && Fat32.IsBoot(d.AsSpan(j, 512))) { r.Partitions++; continue; }
                        if (Sniff(d.AsSpan(j, 16)) is not { } kind || Measure(s, at + j, kind) is not { } f) continue;
                        r.Files++; r.Groups[f.Group] = r.Groups.GetValueOrDefault(f.Group) + 1;
                    }
                }
                meter.Tick(r.Read);
            }
            cell(current, bad ? "bad" : data ? "ok" : "skip");
        }
        catch (OperationCanceledException) { r.Stopped = true; }
    }

    private static bool IsMft(ReadOnlySpan<byte> r) => U16(r, 4) < 80 && r.IndexOf("$\0M\0F\0T\0"u8) > 0 && r.IndexOf("$\0M\0F\0T\0M\0"u8) < 0;

    private enum Kind { Jpeg, Png, Gif, Riff, Mp4, Pdf, Zip, Seven, Ole, Mp3, Mkv }
    private static Kind? Sniff(ReadOnlySpan<byte> d) => d[0] switch
    {
        0xFF when d[1] == 0xD8 && d[2] == 0xFF && d[3] >= 0xC0 => Kind.Jpeg,
        0x89 when U32(d, 0) == 0x474E5089 && U32(d, 4) == 0x0A1A0A0D => Kind.Png,
        (byte)'G' when d.StartsWith("GIF89a"u8) || d.StartsWith("GIF87a"u8) => Kind.Gif,
        (byte)'R' when d.StartsWith("RIFF"u8) => Kind.Riff,
        (byte)'%' when d.StartsWith("%PDF-"u8) => Kind.Pdf,
        (byte)'P' when U32(d, 0) == 0x04034B50 => Kind.Zip,
        (byte)'7' when U32(d, 0) == 0xAFBC7A37 && U16(d, 4) == 0x1C27 => Kind.Seven,
        0xD0 when U32(d, 0) == 0xE011CFD0 && U32(d, 4) == 0xE11AB1A1 => Kind.Ole,
        (byte)'I' when d.StartsWith("ID3"u8) => Kind.Mp3,
        0x1A when U32(d, 0) == 0xA3DF451A => Kind.Mkv,
        _ => d.Slice(4, 4).SequenceEqual("ftyp"u8) ? Kind.Mp4 : null
    };

    private static Found? Measure(RawSource s, long at, Kind kind)
    {
        var (group, ext, size) = kind switch
        {
            Kind.Jpeg => ("Fotos", "jpg", Jpeg(s, at)), Kind.Png => ("Fotos", "png", Png(s, at)), Kind.Gif => ("Fotos", "gif", Gif(s, at)),
            Kind.Riff => Riff(s, at), Kind.Mp4 => Mp4(s, at), Kind.Pdf => ("Documentos", "pdf", Pdf(s, at)), Kind.Zip => Zip(s, at),
            Kind.Seven => ("Compactados", "7z", Seven(s, at)), Kind.Ole => Ole(s, at), Kind.Mp3 => ("Músicas", "mp3", Mp3(s, at)), _ => Mkv(s, at)
        };
        return size > 0 ? new(group, ext, at, size) : null;
    }

    private static int Be16(ReadOnlySpan<byte> d) => BinaryPrimitives.ReadUInt16BigEndian(d);
    private static long Be32(ReadOnlySpan<byte> d) => BinaryPrimitives.ReadUInt32BigEndian(d);

    private static long Jpeg(RawSource s, long at)
    {
        long p = 2; Span<byte> h = stackalloc byte[4]; var frame = false;
        for (var i = 0; i < 5000; i++)
        {
            if (!s.Get(at + p, h) || h[0] != 0xFF) return 0;
            if (h[1] == 0xFF) { p++; continue; }
            if (h[1] == 0xD9) return frame ? p + 2 : 0;
            if (h[1] is 1 or >= 0xD0 and <= 0xD7) { p += 2; continue; }
            if (h[1] < 0xC0 || h[1] == 0xD8 || Be16(h[2..]) < 2) return 0;
            if (h[1] is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC)) frame = true;
            var scan = h[1] == 0xDA; p += 2 + Be16(h[2..]);
            if (scan && (p = Marker(s, at, p)) < 0) return 0;
        }
        return 0;
    }

    private static long Marker(RawSource s, long at, long p)
    {
        var d = new byte[64 << 10];
        for (var end = p + (100 << 20); p < end; p += d.Length - 1)
        {
            s.Read(at + p, d);
            for (var i = 0; (i = Next(d, i)) >= 0; i++) if (d[i + 1] is not (0 or 0xFF or >= 0xD0 and <= 0xD7)) return p + i;
            if (!d.AsSpan().ContainsAnyExcept((byte)0)) return -1; // caiu em área vazia
        }
        return -1;
        static int Next(byte[] d, int i) { var n = d.AsSpan(i, d.Length - 1 - i).IndexOf((byte)0xFF); return n < 0 ? -1 : i + n; }
    }

    private static long Png(RawSource s, long at)
    {
        long p = 8; Span<byte> h = stackalloc byte[8];
        for (var i = 0; i < 100_000 && s.Get(at + p, h); i++)
        {
            var type = h[4..]; var size = Be32(h);
            if (i == 0 && !type.SequenceEqual("IHDR"u8) || size > 1L << 30) return 0;
            foreach (var c in type) if (!char.IsAsciiLetter((char)c)) return 0;
            p += 12 + size; if (type.SequenceEqual("IEND"u8)) return p;
        }
        return 0;
    }

    private static long Gif(RawSource s, long at)
    {
        Span<byte> h = stackalloc byte[13]; if (!s.Get(at, h)) return 0;
        long p = 13 + ((h[10] & 0x80) != 0 ? 3 << ((h[10] & 7) + 1) : 0); var one = h[..1]; var box = h[..10];
        for (var i = 0; i < 100_000 && s.Get(at + p, one); i++)
        {
            if (one[0] == 0x3B) return p + 1;
            if (one[0] == 0x21) p += 2;
            else if (one[0] == 0x2C && s.Get(at + p, box)) p += 11 + ((box[9] & 0x80) != 0 ? 3 << ((box[9] & 7) + 1) : 0);
            else return 0;
            do { if (!s.Get(at + p, one)) return 0; p += 1 + one[0]; } while (one[0] != 0);
        }
        return 0;
    }

    private static (string, string, long) Riff(RawSource s, long at)
    {
        Span<byte> h = stackalloc byte[16]; if (!s.Get(at, h)) return default;
        var size = U32(h, 4) + 8L; foreach (var c in h[12..]) if (c is < 32 or > 126) return default;
        return Encoding.ASCII.GetString(h.Slice(8, 4)) switch { "WEBP" => ("Fotos", "webp", size), "AVI " => ("Vídeos", "avi", size), "WAVE" => ("Músicas", "wav", size), _ => default };
    }

    /// <summary>Anda de bloco em bloco até o fim. Se estava em pedaços, no meio aparece lixo.</summary>
    internal static bool WholeRiff(RawSource s, long at, long size)
    {
        Span<byte> h = stackalloc byte[8]; long p = 12; var n = 0;
        for (; p + 8 <= size && n < 100_000; n++) { if (!s.Get(at + p, h)) return false; foreach (var c in h[..4]) if (c is < 32 or > 126) return false; long body = U32(h, 4); p += 8 + body + (body & 1); }
        return n > 0 && p >= size - 8 && p <= size + 1;
    }
    /// <summary>O 7z guarda uma soma do índice, que fica no final.</summary>
    internal static bool WholeSeven(RawSource s, long at)
    {
        Span<byte> h = stackalloc byte[32]; if (!s.Get(at, h) || I64(h, 20) is <= 0 or > 64 << 20) return false; var d = new byte[I64(h, 20)]; if (!s.Get(at + 32 + I64(h, 12), d)) return false;
        var c = uint.MaxValue; foreach (var b in d) { c ^= b; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? c >> 1 ^ 0xEDB88320 : c >> 1; } return ~c == U32(h, 28);
    }

    private static (string, string, long) Mp4(RawSource s, long at)
    {
        long p = 0; Span<byte> h = stackalloc byte[16]; string brand = ""; bool index = false, media = false, meta = false;
        for (var i = 0; i < 100_000 && s.Get(at + p, h); i++)
        {
            var type = Encoding.ASCII.GetString(h.Slice(4, 4));
            if (type is not ("ftyp" or "moov" or "mdat" or "free" or "skip" or "wide" or "uuid" or "meta" or "moof" or "mfra" or "sidx" or "styp" or "udta")) break;
            var size = Be32(h); if (size == 1) size = BinaryPrimitives.ReadInt64BigEndian(h[8..]);
            if (size < 8 || at + p + size > s.Size) return default;
            if (i == 0) brand = Encoding.ASCII.GetString(h.Slice(8, 4));
            index |= type == "moov"; media |= type == "mdat"; meta |= type == "meta"; p += size;
        }
        if (brand is "heic" or "heix" or "mif1" or "avif") return meta ? ("Fotos", brand == "avif" ? "avif" : "heic", p) : default;
        if (!index || !media) return default; // sem o índice, o vídeo não abre
        return brand switch { "M4A " or "M4B " => ("Músicas", "m4a", p), "qt  " => ("Vídeos", "mov", p), _ => ("Vídeos", "mp4", p) };
    }

    private static long Find(RawSource s, long at, long from, long max, ReadOnlySpan<byte> what)
    {
        var d = new byte[256 << 10];
        for (var p = from; p < max && at + p < s.Size; p += d.Length - what.Length + 1)
        {
            s.Read(at + p, d); var i = d.AsSpan().IndexOf(what); if (i >= 0) return p + i;
            if (!d.AsSpan().ContainsAnyExcept((byte)0)) return -1;
        }
        return -1;
    }

    private static long Pdf(RawSource s, long at)
    {
        Span<byte> after = stackalloc byte[12];
        for (long p = 8, max = 100 << 20; (p = Find(s, at, p, max, "%%EOF"u8)) > 0;)
        {
            p += 5; if (at + p + after.Length > s.Size) return p;
            s.Read(at + p, after);
            var i = 0; while (i < 4 && after[i] is 13 or 10 or 32) i++;
            // Depois do fim pode vir uma atualização do mesmo PDF, que começa com um número.
            if (!char.IsAsciiDigit((char)after[i]) && !after[i..].StartsWith("xref"u8)) return p + Math.Min(i, 2);
        }
        return 0;
    }

    private static (string, string, long) Zip(RawSource s, long at)
    {
        long p = 0; Span<byte> h = stackalloc byte[46];
        while (s.Get(at + p, h[..30]) && U32(h, 0) == 0x04034B50)
        {
            if ((h[6] & 8) != 0 || U32(h, 18) == uint.MaxValue) break; // tamanho não informado
            p += 30L + U16(h, 26) + U16(h, 28) + U32(h, 18);
        }
        // O final diz onde começa o índice: só aceita se bater com a posição real.
        for (long from = p, max = p + (64 << 20); (from = Find(s, at, from, max, "PK\x05\x06"u8)) >= 0; from++)
        {
            if (!s.Get(at + from, h[..22])) return default;
            long list = U32(h, 12), start = U32(h, 16); if (start + list != from) continue;
            var size = from + 22 + U16(h, 20); var names = new byte[Math.Min(list, 1 << 20)]; s.Read(at + start, names);
            bool Has(ReadOnlySpan<byte> x) => names.AsSpan().IndexOf(x) >= 0;
            return Has("word/document"u8) ? ("Documentos", "docx", size) : Has("xl/workbook"u8) ? ("Documentos", "xlsx", size) : Has("ppt/presentation"u8) ? ("Documentos", "pptx", size)
                : Has("AndroidManifest.xml"u8) ? ("Compactados", "apk", size) : Has("content.xml"u8) && Has("mimetype"u8) ? ("Documentos", "odt", size) : ("Compactados", "zip", size);
        }
        return default;
    }

    private static long Seven(RawSource s, long at)
    {
        Span<byte> h = stackalloc byte[32]; if (!s.Get(at, h)) return 0;
        long next = I64(h, 12), size = I64(h, 20); return next >= 0 && size > 0 && next < s.Size && size < 1 << 30 ? 32 + next + size : 0;
    }

    private static (string, string, long) Ole(RawSource s, long at)
    {
        Span<byte> h = stackalloc byte[512]; if (!s.Get(at, h) || U16(h, 30) is not (9 or 12) || U32(h, 44) is 0 or > 100_000) return default;
        int sector = 1 << U16(h, 30); var folder = new byte[4096]; s.Read(at + (U32(h, 48) + 1L) * sector, folder);
        bool Has(string x) => folder.AsSpan().IndexOf(Encoding.Unicode.GetBytes(x)) >= 0;
        var ext = Has("WordDocument") ? "doc" : Has("Workbook") ? "xls" : Has("PowerPoint") ? "ppt" : null;
        return ext is null ? default : ("Documentos", ext, Math.Min(s.Size - at, (U32(h, 44) * (sector / 4L) + 1) * sector));
    }

    private static readonly int[] Rate1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0], Rate2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0], Hertz = [44100, 48000, 32000, 0];
    private static long Mp3(RawSource s, long at)
    {
        Span<byte> h = stackalloc byte[10]; if (!s.Get(at, h) || ((h[6] | h[7] | h[8] | h[9]) & 0x80) != 0) return 0;
        long p = 10 + (h[6] << 21 | h[7] << 14 | h[8] << 7 | h[9]); var frames = 0; var f = h[..4];
        for (; s.Get(at + p, f) && f[0] == 0xFF && (f[1] & 0xE6) == 0xE2; frames++)
        {
            int version = f[1] >> 3 & 3, hertz = Hertz[f[2] >> 2 & 3] >> (version == 3 ? 0 : version == 2 ? 1 : 2), rate = (version == 3 ? Rate1 : Rate2)[f[2] >> 4];
            if (version == 1 || hertz == 0 || rate == 0) break;
            p += (version == 3 ? 144000 : 72000) * rate / hertz + (f[2] >> 1 & 1);
        }
        return frames < 50 ? 0 : f[..3].SequenceEqual("TAG"u8) ? p + 128 : p;
    }

    private static (string, string, long) Mkv(RawSource s, long at)
    {
        Span<byte> h = stackalloc byte[64]; if (!s.Get(at, h)) return default;
        static (long Value, int Length) Number(ReadOnlySpan<byte> d)
        {
            var n = 1; while (n <= 8 && (d[0] & 0x80 >> (n - 1)) == 0) n++; if (n > 8) return (-1, 0);
            long v = d[0] & (0xFF >> n); for (var i = 1; i < n; i++) v = v << 8 | d[i];
            return (v == (1L << 7 * n) - 1 ? -1 : v, n);
        }
        var (head, a) = Number(h[4..]); if (head is < 0 or > 1000) return default;
        var ext = h.IndexOf("webm"u8) > 0 ? "webm" : "mkv"; long p = 4 + a + head;
        Span<byte> seg = stackalloc byte[12]; if (!s.Get(at + p, seg) || U32(seg, 0) != 0x67805318) return default;
        var (size, b) = Number(seg[4..]); return size <= 0 ? default : ("Vídeos", ext, p + 4 + b + size);
    }
}
