using System.Text.Json.Serialization;

namespace PoolDiskAudit.Core;

/// <summary>A varredura da auditoria: um pedaço de cada milésimo do disco, ou o disco todo quando dá tempo.</summary>
public sealed class SweepResult
{
    public long Size { get; set; }
    /// <summary>O que leu de verdade, sem contar área vazia que o HD respondeu sem ler o prato.</summary>
    public long Read { get; set; }
    public long Hollow { get; set; }
    /// <summary>Quanto voltou só com zeros.</summary>
    public long Zeros { get; set; }
    public int Slices { get; set; }
    /// <summary>Partes em que o disco leu de verdade, e não só respondeu que está vazio.</summary>
    public int RealSlices { get; set; }
    public bool Whole { get; set; }
    /// <summary>Blocos que falharam duas vezes seguidas, e os que só falharam na primeira.</summary>
    public int Bad { get; set; }
    public int Flaky { get; set; }
    public List<long> BadAt { get; set; } = [];
    public int Stalls { get; set; }
    public int BusyStalls { get; set; }
    public double StallSeconds { get; set; }
    public double WorstMs { get; set; }
    public List<SlowArea> Areas { get; set; } = [];
    public double Mbps { get; set; }
    public double Ran { get; set; }
    public bool Disconnected { get; set; }
    public bool Enough { get; set; }
    public bool Stopped { get; set; }
    public string Map { get; set; } = "";
    public double Coverage => Size == 0 ? 0 : Math.Min(1, (double)Read / Size);
    /// <summary>Com quantos pontos ruins espalhados ao acaso a varredura acharia pelo menos um em 99% das vezes.</summary>
    public int? Spread99 => Coverage <= 0 ? null : Coverage >= .999 ? 1 : (int)Math.Ceiling(Math.Log(.01) / Math.Log(1 - Coverage));
    [JsonIgnore] public bool Failed => Bad > 0 || Flaky > 0 || Stalls >= 3 || Disconnected;
}

public sealed record AuditStep(string Name, string State, string Text);

public sealed class AuditResult
{
    public DateTime When { get; set; } = DateTime.Now;
    public double Minutes { get; set; }
    /// <summary>"aprovado", "ressalvas", "reprovado" ou "inconclusivo".</summary>
    public string Outcome { get; set; } = "inconclusivo";
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    public bool? SelfTest { get; set; }
    public string? SelfWhy { get; set; }
    public SweepResult? Sweep { get; set; }
    /// <summary>Indicadores do SMART que pioraram durante a auditoria.</summary>
    public List<Reason> Grew { get; set; } = [];
    public bool SmartAfter { get; set; }
    public List<AuditStep> Steps { get; set; } = [];
    /// <summary>O que esta auditoria não prova.</summary>
    public List<string> Limits { get; set; } = [];
}

/// <summary>
/// Auditoria de até 1 hora. Num HD grande não dá tempo de ler tudo, então ela combina provas diferentes: o disco se testa por dentro,
/// lê e grava em ordem sorteada, passa por todos os milésimos do disco, insiste em pontos aleatórios e compara o SMART de antes e depois.
/// Defeito achado é certeza. Não achar é estatística, e o laudo diz o tamanho dela.
/// </summary>
public static class FullAudit
{
    public const double QuickSeconds = 600, SweepSeconds = 1200, StableSeconds = 300; public const int Slices = 1000, MapCells = 400;
    private const int Block = RawIo.Size;

    public static SweepResult Sweep(IQuickDisk disk, DiskKind kind, double seconds, Action<Live> report, Action<int, string> cell, CancellationToken ct, ILoad? load = null, HeatPause? rest = null, Random? random = null)
    {
        var dice = random ?? Random.Shared; var r = new SweepResult { Size = disk.Size }; var speeds = new SpeedMap { Size = disk.Size };
        var slice = disk.Size / Slices / 4096 * 4096; if (slice < 4096) throw new AppException("O disco é pequeno demais pra auditoria.");
        double hang = kind == DiskKind.Hdd ? 1500 : 700, start = disk.Clock, skipped = 0, told = 0, latest = 0, realMs = 0, low = double.MaxValue, high = 0; var empty = false;
        var map = new char[MapCells]; Array.Fill(map, '-');
        double Now() => disk.Clock - start - skipped; var expected = seconds;
        bool Over() => ct.IsCancellationRequested || r.Disconnected || r.Bad >= 10 || r.Stalls >= 12 || r.Stalls >= 3 && r.StallSeconds >= 60;

        // Os números ao vivo saem das partes já fechadas: só no fim de cada uma dá pra saber se ele leu o prato.
        void Tell(int i, long at)
        {
            var now = Now(); if (now - told < .5) return; told = now;
            report(new("Varrendo o disco", 100.0 * i / Slices, empty ? 0 : latest, realMs > 0 ? r.Read / 1e3 / realMs : 0, at, disk.Size, Math.Max(0, expected * (Slices - i) / Slices))
                { Hollow = empty, Low = high > 0 ? low : null, High = high > 0 ? high : null, Slow = r.Stalls + r.BusyStalls, SlowBusy = r.BusyStalls, Areas = speeds.Found });
        }

        // Mede o ritmo no começo, pra saber se dá tempo de ler tudo.
        var rate = kind == DiskKind.Hdd ? 130 : 400.0; double warm = 0; long warmed = 0;
        for (var i = 0; i < 16 && (i + 1L) * Block <= disk.Size && !ct.IsCancellationRequested; i++) if (disk.Read(i * (long)Block, Block, out var ms) == 0 && ms < hang) { warm += ms; warmed += Block; }
        if (warm > 0) rate = Math.Max(10, warmed / 1e3 / warm);
        if (kind == DiskKind.Hdd) rate = Math.Min(rate, 300);
        var full = disk.Size / 1e6 / rate * (kind == DiskKind.Hdd ? 1.35 : 1.1);
        r.Whole = full <= seconds * 1.3; var budget = r.Whole ? Math.Max(60, full * 1.5) : seconds; expected = r.Whole ? full : seconds;
        load?.Look();

        for (var i = 0; i < Slices && !Over(); i++)
        {
            if (rest is not null) skipped += rest.Wait(ct);
            if (Now() > budget * 2) break; // muito mais lento que o previsto: para e diz que não terminou
            long from = i * slice, end = i == Slices - 1 ? disk.Size : from + slice, length = end - from;
            var share = Math.Max(0, budget - Now()) / (Slices - i);
            var plan = r.Whole ? length : Math.Clamp((long)(rate * 1e6 * share) / Block * Block, Math.Min(Block, length), length);
            var at = from + (plan >= length ? 0 : dice.NextInt64((length - plan) / 4096 + 1) * 4096); var stop = at + plan; var began = Now(); var tone = 'o'; long hollow = 0; var good = new List<(long At, int Count, double Ms, bool Busy)>();
            for (; at < stop && !Over(); at += Block)
            {
                var count = (int)Math.Min(Block, stop - at);
                var error = disk.Read(at, count, out var ms);
                if (ct.IsCancellationRequested) break;
                if (Native.IsDisconnected(error)) { r.Disconnected = true; tone = 'x'; break; }
                var hung = error == 995 || error == 0 && ms > hang;
                var busy = (hung || error == 0 && ms > 4 * count / 1e3 / rate) && load?.Look().Busy == true;
                if (hung)
                {
                    if (busy) r.BusyStalls++; else { r.Stalls++; r.StallSeconds += ms / 1000; r.WorstMs = Math.Max(r.WorstMs, ms); }
                    if (tone != 'x') tone = 'l';
                }
                else if (error != 0)
                {
                    // Uma segunda chance no mesmo lugar: falhar duas vezes é defeito, falhar uma é instável.
                    if (disk.Read(at, count, out _) != 0) { r.Bad++; if (r.BadAt.Count < 50) r.BadAt.Add(at); } else r.Flaky++;
                    tone = 'x'; continue;
                }
                if (error != 0) continue;
                var mbps = count / 1e3 / Math.Max(ms, .001);
                var blank = kind == DiskKind.Hdd && !disk.Data[..count].ContainsAnyExcept((byte)0); if (blank) r.Zeros += count;
                if (IsHollow(kind, mbps, blank)) { hollow += count; if (realMs > 0 || empty) Tell(i, at); continue; }
                good.Add((at, count, ms, busy));
                if (!hung) rate = .98 * rate + .02 * mbps;
                if (realMs > 0 || empty) Tell(i, at); // antes da primeira parte fechar, não tem o que mostrar
                if (!r.Whole && at + Block < stop && Now() - began > 4 * Math.Max(share, .2)) break; // não deixa um pedaço lento comer o tempo dos outros
            }
            // O pulo da cabeça faz a primeira resposta vazia parecer leitura de verdade. Se a parte está quase toda vazia, nada nela conta como lido.
            var solid = good.Sum(x => (long)x.Count);
            if (hollow >= solid && hollow > 0) { empty = true; r.Hollow += hollow + solid; if (tone == 'o') tone = 'v'; }
            else if (solid > 0)
            {
                r.Hollow += hollow; r.Read += solid; r.RealSlices++;
                foreach (var x in good) { speeds.Add(x.At, x.Count, x.Ms, x.Busy); realMs += x.Ms; }
                empty = false; latest = solid / 1e3 / Math.Max(.001, good.Sum(x => x.Ms)); low = Math.Min(low, latest); high = Math.Max(high, latest);
            }
            if (ct.IsCancellationRequested) break;
            if (empty || realMs > 0) Tell(i + 1, Math.Min(stop, disk.Size - 1));
            r.Slices = i + 1; var c = (int)((long)i * MapCells / Slices);
            if ("-vol x".IndexOf(tone) > "-vol x".IndexOf(map[c])) { map[c] = tone; cell(c, tone switch { 'x' => "bad", 'l' => "slow", 'v' => "skip", _ => "ok" }); }
        }
        r.Whole &= r.Slices == Slices; r.Stopped = ct.IsCancellationRequested; r.Enough = !r.Stopped && !r.Disconnected && r.Slices < Slices && Over();
        r.Ran = Now(); r.Mbps = realMs > 0 ? r.Read / 1e3 / realMs : 0; r.Whole &= r.Hollow <= r.Size / 100; r.Areas = speeds.Areas(); r.Map = new string(map);

        // Trecho lento só conta se continuar lento na volta.
        foreach (var area in r.Areas)
        {
            if (ct.IsCancellationRequested || r.Disconnected) break;
            double total = 0; long bytes = 0; load?.Look();
            for (var k = 0; k < 6; k++)
            {
                var at = area.From + (long)((area.To - area.From - Block) * Math.Max(0, k / 5.0)); at = Math.Clamp(at, 0, disk.Size - Block) / 4096 * 4096;
                if (disk.Read(at, Block, out _) != 0 || disk.Read(Math.Min(at + Block, disk.Size - Block) / 4096 * 4096, Block, out var ms) != 0) continue; // o primeiro só leva a cabeça até lá
                total += ms; bytes += Block;
            }
            area.Again = load?.Look().Busy == true || bytes == 0 ? null : bytes / 1e3 / Math.Max(total, .001) < .6 * area.Normal;
        }
        return r;
    }

    public static (QuickResult Quick, SweepResult? Sweep, StabilityResult? Stable) RunOnDisk(DiskInfo disk, Action<Live> report, Action<int, string> cell, Action clear, CancellationToken ct, HeatPause? rest)
    {
        double[] lengths = [QuickSeconds, SweepSeconds, StableSeconds]; var all = lengths.Sum();
        Action<Live> Tell(int n) => x =>
        {
            double before = lengths.Take(n).Sum(), done = before + lengths[n] * Math.Min(100, x.Pct) / 100;
            report(x with { Pct = 5 + 95 * done / all, SecondsLeft = Math.Min(x.SecondsLeft, 3600) + lengths.Skip(n + 1).Sum(), Part = $"{n + 2} de 4" });
        };
        var quick = QuickCheck.RunOnDisk(disk, QuickSeconds, true, Tell(0), cell, ct, rest);
        // Já reprovou: ler mais uma hora não muda a resposta e só força o disco.
        if (quick.Stopped || quick.Disconnected || quick.Enough || quick.Mismatches > 0) return (quick, null, null);
        clear(); SweepResult sweep;
        using (var load = new LoadWatch(disk)) using (var raw = QuickCheck.OpenRead(disk, load)) sweep = Sweep(raw, disk.Kind, SweepSeconds, Tell(1), cell, ct, load, rest);
        if (sweep.Stopped || sweep.Disconnected || sweep.Enough) return (quick, sweep, null);
        clear();
        return (quick, sweep, StabilityTester.RunOnDisk(disk, StableSeconds, Tell(2), cell, ct, rest));
    }

    /// <summary>Fecha o laudo. O veredito já precisa estar pronto.</summary>
    public static void Conclude(Report r, DateTime? proven)
    {
        if (r.Audit is not { } a) return;
        var steps = new List<AuditStep>(); var q = r.Quick; var w = a.Sweep; var st = r.Stability; var disc = r.Culprit;
        string N(long n, string one, string many) => n == 1 ? "1 " + one : $"{n:N0} {many}";
        steps.Add(new("Teste interno do disco", a.SelfTest switch { true => "ok", false => "ruim", _ => "pulado" }, a.SelfTest switch { true => "Passou no teste interno curto.", false => "O teste interno do disco encontrou erro.", _ => a.SelfWhy ?? "Não rodou." }));
        if (q is not null) steps.Add(new(q.Wrote ? "Ler e gravar em ordem sorteada" : "Ler em ordem sorteada", Culprit.Failed(q) ? "ruim" : q.Clean ? "ok" : "atencao",
            $"{q.Visits:N0} paradas em {q.Regions} regiões. " + Unread(q.Hollow ? q.Visits - q.RealVisits : 0, q.Visits) + (q.Clean ? "Nenhum erro e nenhuma travada." : $"{N(q.Stalls, "travada", "travadas")} (a pior de {q.WorstMs / 1000:0.#} s), {N(q.Errors, "erro", "erros")} e {N(q.Mismatches, "dado trocado", "dados trocados")}." + (q.Disconnected ? " O disco sumiu do Windows." : ""))));
        steps.Add(w is null ? new("Varredura do disco", "pulado", "Não precisou: o defeito já estava provado.") : new("Varredura do disco", w.Failed ? "ruim" : w.Stalls > 0 || w.Areas.Any(x => x.Again == true) || w.Slices < Slices ? "atencao" : "ok",
            (w.Whole ? $"Li o disco inteiro, a {w.Mbps:N0} MB/s. " : Empty(w) ? $"Passei por {w.Slices:N0} de 1.000 partes, mas o HD só leu o prato em {w.RealSlices:N0}: o resto está vazio e ele responde sem ler. "
                : $"Li {100 * w.Coverage:0.#}% do disco, passando por {w.Slices:N0} de 1.000 partes, a {w.Mbps:N0} MB/s. ")
            + (w.Bad + w.Flaky + w.Stalls == 0 && !w.Disconnected ? "Nenhum ponto falhou." : $"{N(w.Bad, "ponto não leu", "pontos não leram")}, {N(w.Flaky, "leu só na segunda vez", "leram só na segunda vez")} e {N(w.Stalls, "travada", "travadas")}.")
            + (w.Areas.Count(x => x.Again == true) is > 0 and var slow ? $" {N(slow, "trecho continua lento", "trechos continuam lentos")}." : "")));
        steps.Add(st is null ? new("Pontos aleatórios sem parar", "pulado", "Não precisou: o defeito já estava provado.") : new("Pontos aleatórios sem parar", !Steady(st) ? "ruim" : st.Clean ? "ok" : "atencao",
            $"{st.Reads:N0} leituras em {st.Ran / 60:0.#} min. " + Unread(st.Instant, st.Reads) + (st.Clean ? "Nenhum problema." : $"{N(st.Failed, "falha", "falhas")}, {N(st.Hangs, "travada", "travadas")} e {N(st.Mismatches, "dado trocado", "dados trocados")}.")));
        steps.Add(new("SMART antes e depois", a.Grew.Count > 0 ? "ruim" : a.SmartAfter ? "ok" : "pulado", a.Grew.Count > 0 ? string.Join(". ", a.Grew.Select(x => x.Title)) + "." : a.SmartAfter ? "Nenhum indicador de defeito subiu durante a auditoria." : "O disco ou o adaptador não deixou comparar."));
        a.Steps = steps;

        a.Limits = [];
        if (q is { Wrote: false }) a.Limits.Add($"A gravação não foi testada{(q.ReadOnlyWhy is { } why ? $", porque {why}" : "")}.");
        if (w is { Whole: false, Spread99: { } n } && !Empty(w)) a.Limits.Add($"Não leu tudo. Uma área ruim de {2.0 * w.Size / Slices / 1e9:0.##} GB ou mais teria sido atravessada, e {N(n, "ponto ruim espalhado", "pontos ruins espalhados")} ou mais teriam 99% de chance de aparecer. Um defeito isolado menor que isso pode ter escapado.");
        if (w is not null && Empty(w)) a.Limits.Add("Hoje não deu pra testar a superfície das partes vazias, porque o HD responde sem ler o prato." + (proven is { } day ? $" Pra elas, vale o zeramento ou a leitura do disco inteiro de {day:dd/MM/yyyy}, que terminou sem erro." : " Pra provar essa parte, só um zeramento completo."));
        if (w is not null && Blurry(w)) a.Limits.Add("Boa parte do disco devolveu só zeros, e por uma conexão lenta não dá pra saber se ele leu o prato ou respondeu pronto. Ligue direto no SATA pra ter certeza.");
        a.Limits.Add("O laudo vale pro momento do teste. Nenhum teste prevê toda falha: mantenha cópia do que é importante.");

        var failed = steps.Any(s => s.State == "ruim") || r.Verdict.Level == Level.Ruim;
        var busy = (q?.BusyStalls ?? 0) + (w?.BusyStalls ?? 0) >= 3;
        // Etapa que não rodou não passou: o texto diz qual foi.
        var skipped = steps.Where(s => s.State == "pulado").Select(s => s.Name).ToList();
        var passed = skipped.Count == 0 ? "Passou em todas as etapas" : "Passou nas etapas que rodaram"; var left = skipped.Count == 0 ? "" : $" Não rodou: {string.Join(", ", skipped)}.";
        var thin = w is null || w.Slices < Slices || (!Enough(w) || Blurry(w)) && proven is null;
        (a.Outcome, a.Title, a.Text) = failed ? ("reprovado", "Reprovado", disc is { Who: "disco", Sure: "confirmado" } ? "O defeito é do disco, confirmado com a troca de cabo, porta e energia. Não use mais."
                : steps[0].State == "ruim" || w is { Bad: > 0 } || r.Verdict.Level == Level.Ruim ? "Achei defeito no próprio disco. Salve o que for importante e troque ele."
                : "Falhou durante o teste. Não confie nele do jeito que está. " + (disc?.Who == "disco" ? "Tudo indica que é o disco." : "Troque cabo, porta e energia e repita o Teste rápido pra saber se é o disco."))
            : r.Verdict.Level == Level.Desconhecido ? ("inconclusivo", "Inconclusivo", "Não falhou, mas o adaptador esconde a saúde do disco. Ligue direto no SATA e repita a Auditoria com laudo.")
            : busy ? ("inconclusivo", "Inconclusivo", "Outros programas disputaram o disco durante o teste. Feche tudo e repita a Auditoria com laudo.")
            : thin ? ("inconclusivo", "Inconclusivo", "Não falhou, mas consegui ler pouco do disco de verdade. Faça o Teste completo ou zere antes.")
            : r.Verdict.Level == Level.Cuidado || steps.Any(s => s.State == "atencao") ? ("ressalvas", "Aprovado com ressalvas", "Passou nos testes de agora, mas tem sinais que pedem atenção. Não deixe nada importante só nele.")
            : ("aprovado", "Aprovado", w!.Whole ? $"{passed}, com o disco inteiro lido.{left}"
                : Empty(w) && proven is { } full ? $"{passed}. A superfície das partes vazias conta com o teste do disco inteiro de {full:dd/MM/yyyy}.{left}" : $"{passed}.{left}");
    }
    /// <summary>Nenhum HD lê o prato a mais de 300 MB/s. Numa porta mais lenta a resposta pronta não passa disso, mas aí ela vem só com zeros e no limite da porta.</summary>
    internal const double HollowAny = 300, HollowBlank = 240;
    internal static bool IsHollow(DiskKind kind, double mbps, bool blank) => kind == DiskKind.Hdd && (mbps > HollowAny || mbps > HollowBlank && blank);
    /// <summary>Quando boa parte das leituras não saiu do prato, diz isso junto: elas só provam a conexão.</summary>
    internal static string Unread(long? hollow, long all) => hollow is { } n && n * 10 > all ? $"Em {n:N0} o HD respondeu sem ler o prato, porque a área está vazia: nelas, só a conexão foi testada. " : "";
    /// <summary>Num USB antigo tudo chega devagar: não dá pra saber se os zeros vieram do prato.</summary>
    private static bool Blurry(SweepResult w) => w.Mbps is > 0 and < 60 && w.Zeros > w.Read / 4;
    /// <summary>Em disco grande, 5% não cabe no tempo. Um pedaço de cada uma das 1.000 partes, somando 100 GB, já é amostra boa.</summary>
    private static bool Enough(SweepResult w) => w.Coverage >= .05 || w.Read >= 100e9 && !Empty(w);
    private static bool Empty(SweepResult w) => w.Hollow > w.Size / 100;
    internal static bool Steady(StabilityResult s) => s is { Failed: 0, Mismatches: 0, CrcAdded: 0, Disconnected: false, Hangs: < 3 };
}
