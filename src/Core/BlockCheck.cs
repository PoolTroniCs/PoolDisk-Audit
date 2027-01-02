namespace PoolDiskAudit.Core;

/// <summary>Um trecho do Teste rápido: 1 ou 2 GB gravados e lidos de volta dentro de cada 5% do disco.</summary>
public sealed class QuickPart
{
    public long At { get; set; }
    public long Bytes { get; set; }
    /// <summary>Com as paradas dentro. Zero quando não mediu.</summary>
    public double WriteMbps { get; set; }
    public double ReadMbps { get; set; }
    /// <summary>"ok", "lento", "travou", "ruim", "vazio" (o HD respondeu sem ler o prato) ou "pulado".</summary>
    public string State { get; set; } = "pulado";
}

/// <summary>
/// Teste rápido: divide o disco em 20 partes, grava um bloco grande em cada uma e depois volta lendo e conferindo tudo.
/// Como a volta só começa depois da última parte, a leitura sai do disco, e não da memória dele. Só grava em disco sem partição,
/// e não devolve o que estava lá: quem chama precisa ter a confirmação da pessoa.
/// </summary>
public static class BlockCheck
{
    public const int Parts = 20, Block = RawIo.Size, Sector = 4096, Cells = 400;
    /// <summary>As pontas ficam de fora: é onde moram a tabela de partições e a cópia dela.</summary>
    public const long Edge = 256L << 20;
    private const int Head = 24, FlushEvery = 64, MaxErrors = 10, MaxStalls = 12, MaxMarks = 24, Recheck = 32;
    private const double MaxStallSeconds = 60;
    private static ReadOnlySpan<byte> Magic => "PDATESTE"u8;

    /// <summary>1 GB por trecho no de 5 minutos e 2 GB no de 10. Só lendo, cabe o dobro no mesmo tempo.</summary>
    public static long Amount(double seconds, bool write) => (seconds > 300 ? 2L : 1L) * (write ? 1 : 2) * 1_000_000_000;

    /// <summary>Cada setor de 4 KB leva a marca do app e o endereço dele: dá pra ver se o disco gravou no lugar errado.</summary>
    internal static void Stamp(Span<byte> data, long at, long salt)
    {
        for (var o = 0; o + Sector <= data.Length; o += Sector)
        {
            Magic.CopyTo(data[o..]); BitConverter.TryWriteBytes(data[(o + 8)..], at + o); BitConverter.TryWriteBytes(data[(o + 16)..], salt);
        }
    }

    private static bool Same(ReadOnlySpan<byte> data, ReadOnlySpan<byte> wanted, long at, long salt)
    {
        for (var o = 0; o + Sector <= data.Length; o += Sector)
            if (!data.Slice(o, 8).SequenceEqual(Magic) || BitConverter.ToInt64(data[(o + 8)..]) != at + o || BitConverter.ToInt64(data[(o + 16)..]) != salt
                || !data.Slice(o + Head, Sector - Head).SequenceEqual(wanted.Slice(o + Head, Sector - Head))) return false;
        return true;
    }

    /// <summary>Só tem dado de teste do app, ou zeros: não é resto de arquivo de ninguém.</summary>
    internal static bool Ours(ReadOnlySpan<byte> data, long at)
    {
        var any = false;
        for (var o = 0; o + Sector <= data.Length; o += Sector)
            if (data.Slice(o, 8).SequenceEqual(Magic) && BitConverter.ToInt64(data[(o + 8)..]) == at + o) any = true;
            else if (data.Slice(o, Sector).ContainsAnyExcept((byte)0)) return false;
        return any;
    }

    public static QuickResult Run(IQuickDisk disk, DiskKind kind, double seconds, bool write, long amount, Action<Live> report, Action<int, string> cell,
        CancellationToken ct, ILoad? load = null, HeatPause? rest = null, Random? random = null)
    {
        var dice = random ?? Random.Shared; var hdd = kind == DiskKind.Hdd; var hang = hdd ? 1500 : 700;
        var edge = Math.Min(Edge, disk.Size / 20) / Block * Block; var region = (disk.Size - 2 * edge) / Parts / Block * Block;
        if (edge < 16L << 20 || region < 16L * Block) throw new AppException("O disco é pequeno demais pra esse teste.");
        amount = Math.Min(amount, region * 4 / 5) / Block * Block;
        var r = new QuickResult { When = DateTime.Now, Seconds = seconds, Wrote = write, RealVisits = 0, Parts = [] };
        var parts = r.Parts; for (var i = 0; i < Parts; i++) parts.Add(new() { At = edge + i * region + dice.NextInt64((region - amount) / Block + 1) * Block });
        var busy = new bool[Parts]; var unsure = new HashSet<long>(); var marks = new List<(long At, int Part)>(); var states = new string?[Cells];
        var wanted = new byte[write ? Block : 0]; dice.NextBytes(wanted); var salt = dice.NextInt64();
        double start = disk.Clock, skipped = 0; var passes = write ? 2 : 1; var sum = new (long Bytes, double Ms)[2];
        double Now() => disk.Clock - start - skipped;
        bool Over() => ct.IsCancellationRequested || r.Disconnected || r.Errors >= MaxErrors || r.Mismatches >= MaxErrors || r.Stalls >= MaxStalls || r.Stalls >= 3 && r.StallSeconds >= MaxStallSeconds;
        void Worse(int i, string state) { string[] order = ["pulado", "vazio", "ok", "lento", "travou", "ruim"]; if (Array.IndexOf(order, state) > Array.IndexOf(order, parts[i].State)) parts[i].State = state; }
        void Paint(int i, double part, string state)
        {
            var at = i * (Cells / Parts) + (int)Math.Min(Cells / Parts - 1, part * (Cells / Parts));
            if (states[at] == state || states[at] is "bad" || states[at] is "slow" && state != "bad") return;
            states[at] = state; cell(at, state);
        }

        for (var pass = 0; pass < passes && !Over(); pass++)
        {
            var writing = write && pass == 0; var end = writing ? seconds / 2 : seconds; var stage = writing ? "Gravando nos trechos" : write ? "Lendo de volta" : "Lendo nos trechos";
            // Uma janela só fecha com o disco tendo terminado mesmo: na gravação, depois de esvaziar a memória dele.
            long shown = 0, winBytes = 0, moved = 0; double shownMs = 0, winMs = 0, low = double.MaxValue, high = 0, latest = 0, told = -1; bool hollow = false, blank = true;
            if (writing) wanted.CopyTo(disk.Data);
            for (var i = 0; i < Parts && !Over(); i++)
            {
                var part = parts[i]; var target = write && !writing ? part.Bytes : amount; if (target == 0) continue;
                if (rest is not null) skipped += rest.Wait(ct);
                if (Over()) break;
                load?.Look();
                double began = Now(), cap = Math.Max(0, (end - began) / (Parts - i)), ms, total = 0; long done = 0, good = 0, dry = 0; var emptied = 0.0; var fraction = 0.0;
                if (cap <= 0) break;

                void Tell(bool force = false)
                {
                    if (!force && Now() - told < .25) return; told = Now();
                    var pct = 100 * (pass * Parts + i + fraction) / (passes * Parts);
                    var average = shownMs > 0 ? shown / 1e3 / shownMs : 0;
                    report(new(stage, Math.Min(100, pct), hollow ? 0 : latest, average, moved, amount * Parts, Math.Clamp(pct > 0 ? told * (100 - pct) / pct : seconds, 0, Math.Max(0, seconds - told)))
                        { Place = (i + fraction) / Parts, Step = passes == 2 ? pass + 1 : 0, Hollow = hollow, Hangs = r.Stalls, Low = high > 0 ? Math.Min(low, average) : null, High = high > 0 ? Math.Max(high, average) : null });
                }
                void Close()
                {
                    if (winBytes == 0 || winMs <= 0) return;
                    var mbps = winBytes / 1e3 / winMs; hollow = !writing && FullAudit.IsHollow(kind, mbps, blank);
                    if (hollow) { dry += winBytes; emptied += winMs; }
                    else { latest = mbps; shown += winBytes; shownMs += winMs; low = Math.Min(low, mbps); high = Math.Max(high, mbps); }
                    (winBytes, winMs, blank) = (0, 0, true); Tell(true);
                }
                void Stall(long at, double took)
                {
                    Paint(i, fraction, "slow");
                    if (load?.Look().Busy == true) { r.BusyStalls++; busy[i] = true; return; }
                    Worse(i, "travou"); r.Stalls++; if (writing) r.WriteStalls++;
                    r.StallSeconds += took / 1000; r.WorstMs = Math.Max(r.WorstMs, took); if (marks.Count < MaxMarks) marks.Add((at, i));
                }
                bool Failed(int error, long at, double took)
                {
                    if (error == 0) { if (took > hang) Stall(at, took); return false; }
                    if (Native.IsDisconnected(error)) { r.Disconnected = true; Worse(i, "ruim"); Paint(i, fraction, "bad"); }
                    else if (error == 995) Stall(at, took); // não respondeu a tempo: trava, e não setor ruim
                    else { if (writing) r.WriteErrors++; else r.ReadErrors++; Worse(i, "ruim"); Paint(i, fraction, "bad"); }
                    return true;
                }

                while (done < target && !Over() && (done < 8L * Block || Now() - began < cap))
                {
                    var at = part.At + done;
                    if (writing) Stamp(disk.Data[..Block], at, salt);
                    var error = writing ? disk.Write(at, Block, out ms) : disk.Read(at, Block, out ms); total += ms; winMs += ms;
                    fraction = Math.Clamp(Math.Max((double)done / target, (Now() - began) / cap), 0, .999);
                    if (Failed(error, at, ms)) { if (writing) unsure.Add(at); }
                    else
                    {
                        good += Block; winBytes += Block; moved += Block;
                        if (!writing && blank) blank = !disk.Data[..Block].ContainsAnyExcept((byte)0);
                        if (write && !writing && !unsure.Contains(at) && !Same(disk.Data[..Block], wanted, at, salt)) { r.Mismatches++; Worse(i, "ruim"); Paint(i, fraction, "bad"); }
                        Paint(i, fraction, writing ? "wipe" : "ok");
                    }
                    done += Block;
                    if (writing && (done / Block % FlushEvery == 0 || done == target)) Settle();
                    else if (!writing && winMs >= 500) Close();
                    Tell();
                }
                if (writing) { part.Bytes = done; Settle(); } else Close();
                void Settle()
                {
                    if (winBytes == 0 || r.Disconnected) return;
                    var error = disk.Flush(out var wait); total += wait; winMs += wait;
                    // Alguns adaptadores USB não conhecem esse comando: aí só a queda e a demora contam.
                    if (Native.IsDisconnected(error)) Failed(error, part.At + done - Block, wait); else if (wait > 10_000) Stall(part.At + done - Block, wait);
                    Close();
                }
                if (!write) part.Bytes = done;
                var (real, took) = (good - dry, total - emptied); var speed = real > 0 && took > 0 ? real / 1e3 / took : 0;
                if (writing) part.WriteMbps = speed; else part.ReadMbps = dry > real ? 0 : speed;
                if (real > 0 && dry <= real) { sum[writing ? 1 : 0].Bytes += real; sum[writing ? 1 : 0].Ms += took; }
                if (dry > real) r.Hollow = true;
                if (load?.Look().Busy == true) busy[i] = true;
                if (!r.Disconnected && good > 0) Worse(i, dry > real ? "vazio" : "ok");
                if (writing) r.WroteBytes += good; else r.ReadBytes += good;
            }
        }
        r.Ran = Math.Min(Now(), seconds); r.Stopped = ct.IsCancellationRequested;
        r.Visits = r.Regions = parts.Count(p => p.State != "pulado"); r.RealVisits = parts.Count(p => p.State is not ("pulado" or "vazio"));
        r.Enough = !r.Stopped && !r.Disconnected && Over();
        static double Speed((long Bytes, double Ms) s) => s.Ms > 0 ? s.Bytes / 1e3 / s.Ms : 0;
        r.ReadMbps = Speed(sum[0]); r.WriteMbps = Speed(sum[1]); r.RealMbps = Speed((sum[0].Bytes + sum[1].Bytes, sum[0].Ms + sum[1].Ms));

        // Volta onde travou: se continua ruim, é aquele ponto do disco. Se não, é algo que vai e volta.
        var back = disk.Clock;
        foreach (var (at, i) in marks)
        {
            if (ct.IsCancellationRequested || r.Disconnected || disk.Clock - back > 40) break;
            var error = disk.Read(at, Block, out var ms); r.Disconnected |= Native.IsDisconnected(error);
            if (load?.Look().Busy == true) continue;
            if (error != 0 || ms > hang) r.Again++; else r.Gone++;
        }
        if (!r.Stopped && !r.Disconnected) { Compare(false); if (write) Compare(true); }
        // Num HD a mesma cabeça lê e grava: as duas deviam ser parecidas.
        r.WriteLags = hdd && write && parts.Count(p => p.WriteMbps > 0 && p.ReadMbps > 0) >= Parts / 2 && busy.Count(b => b) < 5 && r.WriteMbps < .5 * r.ReadMbps;
        return r;

        // Compara cada trecho com os outros, descontando que o HD perde velocidade do começo pro final. Em SSD, gravar cai sozinho quando o cache enche.
        void Compare(bool writes)
        {
            if (writes && !hdd) return;
            double Level(int i) => (writes ? parts[i].WriteMbps : parts[i].ReadMbps) / (hdd ? 1 - .5 * (i + .5) / Parts : 1);
            var all = Enumerable.Range(0, Parts).Where(i => Level(i) > 0 && !busy[i]).ToList(); if (all.Count < 8) return;
            var usual = all.Select(Level).Order().ElementAt(all.Count / 2); var limit = (hdd ? .6 : .35) * usual; var began = disk.Clock;
            foreach (var i in all.Where(i => Level(i) < limit && parts[i].State == "ok"))
            {
                if (ct.IsCancellationRequested || r.Disconnected) return;
                // Mede de novo antes de acusar: uma queda passageira não é defeito do lugar.
                if (disk.Clock - began < 30)
                {
                    double total = 0; long bytes = 0; load?.Look();
                    for (var k = 0; k < Recheck && k * (long)Block < parts[i].Bytes; k++)
                    {
                        var at = parts[i].At + k * (long)Block; double ms; int error;
                        if (writes) { wanted.CopyTo(disk.Data); Stamp(disk.Data[..Block], at, salt); error = disk.Write(at, Block, out ms); } else error = disk.Read(at, Block, out ms);
                        total += ms; if (error == 0) bytes += Block; if (Native.IsDisconnected(error)) { r.Disconnected = true; return; }
                    }
                    if (writes) { disk.Flush(out var wait); total += wait; }
                    if (load?.Look().Busy == true || total > 0 && bytes / 1e3 / total / (hdd ? 1 - .5 * (i + .5) / Parts : 1) >= limit) continue;
                }
                parts[i].State = "lento"; r.SlowParts++; for (var c = 0; c < Cells / Parts; c++) Paint(i, (c + .5) / (Cells / Parts), "slow");
            }
        }
    }

    /// <summary>Onde deu problema, em % do disco: "entre 45% e 50%". Junta os vizinhos.</summary>
    public static string Places(QuickResult q)
    {
        var bad = Enumerable.Range(0, q.Parts?.Count ?? 0).Where(i => q.Parts![i].State is "lento" or "travou" or "ruim").ToList(); var runs = new List<(int From, int To)>();
        foreach (var i in bad) if (runs.Count > 0 && runs[^1].To == i) runs[^1] = (runs[^1].From, i + 1); else runs.Add((i, i + 1));
        var text = runs.Take(4).Select(x => $"entre {x.From * 100 / Parts}% e {x.To * 100 / Parts}%").ToList(); if (runs.Count > 4) text.Add($"em mais {runs.Count - 4}");
        return text.Count <= 1 ? string.Concat(text) : string.Join(", ", text.SkipLast(1)) + " e " + text[^1];
    }

    /// <summary>Onde a análise só achou área vazia, usa a velocidade que o teste mediu de verdade perto dali.</summary>
    public static List<SpeedPoint>? Fill(DiskKind kind, List<SpeedPoint> speed, QuickResult q)
    {
        if (kind != DiskKind.Hdd || q.Parts is not { Count: Parts } parts || speed.All(p => p.Real(kind))) return null;
        return [.. speed.Select(p => !p.Real(kind) && parts[Math.Min(Parts - 1, p.Position * Parts / 100)] is { ReadMbps: > 0 and var mbps } ? new SpeedPoint(p.Position, mbps) : p)];
    }

    private static bool OnlyRead(string note) => note.StartsWith("O diagnóstico rápido só leu") || note.StartsWith("O Teste rápido só leu");

    /// <summary>Tira os avisos que o teste mais novo desmentiu: o resultado não pode dizer duas coisas opostas.</summary>
    public static Report Tidy(Report r)
    {
        if (r.Quick is { Parts: not null, Wrote: true } || r.Quick is { ReadOnlyWhy: null }) r.Notes.RemoveAll(OnlyRead);
        if (r.Disk.Kind == DiskKind.Hdd && r.Speed.Count > 0 && r.Speed.All(p => p.Real(DiskKind.Hdd))) r.Notes.RemoveAll(n => n.StartsWith("Nas áreas vazias o HD responde"));
        return r;
    }

    /// <summary>O motivo de só ler, sem repetir o do teste anterior.</summary>
    public static void TellOnlyRead(Report r) { r.Notes.RemoveAll(OnlyRead); if (r.Quick?.ReadOnlyWhy is { } why) r.Notes.Insert(0, $"O Teste rápido só leu, sem gravar, porque {why}."); }

    /// <summary>Por que não dá pra gravar. Nulo quando dá. A partição reservada do GPT não guarda arquivo e fica fora dos trechos.</summary>
    public static string? WhyNotWrite(DiskInfo disk) => WhyNotWrite(disk, Partitions.Read, Preparer.RequireEmpty);

    /// <param name="read">Lê a tabela de partições.</param>
    /// <param name="empty">Lança erro se as pontas do disco não estiverem zeradas.</param>
    internal static string? WhyNotWrite(DiskInfo disk, Func<DiskInfo, DiskLayout> read, Action<DiskInfo> empty)
    {
        if (disk.IsSystem) return "é o disco do Windows";
        if (disk.Flash) return "pendrive e cartão têm um teste só deles";
        if (disk.Letters.Length > 0) return "o disco tem partição, e gravar apagaria arquivos";
        DiskLayout layout;
        try { layout = read(disk); } catch (AppException) { return "não consegui conferir as partições dele"; }
        if (Blocked(layout) is { } taken) return taken;
        // Sem tabela o Windows não mostra partição nenhuma, mas o disco pode estar cheio: Linux, console, criptografado ou tabela estragada que ainda dá pra recuperar.
        if (layout.Style == "RAW") try { empty(disk); } catch (AppException) { return NoTable; }
        return null;
    }

    public const string NoTable = "ele não tem tabela de partições, mas tem dados que o Windows não reconhece, ou não deu pra ler. Se não quer mais o que está nele, use antes Apagar disco inteiro, no rápido, que leva segundos";

    internal static string? Blocked(DiskLayout d) => d.Parts.Exists(p => p.Kind != "Reservada" || p.End > Edge) ? "o disco tem partição, e gravar apagaria arquivos" : null;

    public static QuickResult RunOnDisk(DiskInfo disk, double seconds, bool write, Action<Live> report, Action<int, string> cell, CancellationToken ct, HeatPause? rest = null)
    {
        var why = write ? WhyNotWrite(disk) : null; if (why is not null) write = false;
        using var load = new LoadWatch(disk); using var raw = new QuickCheck.Physical(disk, write, load);
        var r = Run(raw, disk.Kind, seconds, write, Amount(seconds, write), report, cell, ct, load, rest); r.ReadOnlyWhy = why;
        return r;
    }
}
