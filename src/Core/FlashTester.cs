using System.Runtime.InteropServices;

namespace PoolDiskAudit.Core;

/// <summary>Resultado do teste de pendrive ou cartão. O teste apaga tudo que tem nele.</summary>
/// <summary>Um ponto que voltou diferente: onde, quantos setores de 512 bytes mudaram, e se falhou de novo ao gravar outra vez.</summary>
public sealed record FlashFault(long At, int Sectors, bool Reread, bool Again);

public sealed class FlashResult
{
    public DateTime When { get; set; } = DateTime.Now;
    public long Size { get; set; }
    /// <summary>Gravou e conferiu tudo, e não só pontos espalhados.</summary>
    public bool Full { get; set; }
    public long Tested { get; set; }
    /// <summary>Devolveu dado de outro lugar, ou nada guarda dali pra frente.</summary>
    public bool Fake { get; set; }
    /// <summary>Até onde ele guarda mesmo, mais ou menos. Só quando não guarda tudo.</summary>
    public long? Real { get; set; }
    /// <summary>Pontos que voltaram diferentes do que foi gravado.</summary>
    public int Wrong { get; set; }
    /// <summary>Os primeiros pontos trocados, repetidos no final.</summary>
    public List<FlashFault> Faults { get; set; } = [];
    public int WriteErrors { get; set; }
    public int ReadErrors { get; set; }
    public double WriteMbps { get; set; }
    public double ReadMbps { get; set; }
    public bool Stopped { get; set; }
    /// <summary>Ele grava tão devagar que o rápido conferiu menos pontos, pra caber em poucos minutos.</summary>
    public bool Fewer { get; set; }
    /// <summary>Uma letra por pedaço: o = bom, x = falhou, - = não testado.</summary>
    public string Map { get; set; } = "";
    public bool Passed => !Stopped && !Fake && Wrong + WriteErrors + ReadErrors == 0 && Tested > 0;
}

/// <summary>
/// Grava uma marca única em cada ponto e lê de volta. Pendrive falso diz que gravou e perde o dado, ou grava por cima de outro lugar.
/// Primeiro procura a mentira em poucos pontos, o que leva segundos. O completo depois enche tudo.
/// </summary>
public static class FlashTester
{
    public const int Cells = 800, MaxErrors = 64;

    public static FlashResult Run(IQuickDisk disk, bool full, Action flush, Action<Live> report, Action<int, string> cell, CancellationToken ct, int block = 1 << 20)
    {
        long total = disk.Size / block, seed = Random.Shared.NextInt64() | 1;
        if (total < 64) throw new AppException("Esse disco é pequeno demais pra testar.");
        var r = new FlashResult { Size = disk.Size, Full = full };
        var pattern = new byte[block]; Random.Shared.NextBytes(pattern);
        var map = new char[Cells]; Array.Fill(map, '-');

        // Cada 512 bytes levam a posição deles, então dá pra saber de onde veio um dado que voltou trocado.
        long Mark(long i, int at) => seed ^ (i * block + at);
        void Stamp(long i) { for (var at = 0; at < block; at += 512) MemoryMarshal.Write(pattern.AsSpan(at), Mark(i, at)); }
        void Alive(int error)
        {
            if (Native.IsDisconnected(error)) throw new AppException("O pendrive sumiu no meio do teste. Tire, ligue direto numa porta do PC, sem extensão, e tente de novo. Se sumir outra vez, ele está ruim.");
            if (error == 19) throw new AppException(FlashFormatter.Locked);
        }
        void Paint(long i, bool ok)
        {
            var c = (int)(i * Cells / total);
            if (!ok && map[c] != 'x') { map[c] = 'x'; cell(c, "bad"); } else if (ok && map[c] == '-') { map[c] = 'o'; cell(c, "ok"); }
        }
        bool Write(long i, out double ms)
        {
            Stamp(i); pattern.CopyTo(disk.Data);
            var error = disk.Write(i * block, block, out ms); if (ct.IsCancellationRequested) return false; Alive(error);
            if (error != 0) { r.WriteErrors++; Paint(i, false); } return error == 0;
        }
        // Devolve de que posição veio o dado: a mesma quando está certo, outra quando gravou por cima, e nulo quando é lixo ou não leu.
        long? Read(long i, out double ms, bool count = true)
        {
            disk.Data[..block].Clear();
            var error = disk.Read(i * block, block, out ms); if (ct.IsCancellationRequested) return i; Alive(error);
            if (error != 0) { if (count) { r.ReadErrors++; Paint(i, false); } return null; }
            Stamp(i); if (disk.Data[..block].SequenceEqual(pattern)) { if (count) Paint(i, true); return i; }
            if (count)
            {
                r.Wrong++; Paint(i, false);
                if (r.Faults.Count < 16) { var off = 0; for (var at = 0; at < block; at += 512) if (!disk.Data.Slice(at, 512).SequenceEqual(pattern.AsSpan(at, 512))) off++; r.Faults.Add(new(i * block, off, false, false)); }
            }
            var from = MemoryMarshal.Read<long>(disk.Data) ^ seed;
            return from >= 0 && from % block == 0 && from / block < total && from / block != i ? from / block : null;
        }
        // Volta em cada ponto que falhou: lê de novo e depois grava e lê outra vez, pra separar tropeço de memória ruim.
        void Repeat()
        {
            for (var k = 0; k < r.Faults.Count && !ct.IsCancellationRequested; k++)
            {
                var i = r.Faults[k].At / block; var reread = Read(i, out _, false) != i; var errors = r.WriteErrors;
                var again = !Write(i, out _); r.WriteErrors = errors; flush(); again = again || Read(i, out _, false) != i;
                if (!ct.IsCancellationRequested) r.Faults[k] = r.Faults[k] with { Reread = reread, Again = again };
            }
        }
        FlashResult End() { r.Stopped = ct.IsCancellationRequested; r.Map = new string(map); return r; }

        // 1. Pontos espalhados, do fim pro começo. Os de 1 + 2^n caem em cima um do outro em quem dá a volta no endereço.
        var places = Enumerable.Range(0, 256).Select(i => i * (total - 1) / 255).ToHashSet();
        foreach (var b in new long[] { 1, 3 }) { places.Add(b); for (var step = 4L; b + step < total; step *= 2) places.Add(b + step); }
        var list = places.OrderDescending().ToList(); var share = full ? 5.0 : 60.0;
        var probe = new Meter(report, "Procurando capacidade falsa", list.Count * 2L * block, 0, share); long step1 = 0;
        var lost = new HashSet<long>(); double spent = 0; const int Sample = 8, Few = 12; const double SlowMs = 500;
        for (var n = 0; n < list.Count; n++)
        {
            if (!Write(list[n], out var took)) lost.Add(list[n]);
            if (ct.IsCancellationRequested) return End();
            spent += took;
            if (n == Sample - 1 && spent / Sample > SlowMs)
            {
                // Lento demais pra todos os pontos: ficam os de 1 + 2^n, que pegam quem dá a volta, e alguns espalhados.
                var keep = new HashSet<long> { 1 }; for (var step = 4L; 1 + step < total; step *= 2) keep.Add(1 + step);
                for (var k = 0; k < Few; k++) keep.Add(k * (total - 1) / Few);
                list = [.. list.Take(Sample), .. keep.Where(i => i < list[Sample - 1]).OrderDescending()]; r.Fewer = true;
                probe = new Meter(report, "Procurando capacidade falsa", list.Count * 2L * block, 0, share, startAt: step1 * block);
            }
            probe.Tick(++step1 * block);
            if (lost.Count != 16 || n != 15) continue;
            // O final inteiro não grava: acha por tentativa onde começa a gravar, em vez de insistir em cada ponto.
            int dead = n, alive = list.Count;
            while (alive - dead > 1) { var mid = (dead + alive) / 2; if (Write(list[mid], out _)) alive = mid; else dead = mid; if (ct.IsCancellationRequested) return End(); }
            if (alive == list.Count) return End(); // não grava em lugar nenhum: é defeito, não mentira
            for (var k = n + 1; k <= dead; k++) lost.Add(list[k]);
            n = dead; step1 = n + 1;
        }
        flush();
        list.Reverse(); var bad = new List<long>(); long jump = 0;
        foreach (var i in list)
        {
            if (lost.Contains(i)) { bad.Add(i); probe.Tick(++step1 * block); continue; }
            var from = Read(i, out _); if (ct.IsCancellationRequested) return End();
            if (from != i) { bad.Add(i); if (from < i) jump = (long)System.Numerics.BigInteger.GreatestCommonDivisor(jump, i - from.Value); }
            probe.Tick(++step1 * block);
        }
        r.Tested = (long)list.Count * block;
        if (bad.Count > 0)
        {
            var first = bad[0]; var above = list.Where(i => i >= first).ToList(); var tail = above.Count >= 3 && bad.Count >= .9 * above.Count;
            if (jump > 0) { r.Fake = true; r.Real = Math.Min(jump, first) * block; } // a distância entre os dois é um múltiplo do tamanho de verdade
            else if (tail) { r.Fake = true; r.Real = (list.LastOrDefault(i => i < first, -1) + 1) * block; }
            return End(); // já está provado: encher o resto não muda a resposta
        }

        double wrote = 0, read = 0; long good = 0;
        if (!full)
        {
            // Um pedaço seguido, pra medir a velocidade depois que o cache dele acaba.
            long from = total / 3, count = Math.Min(Math.Max(16, (512L << 20) / block), total / 4), n = 0;
            var speed = new Meter(report, "Medindo a velocidade", count * 2 * block, 60, 40);
            for (; n < count && wrote < 40000; n++) { if (!Write(from + n, out var ms)) break; wrote += ms; speed.Tick(n * block); }
            var clock = disk.Clock; flush(); wrote += (disk.Clock - clock) * 1000; if (ct.IsCancellationRequested) return End();
            for (long i = 0; i < n; i++) { if (Read(from + i, out var ms) == from + i) good++; if (ct.IsCancellationRequested) return End(); read += ms; speed.Tick((count + i) * block); }
            r.Tested += n * block; r.WriteMbps = n * block / 1e3 / Math.Max(wrote, .001); r.ReadMbps = good * block / 1e3 / Math.Max(read, .001);
            Repeat(); return End();
        }

        // 2. Enche tudo e confere tudo.
        Array.Fill(map, '-'); r.Tested = 0; var every = Math.Max(256, (1L << 30) / block); long written = 0;
        var writing = new Meter(report, "Gravando", total * block, 5, 55, total * block);
        for (; written < total; )
        {
            if (Write(written, out var ms)) wrote += ms; if (ct.IsCancellationRequested || r.WriteErrors >= MaxErrors) break;
            written++; writing.Tick(written * block);
            if (written % every != 0) continue;
            // Quem dá a volta estraga o começo: não precisa esperar encher pra descobrir.
            flush();
            foreach (var i in new[] { 0, written / 2, written - 1 })
                if (Read(i, out _, false) is { } from && from > i) { r.Fake = true; r.Wrong++; r.Real = (from - i) * block; r.Tested = written * block; Paint(i, false); return End(); }
        }
        r.WriteMbps = written * block / 1e3 / Math.Max(wrote, .001); flush();
        if (ct.IsCancellationRequested) return End();
        var reading = new Meter(report, "Conferindo", Math.Max(1, written) * block, 60, 40); long? firstBad = null; long wrongAfter = 0, seen = 0, shift = 0;
        for (; seen < written && r.ReadErrors < MaxErrors; seen++)
        {
            var from = Read(seen, out var ms); if (ct.IsCancellationRequested) return End();
            read += ms; if (from == seen) good++; else { firstBad ??= seen; wrongAfter++; if (from > seen && shift == 0) shift = from.Value - seen; }
            reading.Tick((seen + 1) * block);
        }
        r.Tested = seen * block; r.ReadMbps = seen * block / 1e3 / Math.Max(read, .001);
        if (shift > 0) (r.Fake, r.Real) = (true, shift * block);
        else if (firstBad is { } f && written - f >= total / 100 && wrongAfter >= .9 * (seen - f) && seen == written) (r.Fake, r.Real) = (true, f * block);
        if (!r.Fake) Repeat();
        return End();
    }

    /// <summary>Pendrive, cartão ou um USB que esconde a saúde. Disco de verdade tem os testes dele.</summary>
    public static void Check(DiskInfo disk, SmartData? smart, bool confirmed)
    {
        if (disk.Bus is not ("USB" or "SD") || !disk.Flash) throw new AppException("Isso é só pra pendrive e cartão de memória. Pra HD ou SSD em adaptador USB, use os outros testes.");
        Eraser.Check(disk, confirmed);
        if (disk.Size > 2L << 40) throw new AppException("Isso é só pra pendrive e cartão de até 2 TB.");
    }

    public static FlashResult RunOnDisk(DiskInfo disk, bool full, Action<Live> report, Action<int, string> cell, CancellationToken ct)
    {
        using var alone = Eraser.Alone();
        return FlashFormatter.Guard(() =>
        {
            using var raw = new Eraser.PhysicalDisk(disk);
            raw.SetOffline(false); FlashFormatter.RequireWritable(raw); raw.Prepare(disk);
            var r = Run(raw, full, raw.Flush, report, cell, ct);
            for (var at = 0L; at < 16L << 20; at += RawIo.Size) raw.WriteZeros(at, RawIo.Size); // o Windows não pode achar que a marca é uma partição
            return r;
        });
    }
}

public static class FlashVerdict
{
    private static string Repeated(FlashResult f)
    {
        if (f.Faults.Count == 0) return "";
        int again = f.Faults.Count(x => x.Again), lost = f.Faults.Count(x => x.Reread && !x.Again), came = f.Faults.Count - again - lost;
        var said = new List<string>();
        if (again > 0) said.Add($"{again} não guardou nem gravando outra vez");
        if (lost > 0) said.Add($"{lost} perdeu o dado, mas aceitou quando gravei de novo");
        if (came > 0) said.Add($"{came} leu certo na segunda vez");
        return $" Repetindo os trocados: {string.Join("; ", said)}.{(again == 0 ? " Ele falha de vez em quando, e isso estraga arquivo sem avisar." : "")}";
    }

    public static Verdict Of(Report r)
    {
        var why = new List<Reason>(); var score = 100;
        void Add(Level level, int cost, string title, string text) { why.Add(new(level, title, text)); score -= cost; }
        string Gb(long b) => b >= 10e9 ? $"{b / 1e9:N0} GB" : $"{b / 1e9:0.#} GB";
        var f = r.Flash; var said = r.Disk.Size; var old = f is not null && r.When - f.When > TimeSpan.FromHours(12) ? $" Teste de {f.When:dd/MM/yyyy}." : "";

        if (f is { Fake: true })
            Add(Level.Ruim, 95, f.Real is > 0 and var real ? $"Diz que tem {Gb(said)}, mas só guarda uns {Gb(real)}" : $"Não guarda os {Gb(said)} que promete",
                "O que passar disso some sem avisar. É falso, ou a memória morreu dali pra frente. Se comprou agora, peça o dinheiro de volta.");
        else if (f is not null && f.Wrong + f.WriteErrors + f.ReadErrors > 0)
            Add(Level.Ruim, 85, "A memória está falhando", $"Pontos trocados: {f.Wrong}. Erros ao gravar: {f.WriteErrors}. Erros ao ler: {f.ReadErrors}.{Repeated(f)} Pendrive não tem conserto pra isso.");
        else if (f is { Passed: true, Full: true }) Add(Level.Bom, 0, "Guarda tudo que promete", $"Gravei e conferi os {Gb(f.Tested)}, sem nenhum erro." + old);
        else if (f is { Passed: true }) Add(Level.Bom, 10, "Passou no teste rápido", $"Gravei e conferi {Gb(f.Tested)} em pontos espalhados. É amostra{(f.Fewer ? ", e menor que o normal, porque ele grava devagar demais" : "")}: pra ter certeza, use Testar pendrive no Completo." + old);
        if (f is { Passed: true, WriteMbps: > 0 })
        {
            var speed = $"Grava a {f.WriteMbps:N0} MB/s e lê a {f.ReadMbps:N0}. Um filme de 4 GB leva {(4000 / f.WriteMbps is var sec && sec >= 90 ? $"uns {sec / 60:N0} min" : $"uns {Math.Max(1, sec):N0} s")} pra copiar.";
            if (f.WriteMbps < 6) Add(Level.Bom, 15, "Grava bem devagar", speed + " Serve pra documento e música."); else Add(Level.Bom, 0, "Velocidade medida", speed);
        }
        if (r.Capacity is { Wrong: > 0 } c) Add(Level.Ruim, 90, "Não guarda o que promete", $"Só {Gb(c.GoodBytes)} voltaram certos de {Gb(c.TestedBytes)} gravados.");
        else if (r.Capacity is { Errors: > 0 }) Add(Level.Ruim, 80, "Erros no teste de capacidade", "Falhou ao gravar ou ler os dados do teste.");
        if (r.Surface is { Bad: > 0 } s) Add(Level.Ruim, 80, $"{s.Bad} ponto(s) não leram", "Salve seus arquivos agora, antes de qualquer teste.");
        if (r.FullRead is { Bad: > 0 }) Add(Level.Ruim, 80, "Tem pedaços que não leem", $"{r.FullRead.Bad} no teste completo de leitura.");
        if (r.Erase is { Stopped: false, Passed: false }) Add(Level.Ruim, 80, "Falhou ao zerar", "Pode ter sobrado dado antigo.");
        if (r.Quick is { } q && Culprit.Failed(q)) Add(Level.Cuidado, 40, "Travou ou falhou no diagnóstico rápido", "Ligue em outra porta, direto no PC, e repita o Teste rápido. Se repetir, é ele.");
        if (r.Stability is { } t && !FullAudit.Steady(t)) Add(Level.Cuidado, 40, "Mau contato ou travadas", "Ligue em outra porta, direto no PC, e repita o Testar cabo e conexão. Se repetir, é ele.");
        if (r.Protected is { } locked) Add(Level.Cuidado, 45, "Está travado: só lê, não grava", locked);

        var worst = why.Count == 0 ? Level.Bom : why.Max(x => x.Level);
        var proved = f is { Passed: true } || r.Capacity is { Passed: true };
        if (r.Capacity is { Passed: true } && f is null) Add(Level.Bom, 0, "Guarda o que promete", $"Enchi o espaço livre e conferi {Gb(r.Capacity.TestedBytes)}.");
        if (worst == Level.Bom && !proved)
            return new(Level.Desconhecido, null, "Falta testar", "Lendo não deu erro, mas isso não diz se ele é falso ou se grava bem. Salve seus arquivos e use Testar pendrive.", null, null,
                [new(Level.Desconhecido, "Pendrive não conta a saúde dele", "Não existe SMART como em HD e SSD. Só gravando e lendo de volta dá pra saber."), .. why]);
        score = worst switch { Level.Ruim => Math.Clamp(score, 1, 30), Level.Cuidado => Math.Clamp(score, 31, 69), _ => Math.Clamp(score, 70, 100) };
        var (title, advice) = worst switch
        {
            Level.Ruim when f is { Fake: true } || r.Capacity is { Wrong: > 0 } => ("Não guarda o que diz", "Não confie nele. Arquivo grande vai sumir ou estragar."),
            Level.Ruim => ("Não use mais", "Salve o que for importante agora e troque."),
            Level.Cuidado => ("Toma cuidado", "Copie o que é importante pra outro lugar."),
            _ => ("Pode usar de boa", "Mas nunca deixe a única cópia num pendrive: ele morre sem avisar.")
        };
        return new(worst, score, title, advice, null, null, why.OrderByDescending(x => x.Level).ToList());
    }
}
