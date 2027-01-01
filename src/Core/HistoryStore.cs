using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PoolDiskAudit.Core;

public static class AppJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
}

/// <summary>Uma linha do histórico, já resumida pra mostrar na tela e no PDF.</summary>
public sealed record HistoryRow(DateTime When, Level Level, int? Score, int? Life, long? Reallocated, long? Pending, long? Hours, double? Read, double? Write, bool Certificate = false);
public sealed record HistoryDisk(string Key, string Model, string Serial, long Size, List<HistoryRow> Rows);

/// <summary>Guarda as análises em um arquivo por disco, só neste PC.</summary>
public sealed partial class HistoryStore(string folder)
{
    private readonly Lock _lock = new();

    /// <summary>Só vale o serial lido pelo SMART: sem SMART, o serial pode ser do adaptador e misturaria discos diferentes.</summary>
    public static string? KeyOf(Report r) => r.Disk is { OwnSerial: true } d ? KeyOf(d.Model, d.Serial) : KeyOf(r.Smart?.Model, r.Smart?.Serial);
    public static string? KeyOf(string? model, string? serial) => !IsReal(serial) ? null : Clean($"{model}_{serial}");

    /// <summary>Disco barato às vezes sai de fábrica com serial de enfeite, igual em todos. Aí o histórico de um cairia no outro.</summary>
    internal static bool IsReal(string? serial) => serial?.Trim() is { Length: >= 4 } s && s.Trim('0') is { Length: >= 2 } core && core.Distinct().Count() >= 2 && !"0123456789ABCDEF0123456789".Contains(s.ToUpperInvariant()) && !"1234567890123456789012345678901234567890".Contains(s);
    public static string Clean(string text) => Unsafe().Replace(text.Trim(), "_");

    /// <summary>Salva a análise. Se for a mesma (mesmo horário), atualiza em vez de repetir.</summary>
    public void Save(Report report)
    {
        if (KeyOf(report) is not { } key) return;
        lock (_lock)
        {
            var list = Load(key);
            list.RemoveAll(r => r.When == report.When);
            list.Add(report);
            list.Sort((a, b) => a.When.CompareTo(b.When));
            Directory.CreateDirectory(folder);
            var path = PathOf(key);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(list, AppJson.Options));
            File.Move(path + ".tmp", path, true); // troca de uma vez, pra não perder tudo se faltar luz
        }
    }

    public List<Report> Load(string key)
    {
        lock (_lock)
        {
            var path = PathOf(key);
            if (!File.Exists(path)) return [];
            try { var list = JsonSerializer.Deserialize<List<Report>>(File.ReadAllText(path), AppJson.Options) ?? []; foreach (var r in list) BlockCheck.Tidy(r); return list; }
            catch (JsonException)
            {
                File.Move(path, $"{path}.{DateTime.Now:yyyyMMddHHmmss}.danificado"); // guarda o arquivo ruim em vez de apagar
                return [];
            }
        }
    }

    /// <summary>
    /// A última análise deste mesmo disco, pra não pedir de novo só porque o app fechou. O Windows informa modelo, serial e tamanho sem ler o disco.
    /// Por USB não vale: o serial pode ser do adaptador, e o disco dentro dele pode ser outro.
    /// </summary>
    public Report? Last(DiskInfo disk)
    {
        if (disk.Flash || disk.Bus is not ("SATA" or "NVMe" or "SAS") || !IsReal(disk.Serial) || disk.Serial.Where(char.IsLetterOrDigit).Distinct().Count() < 4 || !Directory.Exists(folder)) return null; // NVMe barato repete um número quase todo zerado
        var found = Directory.EnumerateFiles(folder, "*.json").Select(f => Load(Path.GetFileNameWithoutExtension(f)))
            .Select(list => list.LastOrDefault(r => r.Disk.Bus == disk.Bus && DiskDetector.Matches(disk, r.Disk.Model, r.Disk.Serial, r.Disk.Size))).OfType<Report>().Take(2).ToList();
        if (found is not [var last] || last.When > DateTime.Now) return null; // dois discos com a mesma identidade: melhor não chutar
        last.Disk = disk with { Kind = last.Disk.Kind, Copy = null };
        return last;
    }

    public List<Report> Same(string model, string? except) => !Directory.Exists(folder) ? [] :
        [.. Directory.EnumerateFiles(folder, Clean(model) + "_*.json").Select(f => Path.GetFileNameWithoutExtension(f)).Where(k => k != except).Take(20).SelectMany(Load).Where(r => r.Smart?.Model == model)];

    /// <summary>As análises dos outros discos, pra saber quem passou ou falhou na mesma entrada do PC.</summary>
    public List<Report> Others(string? key) => !Directory.Exists(folder) ? [] : [.. Directory.EnumerateFiles(folder, "*.json").Select(f => Path.GetFileNameWithoutExtension(f)).Where(k => k != key).SelectMany(Load)];

    public List<HistoryDisk> All()
    {
        if (!Directory.Exists(folder)) return [];
        var disks = new List<HistoryDisk>();
        foreach (var file in Directory.GetFiles(folder, "*.json"))
        {
            var key = Path.GetFileNameWithoutExtension(file);
            if (Load(key) is not { Count: > 0 } list) continue;
            var last = list[^1];
            disks.Add(new(key, last.Smart?.Model ?? last.Disk.Model, last.Smart?.Serial ?? last.Disk.Serial, last.Disk.Size, Rows(list)));
        }
        return disks.OrderByDescending(d => d.Rows[0].When).ToList();
    }

    /// <summary>Mais novo primeiro.</summary>
    public static List<HistoryRow> Rows(IEnumerable<Report> list) => list.OrderByDescending(r => r.When).Select(r => new HistoryRow(
        r.When, r.Verdict.Level, r.Verdict.Score, r.Verdict.LifePercent, r.Smart?.Reallocated, r.Smart?.Pending, r.Smart?.Hours,
        r.Speed.Where(p => p.Real(r.Disk.Kind)).Select(p => (double?)p.Mbps).Max(), r.WriteMbps, Leftovers.Certifies(r))).ToList();

    /// <summary>Diz o que mudou de uma análise pra outra.</summary>
    public static List<Reason> Compare(Report before, Report now)
    {
        var changes = new List<Reason>();
        var since = $"Desde {before.When:dd/MM/yyyy HH:mm}";
        void Up(long? a, long? b, Level level, string what)
        {
            if (a is not null && b > a) changes.Add(new(level, $"+{b - a:N0} {what}", $"{since}: foi de {a:N0} pra {b:N0}."));
        }
        if (before.Smart is { } x && now.Smart is { } y)
        {
            Up(x.Reallocated, y.Reallocated, now.Disk.Kind == DiskKind.Hdd ? Level.Ruim : Level.Cuidado, now.Disk.Kind == DiskKind.Hdd ? "setores remapeados" : "blocos trocados");
            Up(x.Pending, y.Pending, Level.Ruim, "setores instáveis");
            Up(x.Uncorrectable, y.Uncorrectable, Level.Ruim, "setores sem correção");
            Up(x.ReportedErrors, y.ReportedErrors, Level.Ruim, "erros de leitura sem correção");
            Up(x.MediaErrors, y.MediaErrors, Level.Ruim, "erros de integridade");
            Up(x.CrcErrors, y.CrcErrors, Level.Cuidado, "erros de comunicação (cabo ou adaptador)");
            Up(x.WearPercent, y.WearPercent, Level.Bom, "ponto(s) de desgaste");
            if (y.Pending < x.Pending)
                changes.Add(new(Level.Bom, $"{x.Pending - y.Pending:N0} setores instáveis a menos", $"{since}: foram relidos ou trocados pela reserva."));
        }
        if (before.Surface?.Bad is { } b0 && now.Surface?.Bad is { } b1 && b1 > b0)
            changes.Add(new(Level.Ruim, "Mais falhas na superfície", $"{since}: foi de {b0} pra {b1}."));
        if (!changes.Any(c => c.Level != Level.Bom))
            changes.Insert(0, new(Level.Bom, "Não piorou", $"{since}, os indicadores de defeito não subiram."));
        return changes.OrderByDescending(c => c.Level).ToList();
    }

    /// <summary>
    /// Quando foi o último teste do disco inteiro que passou: zeramento completo ou leitura completa. Deixa de valer se apareceu defeito novo depois dele.
    /// O modo rápido não conta, porque não grava o disco todo.
    /// </summary>
    public static DateTime? Proven(IEnumerable<Report> list, Report now)
    {
        static bool Whole(Report r, long size) => r.FullRead is { Clean: true } f && f.Size == size
            || r.Erase is { Passed: true, Quick: false, Stopped: false } e && e.Erased == e.Size && e.Size == size;
        var full = list.Append(now).Where(r => r.When <= now.When && Whole(r, now.Disk.Size)).MaxBy(r => r.When);
        return full is null || Compare(full, now).Any(c => c.Level == Level.Ruim) ? null : full.When;
    }

    private string PathOf(string key) => Path.Combine(folder, Clean(key) + ".json");

    [GeneratedRegex(@"[^A-Za-z0-9_-]+")] private static partial Regex Unsafe();
}
