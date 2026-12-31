using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PoolDiskAudit.Core;

/// <summary>Lê o SMART pelo smartctl. Só usa opções de consulta.</summary>
public static partial class SmartReader
{
    private static readonly string Exe = Path.Combine(AppContext.BaseDirectory, "tools", "smartctl.exe");

    public static async Task<SmartData?> ReadAsync(DiskInfo disk, CancellationToken ct)
    {
        // Primeiro deixa o smartctl reconhecer. Se for USB e falhar, tenta os protocolos mais comuns de adaptador.
        string?[] types = disk.Bus == "USB"
            ? [null, "sat", "sat,12", "sntasmedia", "sntrealtek", "sntjmicron"] : [null];
        SmartData? bare = null; // só disse que vai falhar, sem os números: serve se nenhum outro jeito trouxer mais
        foreach (var type in types)
        {
            if (await RunAsync(disk.Number, type, ["-i", "-H", "-A"], ct) is not { } json) continue;
            if (Parse(json) is not { } data) continue;
            if (data.Attributes.Count == 0) { data.Adapter = type; bare ??= data; continue; }
            // Os registros extras vêm separados: alguns adaptadores travam neles.
            if (await RunAsync(disk.Number, type, data.Kind == DiskKind.Nvme ? ["-l", "selftest", "-c"] : ["-l", "selftest", "-l", "devstat"], ct) is { } logs) AddLogs(data, logs);
            data.Adapter = type;
            return data;
        }
        return bare;
    }

    /// <summary>Descobre de quem é o disco sem analisar. Só aceita o serial do próprio disco: o do adaptador USB serviria pra vários.</summary>
    public static async Task<string?> IdentityAsync(DiskInfo disk, CancellationToken ct)
    {
        foreach (var type in disk.Bus == "USB" ? new string?[] { null, "sat" } : [null])
            if (await RunAsync(disk.Number, type, ["-i"], ct) is { } json && ParseIdentity(json) is { } key) return key;
        return null;
    }

    public static string? ParseIdentity(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            return Str(r, "device", "protocol") is "ATA" or "NVMe" ? HistoryStore.KeyOf(Str(r, "model_name"), Str(r, "serial_number")) : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Pro Vigia: não acorda HD que está dormindo. Nesse caso, ou se o serial não vier, devolve nulo.</summary>
    public static async Task<SmartData?> GlanceAsync(DiskInfo disk, CancellationToken ct)
    {
        foreach (var type in disk.Bus == "USB" ? new string?[] { null, "sat" } : [null])
            if (await RunAsync(disk.Number, type, ["-n", "standby", "-i", "-H", "-A"], ct) is { } json && ParseIdentity(json) is not null && Parse(json) is { } data) return data;
        return null;
    }

    /// <summary>Consulta leve, pra usar durante um trabalho longo.</summary>
    public static async Task<int?> TemperatureAsync(int number, string? adapter, CancellationToken ct) =>
        await RunAsync(number, adapter, ["-A"], ct) is { } json ? Parse(json)?.Temperature : null;

    /// <summary>Autoteste: aqui o smartctl também manda comandos pro disco, que não mexem nos dados.</summary>
    public static Task<string?> CommandAsync(int number, string? adapter, string[] options, CancellationToken ct) => RunAsync(number, adapter, options, ct);

    private static async Task<string?> RunAsync(int number, string? type, string[] options, CancellationToken ct)
    {
        var info = new ProcessStartInfo(Exe) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add("-j");
        foreach (var o in options) info.ArgumentList.Add(o);
        if (type is not null) { info.ArgumentList.Add("-d"); info.ArgumentList.Add(type); }
        info.ArgumentList.Add($"/dev/pd{number}");

        using var p = Process.Start(info) ?? throw new AppException("Não consegui abrir o smartctl.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var text = await p.StandardOutput.ReadToEndAsync(timeout.Token);
            await p.WaitForExitAsync(timeout.Token);
            return text;
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(); } catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested();
            return null; // demorou demais
        }
    }

    public static SmartData? Parse(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); } catch (JsonException) { return null; }
        using (doc)
        {
            var r = doc.RootElement;
            var nvme = Get(r, "nvme_smart_health_information_log");
            var table = Get(r, "ata_smart_attributes", "table");
            var empty = nvme is null && (table is null || table.Value.GetArrayLength() == 0);
            if (empty && Get(r, "smart_status", "passed") is not { ValueKind: JsonValueKind.False }) return null; // sem números, só interessa se ele se reprovou

            var s = new SmartData
            {
                Model = Str(r, "model_name"), Serial = Str(r, "serial_number"), Firmware = Str(r, "firmware_version"),
                Rpm = (int?)Num(r, "rotation_rate"),
                LinkSpeed = Str(r, "interface_speed", "current", "string"),
                Passed = Get(r, "smart_status", "passed")?.GetBoolean(),
                Hours = Num(r, "power_on_time", "hours"), PowerCycles = Num(r, "power_cycle_count"),
                Temperature = (int?)Num(r, "temperature", "current"),
                WearPercent = (int?)Num(r, "endurance_used", "current_percent"),
                Kind = nvme is not null ? DiskKind.Nvme : Num(r, "rotation_rate") switch { null => DiskKind.Desconhecido, 0 => DiskKind.Ssd, _ => DiskKind.Hdd }
            };
            if (nvme is { } n) ReadNvme(s, r, n); else if (!empty) ReadAta(s, table!.Value);
            return s;
        }
    }

    private static void ReadNvme(SmartData s, JsonElement r, JsonElement n)
    {
        s.CriticalWarning = (int)(Num(n, "critical_warning") ?? 0);
        s.WearPercent ??= (int?)Num(n, "percentage_used");
        s.Spare = (int?)Num(n, "available_spare");
        s.SpareThreshold = (int?)Num(n, "available_spare_threshold");
        s.MediaErrors = Num(n, "media_errors");
        s.TemperatureLimit = (int?)Num(r, "nvme_composite_temperature_threshold", "warning");
        if (Num(n, "data_units_written") is { } units) s.WrittenTb = units * 512000d / 1e12;
        foreach (var p in n.EnumerateObject())
            if (p.Value.ValueKind == JsonValueKind.Number && p.Name != "nsid")
                s.Attributes.Add(new(0, p.Name, 0, 0, 0, p.Value.ToString(), false));
    }

    private static void ReadAta(SmartData s, JsonElement table)
    {
        foreach (var a in table.EnumerateArray())
        {
            var id = (int)(Num(a, "id") ?? 0);
            var name = Str(a, "name") ?? "";
            var value = (int)(Num(a, "value") ?? 0);
            var text = Str(a, "raw", "string") ?? "";
            s.Attributes.Add(new(id, name, value, (int)(Num(a, "worst") ?? 0), (int)(Num(a, "thresh") ?? 0), text,
                Str(a, "when_failed")?.Equals("now", StringComparison.OrdinalIgnoreCase) == true,
                Str(a, "when_failed")?.Equals("past", StringComparison.OrdinalIgnoreCase) == true));

            // O valor bruto muda por fabricante; por isso o nome também precisa bater, e não só o número.
            long? raw = long.TryParse(Leading().Match(text).Value, out var v) ? v : null;
            bool Has(string part) => name.Contains(part, StringComparison.OrdinalIgnoreCase);
            switch (id)
            {
                case 5 when Has("Realloc") || Has("Retired") || Has("Bad"): s.Reallocated = raw; break;
                case 187 when Has("Uncorrect"): s.ReportedErrors = raw; break;
                case 197 when Has("Pending") && !Has("ECC"): s.Pending = raw; break; // nos Crucial, o "ECC" oscila sem ser defeito
                case 198 when Has("Uncorrect"): s.Uncorrectable = raw; break;
                case 199 when Has("CRC"): s.CrcErrors = raw; break;
                case 193 when Has("Load"): s.LoadCycles = raw; break;
                case 241 when raw is not null:
                    s.WrittenTb = name switch
                    {
                        "Total_LBAs_Written" => raw * 512d / 1e12,
                        "Host_Writes_32MiB" => raw * 33554432d / 1e12,
                        "Host_Writes_GiB" or "Lifetime_Writes_GiB" or "Total_Writes_GiB" => raw * 1073741824d / 1e12,
                        _ => null
                    };
                    break;
            }
            if (s.WearPercent is null && value is >= 0 and <= 100 && name is "SSD_Life_Left" or "Media_Wearout_Indicator"
                or "Percent_Lifetime_Remain" or "Wear_Leveling_Count" or "Remaining_Lifetime_Perc")
                s.WearPercent ??= Math.Clamp(100 - value, 0, 100);
        }
    }

    public static void AddLogs(SmartData s, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            // Só o autoteste mais recente conta.
            if (Get(r, "ata_smart_self_test_log", "standard", "table") is { ValueKind: JsonValueKind.Array } t && t.GetArrayLength() > 0)
                s.SelfTestFailed = Get(t[0], "status", "passed") is { ValueKind: JsonValueKind.False };
            if (Get(r, "nvme_self_test_log", "table") is { ValueKind: JsonValueKind.Array } n && n.GetArrayLength() > 0)
                s.SelfTestFailed = Num(n[0], "self_test_result", "value") is 5 or 6 or 7;
            s.TemperatureLimit ??= (int?)Num(r, "nvme_composite_temperature_threshold", "warning");
            if (s.Kind != DiskKind.Hdd) s.WearPercent ??= (int?)Num(r, "endurance_used", "current_percent");
        }
        catch (JsonException) { }
    }

    internal static JsonElement? Get(JsonElement e, params ReadOnlySpan<string> path)
    {
        foreach (var key in path)
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(key, out e)) return null;
        return e;
    }
    internal static string? Str(JsonElement e, params ReadOnlySpan<string> path) =>
        Get(e, path) is { ValueKind: JsonValueKind.String } v ? v.GetString()!.Trim() : null;
    internal static long? Num(JsonElement e, params ReadOnlySpan<string> path) =>
        Get(e, path) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out var n) ? n : null;

    [GeneratedRegex(@"^\d+")] private static partial Regex Leading();
}
