namespace PoolDiskAudit.Core;

/// <summary>Transforma os números no veredito verde, amarelo ou vermelho. Os limites ficam todos aqui.</summary>
public static class VerdictEngine
{
    /// <summary>A partir daqui é quente demais. O NVMe informa o próprio limite.</summary>
    public static int HeatLimit(DiskKind kind, SmartData? s) => kind == DiskKind.Hdd ? 55 : s?.TemperatureLimit is >= 50 and <= 100 and var own ? own : 70;

    /// <summary>Por quanto tempo um zeramento completo vale como teste da superfície.</summary>
    public const int ProofDays = 7;

    /// <param name="proven">Último teste do disco inteiro que passou, se ainda serve de prova.</param>
    /// <param name="when">Data da análise. Sem ela, vale agora.</param>
    public static Verdict Evaluate(SmartData? s, SurfaceResult? surface, DiskKind kind, CapacityResult? capacity = null, EraseResult? erase = null, ThermalResult? thermal = null,
        DateTime? proven = null, DateTime? when = null, ReadResult? fullRead = null, StabilityResult? stability = null, SelfTestResult? selfTest = null, RescueResult? rescue = null, SpeedScore? speed = null, ReviveResult? revive = null, KnockResult? knock = null, TwoWayResult? twoWay = null, QuickResult? quick = null, DateTime? quickWhen = null, CulpritResult? culprit = null, SweepResult? sweep = null, List<Reason>? grew = null, int speedLost = 0, bool dropped = false)
    {
        var reasons = new List<Reason>();
        var score = 100;
        void Add(Level level, int cost, string title, string text) { reasons.Add(new(level, title, text)); score -= cost; }
        // Conta erros: a partir de 1 é cuidado, a partir de "bad" é ruim.
        void Count(long? n, long bad, string title, string text)
        {
            if (n is > 0) Add(n >= bad ? Level.Ruim : Level.Cuidado, n >= bad ? 70 : 35, $"{n:N0} {title}", text);
        }

        var solved = culprit is { Who: "disco", Sure: "confirmado" or "provavel" };
        if (culprit is { Who: "disco", Sure: "confirmado" }) Add(Level.Ruim, 10, "Confirmado: o defeito é do disco", string.Join(" ", culprit.Disk));
        if (sweep is { } w0)
        {
            if (w0.Bad > 0) Add(w0.Bad > 1 ? Level.Ruim : Level.Cuidado, w0.Bad > 1 ? 70 : 35, $"{(w0.Bad == 1 ? "1 ponto não leu" : w0.Bad + " pontos não leram")} na auditoria", "Tentei duas vezes no mesmo lugar.");
            if (w0.Flaky > 0) Add(Level.Cuidado, 31, "Leu só na segunda tentativa", $"Aconteceu {w0.Flaky} vez(es) na auditoria.");
            if (w0.Disconnected) Add(Level.Cuidado, 45, "Sumiu do Windows na auditoria", solved ? "" : Culprit.Trade);
            else if (w0.Stalls > 0) Add(w0.Stalls >= 3 ? Level.Cuidado : Level.Bom, w0.Stalls >= 3 ? 35 : 8, $"Travou {w0.Stalls} vez(es) na varredura", $"A pior durou {w0.WorstMs / 1000:0.#} s, com o PC livre.");
            if (w0.Areas.Count(x => x.Again == true) is > 0 and var lazy) Add(Level.Bom, 8, $"{lazy} trecho(s) lento(s) na auditoria", "Continuaram lentos quando voltei lá.");
        }
        foreach (var g in grew ?? []) Add(g.Level, g.Level == Level.Ruim ? 70 : 31, g.Title + " durante a auditoria", g.Text);
        if (quick is { } q)
        {
            var trade = solved ? "" : "Desligue o PC, troque o cabo de dados, a porta e o cabo de energia, e repita o Teste rápido. Se continuar com tudo trocado, é o disco.";
            var day = quickWhen is { } seenAt ? $" de {seenAt:dd/MM HH:mm}" : ""; // veio de uma análise anterior
            string N(int n, string one, string many) => n == 1 ? "1 " + one : $"{n:N0} {many}";
            var where = q.Again > 0 && q.Again >= q.Gone ? "Voltei nos lugares e continuaram ruins: parece defeito em pontos fixos do disco. O Teste completo mostra onde."
                : q.Again + q.Gone == 0 ? trade : "Voltei nos lugares e a maioria respondeu bem: é algo que vai e volta" + (solved ? "." : ", como cabo, energia, porta ou a placa do disco. " + trade);
            if (q.Parts is not null)
            {
                // O teste por trechos sabe onde deu problema: o próximo passo é olhar o disco inteiro.
                var places = BlockCheck.Places(q); var full = fullRead is null || fullRead.When < q.When ? "Faça o Teste completo pra ver o disco inteiro. " : "";
                where = (places.Length > 0 ? $"Foi {places} do disco. " : "") + full + where.Replace(" O Teste completo mostra onde.", "");
                if (q.SlowParts > 0) Add(Level.Cuidado, 33, $"{N(q.SlowParts, "trecho bem mais lento", "trechos bem mais lentos")} que o resto no Teste rápido{day}", $"{(places.Length > 0 ? $"Foi {places} do disco. " : "")}Medi de novo e continuou lento. {full}".Trim());
                if (q.WriteLags) Add(Level.Cuidado, 33, $"Grava a menos da metade da velocidade de leitura{day}", $"Gravou a {q.WriteMbps:N0} MB/s e leu a {q.ReadMbps:N0} MB/s. Num HD, as duas deviam ser parecidas. {full}".Trim());
            }
            if (q.Disconnected) Add(Level.Cuidado, 45, $"Sumiu do Windows no Teste rápido{day}", trade);
            // Dois erros ou mais que se repetem no mesmo lugar valem como duas falhas na superfície: é vermelho. Se vão e voltam, pode ser cabo, e fica amarelo.
            var settled = q.Errors >= 2 && q.Again > 0 && q.Again >= q.Gone;
            if (q.Errors > 0) Add(settled ? Level.Ruim : Level.Cuidado, settled ? 80 : 45, $"{N(q.Errors, "erro", "erros")} no Teste rápido{day}", $"{q.ReadErrors} lendo e {q.WriteErrors} gravando. " + where);
            if (q.Mismatches > 0) Add(Level.Cuidado, 45, $"Gravei uma coisa e li outra {N(q.Mismatches, "vez", "vezes")}", "Enquanto não achar a causa, não guarde nada nele. " + trade);
            if (q.CrcAdded > 0) Add(Level.Cuidado, 31, $"+{q.CrcAdded} erros de comunicação no Teste rápido{day}", "Quase sempre é cabo. " + trade);
            if (q.Stalls > 0) Add(q.Stalls >= 3 ? Level.Cuidado : Level.Bom, q.Stalls >= 3 ? 35 : 8, $"Travou ou caiu muito {N(q.Stalls, "vez", "vezes")} no Teste rápido{day}",
                $"{q.Stalls - q.WriteStalls} lendo e {q.WriteStalls} gravando, com o PC livre. A pior demorou {q.WorstMs / 1000:0.#} s{(q.Ran > 0 ? $", e o disco passou {100 * Math.Min(1, q.StallSeconds / q.Ran):0}% do teste parado" : "")}. " + (q.Enough ? $"Terminei antes, aos {q.Ran / 60:0.#} min, porque isso já bastava. " : "") + where);
            // Num HD vazio, lendo sem gravar, nenhum trecho sai do prato: não deu erro, mas também não provou nada do disco.
            var onlyAir = q is { Hollow: true, Wrote: false, RealVisits: 0, Parts: not null };
            if (q.Clean) Add(Level.Bom, 0, onlyAir ? $"Teste rápido{day} só achou área vazia" : $"Passou no Teste rápido{day}", q.Parts is not null
                ? $"{(q.Wrote ? $"Gravei {q.WroteBytes / 1e9:N0} GB a {q.WriteMbps:N0} MB/s, {(q.ReadBytes >= q.WroteBytes ? "li tudo de volta" : $"li de volta {q.ReadBytes / 1e9:N0} GB")} a {q.ReadMbps:N0} MB/s e veio igual{(q.ReadBytes >= q.WroteBytes ? "" : ". O tempo acabou antes de eu reler o resto")}" : $"Li {q.ReadBytes / 1e9:N0} GB{(q.ReadMbps > 0 ? $" a {q.ReadMbps:N0} MB/s" : "")}, sem gravar")}, em {q.Regions} trechos, um a cada 5% do disco. Levou {q.Ran / 60:0.#} min. {(q.Hollow ? $"Em {q.Visits - q.RealVisits} trechos o HD respondeu sem ler o prato, porque a área está vazia: neles, só a conexão foi testada. " : "")}É uma amostra: não garante o disco inteiro."
                : $"{q.Visits:N0} paradas em {q.Regions} regiões, {(q.Wrote ? "lendo e gravando" : "só lendo")}, em {q.Ran / 60:0.#} min. {FullAudit.Unread(q.Hollow ? q.Visits - q.RealVisits : 0, q.Visits)}É uma amostra: não garante o disco inteiro.");
        }
        if (s is not null)
        {
            var hdd = kind == DiskKind.Hdd;
            if (kind != DiskKind.Nvme && s.Passed == false)
                Add(Level.Ruim, 80, "O próprio disco avisou que vai falhar", "O autodiagnóstico SMART reprovou o disco.");
            else if (s.Attributes.Any(a => a.FailingNow && a.Id is not (190 or 194)))
                Add(Level.Ruim, 70, "Indicador abaixo do limite do fabricante", string.Join(", ", s.Attributes.Where(a => a.FailingNow && a.Id is not (190 or 194)).Select(a => a.Name)));
            if (s.SelfTestFailed) Add(Level.Ruim, 60, "Falhou no último autoteste", "O teste interno do disco encontrou erro.");

            if ((s.CriticalWarning & 0b11101) != 0)
                Add(Level.Ruim, 80, "Alerta crítico do NVMe", "O SSD avisou de falta de reserva, perda de confiabilidade ou modo somente leitura.");

            if (hdd) Count(s.Reallocated, 50, "setores remapeados", "Setores que morreram e foram trocados pela reserva do disco.");
            else if (s.Reallocated is > 0) Add(Level.Bom, 3, $"{s.Reallocated:N0} blocos trocados", "Em SSD, alguns blocos trocados pela reserva são normais.");
            Count(s.Pending, 10, "setores instáveis", "O disco não consegue ler esses setores direito.");
            Count(s.Uncorrectable, 10, "setores sem correção", "Os dados desses setores não puderam ser recuperados.");
            Count(s.ReportedErrors, 20, "erros de leitura sem correção", "Erros que o disco já registrou durante o uso.");
            Count(s.MediaErrors, 50, "erros de integridade", "O SSD já falhou ao ler ou gravar dados.");

            if (s.Spare is { } spare && s.SpareThreshold is { } min)
            {
                if (spare <= min) Add(Level.Ruim, 70, $"Reserva do SSD em {spare}%", "Quase não há blocos reservas pra trocar os que falharem.");
                else if (spare <= min + 20) Add(Level.Cuidado, 35, $"Reserva do SSD em {spare}%", "Os blocos reservas estão acabando.");
            }
            if (s.WearPercent is { } wear && !hdd)
            {
                if (wear >= 100) Add(Level.Ruim, 70, "Vida útil esgotada", "Já passou do desgaste previsto pelo fabricante. Pode funcionar mais um tempo, mas sem garantia.");
                else if (wear >= 80) Add(Level.Cuidado, 40, $"SSD bem gasto: {wear}% usado", "Está chegando no fim do desgaste previsto.");
                else score -= wear / 4;
            }
            if (s.Temperature is { } t && (thermal is null || thermal.Max < thermal.Limit)) // senão, a regra de baixo já conta
            {
                if (t >= HeatLimit(kind, s)) Add(Level.Cuidado, 31, $"Quente demais: {t} °C", "Melhore a ventilação e analise de novo.");
            }
            if (s.CrcErrors is > 0) Add(Level.Bom, 2, $"{s.CrcErrors:N0} erros de comunicação", "Costuma ser cabo ou adaptador, não o disco. Se o número subir, troque o cabo.");
            foreach (var a in s.Attributes.Where(a => a.FailedBefore || a.FailingNow && a.Id is 190 or 194))
                if (a.Id is 190 or 194) Add(Level.Bom, 3, "Já esquentou demais no passado", "A temperatura passou do limite do fabricante em algum momento. Cuide da ventilação.");
                else Add(Level.Cuidado, 31, "Indicador já ficou abaixo do limite", $"{a.Name} falhou no passado e depois se recuperou.");
            if (hdd && s.LoadCycles is > 200000) Add(Level.Bom, 4, $"{s.LoadCycles:N0} estacionamentos da cabeça", "Desgaste mecânico acumulado. Sozinho não é defeito.");
            if (hdd && s.Hours is > 30000) Add(Level.Bom, 8, $"{s.Hours:N0} horas ligado", "Disco rodado. Só isso não é defeito, mas mantenha backup.");
        }

        if (surface is { Bad: > 0 })
            Add(surface.Bad >= 2 ? Level.Ruim : Level.Cuidado, surface.Bad >= 2 ? 80 : 45, $"{surface.Bad} falhas de leitura na superfície", "O app não conseguiu ler pontos do disco.");
        // Erro lendo em sequência é falha de leitura igual às da superfície: somam pra decidir entre amarelo e vermelho.
        if (speedLost > 0)
        {
            var unread = (surface?.Bad ?? 0) + speedLost;
            Add(unread >= 2 ? Level.Ruim : Level.Cuidado, unread >= 2 ? 80 : 45, speedLost == 1 ? "1 trecho não leu na medida de velocidade" : $"{speedLost} trechos não leram na medida de velocidade",
                "O disco deu erro ou não respondeu lendo em sequência. O Teste completo mostra onde fica o defeito.");
        }
        if (dropped) Add(Level.Cuidado, 45, "Sumiu do Windows durante a análise", "A análise não terminou. Desligue o PC, troque o cabo de dados, a porta e o cabo de energia, e analise de novo. Se continuar com tudo trocado, é o disco.");
        if (surface is { Tested: > 0 } && surface.Slow * 50 > surface.Tested)
            Add(Level.Cuidado, 31, $"{surface.Slow} pontos lentos", "Demoraram bem mais que o normal pra responder.");
        if (surface is { StoppedEarly: true, Bad: < 2 })
            Add(Level.Cuidado, 31, "Teste de superfície incompleto", "O disco respondeu devagar demais e o tempo acabou.");

        if (fullRead is { Bad: > 0 })
            Add(fullRead.Bad >= 2 ? Level.Ruim : Level.Cuidado, fullRead.Bad >= 2 ? 80 : 45, fullRead.Bad == 1 ? "1 trecho com defeito no disco inteiro" : $"{fullRead.Bad} trechos com defeito no disco inteiro",
                $"Não consegui ler esses pedaços de 64 KB. O primeiro fica em {fullRead.BadAt[0] / 1e9:0.#} GB." + (fullRead.StoppedEarly ? " Parei antes do fim pra não forçar o disco." : ""));
        else if (fullRead is { } f && f.Read == f.Size)
        {
            if (f.SkippedBytes * 10 > f.Size) Add(Level.Bom, 0, "Leitura completa sem falha, mas com áreas vazias", $"Em {100.0 * f.SkippedBytes / f.Size:0}% do disco o HD respondeu sem ler o prato. Só Apagar disco inteiro, no Completo, testa essas áreas, e isso apaga tudo.");
            else Add(Level.Bom, 0, "Disco inteiro lido sem defeito", "Todos os setores responderam na leitura completa.");
        }
        if (fullRead is { Slow: > 0, Pace: null } && fullRead.Slow * 200L > fullRead.Read / RawIo.Size)
            Add(Level.Cuidado, 31, $"{fullRead.Slow} trechos lentos na leitura completa", "Demoraram bem mais que o normal. Se outro programa estava usando o disco, repita o teste.");
        if (selfTest is { Passed: true }) Add(Level.Bom, 0, $"Passou no autoteste {(selfTest.Full ? "completo" : "rápido")}", selfTest.Full ? "O próprio disco se testou por inteiro e não achou defeito." : "O próprio disco testou as partes principais e não achou defeito.");
        else if (selfTest is { Passed: false } && s?.SelfTestFailed != true) Add(Level.Ruim, 60, "Falhou no autoteste", "O teste interno do disco encontrou erro.");
        if (rescue is { Lost: > 0 })
            Add(rescue.Lost > 65536 ? Level.Ruim : Level.Cuidado, rescue.Lost > 65536 ? 80 : 45, $"{rescue.Lost / 1024:N0} KB sem leitura no resgate", $"Nem insistindo o disco leu esses pedaços. O primeiro fica em {rescue.LostAt[0] / 1e9:0.#} GB.");
        if (stability is { } st)
        {
            const string swap = "Troque o cabo, a porta ou o adaptador e repita o Testar cabo e conexão: pode não ser culpa do disco.";
            var time = $"{st.Ran / 60:0.#} min";
            if (st.Disconnected) Add(Level.Cuidado, 31, $"Desconectou no teste de cabo e conexão, em {time}", swap);
            if (st.Mismatches > 0) Add(Level.Cuidado, 31, $"{st.Mismatches} leituras voltaram trocadas", "O mesmo lugar do disco devolveu dados diferentes. " + swap);
            if (st.CrcAdded > 0) Add(Level.Cuidado, 31, $"+{st.CrcAdded} erros de comunicação durante o teste", "O próprio disco registrou. É quase sempre cabo ou adaptador. " + swap);
            if (st.Failed > 0) Add(Level.Cuidado, 45, $"{st.Failed} leituras falharam no teste de cabo e conexão", swap + " Se continuar, rode o Teste completo pra ver se são setores ruins.");
            if (st.Hangs > 0) Add(st.Hangs >= 3 ? Level.Cuidado : Level.Bom, st.Hangs >= 3 ? 31 : 3, $"Travou {st.Hangs} {(st.Hangs == 1 ? "vez" : "vezes")} no teste de cabo e conexão", $"A pior demorou {st.WorstMs / 1000:0.#} s pra responder. " + swap);
            if (st.Clean) Add(Level.Bom, 0, $"Conexão estável por {time}", $"{st.Reads:N0} leituras aleatórias, sem erro, travada nem queda. {FullAudit.Unread(st.Instant, st.Reads)}".TrimEnd());
        }
        if (surface is { Instant: > 0 } && surface.Instant * 10 > surface.Tested)
        {
            var skipped = $"Em {surface.Instant} de {surface.Tested} pontos o HD respondeu sem ler o prato, porque a área está vazia.";
            var age = (when ?? DateTime.Now) - proven;
            if (age >= TimeSpan.Zero && age < TimeSpan.FromDays(ProofDays))
                Add(Level.Bom, 0, "Superfície já provada num teste completo", $"{skipped} Não descontei nada, porque o teste do disco inteiro de {proven:dd/MM/yyyy HH:mm} passou sem erro. Vale até {proven!.Value.AddDays(ProofDays):dd/MM/yyyy HH:mm}.");
            else if (age >= TimeSpan.Zero)
                Add(Level.Bom, 5, "Teste completo já ficou velho", $"{skipped} O último teste do disco inteiro foi em {proven:dd/MM/yyyy}, há {(int)age.Value.TotalDays} dias. Pra recuperar os 5 pontos, faça outro Teste completo.");
            else
                Add(Level.Bom, 5, "Superfície testada só em parte", $"{skipped} Só Apagar disco inteiro, no Completo, testa essas áreas, e isso apaga tudo.");
        }
        if (speed is { } v)
        {
            var got = v is { MeasuredAt: { } place, Measured: { } there }
                ? $"Leu a {there:N0} MB/s em {place}% do disco, porque o começo não deu medida. Pela conta, isso equivale a uns {v.Mbps:N0} MB/s no começo. Pra esse tipo de disco, o normal é uns {v.Expected:N0} ou mais."
                : $"Leu a {v.Mbps:N0} MB/s. Pra esse tipo de disco, o normal é uns {v.Expected:N0} ou mais.";
            if (v.Busy && v.Points is null) Add(Level.Bom, 0, "Lento, mas com o PC ocupado", $"{got} Outro programa estava usando o disco ou o processador na hora, então não descontei. Feche tudo e analise de novo.");
            else if (v.Adapter) Add(Level.Bom, 0, "Lento pelo USB", $"{got} Pode ser a porta ou o adaptador, então não descontei. Pra saber, ligue direto no SATA.");
            else if (v.Points is < 20) Add(Level.Cuidado, 31, $"Muito lento: velocidade {v.Points}/100", $"{got} Medi duas vezes.");
            else if (v.Points is < 80 and var p) Add(Level.Bom, p < 40 ? 15 : p < 60 ? 8 : 3, $"Abaixo do normal: velocidade {p}/100", $"{got} Medi duas vezes, sem outro programa atrapalhando.");
            else if (v.Overall is { } real) Add(real < 40 ? Level.Cuidado : Level.Bom, 0, $"Velocidade {real}/100", $"{got} Mas {v.Why}."); // o desconto já entrou no motivo de cada problema
            else if (v.Points is { } full) Add(Level.Bom, 0, $"Velocidade {full}/100", got);
            if (!v.Busy && v.Best is { } best && v.Mbps < best * .65)
                Add(v.Mbps < best * .4 ? Level.Cuidado : Level.Bom, v.Mbps < best * .4 ? 31 : 8, $"Ficou {100 - 100 * v.Mbps / best:0}% mais lento que ele mesmo", $"Já leu a {best:N0} MB/s aqui, em {v.BestWhen:dd/MM/yyyy}. Agora leu a {v.Mbps:N0}.");
            if (v.Dips.Count > 0) Add(Level.Bom, 5, $"Trecho lento em {string.Join("%, ", v.Dips)}% do disco", "Bem mais lento que os vizinhos, nas duas medidas. O Teste completo mostra se é defeito.");
        }
        foreach (var (pace, work) in new[] { (fullRead?.Pace, "no teste completo"), (erase?.Pace, "no zeramento") })
        {
            if (pace is null) continue;
            if (pace.Confirmed > 0) Add(pace.Confirmed >= 3 ? Level.Cuidado : Level.Bom, pace.Confirmed >= 3 ? 31 : 8, pace.Confirmed == 1 ? $"1 ponto lento de verdade {work}" : $"{pace.Confirmed} pontos lentos de verdade {work}",
                $"Voltei nesses lugares e continuaram lentos: é o disco, não o PC. O primeiro fica em {pace.ConfirmedAt[0] / 1e9:0.#} GB.");
            string Spot(SlowArea a) => $"{a.From / 1e9:N0} a {a.To / 1e9:N0} GB ({a.Mbps:N0} MB/s, onde o normal era {a.Normal:N0})";
            string Few(List<SlowArea> l) => string.Join("; ", l.Take(3).Select(Spot)) + (l.Count > 3 ? $"; e mais {l.Count - 3}" : "");
            var still = pace.Areas.Where(a => a.Again == true).ToList(); var others = pace.Areas.Where(a => a.Again != true).ToList();
            if (still.Count > 0) Add(still.Count >= 3 ? Level.Cuidado : Level.Bom, still.Count >= 3 ? 31 : 8, still.Count == 1 ? $"1 trecho lento de verdade {work}" : $"{still.Count} trechos lentos de verdade {work}",
                $"Voltei neles e continuaram devagar: {Few(still)}. A opção Usar disco com defeito consegue isolar.");
            if (others.Count > 0) Add(Level.Bom, 0, others.Count == 1 ? $"1 trecho ficou lento {work}" : $"{others.Count} trechos ficaram lentos {work}",
                $"{Few(others)}. {(others.All(a => a.Again == false) ? "Na volta responderam bem, então não descontei." : "Não deu pra confirmar em todos.")} Se aparecerem no mesmo lugar em outro teste, é o disco.");
            if (pace.Passed > 0) Add(Level.Bom, 0, pace.Passed == 1 ? $"1 engasgo passageiro {work}" : $"{pace.Passed} engasgos passageiros {work}",
                "Voltei nesses lugares e responderam rápido, então não descontei. " + (pace.Busy > 0 ? $"Em {pace.Busy}, outro programa usava o disco ou o processador estava cheio." : "O disco ou o PC só estava ocupado naquela hora."));
            if (pace.Resets > 0)
                if (pace.Mates.Count == 0) Add(Level.Cuidado, 31, $"O Windows precisou destravar o disco {pace.Resets} {(pace.Resets == 1 ? "vez" : "vezes")} {work}", "Ele estava sozinho na controladora. Troque o cabo e a porta e repita o Teste rápido: se continuar, é o disco.");
                else Add(Level.Bom, 3, $"A controladora travou {pace.Resets} {(pace.Resets == 1 ? "vez" : "vezes")} {work}", $"O Windows não diz qual disco causou. Na mesma controladora estava: {string.Join(", ", pace.Mates)}. Repita só com este ligado.");
        }
        if (twoWay is { } tw)
        {
            var facts = $"No disco inteiro, lê a {tw.Read:N0} MB/s e grava a {tw.Write:N0}.";
            var where = tw.Places.Count == 0 ? "" : $" Caiu mais em {string.Join(", ", tw.Places.Take(3).Select(p => $"{p.From / 1e9:N0} a {p.To / 1e9:N0} GB"))}{(tw.Places.Count > 3 ? " e outros trechos" : "")}.";
            if (tw.Slow == "igual") Add(Level.Bom, 0, "Lê e grava no mesmo ritmo", facts + " É o normal num HD." + where);
            else if (tw.Busy) Add(Level.Bom, 0, "Leitura e gravação diferentes, mas com o PC ocupado", facts + " Outro programa atrapalhou boa parte do trabalho, então não descontei. Repita com o PC livre.");
            else
            {
                var bad = tw.Percent < 60; var write = tw.Slow == "gravacao";
                Add(bad ? Level.Cuidado : Level.Bom, bad ? 31 : 5, write ? $"Lê bem, mas grava devagar: {tw.Percent}% da leitura" : $"Grava bem, mas lê devagar: {tw.Percent}% da gravação",
                    facts + " Num HD bom, as duas são quase iguais." + where + (write ? " Pode ser a cabeça gravando mal, vibração ou falta de energia. Em HD do tipo SMR, gravar bem mais devagar é normal: confira o modelo antes de culpar o disco." : " O disco pode estar insistindo pra ler setores fracos.") + (solved ? "" : " Troque o cabo de energia e repita o Teste rápido: se continuar, é o disco."));
            }
        }
        if (knock is not null)
            Add(knock.Strong ? Level.Ruim : Level.Cuidado, knock.Strong ? 70 : 31, knock.Strong ? "Fortes sinais de batida de agulha" : "Possível batida de agulha",
                $"Sinais: {string.Join("; ", knock.Signs)}. " + (knock.Strong ? "Pare de usar. Se tem algo importante nele, vá direto em Salvar disco morrendo." : "Eu não escuto o disco: encoste o ouvido nele trabalhando. Se ouvir estalo repetido, pare e use o Salvar disco morrendo. Cabo ou energia ruim também travam assim."));
        if (revive is { } life2)
            Add(Level.Cuidado, 31, "Disco em sobrevida", (life2.Treated == 0 ? "Não tinha ponto ruim pra regravar. " : $"Regravei {life2.Treated} pontos ruins e {life2.Healed} voltaram. ") + $"Está usando {life2.Length / 1e9:N0} de {life2.Size / 1e9:N0} GB{(life2.Parts > 1 ? $", em {life2.Parts} partições" : "")}{(life2.Zones > 0 ? ", longe dos trechos que engasgaram" : "")}. Pode falhar sem avisar: só coisa que você pode perder.");
        if (thermal is not null && thermal.Max >= thermal.Limit)
        {
            var time = thermal.SecondsOver >= 60 ? $"uns {thermal.SecondsOver / 60:0} min" : "menos de 1 min";
            var paused = thermal.Pauses > 0 ? $" O app pausou {(thermal.Pauses == 1 ? "1 vez" : thermal.Pauses + " vezes")} pra ele esfriar." : "";
            // Um pico curto não rebaixa o disco: pode ser só falta de ventilação na bancada.
            if (thermal.Max >= thermal.Limit + ThermalWatch.CriticalMargin || thermal.SecondsOver >= 300)
                Add(Level.Cuidado, 31, $"Esquentou demais trabalhando: {thermal.Max} °C", $"Ficou {time} em {thermal.Limit} °C ou mais. Melhore a ventilação e teste de novo.{paused}");
            else Add(Level.Bom, 5, $"Pico de {thermal.Max} °C trabalhando", $"Ficou {time} em {thermal.Limit} °C ou mais. Fique de olho na ventilação.");
        }
        if (erase is { Stopped: false, Passed: false })
            Add(Level.Ruim, 80, "Falhou ao zerar o disco", $"{erase.WriteErrors} trechos não gravaram, {erase.ReadErrors} não leram e {erase.NotZero} não ficaram zerados. Pode ter sobrado dado antigo.");
        if (capacity is { Wrong: > 0 })
            Add(Level.Ruim, 90, "Não guarda o que promete", $"Só {capacity.GoodBytes / 1e9:0} GB voltaram certos de {capacity.TestedBytes / 1e9:0} GB gravados. É sinal de capacidade falsa ou memória com defeito.");
        else if (capacity is { Errors: > 0 })
            Add(Level.Ruim, 80, "Erros no teste de capacidade", "O disco falhou ao gravar ou ler os dados do teste.");

        var worst = reasons.Count == 0 ? Level.Bom : reasons.Max(r => r.Level);
        if (s is null && worst != Level.Ruim) // sem SMART não dá pra dizer que está bom
        {
            var blind = new Reason(Level.Desconhecido, "Não consegui ler a saúde (SMART)", "O adaptador pode estar bloqueando. Ligue direto na SATA ou use outro adaptador.");
            if (worst == Level.Bom) { reasons.Insert(0, blind); return new(Level.Desconhecido, null, "Não dá pra garantir", "Sem os dados de saúde, eu não posso dizer que esse disco está bom.", null, null, reasons); }
            reasons.Add(blind); // já tem defeito medido: o cinza esconderia ele, então segue amarelo e avisa que faltou a saúde
        }

        score = worst switch { Level.Ruim => Math.Clamp(score, 1, 30), Level.Cuidado => Math.Clamp(score, 31, 69), _ => Math.Clamp(score, 70, 100) };
        int? life = kind != DiskKind.Hdd && s?.WearPercent is { } w ? Math.Clamp(100 - w, 0, 100) : null;
        if (worst == Level.Bom && reasons.Count == 0) reasons.Add(new(Level.Bom, "Nenhum sinal de defeito", "Os indicadores lidos estão dentro do normal."));
        var (headline, advice) = worst switch
        {
            Level.Ruim => ("Não use mais", "Salve o que for importante agora e troque esse disco."),
            Level.Cuidado => ("Toma cuidado", "Faça backup e não deixe nada importante só nele."),
            _ => ("Pode usar de boa", "Mesmo assim, mantenha backup: nenhum disco avisa sempre antes de falhar.")
        };
        return new(worst, score, headline, advice, life, LifeText(s, kind, worst), reasons.OrderByDescending(r => r.Level).ToList());
    }

    private static string? LifeText(SmartData? s, DiskKind kind, Level level)
    {
        if (kind == DiskKind.Hdd) return level switch
        {
            Level.Ruim => "Risco alto de falhar", Level.Cuidado => "Risco médio de falhar", _ => "Risco baixo de falhar"
        };
        if (level == Level.Ruim || s?.WearPercent is not { } wear) return null;
        if (wear < 3 || s.Hours is not >= 500) return "Pouco uso ainda pra estimar em anos";
        var years = (double)s.Hours * (100 - wear) / wear / (8 * 365);
        return years > 10 ? "Mais de 10 anos no ritmo atual, com 8 h por dia"
            : years < 1 ? "Menos de 1 ano no ritmo atual, com 8 h por dia"
            : $"Cerca de {years:0.#} anos no ritmo atual, com 8 h por dia";
    }
}
