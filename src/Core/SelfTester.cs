using System.Diagnostics;
using System.Text.Json;

namespace PoolDiskAudit.Core;

/// <summary>Situação do autoteste, lida do próprio disco. Remaining é quanto falta, em %.</summary>
public sealed record SelfTestStatus(bool Supported, bool Running, int Remaining, bool? Passed, int? ShortMinutes, int? LongMinutes, bool LastWasLong, long? FailedAt, int? Temperature, string Log);

/// <summary>
/// Manda o disco se testar por dentro e acompanha. O teste roda no próprio disco, não mexe nos dados,
/// e continua lá mesmo se o app fechar: nesse caso, é só pedir de novo que ele volta a acompanhar.
/// </summary>
public static class SelfTester
{
    private static readonly string[] Query = ["-A", "-c", "-l", "selftest"];

    /// <param name="smart">Roda o smartctl com essas opções e devolve a resposta em JSON, ou nulo se demorou demais.</param>
    /// <param name="maxTemperature">Se chegar aqui, para o teste: ele esquenta o disco e não tem como pausar.</param>
    public static async Task<SelfTestResult> RunAsync(Func<string[], CancellationToken, Task<string?>> smart, bool full, int maxTemperature,
        Action<double, string> report, CancellationToken ct, Func<TimeSpan, CancellationToken, Task>? wait = null)
    {
        wait ??= Task.Delay;
        async Task<SelfTestStatus?> Ask(CancellationToken c) => await smart(Query, c) is { } json ? Parse(json) : null;

        var now = await Ask(ct) ?? throw new AppException("O disco ou o adaptador não deixou consultar o autoteste.");
        if (!now.Supported) throw new AppException("Esse disco ou adaptador não tem autoteste.");
        var adopted = now.Running;
        var clock = Stopwatch.StartNew();
        var stop = true;
        try
        {
            if (!adopted)
            {
                var before = now.Log;
                await smart(["-t", full ? "long" : "short"], ct);
                for (var i = 0; ; i++)
                {
                    await wait(TimeSpan.FromSeconds(3), ct);
                    if (await Ask(ct) is { } s && (s.Running || s.Log != before)) { now = s; break; }
                    if (i == 4) throw new AppException("O disco não começou o autoteste. Por USB, é comum o adaptador bloquear: ligue direto no SATA e tente de novo.");
                }
            }
            for (var missed = 0; now.Running;)
            {
                var minutes = full ? now.LongMinutes : now.ShortMinutes;
                double done = 100 - now.Remaining;
                // O SATA só informa de 10 em 10%. Dentro da faixa, completa pelo tempo que o fabricante promete.
                if (minutes is > 0 && !adopted) done = Math.Clamp(clock.Elapsed.TotalMinutes / minutes.Value * 100, Math.Max(0, done - 10), done);
                report(Math.Min(99, done), $"Teste interno {(adopted ? "que já estava rodando" : full ? "completo" : "rápido")}{(now.Temperature is { } c ? $", a {c} °C" : "")}");
                if (now.Temperature >= maxTemperature) throw new AppException($"Parei o autoteste: o disco chegou a {now.Temperature} °C. Deixe esfriar, coloque um ventilador e tente de novo.");
                await wait(TimeSpan.FromSeconds(now.Remaining > 20 && (full || adopted) ? 20 : 5), ct);
                if (await Ask(ct) is { } next) { now = next; missed = 0; }
                else if (++missed == 6) { stop = false; throw new AppException("O disco parou de responder durante o autoteste. Confira o cabo. O teste pode estar seguindo dentro dele: tente o autoteste de novo pra acompanhar."); }
            }
            stop = false;
            return new() { Full = adopted ? now.LastWasLong : full, Passed = now.Passed, FailedAt = now.FailedAt, Minutes = clock.Elapsed.TotalMinutes };
        }
        finally { if (stop) await smart(["-X"], CancellationToken.None); } // sem isso, ele seguiria rodando sozinho no disco
    }

    public static SelfTestStatus? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var temperature = (int?)SmartReader.Num(r, "temperature", "current");
            if (SmartReader.Str(r, "device", "protocol") == "NVMe")
            {
                var log = SmartReader.Get(r, "nvme_self_test_log");
                var last = First(SmartReader.Get(r, "nvme_self_test_log", "table"));
                var running = SmartReader.Num(r, "nvme_self_test_log", "current_self_test_operation", "value") is > 0;
                bool? passed = last is { } l ? SmartReader.Num(l, "self_test_result", "value") switch { 0 => true, 5 or 6 or 7 => false, _ => null } : null;
                return new(SmartReader.Get(r, "nvme_optional_admin_commands", "self_test") is { ValueKind: JsonValueKind.True } && log is not null, running,
                    100 - (int)Math.Clamp(SmartReader.Num(r, "nvme_self_test_log", "current_self_test_completion_percent") ?? 0, 0, 100), passed, null, null,
                    last is { } t && SmartReader.Num(t, "self_test_code", "value") == 2, last is { } at ? SmartReader.Num(at, "lba") : null, temperature,
                    SmartReader.Get(r, "nvme_self_test_log", "table")?.GetRawText() ?? "");
            }
            if (SmartReader.Num(r, "ata_smart_data", "self_test", "status", "value") is not { } status) return null;
            var first = First(SmartReader.Get(r, "ata_smart_self_test_log", "standard", "table"));
            var code = status >> 4; // 15 = rodando; 1 e 2 = interrompido; 3 a 8 = falhou
            return new(SmartReader.Get(r, "ata_smart_data", "capabilities", "self_tests_supported") is { ValueKind: JsonValueKind.True }, code == 15,
                (int)Math.Min(100, (status & 15) * 10), code switch { 0 => true, >= 3 and <= 8 => false, _ => null },
                (int?)SmartReader.Num(r, "ata_smart_data", "self_test", "polling_minutes", "short"), (int?)SmartReader.Num(r, "ata_smart_data", "self_test", "polling_minutes", "extended"),
                first is { } f && SmartReader.Num(f, "type", "value") is 2 or 130, first is { } bad ? SmartReader.Num(bad, "lba") : null, temperature,
                SmartReader.Get(r, "ata_smart_self_test_log", "standard", "table")?.GetRawText() ?? "");
        }
        catch (JsonException) { return null; }
    }

    private static JsonElement? First(JsonElement? table) => table is { ValueKind: JsonValueKind.Array } t && t.GetArrayLength() > 0 ? t[0] : null;
}
