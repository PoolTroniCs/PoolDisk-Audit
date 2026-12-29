using System.Text.Json;

namespace PoolDiskAudit.Core;

public sealed record WatchAlert(DateTime When, string Key, string Disk, Level Level, string Title, string Text);

public sealed class WatchSeen
{
    public DateTime When { get; set; }
    public required SmartData Smart { get; set; }
    public DiskKind Kind { get; set; }
    public bool Hot { get; set; }
}

public sealed class WatchState
{
    public bool On { get; set; }
    public DateTime? Last { get; set; }
    public Dictionary<string, WatchSeen> Seen { get; set; } = [];
    public List<WatchAlert> Alerts { get; set; } = [];
}

/// <summary>Compara a saúde de cada disco com a última vez que olhou. Cada problema é avisado uma vez só.</summary>
public static class Watchman
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(30);
    private const int MaxAlerts = 50;

    public static List<WatchAlert> Look(WatchState state, string key, string name, DiskInfo disk, SmartData now, DateTime when)
    {
        var kind = now.Kind != DiskKind.Desconhecido ? now.Kind : disk.Kind;
        var alerts = new List<WatchAlert>(); var before = state.Seen.GetValueOrDefault(key);
        Report Of(SmartData s, DateTime at) => new() { Disk = disk with { Kind = kind }, When = at, Smart = s, Verdict = Judge(s, kind) };
        var today = Of(now, when); var past = before is null ? null : Of(before.Smart, before.When);

        var worse = past is null ? [] : HistoryStore.Compare(past, today).Where(c => c.Level != Level.Bom).ToList();
        var level = today.Verdict.Level;
        if (level is Level.Cuidado or Level.Ruim && (past is null ? level == Level.Ruim : level > past.Verdict.Level))
        {
            var why = today.Verdict.Reasons[0];
            alerts.Add(new(when, key, name, level, level == Level.Ruim ? "Entrou em vermelho: salve seus arquivos" : "Entrou em amarelo: faça backup", $"{why.Title}. {why.Text}"));
        }
        else if (worse.Count > 0) alerts.Add(new(when, key, name, worse[0].Level, "Piorou: " + worse[0].Title, string.Join(" ", worse.Select(w => w.Text))));

        // Calor não estraga na hora: avisa quando passa do perigo, e só de novo depois que esfriar.
        var limit = VerdictEngine.HeatLimit(kind, now);
        var hot = before?.Hot == true ? now.Temperature is null || now.Temperature >= limit : now.Temperature >= limit + ThermalWatch.CriticalMargin;
        if (hot && before?.Hot != true) alerts.Add(new(when, key, name, Level.Cuidado, $"Muito quente: {now.Temperature} °C", "Veja a ventilação do PC. Se continuar assim, o disco pode falhar antes da hora."));

        state.Seen[key] = new() { When = when, Smart = now, Kind = kind, Hot = hot };
        state.Alerts.InsertRange(0, alerts);
        if (state.Alerts.Count > MaxAlerts) state.Alerts.RemoveRange(MaxAlerts, state.Alerts.Count - MaxAlerts);
        return alerts;
    }

    private static Verdict Judge(SmartData s, DiskKind kind)
    {
        var heat = s.Temperature; s.Temperature = null; // o calor é avisado à parte
        try { return VerdictEngine.Evaluate(s, null, kind); } finally { s.Temperature = heat; }
    }
}

public sealed class WatchStore(string file)
{
    public WatchState Load()
    {
        try { return JsonSerializer.Deserialize<WatchState>(File.ReadAllText(file), AppJson.Options) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save(WatchState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(state, AppJson.Options));
        File.Move(file + ".tmp", file, true);
    }
}
