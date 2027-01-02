using PoolDiskAudit.Core;

var failed = 0;
void Check(string name, bool ok) { Console.WriteLine($"{(ok ? "OK   " : "FALHA")} {name}"); if (!ok) failed++; }

if (Array.IndexOf(args, "--imagem") is >= 0 and var img) // --imagem <arquivo .vhd fixo> <pasta de saída> [busca]
{
    using var file = File.OpenRead(args[img + 1]);
    return Recover(new FileSource(file), args[img + 2], args.Length > img + 3);
}
static string Ata(int rotation, bool passed, params (int id, string name, int value, string raw)[] attrs) =>
    $$"""{"model_name":"TESTE","rotation_rate":{{rotation}},"smart_status":{"passed":{{(passed ? "true" : "false")}}},"power_on_time":{"hours":9000},"temperature":{"current":35},"ata_smart_attributes":{"table":[{{string.Join(",", attrs.Select(a => $$"""{"id":{{a.id}},"name":"{{a.name}}","value":{{a.value}},"worst":{{a.value}},"thresh":0,"when_failed":"","raw":{"value":999999,"string":"{{a.raw}}"} }"""))}}]} }""";
static string Nvme(int warning, int used, int spare, int media) =>
    $$"""{"smart_status":{"passed":{{(warning == 0 ? "true" : "false")}}},"power_on_time":{"hours":3000},"temperature":{"current":40},"nvme_smart_health_information_log":{"critical_warning":{{warning}},"percentage_used":{{used}},"available_spare":{{spare}},"available_spare_threshold":10,"media_errors":{{media}},"data_units_written":2000000} }""";
static Verdict V(string json, SurfaceResult? surface = null) { var s = SmartReader.Parse(json)!; return VerdictEngine.Evaluate(s, surface, s.Kind); }
var ok = new SurfaceResult { Planned = 400, Tested = 400 };

(int, string, int, string) R(string raw) => (5, "Reallocated_Sector_Ct", 100, raw);
if (args.Contains("--ext4")) { Ext4Linux.Run(Check); Console.WriteLine(failed == 0 ? "Tudo certo." : $"{failed} falha(s)."); return failed; }
if (args.Contains("--trechos")) { Trechos(); Console.WriteLine($"memória: {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB"); Console.WriteLine(failed == 0 ? "Tudo certo." : $"{failed} falha(s)."); return failed; }
Check("HD limpo é verde", V(Ata(7200, true, R("0")), ok).Level == Level.Bom);
Check("HD com 3 remapeados é amarelo", V(Ata(7200, true, R("3")), ok).Level == Level.Cuidado);
Check("HD com 50 remapeados é vermelho", V(Ata(7200, true, R("50")), ok).Level == Level.Ruim);
Check("Análise: erro lendo na medida de velocidade não sai verde", VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, speedLost: 1) is { Level: Level.Cuidado } oneLost && oneLost.Reasons.Any(r => r.Title.Contains("não leu na medida de velocidade"))
    && VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, speedLost: 2).Level == Level.Ruim
    && VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), new SurfaceResult { Planned = 400, Tested = 400, Bad = 1 }, DiskKind.Hdd, speedLost: 1).Level == Level.Ruim
    && VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd).Level == Level.Bom);
Check("Sem SMART: defeito medido fica amarelo com o aviso, e sem defeito continua cinza", VerdictEngine.Evaluate(null, new SurfaceResult { Planned = 400, Tested = 400, Bad = 1 }, DiskKind.Hdd) is { Level: Level.Cuidado } blind1 && blind1.Reasons.Any(r => r.Title.Contains("SMART"))
    && VerdictEngine.Evaluate(null, ok, DiskKind.Hdd).Level == Level.Desconhecido);
Check("Teste rápido: erros que se repetem no mesmo lugar são vermelho, e os que vão e voltam são amarelo", VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, quick: new() { Visits = 20, Regions = 20, ReadErrors = 3, Again = 2 }).Level == Level.Ruim
    && VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, quick: new() { Visits = 20, Regions = 20, ReadErrors = 3, Gone = 2 }).Level == Level.Cuidado
    && VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, quick: new() { Visits = 20, Regions = 20, ReadErrors = 1, Again = 1 }).Level == Level.Cuidado);
Check("Teste rápido: lendo só área vazia, o título não diz que passou", VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, quick: new() { Visits = 20, RealVisits = 0, Regions = 20, Hollow = true, ReadBytes = 40_000_000_000, Parts = [] }).Reasons is var air && air.Any(r => r.Title == "Teste rápido só achou área vazia") && !air.Any(r => r.Title.StartsWith("Passou"))
    && VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, quick: new() { Visits = 20, RealVisits = 3, Regions = 20, Hollow = true, ReadBytes = 40_000_000_000, Parts = [] }).Reasons.Any(r => r.Title == "Passou no Teste rápido"));
Check("Teste rápido: só diz que leu tudo de volta se leu mesmo", VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, quick: new() { Visits = 20, RealVisits = 20, Regions = 20, Wrote = true, WroteBytes = 20_000_000_000, ReadBytes = 10_000_000_000, ReadMbps = 100, WriteMbps = 100, Parts = [] }).Reasons.Any(r => (r.Title + r.Text).Contains("li de volta 10 GB") && (r.Title + r.Text).Contains("antes de eu reler"))
    && VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, quick: new() { Visits = 20, RealVisits = 20, Regions = 20, Wrote = true, WroteBytes = 20_000_000_000, ReadBytes = 20_000_000_000, ReadMbps = 100, WriteMbps = 100, Parts = [] }).Reasons.Any(r => (r.Title + r.Text).Contains("li tudo de volta")));
{
    var rec = new byte[1024]; BitConverter.TryWriteBytes(rec.AsSpan(20), (ushort)56); BitConverter.TryWriteBytes(rec.AsSpan(56), 0x10u); BitConverter.TryWriteBytes(rec.AsSpan(60), 0x7FFFFFF0u);
    var calm14 = false; try { calm14 = Ntfs.ClusterOf(rec) == 0; } catch (Exception) { }
    Check("NTFS: registro com tamanho estragado não derruba a leitura", calm14);
}
Check("Análise: disco que some no meio não sai verde", VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), null, DiskKind.Hdd, dropped: true) is { Level: Level.Cuidado } fell0 && fell0.Reasons.Any(r => r.Title == "Sumiu do Windows durante a análise")
    && VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, dropped: true).Level == Level.Cuidado);
Check("HD com 12 instáveis é vermelho", V(Ata(7200, true, (197, "Current_Pending_Sector", 100, "12"))).Level == Level.Ruim);
Check("SMART reprovado é vermelho", V(Ata(7200, false, R("0")), ok).Level == Level.Ruim);
Check("Erro de cabo (CRC) não condena o disco", V(Ata(7200, true, (199, "UDMA_CRC_Error_Count", 200, "500")), ok).Level == Level.Bom);
Check("HD não promete vida em %", V(Ata(7200, true, R("0"))).LifePercent is null);
Check("SSD SATA: vida pelo valor normalizado", V(Ata(0, true, (231, "SSD_Life_Left", 87, "87"))).LifePercent == 87);
Check("SSD SATA com 85% gasto é amarelo", V(Ata(0, true, (202, "Percent_Lifetime_Remain", 15, "85"))).Level == Level.Cuidado);
Check("Crucial: pendente ECC é ignorado", V(Ata(0, true, (197, "Current_Pending_ECC_Cnt", 100, "1"))).Level == Level.Bom);
Check("NVMe saudável é verde", V(Nvme(0, 3, 100, 0), ok).Level == Level.Bom);
Check("NVMe só quente é amarelo, não vermelho", V(Nvme(2, 3, 100, 0).Replace("\"current\":40", "\"current\":85")).Level == Level.Cuidado);
Check("NVMe somente leitura é vermelho", V(Nvme(8, 3, 100, 0)).Level == Level.Ruim);
Check("NVMe sem reserva é vermelho", V(Nvme(0, 3, 9, 0)).Level == Level.Ruim);
Check("NVMe com 100% gasto é vermelho", V(Nvme(0, 104, 100, 0)) is { Level: Level.Ruim, LifePercent: 0 });
Check("Duas falhas de superfície é vermelho", V(Nvme(0, 3, 100, 0), new() { Planned = 400, Tested = 400, Bad = 2 }).Level == Level.Ruim);
Check("Sem SMART nunca é verde", VerdictEngine.Evaluate(null, ok, DiskKind.Hdd) is { Level: Level.Desconhecido, Score: null });
Check("Sem SMART mas com falhas é vermelho", VerdictEngine.Evaluate(null, new() { Tested = 10, Bad = 5 }, DiskKind.Hdd).Level == Level.Ruim);
Check("Resposta inválida do smartctl não quebra", SmartReader.Parse("") is null && SmartReader.Parse("{}") is null);

// Histórico, numa pasta temporária
var temp = Path.Combine(Path.GetTempPath(), "PoolDiskTeste-" + Guid.NewGuid().ToString("N"));
var store = new HistoryStore(temp);
Report Rep(string raw, int day, string serial = "ABC/1") { var s = SmartReader.Parse(Ata(7200, true, R(raw)))!; s.Serial = serial; return new Report { Disk = new("x", 1, "TESTE", "", 1000, "USB", DiskKind.Hdd, false, []), When = new DateTime(2026, 1, day, 10, 0, 0, DateTimeKind.Local), Smart = s, Verdict = VerdictEngine.Evaluate(s, ok, DiskKind.Hdd) }; }
var (r1, r2) = (Rep("3", 1), Rep("9", 2));
store.Save(r2); store.Save(r1); store.Save(Rep("0", 3, "OUTRO"));
var key = HistoryStore.KeyOf(r1)!;
Check("Histórico separa por serial e ordena por data", store.Load(key) is [{ Smart.Reallocated: 3 }, { Smart.Reallocated: 9 }] && store.All().Count == 2);
r2.WriteMbps = 99; store.Save(r2);
{
    // O app lembra da última análise quando abre de novo, sem confundir discos
    var keep = new HistoryStore(temp + "-lembra"); DiskInfo Seen(string serial, string bus = "SATA", int n = 1, long big = 5000, DiskKind kind = DiskKind.Hdd) => new($"{n}|HD|{serial}|{big}", n, "HD", serial, big, bus, kind, false, ["E"]);
    Report Of(DiskInfo d, int day, string smart) { var r = Rep("0", day, smart); r.Disk = d; return r; }
    keep.Save(Of(Seen("WX12345"), 1, "WX12345")); keep.Save(Of(Seen("WX12345"), 5, "WX12345")); keep.Save(Of(Seen("ZZ98765"), 9, "ZZ98765")); keep.Save(Of(Seen("UU55501", "USB"), 9, "UU55501"));
    var recalled = keep.Last(Seen("WX12345", n: 7));
    Check("Lembra da análise mais nova do mesmo disco, no lugar atual", recalled is { When.Day: 5, Disk: { Number: 7, Letters: ["E"] } } && keep.Last(Seen("ZZ98765"))?.When.Day == 9);
    Check("Não lembra com serial, tamanho ou ligação diferente, nem serial de enfeite", keep.Last(Seen("WX00000")) is null && keep.Last(Seen("WX12345", big: 6000)) is null && keep.Last(Seen("WX12345", "NVMe")) is null && keep.Last(Seen("")) is null && keep.Last(Seen("00000000")) is null);
    Check("Por USB não lembra: pode ser outro disco no adaptador", keep.Last(Seen("UU55501", "USB")) is null);
    DiskInfo Chip(string serial) => Seen(serial, "NVMe", kind: DiskKind.Nvme); keep.Save(Of(Chip("0025_3881_11B4_9C7E."), 3, "S5H9NS0N")); keep.Save(Of(Chip("0100_0000_0000_0000_0000_0000_0000_0001."), 3, "S5H9NS0Z"));
    Check("NVMe: lembra com número próprio, não com número repetido de fábrica", keep.Last(Chip("0025_3881_11B4_9C7E.")) is not null && keep.Last(Chip("0100_0000_0000_0000_0000_0000_0000_0001.")) is null);
    keep.Save(Of(Seen("WX12345"), 6, "OUTRO777")); Check("Dois discos com a mesma identidade: não chuta", keep.Last(Seen("WX12345")) is null);
    Directory.Delete(temp + "-lembra", true);
}
Check("Gravação atualiza a mesma análise, sem repetir", store.Load(key) is [_, { WriteMbps: 99 }]);
Check("Comparação avisa que piorou", HistoryStore.Compare(r1, r2)[0] is { Level: Level.Ruim, Title: "+6 setores remapeados" });
Check("Comparação sem mudança diz que não piorou", HistoryStore.Compare(r1, Rep("3", 5))[0].Title == "Não piorou");
Check("Sem serial do SMART não entra no histórico", HistoryStore.KeyOf(new Report { Disk = r1.Disk, Verdict = r1.Verdict }) is null);
Check("Nome de arquivo não escapa da pasta", !HistoryStore.Clean("..\\..\\x/y").Contains('.'));
File.WriteAllText(Path.Combine(temp, key + ".json"), "{quebrado");
Check("Arquivo danificado é guardado, não apagado", store.Load(key).Count == 0 && Directory.GetFiles(temp, "*.danificado").Length == 1);
Directory.Delete(temp, true);

// Capacidade: disco honesto, falso que dá a volta, falso que descarta e com erro
CapacityResult Cap(FakeDisk d) => CapacityTester.Run(d, _ => { }, default, 16);
Check("Capacidade: disco honesto passa", Cap(new(200, 200, 0)) is { Passed: true, Wrong: 0 });
var wrap = Cap(new(200, 64, 1));
Check("Capacidade: falso que dá a volta é pego cedo", wrap is { Passed: false, Wrong: > 0, StoppedEarly: true } && wrap.TestedBytes < 200 * 4096);
Check("Capacidade: falso que descarta é pego e estima o tamanho", Cap(new(200, 64, 2)) is { Passed: false, GoodBytes: 64 * 4096 });
Check("Capacidade: erro de gravação reprova sem travar", Cap(new(200, 64, 3)) is { Passed: false, Errors: 5 });
Check("Capacidade falsa vira vermelho, mesmo sem SMART", VerdictEngine.Evaluate(null, ok, DiskKind.Ssd, wrap).Level == Level.Ruim);
var temp2 = Directory.CreateTempSubdirectory("PoolDiskCap-").FullName;
using (var files = new CapacityTester.FileStore(temp2, 64L << 20, default))
    Check("Capacidade: arquivos de verdade conferem", CapacityTester.Run(files, _ => { }, default, 4) is { Passed: true, TestedBytes: 64L << 20 });
Check("Capacidade: arquivos do teste somem", Directory.GetFiles(temp2).Length == 0);
Directory.Delete(temp2);
bool Refuses(DiskInfo d) { try { CapacityTester.Check(d); return false; } catch (AppException) { return true; } }
Check("Capacidade: recusa o disco do Windows e o deste projeto", DiskDetector.List().Where(d => d.IsSystem || d.Letters.Contains(AppContext.BaseDirectory[..1])).All(Refuses));

// Apagamento, em disco de memória
(EraseResult, MemoryDisk) Wipe(int size, bool full = true, int badAt = -1, int stopAt = -1, bool lies = false)
{
    using var stop = new CancellationTokenSource();
    var d = new MemoryDisk(size, badAt, lies) { OnWrite = n => { if (n == stopAt) stop.Cancel(); } };
    return (Eraser.Run(d, full, _ => { }, stop.Token), d);
}
var odd = (41 << 20) + 512; // tamanho que não fecha em blocos de 4 MB
var (e1, m1) = Wipe(odd);
Check("Zerar: disco inteiro fica zerado, até o último setor", e1 is { Passed: true } && e1.Erased == odd && !m1.Data.AsSpan().ContainsAnyExcept((byte)0));
Check("Zerar: conferência rápida também passa", Wipe(odd, full: false).Item1.Passed);
var (e2, m2) = Wipe(100 << 20, stopAt: 10);
Check("Zerar: parar no meio já limpou as duas pontas, e avisa", e2 is { Stopped: true, Passed: false } && !m2.Data.AsSpan(0, 16 << 20).ContainsAnyExcept((byte)0) && !m2.Data.AsSpan(84 << 20).ContainsAnyExcept((byte)0) && m2.Data[50 << 20] != 0);
Check("Zerar: setor ruim é contado e o resto é apagado", Wipe(64 << 20, badAt: 30 << 20) is ({ Passed: false, WriteErrors: 1 }, { } m3) && m3.Data.AsSpan().IndexOfAnyExcept((byte)0) >= 30 << 20 && !m3.Data.AsSpan(31 << 20).ContainsAnyExcept((byte)0));
Check("Zerar: disco que finge gravar é pego na conferência", Wipe(64 << 20, lies: true).Item1 is { Passed: false, NotZero: > 0 });

// Continuar de onde parou
(MemoryDisk, EraseState) Half(int stopAt, bool atCheck = false)
{
    using var stop = new CancellationTokenSource(); EraseState? kept = null;
    var d = new MemoryDisk(400 << 20, -1, false) { OnWrite = n => { if (!atCheck && n == stopAt) stop.Cancel(); }, OnRead = n => { if (atCheck && n == stopAt) stop.Cancel(); } };
    Eraser.Run(d, true, _ => { }, stop.Token, null, s => kept = s);
    return (d, System.Text.Json.JsonSerializer.Deserialize<EraseState>(System.Text.Json.JsonSerializer.Serialize(kept, AppJson.Options), AppJson.Options)!);
}
bool Refused(MemoryDisk d, EraseState s) { try { Eraser.CheckResume(d, s); return false; } catch (AppException) { return true; } }
var (h1, s1) = Half(60);
Check("Continuar: guarda onde parou na gravação", s1 is { Checking: false, FullCheck: true } && s1.Done == 51L * (4 << 20) && h1.Data[(int)s1.Done + (8 << 20)] != 0 && !Refused(h1, s1));
var wrote = h1.Writes; var again = Eraser.Run(h1, true, _ => { }, default, s1);
Check("Continuar: termina o resto sem regravar tudo", again is { Passed: true, Stopped: false } && again.Erased == h1.Size && !h1.Data.AsSpan().ContainsAnyExcept((byte)0) && h1.Writes - wrote == 8 + 100 - 51 + 16);
var (h2, s2) = Half(30, true); wrote = h2.Writes; var reads = h2.Reads;
Check("Continuar: guarda onde parou na conferência", s2 is { Checking: true } && s2.Done == 29L * (4 << 20) && !Refused(h2, s2));
reads = h2.Reads; h2.Data[350 << 20] = 7; var seen = Eraser.Run(h2, true, _ => { }, default, s2);
Check("Continuar: conferência segue do ponto, sem gravar de novo, e ainda pega erro", h2.Writes == wrote && h2.Reads - reads == 71 && seen is { Passed: false, NotZero: 1, Checked: 100 });
var (h3, s3) = Half(60); h3.Data[510] = 0x55;
Check("Continuar: recusa se criaram partição depois", Refused(h3, s3));
var (h4, s4) = Half(60); s4.Size++;
Check("Continuar: recusa se o tamanho mudou", Refused(h4, s4));
var folder = Directory.CreateTempSubdirectory("PoolDiskZerar-").FullName; var erases = new EraseStore(folder);
erases.Save("a/b", s2); var back = erases.Load("a/b"); File.WriteAllText(Path.Combine(folder, "ruim.json"), "{quebrado");
Check("Continuar: arquivo salvo volta igual, e o quebrado é ignorado", back is { Checking: true } && back.Done == s2.Done && erases.Load("ruim") is null && erases.Load("nada") is null);
erases.Delete("a/b"); Check("Continuar: some quando termina", erases.Load("a/b") is null); Directory.Delete(folder, true);

// Completo em 2 estágios
var st = new MemoryDisk(400 << 20, -1, false) { Parts = [(100L << 20, 200L << 20)] }; var lone = new MemoryDisk(400 << 20, -1, false) { Parts = [(100L << 20, 200L << 20)] };
Eraser.RunQuick(lone, _ => { }, default); EraseState? stSave = null;
var both = Eraser.RunStages(st, true, _ => { }, default, s => stSave = s);
Check("Estágios: roda o rápido e depois zera tudo", both is { Passed: true, Quick: false, FullCheck: true } && both.Erased == st.Size && !st.Data.AsSpan().ContainsAnyExcept((byte)0) && st.Writes == lone.Writes + 8 + 100);
using (var stop1 = new CancellationTokenSource())
{
    EraseState? none = null; var s5 = new MemoryDisk(400 << 20, -1, false) { OnWrite = n => { if (n == 30) stop1.Cancel(); } };
    Check("Estágios: parar no 1 não começa o 2 nem guarda ponto", Eraser.RunStages(s5, false, _ => { }, stop1.Token, s => none = s) is { Stopped: true, Quick: true, Passed: false } && none is null && s5.Writes <= 31);
}
using (var stop2 = new CancellationTokenSource())
{
    EraseState? mid = null; var s6 = new MemoryDisk(400 << 20, -1, false) { OnWrite = n => { if (n == lone.Writes + 60) stop2.Cancel(); } };
    var cut2 = Eraser.RunStages(s6, false, _ => { }, stop2.Token, s => mid = s); var w6 = s6.Writes;
    Check("Estágios: parar no 2 guarda o ponto e continua sem repetir o 1", cut2 is { Stopped: true, Quick: false } && mid is { Done: > 0 } && Eraser.Run(s6, false, _ => { }, default, mid) is { Passed: true } && s6.Writes - w6 < 8 + 100 && !s6.Data.AsSpan().ContainsAnyExcept((byte)0));
}
Check("Estágios: setor ruim ainda reprova no final", Eraser.RunStages(new MemoryDisk(400 << 20, 5 << 20, false), false, _ => { }, default) is { Passed: false, WriteErrors: > 0 });

// Modo rápido
var q1 = new MemoryDisk(1 << 30, -1, false) { Parts = [(200L << 20, 300L << 20)] }; var quick = Eraser.RunQuick(q1, _ => { }, default);
bool Zero(MemoryDisk d, int mb, int count) => !d.Data.AsSpan(mb << 20, count << 20).ContainsAnyExcept((byte)0);
Check("Rápido: limpa pontas e partição, e admite que sobrou dado", quick is { Quick: true, Passed: true, ZeroPercent: < 95 } && Zero(q1, 0, 16) && Zero(q1, 1008, 16) && Zero(q1, 200, 16) && Zero(q1, 484, 16));
var q2 = new MemoryDisk(1 << 30, -1, false) { CanTrim = true };
Check("Rápido: com TRIM a amostra volta toda zerada", Eraser.RunQuick(q2, _ => { }, default) is { Passed: true, ZeroPercent: 100 });
Check("Rápido: disco que finge gravar é pego", Eraser.RunQuick(new MemoryDisk(64 << 20, -1, true), _ => { }, default) is { Passed: false });

bool Blocks(DiskInfo d, bool w) { try { Eraser.Check(d, w); return false; } catch (AppException) { return true; } }
var spare = new DiskInfo("x", 9, "T", "", 1, "SATA", DiskKind.Hdd, false, []);
Check("Zerar: exige a confirmação", Blocks(spare, false) && !Blocks(spare, true));
Check("Zerar: só continuar dispensa a confirmação, e o disco do Windows segue bloqueado", ((Func<EraseMode, DiskInfo, bool>)((m, d) => { try { Eraser.Check(d, false, m); return false; } catch (AppException) { return true; } })) is var no
    && !no(EraseMode.Continuar, spare) && no(EraseMode.Completo, spare) && no(EraseMode.Rapido, spare) && no(EraseMode.Continuar, spare with { IsSystem = true }));
Check("Zerar: continuar sem ponto salvo é recusado", ((Func<bool>)(() => { try { Eraser.RunOnDisk(spare, false, false, _ => { }, default, EraseMode.Continuar); return false; } catch (AppException e) { return e.Message.Contains("Não achei onde"); } }))());
Check("Zerar: bloqueia o disco do Windows e o do app", DiskDetector.List().Where(d => d.Letters.Contains("C") || d.Letters.Contains(AppContext.BaseDirectory[..1])).ToList() is { Count: > 0 } mine && mine.All(d => Blocks(d, true)) && DiskDetector.List().Any(d => d.IsSystem));
Check("Zerar: falha vira vermelho", VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, null, new EraseResult { WriteErrors = 2 }).Level == Level.Ruim);
Check("HD que responde sem ler é avisado", VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), new() { Tested = 400, Instant = 300 }, DiskKind.Hdd).Reasons.Any(r => r.Title.Contains("só em parte")));

// Teste de verdade, só em disco virtual cheio de dados: --vhd <número> parar|rapido
// Autoteste rápido em disco de verdade, que não mexe nos dados: --autoteste <número>
if (Array.IndexOf(args, "--autoteste") is >= 0 and var self0)
{
    var disk = DiskDetector.List().Single(d => d.Number == int.Parse(args[self0 + 1]));
    var steps0 = new List<string>();
    try
    {
        var r = await SelfTester.RunAsync((o, c) => SmartReader.CommandAsync(disk.Number, null, o, c), false, 70, (p, s) => { if (steps0.Count == 0 || steps0[^1] != $"{p:0}%") steps0.Add($"{p:0}%"); }, default);
        Check($"Autoteste de verdade em {disk.Kind} {disk.Size / 1e9:0} GB: passou={r.Passed}, completo={r.Full}, {r.Minutes:0.#} min, andamento {string.Join(" ", steps0)}", r is { Passed: true, Full: false });
    }
    catch (AppException e) { Check($"Autoteste de verdade em {disk.Kind}: {e.Message}", false); }
    return failed;
}

// Só leitura, em disco de verdade: --estavel <número> <segundos>
if (Array.IndexOf(args, "--estavel") is >= 0 and var st0)
{
    var disk = DiskDetector.List().Single(d => d.Number == int.Parse(args[st0 + 1]));
    var before = await SmartReader.ReadAsync(disk, default);
    var r = StabilityTester.RunOnDisk(disk, double.Parse(args[st0 + 2]), _ => { }, (_, _) => { }, default);
    var after = await SmartReader.ReadAsync(disk, default);
    Check($"Estável de verdade em {disk.Kind} {disk.Size / 1e9:0} GB: {r.Reads} leituras em {r.Ran:0} s, falhas {r.Failed}, travadas {r.Hangs}, trocadas {r.Mismatches}, CRC {before?.CrcErrors} -> {after?.CrcErrors}", r.Clean);
}

// Recuperar arquivos: um disco na memória, com arquivos plantados sem nenhum sistema de arquivos
{
    var disk = new byte[24 << 20]; var rnd = new Random(7); var planted = new Dictionary<string, (int At, byte[] Data)>();
    static byte[] Join(params byte[][] p) => p.SelectMany(x => x).ToArray();
    static byte[] Be(uint n) { var b = BitConverter.GetBytes(n); Array.Reverse(b); return b; }
    byte[] Noise(int n) { var b = new byte[n]; rnd.NextBytes(b); for (var i = 0; i < n; i++) if (b[i] == 0xFF) b[i] = 0x7F; return b; }
    byte[] Box(string type, byte[] body) => Join(Be((uint)body.Length + 8), System.Text.Encoding.ASCII.GetBytes(type), body);
    byte[] Chunk(string type, byte[] body) => Join(Be((uint)body.Length), System.Text.Encoding.ASCII.GetBytes(type), body, new byte[4]);
    var thumb = Join([0xFF, 0xD8, 0xFF, 0xC0, 0, 4, 1, 1, 0xFF, 0xDA, 0, 4, 1, 1], Noise(500), [0xFF, 0xD9]);
    byte[] Jpeg(int n) => Join([0xFF, 0xD8, 0xFF, 0xE1], [(byte)((thumb.Length + 2) >> 8), (byte)(thumb.Length + 2)], thumb, [0xFF, 0xC2, 0, 4, 1, 1, 0xFF, 0xDA, 0, 4, 1, 1], Noise(n), [0xFF, 0, 0xFF, 0xD0], Noise(n), [0xFF, 0xDA, 0, 4, 1, 1], Noise(n), [0xFF, 0xD9]);
    byte[] Zipped(string inside) { using var m = new MemoryStream(); using (var z = new System.IO.Compression.ZipArchive(m, System.IO.Compression.ZipArchiveMode.Create, true)) foreach (var n in new[] { inside, "outro.bin" }) using (var w = z.CreateEntry(n).Open()) w.Write(Noise(30000)); return m.ToArray(); }
    void Plant(string ext, int at, byte[] data) { data.CopyTo(disk, at); planted[ext] = (at, data); }
    Plant("jpg", 1 << 20, Jpeg(200_000));
    Plant("png", 2 << 20, Join([0x89, 0x50, 0x4E, 0x47, 13, 10, 26, 10], Chunk("IHDR", new byte[13]), Chunk("IDAT", Noise(50000)), Chunk("IEND", [])));
    Plant("mp4", (4 << 20) - 512, Join(Box("ftyp", Join("isom"u8.ToArray(), new byte[8])), Box("mdat", Noise(5 << 20)), Box("moov", Noise(900)))); // atravessa vários blocos de leitura
    Plant("pdf", 10 << 20, Join("%PDF-1.4\n"u8.ToArray(), Noise(3000), "\n%%EOF\n12 0 obj"u8.ToArray(), Noise(2000), "\n%%EOF\n"u8.ToArray()));
    Plant("docx", 11 << 20, Zipped("word/document.xml")); Plant("zip", 12 << 20, Zipped("a.txt"));
    Plant("wav", 13 << 20, Join("RIFF"u8.ToArray(), BitConverter.GetBytes(20004 + 0), "WAVEfmt "u8.ToArray(), Noise(19996)));
    var frame = new byte[417]; frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90;
    Plant("mp3", 14 << 20, Join([.. "ID3"u8, 3, 0, 0, 0, 0, 0, 10], new byte[10], Enumerable.Repeat(frame, 80).SelectMany(x => x).ToArray()));
    new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 16 }.CopyTo(disk, 15 << 20); // começo de foto sem o resto: não pode entrar
    Join(Box("ftyp", Join("isom"u8.ToArray(), new byte[8])), Box("mdat", Noise(90000))).CopyTo(disk, 16 << 20); // vídeo sem índice também não
    var source = new MemorySource(disk); var cells = new List<string>();
    var carved = Carver.Run(source, _ => { }, (_, c) => cells.Add(c), default);
    foreach (var (ext, plant) in planted) Check($"Busca por tipo acha {ext} inteiro", carved.Files.Exists(f => f.Ext == ext && f.At == plant.At && f.Size == plant.Data.Length));
    Check("Busca por tipo não inventa arquivo", carved.Files.Count == planted.Count && carved.BadBytes == 0);
    source.BadAt = 5 << 20; var hurt = Carver.Run(source, _ => { }, (_, _) => { }, default);
    Check("Busca por tipo passa por cima de trecho que não lê", hurt.BadBytes > 0 && hurt.Files.Exists(f => f.Ext == "pdf") && hurt.Read == disk.Length);
    var recovery = Recoverer.Open(source, "SATAFIRM   S11", false, (_, _) => { }, default);
    Check("Controladora morta é avisada", recovery.Diagnosis.Exists(d => d.Level == Level.Ruim && d.Title.Contains("controladora")));
    {
        var part = new byte[2 << 20]; Array.Fill(part, (byte)7); var tries = 0; var sore = new MemorySource(part) { BadAt = 40960 }; sore.Before = at => { if (at == 40960) tries++; };
        var four = new byte[4]; bool near = sore.Get(8192, four) && four[0] == 7 && sore.Get(45056, four) && sore.Get(36864, four), gone = sore.Get(40960, four) || sore.Get(40964, four);
        Check("Trecho ruim não leva junto o vizinho bom", near && !gone && sore.Read(0, new byte[1 << 20]) is > 0 and <= 4096);
        Check("Pedacinho ruim não é tentado sem parar", tries == 1);
    }
    {
        // Disco lento ou PC congestionado
        const int mb4 = 4 << 20; var quiet = new FakeLoad(); var crowd = new FakeLoad();
        Pace Feed(FakeLoad load, params long[] slowBlocks) { var pc = new Pace(load); for (long b = 0; b < 400; b++) { load.Now = slowBlocks.Contains(b) && load == crowd ? new(80, 200, .3) : default; pc.See(b * mb4, mb4, slowBlocks.Contains(b) ? 2000 : 25); } load.Now = default; return pc; }
        var hurtDisk = Feed(quiet, 50, 200).Finish((at, _) => at == 200L * mb4 ? 1800 : 30, default);
        Check("Ritmo: repete no mesmo lugar é o disco, não repete é passageiro", hurtDisk is { Slow: 2, Confirmed: 1, Passed: 1, Busy: 0 } && hurtDisk.ConfirmedAt[0] == 200L * mb4);
        Check("Ritmo: engasgo com outro programa usando o disco é anotado", Feed(crowd, 50, 200).Finish((_, _) => 30, default) is { Confirmed: 0, Passed: 2, Busy: 2 });
        crowd.Now = new(80, 200, .3); var tied = Feed(crowd, 50); crowd.Always = new(80, 200, .3);
        Check("Ritmo: lento na volta mas com o PC ocupado não condena", tied.Finish((_, _) => 2000, default) is { Confirmed: 0, Passed: 0 }); crowd.Always = null;
        var zone = new Pace(); for (var b = 0; b < 400; b++) zone.See((long)b * mb4, mb4, b < 200 ? 80 : 350);
        Check("Ritmo: área toda mais lenta não vira fila de defeitos", zone.Spots.Count <= 1);
        var smooth = new Pace(); for (var b = 0; b < 400; b++) smooth.See((long)b * mb4, mb4, 20 + b * .1);
        Check("Ritmo: HD perdendo velocidade aos poucos é normal", smooth.Spots.Count == 0);

        var lag = new MemoryDisk(200 << 20, -1, false); var sticky = 100L << 20; lag.Delay = at => at == sticky ? 700 : at == 60 << 20 && lag.Reads == 0 ? 700 : 0;
        var paced = Eraser.Run(lag, true, _ => { }, default, null, null, null, new Pace());
        Check("Zerar: acha o ponto lento de verdade e perdoa o passageiro", paced is { Passed: true, Pace: { Confirmed: 1, Passed: 1 } } && paced.WeakAt is [var w0] && w0 == sticky && !lag.Data.AsSpan().ContainsAnyExcept((byte)0));

        // Nota de velocidade
        SmartData Sm(string link, int rpm) => new() { LinkSpeed = link, Rpm = rpm };
        SpeedPoint[] Curve(double top, params double[] f) => [.. f.Select((x, i) => new SpeedPoint(i * 25, top * x))];
        SpeedScore Gr(DiskKind k, SpeedPoint[] pts, string bus = "SATA", bool busy = false, string link = "6.0 Gb/s") => SpeedGrade.Grade(k, bus, Sm(link, 7200), 1_000_204_886_016, pts, busy)!;
        double[] hd = [1, .93, .82, .67, .48]; double[] flat = [1, 1, 1, 1, 1];
        Verdict Vs(SpeedScore g, PaceResult? pr = null) => VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, speed: g, fullRead: pr is null ? null : new() { Size = 10, Read = 10, Pace = pr });
        Check("Velocidade: HD bom tira 100 e não perde nota", Gr(DiskKind.Hdd, Curve(180, hd)) is { Points: 100 } g1 && Vs(g1).Score == 100);
        Check("Velocidade: HD lento perde nota, muito lento é amarelo", Vs(Gr(DiskKind.Hdd, Curve(60, hd))) is { Level: Level.Bom, Score: < 95 } && Vs(Gr(DiskKind.Hdd, Curve(15, hd))).Level == Level.Cuidado);
        Check("Velocidade: PC ocupado ou USB não tiram ponto", Gr(DiskKind.Hdd, Curve(30, hd), busy: true) is { Points: null } g2 && Vs(g2).Score == 100 && Gr(DiskKind.Hdd, Curve(30, hd), "USB") is { Points: null, Adapter: true } g3 && Vs(g3).Score == 100);
        Check("Velocidade: SSD em SATA antigo é julgado pelo cabo que tem", Gr(DiskKind.Ssd, Curve(265, flat), link: "3.0 Gb/s").Points == 98 && Gr(DiskKind.Ssd, Curve(265, flat)).Points < 60);
        var shifted = Gr(DiskKind.Hdd, [new(0, 900, true), new(25, 100), new(50, 90), new(75, 75), new(100, 55)]); var fromStart = Gr(DiskKind.Hdd, [new(0, 120), new(25, 100), new(50, 90), new(75, 75), new(100, 55)]);
        Check("Velocidade: quando o começo não deu medida, o texto diz onde mediu e que o número é uma conta", shifted is { MeasuredAt: 25, Measured: 100 } && fromStart is { MeasuredAt: null, Mbps: 120 }
            && VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, speed: shifted).Reasons.Any(r => r.Text.Contains("Leu a 100 MB/s em 25% do disco") && r.Text.Contains("equivale"))
            && !VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, speed: fromStart).Reasons.Any(r => r.Text.Contains("equivale")));
        Check("Velocidade: HD que responde sem ler o prato não engana a nota", Gr(DiskKind.Hdd, [new(0, 90), new(25, 420), new(50, 410), new(75, 400), new(100, 390)]).Mbps == 90 && SpeedGrade.Grade(DiskKind.Hdd, "SATA", null, 1, Curve(400, 1, 1), false) is null);
        Check("Velocidade: buraco no meio do disco é apontado", Gr(DiskKind.Hdd, Curve(180, 1, .93, .3, .67, .48)).Dips is [50]);
        var fast1 = Rep("0", 1); fast1.Speed = [.. Curve(180, hd)]; var slow1 = Rep("0", 2); slow1.Speed = [.. Curve(100, hd)]; slow1.SpeedScore = Gr(DiskKind.Hdd, Curve(100, hd)); SpeedGrade.Against(slow1, [fast1, slow1]);
        Check("Velocidade: compara o disco com ele mesmo", slow1.SpeedScore.Best == 180 && Vs(slow1.SpeedScore).Reasons.Any(x => x.Title.Contains("44% mais lento")));
        Check("Ritmo no veredito: 3 pontos lentos é amarelo, passageiro não desconta", Vs(Gr(DiskKind.Hdd, Curve(180, hd)), new() { Confirmed = 3, ConfirmedAt = [1, 2, 3] }).Level == Level.Cuidado && Vs(Gr(DiskKind.Hdd, Curve(180, hd)), new() { Passed = 9, Busy = 2 }).Score == 100);
        Check("Ritmo no veredito: travada com outro disco na controladora não condena este", Vs(Gr(DiskKind.Hdd, Curve(180, hd)), new() { Resets = 3, Mates = ["OUTRO"] }).Level == Level.Bom && Vs(Gr(DiskKind.Hdd, Curve(180, hd)), new() { Resets = 3 }).Level == Level.Cuidado);

        // Sobrevida
        var sick1 = new MemoryDisk(200 << 20, 40 << 20, false); sick1.Data.AsSpan().Clear(); sick1.Delay = at => at == 80 << 20 ? 700 : 0;
        var treated = Reviver.Treat(sick1, [40L << 20, (40L << 20) + 65536, 80L << 20, 120L << 20], _ => { }, default);
        Check("Sobrevida: separa o que voltou do que continua ruim", treated is { Treated: 3, Healed: 1 } && treated.StillAt.SequenceEqual([40L << 20, 80L << 20]));
        const long tb = 1_000_204_886_016, gib = 1L << 30; bool No(Action a) { try { a(); return false; } catch (AppException) { return true; } }
        var cut = Reviver.Choose(tb, DiskKind.Hdd, [100 * gib, 101 * gib]); var part = cut[^1];
        Check("Sobrevida: HD usa o maior pedaço, com folga da área ruim", part.Start >= 105 * gib && part.Start < 107 * gib && part.Start % (1 << 20) == 0 && part.Start + part.Length <= tb - (32 << 20) && part.Length > 800 * gib);
        Check("Sobrevida: pontos espalhados demais são recusados", No(() => Reviver.Choose(tb, DiskKind.Hdd, [.. Enumerable.Range(0, 12).Select(i => i * 80 * gib)])));
        Check("Sobrevida: SSD deixa 10% livre, e recusa se continua falhando", Reviver.Choose(tb, DiskKind.Ssd, []) is [{ Length: > 890_000_000_000 and < 901_000_000_000 }] && No(() => Reviver.Choose(tb, DiskKind.Ssd, [gib])));
        var bay = new DiskInfo("x", 9, "T", "", tb, "SATA", DiskKind.Hdd, false, []); var chart = new DiskMap();
        SmartData fine = SmartReader.Parse(Ata(7200, true, R("60")))!, dying1 = SmartReader.Parse(Ata(7200, false, R("0")))!;
        Check("Sobrevida: recusa Windows, SMART reprovado, sem SMART, sem mapa e defeito demais", No(() => Reviver.Check(bay with { IsSystem = true }, fine, chart)) && No(() => Reviver.Check(bay, dying1, chart)) && No(() => Reviver.Check(bay, null, chart))
            && No(() => Reviver.Check(bay, fine, null)) && No(() => Reviver.Check(bay, fine, new() { Errors = 64 })) && !No(() => Reviver.Check(bay, fine, chart)));
        Check("Sobrevida: nunca volta pro verde", VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, revive: treated).Level == Level.Cuidado);
        // Isolar trechos
        SlowSpot Sp(double gb, bool busy = false, double ms = 900, bool? again = false) => new() { At = (long)(gb * 1e9), Count = 8 << 20, Ms = ms, Normal = 50, Busy = busy, Again = again };
        var spread = new[] { 286, 291, 296, 297, 299, 301, 303, 306, 312, 319, 324.0 }.Select(g => Sp(g)).ToList();
        var zoned = Pace.Group([.. spread, Sp(700), Sp(900)]);
        Check("Isolar: engasgos vizinhos viram um trecho, soltos e com PC ocupado não", zoned is [{ Count: >= 5 }] && zoned[0].From < 300e9 && zoned[0].To > 300e9 && Pace.Group(spread.Select(s => Sp(s.At / 1e9, true))).Count == 0);
        var two = Reviver.Choose(tb, DiskKind.Hdd, [], zoned);
        Check("Isolar: HD ganha uma partição de cada lado do trecho", two.Count == 2 && two[0].Start + two[0].Length < zoned[0].From - 4e9 && two[1].Start > zoned[0].To + 4e9 && two[1].Start + two[1].Length <= tb - (32 << 20) && two.Sum(x => x.Length) > 900e9 && two.All(x => x.Start % (1 << 20) == 0));
        EraseResult WipedMap(bool full, DateTime when, params SlowZone[] z) => new() { Size = tb, Erased = tb, FullCheck = full, When = when, Pace = new() { Zones = [.. z] } };
        ReadResult Scan(DateTime when, params long[] bad) => new() { Size = tb, Read = tb, When = when, Bad = bad.Length, BadAt = [.. bad] };
        Report With(EraseResult? e, ReadResult? f) { var r = Rep("0", 1); r.Erase = e; r.FullRead = f; return r; }
        var d0 = new DateTime(2026, 12, 30);
        Check("Isolar: zeramento por amostragem pede o Teste completo", Reviver.MapOf([With(WipedMap(false, d0), null)], tb) is null && Reviver.NeedsRead([With(WipedMap(false, d0), null)], tb) && !Reviver.NeedsRead([With(null, null)], tb)
            && Reviver.MapOf([With(WipedMap(false, d0), Scan(d0.AddDays(-1)))], tb) is null);
        var pairMap = Reviver.MapOf([With(WipedMap(false, d0, zoned[0]), null), With(null, Scan(d0.AddHours(3), 65536 * 200))], tb);
        Check("Isolar: junta o zeramento com o Teste completo feito depois", pairMap is { Errors: 1, Weak: [_], Zones: [_], Scattered: false } && Reviver.MapOf([With(WipedMap(true, d0), null)], tb) is { Weak: [] });
        Check("Isolar: engasgo no disco inteiro não vira trecho isolado", Reviver.MapOf([With(WipedMap(true, d0, new SlowZone(0, tb, 90)), null)], tb) is { Scattered: true, Zones: [] });

        // Mapa de trechos lentos, num HD de 1 TB que perde velocidade até o final
        double Hdd(double x) => 180 - 95 * x;
        SpeedMap Mapped(Func<double, double> rate, Func<double, bool>? pc = null, double until = 1) { var m = new SpeedMap { Size = tb }; for (var i = 0; i < 4000 * until; i++) { var x = i / 4000.0; m.Add((long)(x * tb), 4 << 20, (4 << 20) / 1e3 / rate(x), pc?.Invoke(x) ?? false); } return m; }
        Check("Mapa: HD bom do começo ao fim não tem trecho lento", Mapped(Hdd).Areas().Count == 0);
        var halfEmpty = Mapped(x => x >= .5 ? 1500 : Hdd(x)); var wrongly = halfEmpty.Areas().Count; halfEmpty.Platter = true;
        var pitToo = Mapped(x => x >= .5 ? 1500 : x is >= .11 and < .13 ? 16 : Hdd(x)); pitToo.Platter = true;
        Check($"Mapa: em HD meio vazio, a área vazia não faz o trecho com dado parecer lento (sem saber que é HD: {wrongly})", wrongly > 0 && halfEmpty.Areas().Count == 0 && pitToo.Areas() is [{ Mbps: > 15 and < 17, Normal: < 300 }]);
        var lazy = Mapped(x => x is >= .11 and < .13 ? 16 : Hdd(x)).Areas();
        Check("Mapa: área comprida a 16 MB/s é achada no lugar certo", lazy is [{ Mbps: > 15 and < 17, Normal: > 150 }] && Math.Abs(lazy[0].From - .11 * tb) < .002 * tb && Math.Abs(lazy[0].To - .13 * tb) < .002 * tb);
        Check("Mapa: acha ainda no meio do teste, e vizinhos viram um só", Mapped(x => x is >= .11 and < .13 && (int)(x * 1000) % 3 != 0 ? 16 : Hdd(x), until: .3).Found == 1);
        Check("Mapa: com o PC ocupado não culpa o disco", Mapped(x => x is >= .11 and < .13 ? 16 : Hdd(x), x => x is >= .11 and < .13).Areas().Count == 0);
        Pace Drive(Func<long, bool> slowAt) { var p = new Pace(); p.Use(new() { Size = tb }); for (long at = 0; at < tb; at += tb / 20000 / 4096 * 4096) p.See(at, 4 << 20, slowAt(at) ? 260 : 25); return p; }
        var inPit = Drive(at => at is > 110_000_000_000 and < 130_000_000_000);
        Check("Mapa: lentidão contínua, que não é engasgo, agora aparece e é confirmada", inPit.Finish((at, _) => at is > 110_000_000_000 and < 130_000_000_000 ? 260 : 30, default) is { Slow: 0, Areas: [{ Again: true }] });
        Check("Mapa: voltar a menos da metade do normal não conta como responder bem", inPit.Finish((_, _) => 100, default) is { Areas: [{ Again: true }] });
        Check("Mapa: se na volta responde bem, não condena", inPit.Finish((_, _) => 35, default) is { Areas: [{ Again: false }] } fineAgain && VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, fullRead: new() { Size = tb, Read = tb, Pace = fineAgain }).Score == 100);
        var slowRead = Scan(d0.AddHours(3)); slowRead.Pace = new() { Areas = [new() { From = 110_000_000_000, To = 130_000_000_000, Mbps = 16, Normal = 170, Again = true }] };
        var away = Reviver.MapOf([With(WipedMap(false, d0, zoned[0]), null), With(null, slowRead)], tb)!; var kept = Reviver.Choose(tb, DiskKind.Hdd, [], away.Zones);
        Check("Mapa: a sobrevida isola o trecho lento da leitura e o da gravação", away.Zones.Count == 2 && kept.Count == 3 && kept.All(x => away.Zones.All(z => x.Start >= z.To || x.Start + x.Length <= z.From)));
        var oldScan = Scan(d0.AddHours(3)); oldScan.Map = new string('o', 45) + "lll" + new string('o', 352);
        Check("Mapa: o desenho de um teste antigo também serve", Reviver.MapOf([With(WipedMap(false, d0), oldScan)], tb) is { Zones: [{ } oldZone] } && oldZone.From is > 112_000_000_000 and < 113_000_000_000 && oldZone.To is > 119_000_000_000 and < 121_000_000_000);
        var cellsSeen = new List<string>(); ReadTester.Run(4L << 30, DiskKind.Hdd, (at, n) => (0, at is > 1L << 30 and < 5L << 28 ? 300 : 25), _ => { }, (_, c) => cellsSeen.Add(c), default);
        Check("Mapa: o desenho pinta de lento a área devagar, e só ela", cellsSeen.Count(c => c == "slow") is > 15 and < 30);
        var mapDisk = Eraser.Run(new MemoryDisk(200 << 20, -1, false), false, _ => { }, default, pace: new Pace());
        Check("Mapa: zeramento segue normal com o mapa ligado", mapDisk is { Passed: true, Pace: not null });

        // Continuar o Teste completo: para em vários pontos e tem que dar igual ao teste direto
        const long rs = 4L << 30; long[] sickAt = [300L << 20, 1500L << 20, 3900L << 20];
        (ReadResult R, string Cells, long Reads) Sweep(HalfRead? from, long stopAt, Action<HalfRead>? keep, int fall = 0)
        {
            var stop = new CancellationTokenSource(); var seen = new SortedDictionary<int, string>(); long count = 0; var p = new Pace { Spots = from?.Spots ?? [] };
            var r = ReadTester.Run(rs, DiskKind.Hdd, (at, n) =>
            {
                count++; if (at >= stopAt) { if (fall != 0) return (fall, 1); stop.Cancel(); }
                return (sickAt.Any(b => b >= at && b < at + n) ? 23 : 0, at is > 2000L << 20 and < 2200L << 20 ? 400 : 25);
            }, _ => { }, (i, c) => seen[i] = c, stop.Token, null, p, from, keep);
            return (r, string.Join(",", seen.Select(x => x.Key + x.Value)), count);
        }
        var straight = Sweep(null, long.MaxValue, null);
        var sameEverywhere = true; var diff = ""; var saves = 0;
        foreach (var mb in new long[] { 100, 299, 304, 1000, 1501, 2100, 3000, 4090 })
        {
            HalfRead? kept1 = null; Sweep(null, mb << 20, x => { kept1 = System.Text.Json.JsonSerializer.Deserialize<HalfRead>(System.Text.Json.JsonSerializer.Serialize(x, AppJson.Options), AppJson.Options); saves++; });
            var at1 = kept1?.Done ?? long.MaxValue; var rest1 = Sweep(kept1, long.MaxValue, null);
            if (rest1.Cells != straight.Cells) diff += $" mapa em {mb}"; if (rest1.R.Slow != straight.R.Slow) diff += $" lentos em {mb}: {rest1.R.Slow}/{straight.R.Slow}"; if (rest1.R.Pace!.Areas.Count != straight.R.Pace!.Areas.Count) diff += $" trechos em {mb}";
            sameEverywhere &= at1 < (mb << 20) + RawIo.Size && rest1.R.Bad == 3 && rest1.R.BadAt.SequenceEqual(straight.R.BadAt) && rest1.R.Read == rs && rest1.R.Map == straight.R.Map && rest1.Cells == straight.Cells
                && rest1.Reads < straight.Reads - at1 / RawIo.Size + 20 && rest1.R.Slow == straight.R.Slow && rest1.R.Pace!.Areas.Count == straight.R.Pace!.Areas.Count;
        }
        Check("Continuar leitura: parar em 8 pontos dá o mesmo mapa e os mesmos defeitos" + diff, straight.R is { Bad: 3 } && sameEverywhere && saves == 8);
        HalfRead? fell = null; var threw = false; try { Sweep(null, 2500L << 20, x => fell = x, 1167); } catch (AppException) { threw = true; }
        Check("Continuar leitura: se o disco cair, guarda o ponto", threw && fell is { Done: > 2_400_000_000 } && Sweep(fell, long.MaxValue, null).R is { Bad: 3, Read: rs });
        var halfDir = Path.Combine(Path.GetTempPath(), "pda-" + Guid.NewGuid().ToString("N")); var halves = new ReadStore(halfDir); halves.Save("HD|1", fell!); var backHalf = halves.Load("HD|1", rs); var wrongSize = halves.Load("HD|1", rs * 2); halves.Delete("HD|1");
        Check("Continuar leitura: o ponto salvo no PC volta igual e some quando termina", backHalf?.Done == fell!.Done && backHalf.Map == fell.Map && wrongSize is null && halves.Load("HD|1", rs) is null); Directory.Delete(halfDir);
        Check("Continuar leitura: não aceita outro tamanho nem ponto velho", fell!.Fits(rs) && !fell.Fits(rs * 2) && !new HalfRead { Size = rs, Done = 9, Map = fell.Map, Trace = fell.Trace, Speeds = fell.Speeds, Started = DateTime.Now.AddDays(-8) }.Fits(rs));

        // Diagnóstico rápido, num HD de 1 TB simulado com relógio de mentira
        QuickResult Probe(Action<FakeQuick> sick, bool write = true, double secs = 40, DiskKind kind = DiskKind.Hdd, ILoad? pc = null, CancellationToken ct = default, Action<FakeQuick>? look = null)
        { var d = new FakeQuick(tb); sick(d); var r = QuickCheck.Run(d, kind, secs, write, _ => { }, (_, _) => { }, ct, pc, null, new Random(7)); look?.Invoke(d); return r; }
        var clean = true; var touched = 0L;
        var healthy = Probe(_ => { }, look: d => { clean = d.Restored; touched = d.Writes; });
        Check("Rápido: HD bom passa, gravou e devolveu tudo", healthy is { Clean: true, Wrote: true, Dirty: false, Regions: > 20, WriteMbps: > 80 } && clean && touched > 100);
        Check("Rápido: só ler nunca grava", Probe(_ => { }, false, look: d => touched = d.Writes) is { Clean: true, Wrote: false } && touched == 0);
        var frozen = Probe(d => d.Delay = (at, w, n) => n % 60 == 59 ? 9000 : 0, secs: 200, look: d => clean = d.Restored);
        Check("Rápido: travada que vai e volta é achada e termina antes", frozen is { Stalls: >= 3, Enough: true } && frozen.Gone > frozen.Again && clean);
        var patch = Probe(d => d.Delay = (at, w, n) => at is > 300_000_000_000 and < 420_000_000_000 ? 2500 : 0, secs: 120);
        Check("Rápido: defeito num lugar fixo é separado do que vai e volta", patch is { Stalls: >= 3 } && patch.Again > patch.Gone);
        var crawl = Probe(d => d.Delay = (at, w, n) => w && at > 500_000_000_000 ? 300 : 0, secs: 120);
        Check("Rápido: gravação arrastada, sem travar, também aparece", crawl.WriteStalls >= 3 && crawl.Stalls == crawl.WriteStalls);
        Check("Rápido: gravou uma coisa e leu outra", Probe(d => d.Garble = true, look: d => clean = d.Restored) is { Mismatches: >= 10, Enough: true } && clean);
        Check("Rápido: disco que some para na hora e avisa que ficou sujo", Probe(d => d.DieAtWrite = 21) is { Disconnected: true, Dirty: true });
        using (var quitting = new CancellationTokenSource()) Check("Rápido: parar no meio da gravação devolve o que estava lá", Probe(d => d.OnWrite = n => { if (n == 37) quitting.Cancel(); }, ct: quitting.Token, look: d => clean = d.Restored) is { Stopped: true, Dirty: false } && clean);
        Check("Rápido: com o PC ocupado não culpa o disco", Probe(d => d.Delay = (at, w, n) => n % 60 == 59 ? 9000 : 0, pc: new FakeLoad { Always = new(200, 500, .2) }) is { Stalls: 0, BusyStalls: > 0 });
        QuickResult[] shaky = [frozen, patch]; var said = shaky.Select(x => VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, quick: x)).ToArray();
        Check("Rápido: veredito fica amarelo e explica a causa", said.All(v => v.Level == Level.Cuidado) && said[0].Reasons.Any(r => r.Text.Contains("vai e volta")) && said[1].Reasons.Any(r => r.Text.Contains("pontos fixos")));

        // O caso real do HD de 1 TB: lê a 173 MB/s, mas travou 14 vezes
        QuickResult real14 = new() { Seconds = 300, Ran = 239.2, Wrote = true, Visits = 64, Regions = 64, ReadMbps = 120, WriteMbps = 140, Stalls = 14, WriteStalls = 2, StallSeconds = 78.8, WorstMs = 19021, Gone = 14, Enough = true };
        SpeedScore Fast() => new() { Points = 100, Mbps = 173, Expected = 100 };
        var pace141 = Fast(); SpeedGrade.Settle(pace141, real14, null); var pace142 = Fast(); SpeedGrade.Settle(pace142, null, new TwoWayResult { Read = 137, Write = 105, Slow = "gravacao", Percent = 76 }); var pace143 = Fast(); SpeedGrade.Settle(pace143, healthy, null);
        Check("Velocidade: travando não tira 100, gravando devagar também não", pace141 is { Overall: <= 20 } && pace142.Overall == 76 && pace143.Overall is null);
        SpeedGrade.Settle(pace141, null, null); Check("Velocidade: refazer a conta não acumula", pace141 is { Overall: null, Points: 100 }); SpeedGrade.Settle(pace141, real14, null);
        var told14 = VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, speed: pace141, quick: real14);
        Check("Velocidade: o veredito explica a parada antes da hora", told14.Reasons[0].Title.StartsWith("Travou") && told14.Reasons[0].Text.Contains("Terminei antes, aos 4 min") && told14.Reasons[0].Text.Contains("33%") && told14.Reasons.Any(r => r.Title == "Velocidade 10/100"));
        Report At(double h, QuickResult? x) { var r = With(null, null); r.When = d0.AddHours(h); r.Quick = x; return r; }
        Check("Velocidade: analisar de novo não apaga as travadas, passar limpo apaga", SpeedGrade.LastQuick(At(5, null), [At(1, healthy), At(2, real14)]) is { Result: not null, When: not null } && SpeedGrade.LastQuick(At(5, null), [At(1, real14), At(2, healthy)]).Result is null
            && SpeedGrade.LastQuick(At(24 * 9, null), [At(1, real14)]).Result is null);

        // Analisar de novo não pode apagar o que outro teste já provou
        Report Old(double h, Action<Report> set) { var r = With(null, null); r.When = d0.AddHours(h); set(r); return r; }
        var cleanSmart = SmartReader.Parse(Ata(7200, true, R("0")));
        ReadResult ruined = new() { When = d0.AddHours(1), Size = 1000, Read = 1000, Bad = 3, BadAt = [5] }, readAgain = new() { When = d0.AddHours(2), Size = 1000, Read = 1000 };
        EraseResult wipe = new() { When = d0.AddHours(3), Size = 1000, Erased = 1000, Passed = true }, halfWipe = new() { When = d0.AddHours(3), Size = 1000, Erased = 1000, Passed = true, Quick = true };
        var fresh = Old(30, _ => { }); var keptRead = HistoryStore.Keep(fresh, [Old(1, r => r.FullRead = ruined)]);
        Check("Guardar defeito: Teste completo com trechos ruins continua valendo depois de analisar de novo", keptRead.FullRead == ruined && keptRead.Since == ruined.When && keptRead.Note is not null
            && VerdictEngine.Evaluate(cleanSmart, ok, DiskKind.Hdd, fullRead: fresh.FullRead ?? keptRead.FullRead).Level == Level.Ruim && VerdictEngine.Evaluate(cleanSmart, ok, DiskKind.Hdd, fullRead: fresh.FullRead).Level == Level.Bom);
        Check("Guardar defeito: sai quando o mesmo teste passa ou o disco inteiro é zerado, mas não com o apagar rápido", HistoryStore.Keep(fresh, [Old(1, r => r.FullRead = ruined), Old(2, r => r.FullRead = readAgain)]) is { FullRead: null, Since: null, Note: null }
            && HistoryStore.Keep(fresh, [Old(1, r => r.FullRead = ruined), Old(3, r => r.Erase = wipe)]).FullRead is null && HistoryStore.Keep(fresh, [Old(1, r => r.FullRead = ruined), Old(3, r => r.Erase = halfWipe)]).FullRead == ruined
            && HistoryStore.Keep(Old(30, r => r.FullRead = readAgain), [Old(1, r => r.FullRead = ruined)]).FullRead is null);
        var fake = new CapacityResult { TestedBytes = 1000, GoodBytes = 100, Wrong = 9 }; var lostSome = new RescueResult { When = d0.AddHours(1), Size = 1000, Copied = 900, Lost = 100 << 10, LostAt = [7] };
        Check("Guardar defeito: capacidade falsa, zeramento que falhou, autoteste reprovado e resgate com perda não somem", HistoryStore.Keep(Old(24 * 400, _ => { }), [Old(1, r => r.Capacity = fake)]).Capacity == fake
            && HistoryStore.Keep(fresh, [Old(1, r => r.Erase = new() { When = d0.AddHours(1), Size = 1000, Erased = 1000, NotZero = 4 })]).Erase is { NotZero: 4 }
            && HistoryStore.Keep(fresh, [Old(1, r => r.SelfTest = new() { When = d0.AddHours(1), Passed = false })]).SelfTest is { Passed: false } && HistoryStore.Keep(fresh, [Old(1, r => r.SelfTest = new() { When = d0.AddHours(1), Passed = true })]).SelfTest is null
            && HistoryStore.Keep(fresh, [Old(1, r => r.Rescue = lostSome)]).Rescue == lostSome && HistoryStore.Keep(fresh, [Old(1, r => r.Rescue = lostSome), Old(3, r => r.Erase = wipe)]).Rescue is null);
        ReadResult barely = new() { When = d0.AddHours(2), Size = 1000, Read = 20, Stopped = true }; EraseResult failedWipe = new() { When = d0.AddHours(1), Size = 1000, Erased = 1000, NotZero = 4 };
        Check("Guardar defeito: teste parado no começo não limpa o que já foi provado, nem guardado nem agora", HistoryStore.Keep(fresh, [Old(1, r => r.FullRead = ruined), Old(2, r => r.FullRead = barely)]).FullRead == ruined && HistoryStore.Keep(Old(30, r => r.FullRead = barely), [Old(1, r => r.FullRead = ruined)]).FullRead == ruined
            && HistoryStore.Keep(Old(30, r => r.FullRead = ruined), [Old(1, r => r.FullRead = ruined)]).FullRead is null);
        Check("Guardar defeito: apagar rápido ou apagar parado não limpa um apagar completo que falhou, e o completo limpa", HistoryStore.Keep(fresh, [Old(1, r => r.Erase = failedWipe), Old(3, r => r.Erase = halfWipe)]).Erase == failedWipe
            && HistoryStore.Keep(Old(30, r => r.Erase = new() { Size = 1000, Erased = 10, Stopped = true }), [Old(1, r => r.Erase = failedWipe)]).Erase == failedWipe && HistoryStore.Keep(fresh, [Old(1, r => r.Erase = failedWipe), Old(3, r => r.Erase = wipe)]).Erase is null);
        SelfTestResult longBad = new() { When = d0.AddHours(1), Full = true, Passed = false }; RescueResult cutShort = new() { When = d0.AddHours(2), Size = 1000, Copied = 10, Stopped = true };
        Check("Guardar defeito: autoteste curto não limpa o longo, e resgate parado não limpa a perda", HistoryStore.Keep(fresh, [Old(1, r => r.SelfTest = longBad), Old(2, r => r.SelfTest = new() { Passed = true })]).SelfTest == longBad && HistoryStore.Keep(fresh, [Old(1, r => r.SelfTest = longBad), Old(2, r => r.SelfTest = new() { Full = true, Passed = true })]).SelfTest is null
            && HistoryStore.Keep(fresh, [Old(1, r => r.Rescue = lostSome), Old(2, r => r.Rescue = cutShort)]).Rescue == lostSome);
        StabilityResult loose = new() { Reads = 500, Failed = 3, Ran = 120 };
        Check("Guardar defeito: o de cabo vale por uns dias, e resultado bom ou análise futura não entram", HistoryStore.Keep(fresh, [Old(1, r => r.Stability = loose)]).Stability == loose && HistoryStore.Keep(Old(24 * 9, _ => { }), [Old(1, r => r.Stability = loose)]).Stability is null
            && HistoryStore.Keep(fresh, [Old(1, r => r.Stability = new() { Reads = 500, Ran = 120 })]).Stability is null && HistoryStore.Keep(fresh, [Old(40, r => r.FullRead = ruined)]) is { FullRead: null, Since: null });

        // Troca de cabos: o caso real de 30/12
        QuickResult Hung(int n = 11) => new() { Ran = 300, Visits = 130, Regions = 100, Stalls = n, WorstMs = 5000, Gone = n, Wrote = true };
        Report Trial(double h, QuickResult? x, string? where = null, bool? movedAll = null, bool? goodOld = null) { var r = At(h, x); r.Disk = r.Disk with { Port = where }; r.Swapped = movedAll; r.GoodThere = goodOld; return r; }
        var one = Culprit.Of(Trial(1, real14), [], [])!;
        Check("Culpado: um teste só nunca acusa ninguém", one is { Who: "", Sure: "suspeito", Ask: true });
        var clean2T = Trial(1.3, healthy); healthy.Ran = 300;
        var unknown = Culprit.Of(Trial(2, Hung()), [Trial(1, real14)], [clean2T])!;
        Check("Culpado: sem saber da troca, não confirma, mas pergunta e sugere o outro disco", unknown is { Sure: not "confirmado", Ask: true, Witness: not null });
        var solved = Culprit.Of(Trial(2, Hung(), null, true, true), [Trial(1, real14)], [clean2T])!;
        Check("Culpado: trocou tudo e o outro passou no lugar: confirmado, é o disco", solved is { Who: "disco", Sure: "confirmado", Ask: false });
        Check("Culpado: vale ao analisar de novo depois", Culprit.Of(Trial(9, null), [Trial(1, real14), Trial(2, Hung(), null, true, true)], [])! is { Who: "disco", Sure: "confirmado" });
        Check("Culpado: dizer que trocou com um teste só não confirma", Culprit.Of(Trial(1, real14, null, true, true), [], [])!.Sure != "confirmado");
        Check("Culpado: portas diferentes sozinhas só dão provável", Culprit.Of(Trial(2, Hung(), "0/3/0"), [Trial(1, real14, "0/4/0")], [Trial(1.5, healthy, "0/4/0")])! is { Who: "disco", Sure: "provavel" });
        Check("Culpado: outro disco falhou na mesma porta: ligação", Culprit.Of(Trial(1, real14, "0/4/0"), [], [Trial(1.5, Hung(), "0/4/0")])! is { Who: "ligacao", Sure: "provavel" });
        Check("Culpado: passou duas vezes depois da troca: ligação provável", Culprit.Of(Trial(3, healthy, "0/3/0"), [Trial(1, real14, "0/4/0"), Trial(2, healthy, "0/3/0")], [])! is { Who: "ligacao", Sure: "provavel" });
        Check("Culpado: passou uma vez sem trocar não prova que sarou", Culprit.Of(Trial(2, healthy), [Trial(1, real14)], [])! is { Who: "", Sure: "suspeito" });
        Check("Culpado: disco sem falha não tem culpado", Culprit.Of(Trial(1, healthy), [], []) is null);
        var redOne = VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, quick: Hung(), culprit: solved);
        Check("Culpado: confirmado vira vermelho e não manda mais trocar cabo", redOne is { Level: Level.Ruim, Score: <= 30 } && !redOne.Reasons.Any(r => r.Text.Contains("troque o cabo")));

        // Auditoria Full
        SweepResult Pass(FakeQuick f, DiskKind k, double sec) { f.Light = true; return FullAudit.Sweep(f, k, sec, _ => { }, (_, _) => { }, default, null, null, new Random(5)); }
        var bigHd = Pass(new FakeQuick(1_000_204_886_016), DiskKind.Hdd, 1200);
        Check("Auditoria: HD de 1 TB passa por todas as 1.000 partes em 20 min", bigHd is { Slices: 1000, Whole: false, Failed: false } && bigHd.Coverage is > .1 and < .25 && bigHd.Ran < 1400);
        Check("Auditoria: diz quantos defeitos espalhados pegaria", bigHd.Spread99 is > 10 and < 45);
        var tiny = Pass(new FakeQuick(60_000_002_048), DiskKind.Ssd, 1200);
        Check("Auditoria: disco que dá tempo é lido inteiro", tiny is { Whole: true, Coverage: 1, Spread99: 1 } && tiny.Read == tiny.Size);
        // Caso real de 30/12: HD vazio responde rápido, e só a primeira leitura depois do pulo demora
        long after = -1; double Echo(long at, bool _, long __) { var jump = at != after; after = at + RawIo.Size; return -(RawIo.Size / 1e3 / (180 - 95.0 * at / 2_000_398_934_016)) + (jump ? 22 : 4); }
        var ghost = Pass(new FakeQuick(2_000_398_934_016) { Delay = Echo }, DiskKind.Hdd, 1200);
        Check("Auditoria: HD vazio não conta o pulo da cabeça como leitura", ghost is { Slices: 1000, RealSlices: 0, Read: 0, Mbps: 0, Whole: false } && ghost.Hollow > 0 && !ghost.Map.Contains('o') && ghost.Areas.Count == 0);
        var ghostSmall = Pass(new FakeQuick(100_000_002_048) { Delay = (_, _, _) => -18 }, DiskKind.Hdd, 1200);
        Check("Auditoria: HD vazio nunca é dado como lido inteiro", ghostSmall is { Whole: false, Slices: 1000 });
        after = -1; var halfFull = Pass(new FakeQuick(2_000_398_934_016) { Delay = (at, w, n) => at < 1_000_000_000_000 ? 0 : Echo(at, w, n) }, DiskKind.Hdd, 1200);
        Check("Auditoria: metade cheia conta só a metade lida, na velocidade certa", halfFull.RealSlices is > 480 and < 510 && halfFull.Mbps is > 100 and < 185);
        var badZone = Pass(new FakeQuick(1_000_204_886_016) { Fail = at => at is > 400_000_000_000 and < 402_100_000_000 ? 23 : 0 }, DiskKind.Hdd, 1200);
        Check("Auditoria: área ruim de 2 partes nunca escapa", badZone is { Bad: > 0, Failed: true } && badZone.Map.Contains('x'));
        var hitOnce = new HashSet<long>(); var weakSpot = Pass(new FakeQuick(60_000_002_048) { Fail = at => at is > 30_000_000_000 and < 30_004_000_000 && hitOnce.Add(at) ? 23 : 0 }, DiskKind.Ssd, 1200);
        Check("Auditoria: falhou uma vez e leu na segunda é instável, não setor morto", weakSpot is { Bad: 0, Flaky: 1 });
        var freezing = Pass(new FakeQuick(1_000_204_886_016) { Delay = (_, _, n) => n > 500 && n % 400 == 0 ? 15000 : 0 }, DiskKind.Hdd, 1200);
        Check("Auditoria: disco que trava para antes e reprova", freezing is { Enough: true, Failed: true, Slices: < 1000 });
        var lazyZone = Pass(new FakeQuick(1_000_204_886_016) { Delay = (at, _, _) => at is > 600_000_000_000 and < 620_000_000_000 ? 90 : 0 }, DiskKind.Hdd, 1200);
        Check("Auditoria: trecho lento é confirmado na volta", lazyZone.Areas is [{ Again: true }] && !lazyZone.Failed);
        Report Audited(SweepResult? sw, QuickResult qk, StabilityResult? sb, bool? self = true, List<Reason>? grew = null, string raw = "0")
        {
            var r = At(1, qk); r.Smart = SmartReader.Parse(Ata(7200, true, R(raw))); r.Stability = sb; r.Audit = new() { SelfTest = self, Sweep = sw, SmartAfter = true, Grew = grew ?? [] };
            r.Culprit = Culprit.Of(r, [], []); r.Verdict = VerdictEngine.Evaluate(r.Smart, ok, DiskKind.Hdd, stability: sb, quick: qk, culprit: r.Culprit, sweep: sw, grew: r.Audit.Grew); FullAudit.Conclude(r, null); return r;
        }
        StabilityResult calm = new() { Reads = 9000, Ran = 300, Seconds = 300 };
        Check("Laudo: disco bom é aprovado e diz o que não provou", Audited(bigHd, healthy, calm).Audit is { Outcome: "aprovado", Steps.Count: 5 } a1 && a1.Limits.Any(x => x.Contains("99%")));
        Check("Laudo: com etapa que não rodou, não diz que passou em todas", Audited(bigHd, healthy, calm, null).Audit is { } a0 && !a0.Text.Contains("todas as etapas") && (a0.Outcome != "aprovado" || a0.Text.Contains("Não rodou: Teste interno do disco")));
        Check("Laudo: travou é reprovado, sem culpar o disco antes da troca", Audited(null, real14, null).Audit is { Outcome: "reprovado" } a2 && a2.Text.Contains("pra saber se é o disco") && !a2.Text.Contains("defeito") && a2.Steps.Any(x => x.State == "pulado"));
        Check("Laudo: setor que não lê reprova", Audited(badZone, healthy, calm).Audit!.Outcome == "reprovado");
        Check("Laudo: autoteste reprovado reprova", Audited(bigHd, healthy, calm, false).Audit!.Outcome == "reprovado");
        Check("Laudo: SMART piorou durante o teste reprova", Audited(bigHd, healthy, calm, true, [new(Level.Ruim, "+3 setores instáveis", "")]) is { Audit.Outcome: "reprovado", Verdict.Level: Level.Ruim });
        Check("Laudo: defeito antigo passa com ressalvas", Audited(bigHd, healthy, calm, true, null, "3").Audit!.Outcome == "ressalvas");
        Check("Laudo: PC ocupado é inconclusivo", Audited(bigHd, new() { Visits = 100, Regions = 100, Ran = 600, BusyStalls = 5 }, calm).Audit!.Outcome == "inconclusivo");
        Check("Laudo: HD vazio que não leu o prato não é aprovado", Audited(new() { Size = 1000, Read = 10, Hollow = 900, Slices = 1000 }, healthy, calm).Audit!.Outcome == "inconclusivo");
        Report Backed(DateTime? day) { var r = Audited(ghost, healthy, calm); FullAudit.Conclude(r, day); return r; }
        Check("Laudo: HD vazio sem prova anterior é inconclusivo", Backed(null).Audit!.Outcome == "inconclusivo");
        Check("Laudo: HD vazio com prova diz de quando ela é e não promete área atravessada", Backed(new(2026, 12, 29)).Audit is { Outcome: "aprovado" } a3 && a3.Text.Contains("29/12/2026") && a3.Steps.Any(x => x.Text.Contains("sem ler")) && !a3.Limits.Any(x => x.Contains("99%")));
        Check("Laudo: etiqueta leva o resultado", LabelQr.Text(Audited(bigHd, healthy, calm), null).Contains("AUDITORIA: Aprovado"));

        // Batida de agulha
        SmartData Mech(string model, long seek, long spin = 0, long timeout = 24) => new() { Model = model, Passed = true, Kind = DiskKind.Hdd, Attributes = [new(7, "Seek_Error_Rate", 89, 60, 45, seek.ToString(), false), new(10, "Spin_Retry_Count", 100, 100, 97, spin.ToString(), false), new(188, "Command_Timeout", 100, 100, 0, timeout.ToString(), false)] };
        Report Hd(SmartData s, int day = 5, int hangs = 0, bool? heard = null) { var r = Rep("0", day); r.Disk = r.Disk with { Kind = DiskKind.Hdd }; r.Smart = s; r.Heard = heard; if (hangs > 0) r.Erase = new() { Pace = new() { Hangs = hangs } }; return r; }
        Check("Agulha: número gigante da Seagate não é erro (HD de 1 TB de verdade)", Knock.Seeks(Mech("ST1000VM002-1SD102", 812514227)) == 0 && Knock.Look(Hd(Mech("ST1000VM002-1SD102", 812514227)), []) is null && Knock.Seeks(Mech("ST1000VM002-1SD102", (150L << 32) + 9)) == 150);
        Check("Agulha: um sinal fraco sozinho não acusa", Knock.Look(Hd(Mech("WDC WD10EZEX", 0), hangs: 5), []) is null && Knock.Look(Hd(Mech("WDC WD10EZEX", 3)), []) is null);
        Check("Agulha: demora pra girar é possível, com travadas e erro de posição é forte", Knock.Look(Hd(Mech("WDC WD10EZEX", 0, 4)), []) is { Strong: false } && Knock.Look(Hd(Mech("WDC WD10EZEX", 120, 4), hangs: 12), []) is { Strong: true });
        Check("Agulha: estalo ouvido vale nas próximas análises, até responderem que não", Knock.Look(Hd(Mech("WDC WD10EZEX", 0)), [Hd(Mech("WDC WD10EZEX", 0), 3, heard: true)]) is { Strong: false } && Knock.Look(Hd(Mech("WDC WD10EZEX", 0), 5, heard: false), [Hd(Mech("WDC WD10EZEX", 0), 3, heard: true)]) is null);
        var ssdNow = Hd(Mech("SSD", 999, 9)); ssdNow.Disk = ssdNow.Disk with { Kind = DiskKind.Ssd };
        Check("Agulha: SSD não tem agulha", Knock.Look(ssdNow, []) is null);
        Check("Agulha no veredito: possível é amarelo, forte é vermelho", VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, knock: new(false, ["x"])).Level == Level.Cuidado && VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, knock: new(true, ["x"])).Level == Level.Ruim);
        var hung = new Pace { Spots = [Sp(1, ms: 2500), Sp(9, true, 5000), Sp(20, ms: 900)] };
        Check("Agulha: só travada longa com o PC livre conta", hung.Finish(null, default).Hangs == 1);

        // Tour: toda versão precisa contar o que mudou
        var tour = new[] { "..", "../../../..", "." }.Select(x => Path.Combine(x, "src")).FirstOrDefault(x => File.Exists(Path.Combine(x, "PoolDiskAudit.csproj")));
        if (tour is not null)
        {
            var nowV = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Path.Combine(tour, "PoolDiskAudit.csproj")), "<Version>(.+?)<").Groups[1].Value;
            Check($"Tour: a versão {nowV} está nas novidades", File.ReadAllText(Path.Combine(tour, "wwwroot/app.js")).Contains($"['{nowV}', ["));
        }
        else Console.WriteLine("(tour não conferido: código não está aqui)");
        Check("Cópia: avisa quando não compensa insistir", new CopyInfo { Size = 240_000_000_000, Good = 41_758_720, Hangs = 129, Seconds = 1800 } is { Hopeless: true, Outlook: { } gloom } && gloom.Contains("dias") && new CopyInfo { Size = 240_000_000_000, Good = 90_000_000_000, Hangs = 12 } is { Hopeless: false });
        using (var real = new LoadWatch(DiskDetector.List().First(d => d.IsSystem))) { var look = real.Look(); Check("Ritmo: contadores do Windows respondem", look.Cpu is >= 0 and <= 1 && look.OtherMbps >= 0 && real.Resets() >= 0); }
    }
    {
        // Velocidade esperada ao vivo, com as curvas reais de dois HDs
        double[] two = [226, 227, 201, 164, 107], oneTb = [179, 169, 148, 124, 84];
        Report Seen(string model, double[] c, int day, string bus = "SATA", string serial = "A") => new() { When = new(2026, 1, day), Disk = new("x", 1, model, serial, 2_000_398_934_016, bus, DiskKind.Hdd, false, []), Smart = new() { Model = model, Serial = serial }, Speed = [.. c.Select((v, i) => new SpeedPoint(i * 25, v))], Verdict = VerdictEngine.Evaluate(null, null, DiskKind.Hdd) };
        SpeedGoal Goal(string model, Report[] own, Report[]? twin = null, string bus = "SATA") => SpeedGoal.For(DiskKind.Hdd, bus, new() { Model = model }, model, 2_000_398_934_016, own, twin ?? [])!;
        const string bigHd = "ST2000DM008-2FR102"; var mineGoal = Goal(bigHd, [Seen(bigHd, two, 1), Seen(bigHd, [228, 427, 341, 428, 430], 2), Seen(bigHd, two, 3)]);
        Check("Esperada: aprende com o próprio disco e ignora a leitura sem prato", mineGoal is { Source: "disco" } && mineGoal.At(.75) == 164 && mineGoal.At(1) == 107 && Math.Abs(mineGoal.At(.625) - 182.5) < .1);
        Check("Esperada: sem histórico usa a ficha do fabricante", Goal(bigHd, []) is { Source: "fabricante", Top: 220 } && Goal("HD QUALQUER", []).Source == "tipo");
        Check("Esperada: outro igual testado aqui vale mais que a ficha", Goal(bigHd, [], [Seen(bigHd, two, 1, serial: "B")]).Source == "modelo");
        Check("Esperada: disco que já chegou cansado não vira a própria régua", Goal(bigHd, [Seen(bigHd, [.. two.Select(v => v * .6)], 1)]).Source == "fabricante");
        Check("Esperada: medida no USB não cobra o SATA", Goal(bigHd, [Seen(bigHd, [40, 40, 40, 40, 40], 1, "USB")]).Source == "fabricante");
        const long gb2 = 2_000_398_934_016;
        // Percorre o disco inteiro na velocidade pedida e devolve tudo que foi dito
        (List<(double Place, Rhythm R)> Said, CruiseResult Sum) Walk(SpeedGoal goal, Func<double, double> speed, CruiseWork work = CruiseWork.Zerar, string stage = "Zerando", string bus = "SATA", bool crowd = false, bool hot = false, DiskKind kind = DiskKind.Hdd, long total = gb2)
        {
            var c = new Cruise(goal, kind, bus, gb2, work) { Hot = hot }; var said = new List<(double, Rhythm)>(); double clock = 0, done = 0;
            while (done < total) { clock += 2; done += speed(done / gb2) * 2e6; if (c.Tell(new(stage, 0, 0, 0, (long)Math.Min(done, total), total, 0) { Phase = 2, Clock = clock, Crowded = crowd }).Rhythm is { } r) said.Add((done / gb2, r)); }
            return (said, c.Result);
        }
        // Leitura contra gravação, com os números medidos nos dois HDs
        Report Both(double[] c, double write, double[]? curve = null, double? fullRead = null, double[]? readCurve = null, DiskKind kind = DiskKind.Hdd, CruiseResult? cruise = null)
        {
            var r = Seen("HD", c, 5); r.Disk = r.Disk with { Kind = kind }; r.Cruise = cruise; r.Erase = new() { Size = gb2, Erased = gb2, Passed = true, WriteMbps = write, Curve = curve };
            if (fullRead is { } v) r.FullRead = new() { Size = gb2, Read = gb2, Mbps = v, Curve = readCurve }; return r;
        }
        Verdict Told(TwoWayResult? t) => VerdictEngine.Evaluate(new() { Passed = true, Kind = DiskKind.Hdd }, new() { Planned = 400, Tested = 400 }, DiskKind.Hdd, twoWay: t);
        Check("Ler x gravar: gravação lenta avisa que em HD SMR isso é normal", Told(new TwoWayResult { Read = 137, Write = 50, Slow = "gravacao", Percent = 36 }).Reasons.Any(r => r.Text.Contains("SMR")));
        var goodHd = TwoWay.Of(Both(two, 182), []); var weakHd = TwoWay.Of(Both(oneTb, 105), []);
        Check($"Ler x gravar: o HD de 2 TB faz as duas iguais ({goodHd?.Read:0} e 182)", goodHd is { Slow: "igual", Percent: >= 95 } && Told(goodHd).Score == 100);
        Check($"Ler x gravar: o HD de 1 TB grava mal ({weakHd?.Read:0} e 105)", weakHd is { Slow: "gravacao", Percent: > 70 and < 82 } && Told(weakHd) is { Level: Level.Bom, Score: 95 });
        Check("Ler x gravar: menos de 60% é amarelo, com PC ocupado não julga", Told(TwoWay.Of(Both(oneTb, 60), [])).Level == Level.Cuidado && Told(TwoWay.Of(Both(oneTb, 60, cruise: new() { Seconds = 100, Crowded = 50 }), [])).Score == 100);
        Check("Ler x gravar: aponta quando a leitura é que está ruim", TwoWay.Of(Both(two, 182, fullRead: 90), []) is { Slow: "leitura", Percent: 49 });
        var evenly = Enumerable.Repeat(150.0, 20).ToArray(); var pitted = evenly.ToArray(); pitted[5] = pitted[6] = 40; pitted[12] = 0;
        Check("Ler x gravar: mostra o trecho, e fatia sem medida não conta", TwoWay.Of(Both(two, 100, pitted, 150, evenly), []) is { Places: [{ Count: 2 } spot5] } && spot5.From == gb2 / 20 * 5 && spot5.To == gb2 / 20 * 7);
        var later = Seen("HD", two, 9); var wroteBefore = Both(two, 182);
        Check("Ler x gravar: junta trabalhos de dias diferentes, e outro cabo não vale", TwoWay.Of(later, [wroteBefore]) is { Slow: "igual" } && TwoWay.Of(Seen("HD", two, 9, "USB"), [wroteBefore]) is null);
        Check("Ler x gravar: SSD e área vazia ficam de fora", TwoWay.Of(Both(two, 100, kind: DiskKind.Ssd), []) is null && TwoWay.Of(Both([228, 427, 341, 428, 430], 182), []) is null);
        var wipedMem = Eraser.Run(new MemoryDisk(200 << 20, -1, false) { Delay = _ => 40 }, false, _ => { }, default);
        Check("Ler x gravar: o zeramento guarda a curva", wipedMem.Curve is { Length: 20 } && wipedMem.Curve.Any(v => v > 0));
        var well = Walk(mineGoal, x => mineGoal.At(x) * .97);
        Check("Ao vivo: HD bom do começo ao fim nunca é acusado", well.Said.Count > 4000 && well.Said.All(x => x.R.Level == "ok") && well.Sum.Tell() is null && well.Said[^1].R.Text.Contains("perto do final"));
        Check("Ao vivo: a curva genérica também não acusa HD bom", Walk(new() { Curve = [220, 204.6, 180.4, 147.4, 105.6], Source = "fabricante" }, x => mineGoal.At(x)).Said.All(x => x.R.Level == "ok"));
        var tired = Walk(mineGoal, x => mineGoal.At(x) * .8, CruiseWork.Leitura, "Lendo tudo");
        Check("Ao vivo: 80% do que ele fazia é um pouco abaixo, e vai pro relatório", tired.Said.SkipLast(1).All(x => x.R is { Level: "pouco", Percent: 79 or 80 }) && tired.Said[^1].R.Percent >= 70 && tired.Sum.Tell()!.Contains("100% do tempo"));
        Check("Ao vivo: leitura a 180 num disco que fazia 200 é sinalizada", Walk(new() { Curve = [200, 200, 200, 200, 200], Source = "disco", Tolerance = .92 }, _ => 180, CruiseWork.Leitura, "Lendo tudo").Said.SkipLast(1).All(x => x.R is { Level: "pouco", Percent: 90 or 89 }));
        var pit = Walk(mineGoal, x => x is > .4 and < .5 ? 40 : mineGoal.At(x));
        Check("Ao vivo: trecho ruim no meio acende e apaga", pit.Said.Where(x => x.Place is > .42 and < .49).All(x => x.R.Level == "muito") && pit.Said.Where(x => x.Place is < .39 or > .52).All(x => x.R.Level == "ok"));
        var peak = 0; var blip = Walk(mineGoal, x => x > .3 && peak++ < 1 ? 5 : mineGoal.At(x));
        Check("Ao vivo: engasgo de 2 segundos não vira alarme", blip.Said.All(x => x.R.Level == "ok"));
        Check("Ao vivo: PC ocupado é dito, e não conta contra o disco", Walk(mineGoal, x => mineGoal.At(x) * .4, crowd: true) is var cr && cr.Said.All(x => x.R.Level == "pc") && cr.Sum is { Below: 0, Crowded: > 1000 } && cr.Sum.Tell() is null);
        Check("Ao vivo: calor e USB aparecem no motivo", Walk(mineGoal, x => mineGoal.At(x) * .5, hot: true).Said[0].R.Text.Contains("quente") && Walk(mineGoal, x => mineGoal.At(x) * .5, bus: "USB").Said[0].R.Text.Contains("adaptador"));
        Check("Ao vivo: SSD gravando não é cobrado, por causa do cache", Walk(new() { Curve = [500, 500, 500, 500, 500] }, _ => 90, kind: DiskKind.Ssd).Said.Count == 0);
        Check("Ao vivo: conferência sorteada não é julgada", Walk(mineGoal, _ => 60, stage: "Conferindo", total: 40_000_000_000).Said.Count == 0);
        Check("Ao vivo: gravar arquivo só cobra o mínimo do disco", Walk(mineGoal, _ => 110, CruiseWork.Gravacao, "Gravando", total: 90_000_000_000).Said.All(x => x.R.Level == "ok") && Walk(mineGoal, _ => 40, CruiseWork.Gravacao, "Gravando", total: 90_000_000_000).Said.All(x => x.R.Level == "muito"));

        // O gráfico volta ao continuar
        using var pauseIt = new CancellationTokenSource(); EraseState? left1 = null; var graphDisk = new MemoryDisk(400 << 20, -1, false) { OnWrite = n => { if (n == 60) pauseIt.Cancel(); Thread.Sleep(12); } };
        Eraser.Run(graphDisk, false, _ => { }, pauseIt.Token, null, x => left1 = x); var back1 = System.Text.Json.JsonSerializer.Deserialize<EraseState>(System.Text.Json.JsonSerializer.Serialize(left1, AppJson.Options), AppJson.Options)!;
        var had = back1.WriteTrace!.Count.Sum(); var firstLive = (Live?)null; Eraser.Run(graphDisk, false, l => { if (l.Stage == "Zerando") firstLive ??= l; }, default, back1, _ => { });
        Check("Continuar: gráfico, mínima, máxima e média não recomeçam", had > 0 && back1.WriteTrace.Count.Sum() > had && firstLive is not null && Math.Abs(firstLive.Average - firstLive.Done / 1e6 / (left1!.WriteSeconds + firstLive.Clock)) < 5);
        var older = System.Text.Json.JsonSerializer.Deserialize<EraseState>("{\"size\":419430400,\"done\":104857600,\"writeSeconds\":3}", AppJson.Options)!;
        Check("Continuar: ponto salvo por versão antiga ainda funciona", Eraser.Run(new MemoryDisk(400 << 20, -1, false), false, _ => { }, default, older, _ => { }).Erased == 400 << 20);
    }
    {
        // Resgate pra arquivo: disco que falha, trava, cai e some
        var dying = new byte[(40 << 20) + 5 * 512]; new Random(9).NextBytes(dying); Array.Clear(dying, 8 << 20, 3 << 20);
        var bench = Path.Combine(temp, "copia"); Directory.CreateDirectory(bench);
        CopyInfo Sheet(string name) => new() { Path = Path.Combine(bench, name + ".img"), Model = "TESTE", Key = "k", Size = dying.Length };
        bool Same(string file, params (long At, int Length)[] lost) { var got = File.ReadAllBytes(file); var want = (byte[])dying.Clone(); foreach (var (at, length) in lost) Array.Clear(want, (int)at, length); return got.AsSpan().SequenceEqual(want); }
        ImageResult Go(CopyInfo i, Dying d, CancellationToken c = default) { using var m = ImageRescue.Start(i, d, c); m.RestMs = 0; return m.Run((_, _) => { }, _ => { }); }
        var bad4 = (20L << 20) + 12288; var hang = 30L << 20;
        var info = Sheet("a"); var sick = new Dying(dying) { Bad = { [bad4] = 23, [hang + 4096] = 21 } }; var first = Go(info, sick);
        Check("Resgate pra arquivo: copia tudo e perde só o que não lê", Same(info.Path, (bad4, 4096), (hang, 65536)) && first is { Stopped: false, Falls: >= 1 } && first.Missing == 4096 + 65536 && info.Done && info.Good == dying.Length - first.Missing);
        Check("Resgate pra arquivo: não relê o que já veio", sick.Again == 0);
        sick = new Dying(dying); Go(info, sick);
        Check("Resgate pra arquivo: insiste no que faltou e completa, só lendo isso", Same(info.Path) && info.Good == dying.Length && sick.Bytes == 4096 + 65536);
        info = Sheet("b"); sick = new Dying(dying) { Bad = { [hang] = 1167 }, Gone = true }; var fell = false;
        try { Go(info, sick); } catch (AppException) { fell = true; }
        var kept = info.Good; sick = new Dying(dying); Go(info, sick);
        Check("Resgate pra arquivo: disco sumiu, guarda e continua depois", fell && kept > 25 << 20 && info.Good >= dying.Length - 65536 && sick.Bytes <= dying.Length - kept);
        var halted = true;
        for (var after = 1; after < 60; after += 7)
        {
            info = Sheet("c" + after); using var cut = new CancellationTokenSource(); var left = after; var run1 = Go(info, new Dying(dying) { Before = () => { if (--left == 0) cut.Cancel(); } }, cut.Token);
            var run2 = Go(info, new Dying(dying)); halted &= run1.Stopped && !run2.Stopped && Same(info.Path) && run2.Missing == 0;
        }
        Check("Resgate pra arquivo: parar em qualquer ponto e continuar dá a mesma cópia", halted);
        var shelf = new CopyStore(Path.Combine(bench, "copias.json")); shelf.Add(info.Path); CopyStore.Write(info); var sheet = shelf.Find(info.Path)!;
        using (var only = ImageRescue.Open(sheet, default)) { var some = new byte[70000]; Check("Resgate pra arquivo: a cópia abre sem o disco", only.Read(12345, some) == 0 && some.AsSpan().SequenceEqual(dying.AsSpan(12345, 70000)) && sheet.Pct == 100); }
        shelf.Forget(info.Path); Check("Resgate pra arquivo: tirar da lista não apaga a cópia", shelf.All().Count == 0 && File.Exists(info.Path));

        // 60 pontos que travam, um a cada 16 MB: cada tentativa para na 40ª travada, e a seguinte tem que continuar dali
        const int spots = 60; var wide = new CopyInfo { Path = Path.Combine(bench, "travado.img"), Model = "TESTE", Key = "k", Size = (spots + 1) * (16L << 20) };
        bool Stuck(long at, int n) { var k = (at - (8L << 20) + (16L << 20) - 1) / (16L << 20); return k is >= 0 and < spots && (8L << 20) + k * (16L << 20) < at + n; }
        var tries60 = 0; var moved60 = true; ImageResult? allOfIt = null;
        for (; tries60 < 8 && allOfIt is null; tries60++)
        {
            var had = wide.Good;
            try { using var m = ImageRescue.Start(wide, new Sticky(Stuck), default); m.RestMs = 0; allOfIt = m.Run((_, _) => { }, _ => { }); } catch (AppException) { moved60 &= wide.Good > had; }
        }
        Check("Salvar disco: com mais de 40 travadas, cada Continuar avança e a cópia termina", allOfIt is { Stopped: false } && moved60 && tries60 is > 1 and <= 5 && wide.Done && allOfIt.Missing == spots * 65536L);
        var insisted = 0; var ended = false;
        for (; insisted < 4 && !ended; insisted++)
            try { using var m = ImageRescue.Start(wide, new Sticky(Stuck), default); m.RestMs = 0; m.Run((_, _) => { }, _ => { }); ended = true; } catch (AppException) { }
        Check("Salvar disco: insistir nos que travaram também não repete sempre os mesmos 40", ended && insisted == 2 && wide.Insisted == 0);
        Directory.Delete(bench, true);
    }
    {
        var small = new MemorySource(new byte[8 << 20]); var box = new Recovery(); var one = new Found("Fotos", "jpg", 1 << 20, 5);
        var crowded = new CarveResult { Size = 8 << 20, Read = 4 << 20 }; for (var i = 0; i < Carver.MaxFiles; i++) crowded.Files.Add(one);
        Recoverer.Scan(small, box, _ => { }, (_, _) => { }, default, null, crowded);
        Check("Busca por tipo: parar no limite de arquivos avisa que o resto do disco não foi lido", box.Diagnosis[^1] is { Level: Level.Cuidado } capNote && capNote.Title.Contains("parada em 50%") && capNote.Text.Contains("limite"));
        var jpgAt8k = new byte[1 << 20]; new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.CopyTo(jpgAt8k, 8192); var gone24 = new MemorySource(jpgAt8k);
        Check("NTFS: arquivo apagado cujo começo não combina com o tipo sai sem garantia", Ntfs.DoubtOf(gone24, "foto.jpg", false, 5000, false, 0, 4096) == Recoverer.Taken && Ntfs.DoubtOf(gone24, "foto.jpg", false, 5000, false, 0, 8192) is null
            && Ntfs.DoubtOf(gone24, "foto.jpg", true, 5000, false, 0, 4096) is null && Ntfs.DoubtOf(gone24, "nota.xyz", false, 5000, false, 0, 4096) is null && Ntfs.DoubtOf(gone24, "foto.jpg", false, 5000, true, 0, -1) is null);
    }
    Check("Disco vazio é avisado", Recoverer.Open(new MemorySource(new byte[8 << 20]), "SSD BOM", false, (_, _) => { }, default).Diagnosis.Exists(d => d.Title.Contains("vazio")));
    Recoverer.Scan(source, recovery, _ => { }, (_, _) => { }, default);
    var output = Path.Combine(Path.GetTempPath(), "pda-" + Guid.NewGuid().ToString("N"));
    try
    {
        var evil = recovery.Tree.Add(0, "..", true); recovery.Tree.Add(evil, "..\\..\\fora.txt", false, 5, null, false, new Found("", "", 1 << 20, 5)); recovery.Tree.Add(evil, "CON", false, 5, null, false, new Found("", "", 1 << 20, 5));
        recovery.Tree.Add(evil, "zeros.txt", false, 5000, null, false, new Found("", "", 20 << 20, 5000));
        var all = recovery.Tree.Files([0], true); var saved = Recoverer.Save(source, recovery.Tree, all, output, _ => { }, default);
        var written = Directory.GetFiles(output, "*", SearchOption.AllDirectories);
        Check("Salvar: conteúdo igual ao original", planted.Where(p => p.Key != "mp4").All(p => written.Any(w => w.EndsWith("." + p.Key) && File.ReadAllBytes(w).AsSpan().SequenceEqual(p.Value.Data))));
        Check("Salvar: pedaço que não leu é avisado e o só com zeros fica de fora", saved is { Damaged: 1, Empty: 1, Failed: 0, Stopped: false } && !written.Any(w => w.EndsWith("zeros.txt")) && File.ReadAllText(saved.Summary).Contains("não leram"));
        Check("Salvar: nome malicioso não sai da pasta", written.Any(w => w.EndsWith(".._.._fora.txt")) && written.Any(w => w.EndsWith("_CON")) && !File.Exists(Path.Combine(output, "..", "fora.txt")));
        var stop = new CancellationTokenSource(); stop.Cancel();
        {
            var readsQ = 0; source.Before = _ => { if (++readsQ > 2) throw new AppException("O disco desconectou."); }; AppException? fellOff = null; var half = output + "\\q";
            try { Recoverer.Save(source, recovery.Tree, all, half, _ => { }, default); } catch (AppException e) { fellOff = e; }
            source.Before = null; var note = Path.Combine(half, "Resumo da recuperação.txt"); var kept = File.Exists(note) ? Directory.GetFiles(half, "*", SearchOption.AllDirectories).Length - 1 : -1;
            Check("Salvar: disco que some no meio não deixa arquivo pela metade e escreve o resumo", fellOff is not null && kept >= 0 && fellOff.Message.Contains($"salvos {kept:N0} arquivos") && File.ReadAllText(note).Contains("parou de responder"));
        }
        Check("Salvar: parar não deixa arquivo pela metade", Recoverer.Save(source, recovery.Tree, all, output + "\\p", _ => { }, stop.Token) is { Stopped: true, Saved: 0 } && Directory.GetFiles(output + "\\p").Length == 1);
    }
    finally { if (Directory.Exists(output)) Directory.Delete(output, true); }
    // Filtro rápido, prévia e o que já tem nome não aparece duas vezes
    var named = Recoverer.Open(source, "X", false, (_, _) => { }, default); var album = named.Tree.Add(0, "Album", true);
    named.Tree.Add(album, "Praia.JPG", false, planted["jpg"].Data.Length, null, false, new Found("", "", planted["jpg"].At, planted["jpg"].Data.Length)); named.Tree.Add(album, "texto.pdf", false, 9, null, true, new Found("", "", planted["pdf"].At, 9));
    Recoverer.Scan(source, named, _ => { }, (_, _) => { }, default);
    Check("Busca por tipo não repete o que já tem nome", named.Tree.List(0, null, true, 500, "fotos").Items.Count(n => n.Name.EndsWith("jpg", StringComparison.OrdinalIgnoreCase)) == 1 && named.Diagnosis[^1].Text.Contains("Outros 1 "));
    Check("Filtro: só documentos, e apagado só quando pedido", named.Tree.List(0, null, false, 500, "documentos").Total == 2 && named.Tree.List(0, null, true, 500, "documentos").Total == 3 && named.Tree.List(album, "praia", false, 500, "fotos").Total == 1 && named.Tree.List(0, null, false).Items.All(n => n.Folder));
    var praia = named.Tree.List(0, "praia", false).Items[0];
    Check("Prévia lê a foto inteira e recusa arquivo grande", Recoverer.Peek(source, praia, 1 << 20, default)!.AsSpan().SequenceEqual(planted["jpg"].Data) && Recoverer.Peek(source, praia, 1000, default) is null);
    // Continuar a busca: parar em qualquer ponto e seguir dá o mesmo resultado, passando pelo arquivo guardado
    source = new MemorySource(disk); var scans = new ScanStore(Path.Combine(temp, "buscas")); var equal = true;
    for (var stopAt = 1; stopAt <= 400; stopAt = stopAt < 12 ? stopAt + 1 : stopAt * 2)
    {
        using var halt = new CancellationTokenSource(); var laps = 0; var slow = new MemorySource(disk) { Before = _ => { if (++laps == stopAt) halt.Cancel(); if (stopAt % 2 == 0) halt.Token.ThrowIfCancellationRequested(); } };
        var half = Carver.Run(slow, _ => { }, (_, _) => { }, halt.Token, save: x => { if (x.Read > 0) scans.Save("d" + stopAt, x); });
        var state = scans.Load("d" + stopAt, disk.Length); equal &= half.Stopped && !half.Done || half.Done;
        var rest2 = Carver.Run(source, _ => { }, (_, _) => { }, default, state: state);
        equal &= rest2.Done && !rest2.Stopped && rest2.DataBytes == carved.DataBytes && rest2.Files.OrderBy(f => f.At).SequenceEqual(carved.Files.OrderBy(f => f.At)) && rest2.Map == carved.Map;
    }
    Check("Busca por tipo: parar e continuar dá o mesmo resultado", equal);
    Check("Busca guardada: não serve em disco de outro tamanho", scans.Load("d3", disk.Length + 4096) is null && scans.Load("nada", 1) is null);
    Check("Busca guardada: percebe quando o disco foi zerado ou usado", Carver.StillThere(source, carved) && !Carver.StillThere(new MemorySource(new byte[disk.Length]), carved));
    var again2 = Recoverer.Open(source, "X", false, (_, _) => { }, default); Recoverer.Scan(source, again2, _ => { }, (_, _) => { }, default, state: carved);
    Check("Busca guardada pronta abre sem ler de novo", again2.Paused is null && again2.Tree.Count > planted.Count);

    Directory.Delete(Path.Combine(temp, "buscas"), true); Directory.Delete(temp);

    // Restos
    LeftoverResult Rest(byte[] bytes, bool full) => Leftovers.Check(new MemorySource(bytes), full, _ => { }, (_, _) => { }, default);
    Check("Restos: disco cheio de arquivos é pego nos dois modos", Rest(disk, true) is { Clean: false, Files: var rf } && rf == planted.Count && Rest(disk, true).Tell().Level == Level.Ruim && Rest(disk, false) is { Clean: false, Data: > 0 });
    Check("Restos: disco zerado passa", Rest(new byte[8 << 20], true) is { Clean: true, Read: 8 << 20 } && Rest(new byte[8 << 20], false) is { Clean: true } q0 && q0.Tell().Text.Contains("amostra"));
    var speck = new byte[8 << 20]; speck[5_000_001] = 1; Check("Restos: um único byte aparece na completa", Rest(speck, true) is { Clean: false, Files: 0 } sp && sp.Tell().Level == Level.Cuidado);
    Check("Restos: ponto que não lê não vira disco limpo", new LeftoverResult { Read = 100, BadBytes = 4096 } is { Clean: false } nb && nb.Tell().Title.Contains("não dá pra garantir"));

    // Certificado: só de zeramento completo que passou, com serial
    Report Er(int day, bool quick = false, bool passed = true, string serial = "ABC/1", LeftoverResult? left = null) { var x = Rep("0", day, serial); x.Erase = new() { When = x.When, Size = 1000, Erased = 1000, Passed = passed, Quick = quick }; x.Leftover = left; return x; }
    Check("Certificado: rápido, com falha ou sem serial não vale", Leftovers.Proof([Er(1, quick: true), Er(2, passed: false), Er(3, serial: "")]) is null && !HistoryStore.Rows([Er(1, quick: true)])[0].Certificate && HistoryStore.Rows([Er(1)])[0].Certificate);
    var (dirty, neat) = (new LeftoverResult { When = new(2026, 1, 9), Read = 9, Data = 9 }, new LeftoverResult { When = new(2026, 1, 6), Read = 9 });
    Report With2(int day, LeftoverResult l) { var x = Rep("0", day); x.Leftover = l; return x; }
    Check("Certificado: pega o último zeramento e a verificação feita depois dele", Leftovers.Proof([Er(1), Er(5), With2(6, neat), With2(9, dirty)]) is { } proof && proof.Erased.When.Day == 5 && proof.After == dirty && Leftovers.Proof([With2(1, new() { When = new(2026, 1, 1) }), Er(5)]) is { After: null });

    // Comparar
    Report Cm(string raw, double speed, DiskKind kind = DiskKind.Hdd) { var x = Rep(raw, 1); x.Disk = x.Disk with { Kind = kind }; x.Verdict = VerdictEngine.Evaluate(x.Smart, ok, kind); x.Speed = [new(0, speed)]; return x; }
    CompareResult Cmp(Report a, Report b) => DiskCompare.Run(a, b, "UM", "DOIS");
    Check("Comparar: o mais saudável ganha, nos dois lados", Cmp(Cm("0", 100), Cm("3", 900)) is { Winner: -1, Title: "Eu usaria o UM" } && Cmp(Cm("3", 900), Cm("0", 100)).Winner == 1);
    Check("Comparar: dois ruins, nenhum serve; saúde igual, vale a velocidade; tudo igual é empate", Cmp(Cm("90", 100), Cm("80", 100)).Title == "Nenhum dos dois" && Cmp(Cm("0", 100), Cm("0", 250)) is { Winner: 1 } fast && fast.Title.StartsWith("Empate na saúde") && Cmp(Cm("0", 100), Cm("0", 105)).Title == "Empate");
    var mute = Cm("0", 100); mute.Smart = null; mute.Verdict = VerdictEngine.Evaluate(null, ok, DiskKind.Hdd); Check("Comparar: sem SMART não escolhe", Cmp(mute, Cm("0", 100)) is { Winner: 0 } mu && mu.Title.StartsWith("Não dá"));
    Check("Comparar: menos defeito e menos horas é melhor", Cmp(Cm("0", 100), Cm("3", 100)).Rows.Single(r => r.Name == "Setores remapeados").Better == -1);

    // Vigia
    var ws = new WatchState(); var wd = new DiskInfo("x", 1, "TESTE", "", 1000, "SATA", DiskKind.Hdd, false, []); var tick2 = new DateTime(2026, 1, 1);
    List<WatchAlert> Look(string raw, int temp = 35, string key = "a") => Watchman.Look(ws, key, "Meu HD", wd, SmartReader.Parse(Ata(7200, true, R(raw)).Replace("\"current\":35", $"\"current\":{temp}"))!, tick2 = tick2.AddHours(1));
    Check("Vigia: disco bom fica calado, na primeira e nas próximas vezes", Look("0").Count == 0 && Look("0").Count == 0);
    Check("Vigia: piorou avisa uma vez só", Look("3") is [{ Level: Level.Cuidado, Disk: "Meu HD" }] && Look("3").Count == 0 && Look("5") is [{ } rose] && rose.Title.Contains("+2") && Look("60") is [{ Level: Level.Ruim }] && Look("60").Count == 0);
    Check("Vigia: disco que já chega em vermelho é avisado, amarelo antigo não", Look("99", key: "b") is [{ Level: Level.Ruim }] && Look("3", key: "c").Count == 0);
    Check("Vigia: calor avisa uma vez e só repete depois de esfriar", Look("0", 58, "d").Count == 0 && Look("0", 61, "d").Count == 1 && Look("0", 57, "d").Count == 0 && Look("0", 62, "d").Count == 0 && Look("0", 40, "d").Count == 0 && Look("0", 60, "d").Count == 1);
    var wf = Path.Combine(Path.GetTempPath(), "PoolDiskVigia-" + Guid.NewGuid().ToString("N"), "vigia.json"); var ws2 = new WatchStore(wf); ws.On = true; ws2.Save(ws); var reread = ws2.Load();
    Check("Vigia: guarda e lê de volta", reread is { On: true } && reread.Seen["a"].Smart.Reallocated == 60 && reread.Alerts.Count == ws.Alerts.Count && new WatchStore(wf + "x").Load() is { On: false }); Directory.Delete(Path.GetDirectoryName(wf)!, true);

    // Prévia de documentos
    byte[] Zip(params (string Name, string Text)[] parts) { var ms = new MemoryStream(); using (var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true)) foreach (var p in parts) { using var w = new StreamWriter(z.CreateEntry(p.Name).Open()); w.Write(p.Text); } return ms.ToArray(); }
    Check("Prévia: Word", Previewer.Text(Zip(("word/document.xml", "<w:d xmlns:w='x'><w:p><w:t>Olá</w:t></w:p><w:p><w:t>mundo</w:t></w:p></w:d>")), "a.docx") == "Olá\nmundo");
    Check("Prévia: slides na ordem certa", Previewer.Text(Zip(("ppt/slides/slide10.xml", "<a><p>dez</p></a>"), ("ppt/slides/slide2.xml", "<a><p>dois</p></a>")), "a.PPTX")!.IndexOf("dois") == 0);
    Check("Prévia: texto com acento em UTF-8, Windows e UTF-16", new[] { System.Text.Encoding.UTF8, System.Text.Encoding.Latin1 }.All(e => Previewer.Text(e.GetBytes("ação"), "a.txt") == "ação") && Previewer.Text([0xFF, 0xFE, .. System.Text.Encoding.Unicode.GetBytes("ação")], "a.txt") == "ação");
    Check("Prévia: arquivo estragado, sem documento ou com DTD não abre", Previewer.Text([1, 2, 3], "a.docx") is null && Previewer.Text(Zip(("x", "y")), "a.docx") is null && Previewer.Text(new byte[5000], "a.txt") is null
        && Previewer.Text(Zip(("word/document.xml", "<!DOCTYPE a [<!ENTITY b 'c'>]><a>&b;</a>")), "a.docx") is null);
    Check("Prévia: documento gigante é cortado", Previewer.Text(System.Text.Encoding.UTF8.GetBytes(new string('ã', 90_000)), "a.txt")!.EndsWith("(continua)") && Previewer.Text(Zip(("word/document.xml", "<d>" + string.Concat(Enumerable.Repeat("<p>linha</p>", 900_000)) + "</d>")), "a.docx")!.EndsWith("(continua)"));
    var plain = new byte[4096]; var packed = new byte[] { 0x03, 0xB0, 0x02, (byte)'A', 0xFC, 0x0F, 0, 0 }; // "A" repetido
    Check("NTFS compactado é aberto", Ntfs.Lznt1(packed, plain) && plain.All(b => b == 'A'));
}

int Recover(RawSource source, string output, bool scan)
{
    var clock = System.Diagnostics.Stopwatch.StartNew();
    var r = Recoverer.Open(source, "TESTE", false, (_, _) => { }, default);
    if (scan) Recoverer.Scan(source, r, _ => { }, (_, _) => { }, default);
    foreach (var d in r.Diagnosis) Console.WriteLine($"  [{d.Level}] {d.Title} | {d.Text}");
    var gone = r.Tree.Files([0], true).Where(f => f.Deleted).ToList();
    Console.WriteLine($"  apagados: {gone.Count}: {string.Join(", ", gone.Take(5).Select(f => f.Name))}");
    var saved = Recoverer.Save(source, r.Tree, r.Tree.Files([0], false).Concat(gone.Where(f => f.Name.StartsWith("apagado"))).ToList(), output, _ => { }, default);
    Console.WriteLine($"  salvos {saved.Saved}, faltando pedaço {saved.Damaged}, zeros {saved.Empty}, bloqueados {saved.Blocked}, falhas {saved.Failed}, em {clock.Elapsed.TotalSeconds:0.0} s");
    return 0;
}

if (Array.IndexOf(args, "--vhd") is >= 0 and var at)
{
    var vhd = DiskDetector.Virtual(int.Parse(args[at + 1])); // recusa qualquer disco que não seja virtual
    Console.WriteLine($"VHD {vhd.Number}: {vhd.Size >> 20} MB, letras {string.Join(",", vhd.Letters)}");
    double Dirty() // quanto do disco ainda tem dado, lendo direto
    {
        using var raw = File.OpenHandle($@"\\.\PhysicalDrive{vhd.Number}", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var piece = new byte[1 << 20]; var dirty = 0; var all = (int)(vhd.Size >> 20) / 8;
        for (var i = 0; i < all; i++) { RandomAccess.Read(raw, piece, (long)i << 23); if (piece.AsSpan().ContainsAnyExcept((byte)0)) dirty++; }
        return 100.0 * dirty / all;
    }
    if (args[at + 2] == "recuperar") // --vhd <número> recuperar <pasta de saída>
    {
        try { Recoverer.CheckFolder(vhd, vhd.Letters.Length > 0 ? vhd.Letters[0] + ":\\x" : args[at + 3]); Console.WriteLine(vhd.Letters.Length > 0 ? "FALHA VHD: deixou salvar no próprio disco" : "  sem letra"); }
        catch (AppException e) { Console.WriteLine("OK    VHD: recusou salvar no próprio disco: " + e.Message); }
        Recoverer.CheckFolder(vhd, args[at + 3]);
        using var raw = new DiskSource(vhd, default); return Recover(raw, args[at + 3], false);
    }
    if (args[at + 2] == "resgatar") // --vhd <origem> resgatar <destino>
    {
        var to = DiskDetector.Virtual(int.Parse(args[at + 3]));
        using var halt = new CancellationTokenSource(); string? mark = null; void Keep(RescueState s) => mark = System.Text.Json.JsonSerializer.Serialize(s);
        var cut = Rescuer.RunOnDisks(vhd, to, true, null, l => { if (l.Pct > 20) halt.Cancel(); }, (_, _) => { }, halt.Token, Keep);
        var state = System.Text.Json.JsonSerializer.Deserialize<RescueState>(mark!)!;
        Check($"VHD: resgate parou em {state.SavedPct():0.#}% e o destino ficou escondido do Windows", cut.Stopped && state.SavedPct() is > 5 and < 95 && DiskDetector.Virtual(to.Number).Letters.Length == 0);
        var done = Rescuer.RunOnDisks(vhd, DiskDetector.Virtual(to.Number), false, state, _ => { }, (_, _) => { }, default, Keep);
        Check($"VHD: resgate continuou e terminou, {done.Checked} pontos conferidos, {done.Mbps:0} MB/s, copiado {done.Copied == vhd.Size}, perdido {done.Lost}, errados {done.Wrong} em {string.Join(",", done.WrongAt.Select(x => x >> 20))} MB", done is { Stopped: false, Lost: 0, Wrong: 0 } && done.Copied == vhd.Size);
        var whole3 = Rescuer.RunOnDisks(vhd, DiskDetector.Virtual(to.Number), true, null, _ => { }, (_, _) => { }, default);
        Check($"VHD: resgate direto, sem parar: errados {whole3.Wrong} em {string.Join(",", whole3.WrongAt.Select(x => x >> 20))} MB", whole3 is { Stopped: false, Lost: 0, Wrong: 0 } && whole3.Copied == vhd.Size);
        return failed;
    }
    if (args[at + 2] == "preparar")
    {
        async Task<string> Prep(string fs, bool mbr, string name) { try { return await Preparer.RunAsync(DiskDetector.Virtual(vhd.Number), fs, mbr, name); } catch (AppException e) { return e.Message; } }
        var secret = $@"{vhd.Letters[0]}:\segredo.txt";
        Check("VHD: preparar recusa disco com partição", (await Prep("NTFS", false, "X")).Contains("já tem partição") && File.Exists(secret));
        var whole2 = ReadTester.RunOnDisk(vhd, _ => { }, (_, _) => { }, default);
        Check($"VHD: leitura completa passou a {whole2.Mbps:0} MB/s e não mexeu nos arquivos", whole2 is { Bad: 0, StoppedEarly: false } && whole2.Read == vhd.Size && File.Exists(secret));
        foreach (var (fs, mbr, name, want) in new[] { ("NTFS", false, "PS4 do João $(calc)", "PS4 do João $(calc)"), ("exFAT", true, "Disco do Pool grande", "Disco do Po") })
        {
            Eraser.RunOnDisk(DiskDetector.Virtual(vhd.Number), true, false, _ => { }, default, EraseMode.Rapido);
            var clock = System.Diagnostics.Stopwatch.StartNew(); var got = await Prep(fs, mbr, name);
            if (got.Length != 1) { Check($"VHD: preparar {fs}: {got}", false); continue; }
            var drive = new DriveInfo(got); var file = $@"{got}:\teste.txt"; File.WriteAllText(file, "ok");
            Check($"VHD: preparou {drive.DriveFormat} \"{drive.VolumeLabel}\" em {clock.Elapsed.TotalSeconds:0.#} s, {drive.TotalSize >> 20} MB, e gravou um arquivo",
                drive.DriveFormat == fs && drive.VolumeLabel == want && drive.TotalSize > vhd.Size * .95 && File.ReadAllText(file) == "ok" && DiskDetector.Virtual(vhd.Number).Letters is [var l] && l == got);
        }
        return failed;
    }
    if (args[at + 2] == "parar")
    {
        var busy = false;
        using (File.Create($@"{vhd.Letters[0]}:\aberto.txt"))
            try { Eraser.RunOnDisk(vhd, true, true, _ => { }, default); } catch (AppException e) { busy = e.Message.Contains("programa usando"); }
        Check("VHD: recusa com arquivo aberto, sem apagar nada", busy && File.Exists($@"{vhd.Letters[0]}:\segredo.txt"));
        var full = Dirty();
        using var halt = new CancellationTokenSource(); EraseState? mark = null;
        var cut = Eraser.RunOnDisk(vhd, true, true, l => { if (l.Phase == 2) halt.Cancel(); }, halt.Token, EraseMode.Completo, null, s => mark = s);
        var left = Dirty();
        Check($"VHD: parou em {mark?.Pct:0.#}%, com dado antes em {full:0}% e depois em {left:0}% do disco", cut.Stopped && mark is { Checking: false, Pct: > 0 and < 50 } && full > 70 && left > 10 && left < full);
        var r = Eraser.RunOnDisk(vhd, true, true, _ => { }, default, EraseMode.Continuar, mark);
        Check($"VHD: continuou, zerou e conferiu, sobrou {Dirty():0.#}%", r is { Passed: true } && r.Erased == vhd.Size && Dirty() == 0);
    }
    else
    {
        var full = Dirty();
        var fast = Eraser.RunOnDisk(vhd, true, false, _ => { }, default, EraseMode.Rapido);
        var left = 100 - Dirty();
        Check($"VHD: rápido passou, tinha dado em {full:0}%, app diz {fast.ZeroPercent:0.#}% zerado e a leitura direta {left:0.#}%", fast is { Passed: true, Quick: true } && full > 70 && Math.Abs(fast.ZeroPercent!.Value - left) < 12);
    }
    Check("VHD: partição e letra sumiram", DiskDetector.Virtual(vhd.Number).Letters.Length == 0);
}

// Memória do zeramento completo
Report Wiped(int day, bool quick, string raw = "0", bool passed = true)
{
    var r = Rep(raw, day); r.Surface = new() { Planned = 400, Tested = 400, Instant = quick ? 392 : 0 };
    r.Erase = new() { Size = 1000, Erased = quick ? 10 : 1000, Quick = quick, Passed = passed }; return r;
}
Verdict Judged(Report r, params Report[] past) => VerdictEngine.Evaluate(r.Smart, r.Surface, DiskKind.Hdd, null, r.Erase, null, HistoryStore.Proven(past, r), r.When);
var whole = Wiped(1, false);
Check("Prova: rápido logo depois do completo não perde ponto", Judged(Wiped(2, true), whole) is { Score: 100 } v1 && v1.Reasons.Any(r => r.Title.Contains("já provada")));
Check("Prova: vale até o 7º dia e depois volta o desconto", Judged(Wiped(7, true), whole).Score == 100 && Judged(Wiped(8, true), whole) is { Score: 95 } v2 && v2.Reasons.Any(r => r.Title.Contains("velho")));
Check("Prova: sem completo, só rápido ou completo que falhou, desconta", Judged(Wiped(2, true)).Score == 95 && Judged(Wiped(3, true), Wiped(2, true)).Score == 95 && Judged(Wiped(2, true), Wiped(1, false, passed: false)).Score == 95);
Check("Prova: outro completo renova o prazo", Judged(Wiped(12, true), whole, Wiped(9, false)).Score == 100);
Check("Prova: defeito novo depois do completo cancela", HistoryStore.Proven([whole], Wiped(2, true, "3")) is null);
Check("Prova: completo feito depois não vale pra análise antiga", HistoryStore.Proven([Wiped(5, false)], Wiped(2, true)) is null);
if (Array.IndexOf(args, "--historico") is >= 0 and var from) // cópia do histórico de verdade
{
    var real = new HistoryStore(args[from + 1]);
    foreach (var d in real.All()) { var list = real.Load(d.Key); foreach (var r in list) foreach (var later in new[] { 0, 1, 8 })
    {
        var shifted = r.When.AddDays(later); var p = HistoryStore.Proven(list.Where(x => x.When <= r.When), r);
        Console.WriteLine($"REAL {r.When:dd/MM HH:mm} +{later}d: salvo {r.Verdict.Score}, agora {VerdictEngine.Evaluate(r.Smart, r.Surface, r.Disk.Kind, r.Capacity, r.Erase, r.Thermal, p, shifted).Score}");
    } }
}

// Pausa por calor
var turns = new List<bool>(); var rest = new HeatPause(55, turns.Add);
rest.See(59); var early = rest.Wait(default); rest.See(60);
var held = Task.Run(() => rest.Wait(default)); await Task.Delay(120); rest.See(55); rest.See(51); rest.See(null); await Task.Delay(120); var stillHeld = !held.IsCompleted; rest.See(50);
Check("Pausa: para em 60, ignora 51 e leitura perdida, volta em 50", early == 0 && stillHeld && await held >= .2 && rest is { Pauses: 1, Seconds: >= .2 } && turns is [true, false]);
rest.See(61); rest.Force(); rest.See(62); var forced = rest.Wait(default) == 0; rest.See(49); rest.See(60);
Check("Pausa: mandar continuar vale até esfriar, depois protege de novo", forced && rest.Pauses == 3);
using (var quit = new CancellationTokenSource(80)) Check("Pausa: Parar funciona durante a pausa", rest.Wait(quit.Token) is > 0 and < 2);
{
    var hotDisk = new MemoryDisk(400 << 20, -1, false); HeatPause? mid = null; EraseState? kept = null; var savedAt = 0L; int[] seq = [61, 58, 50]; var step = 0;
    mid = new HeatPause(55, on => { });
    hotDisk = new MemoryDisk(400 << 20, -1, false) { OnWrite = n => { if (n == 40) { mid.See(seq[0]); _ = Task.Run(async () => { await Task.Delay(400); savedAt = kept?.Done ?? 0; step = hotDiskWrites(); mid.See(seq[1]); await Task.Delay(100); if (hotDiskWrites() == step) step = -1; mid.See(seq[2]); }); } } };
    int hotDiskWrites() => hotDisk.Writes;
    var cooled = Eraser.Run(hotDisk, true, _ => { }, default, null, s => kept = s, mid);
    Check("Pausa: zeramento para, guarda o ponto, não grava quente e termina certo", cooled is { Passed: true } && step == -1 && savedAt == 32L * (4 << 20) && mid.Pauses == 1 && !hotDisk.Data.AsSpan().ContainsAnyExcept((byte)0));
    Check("Pausa: tempo parado não derruba a velocidade média", cooled.WriteMbps > 400 / Math.Max(.001, mid.Seconds) * 1.05);
}
Check("Pausa: o motivo aparece no resultado", VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, null, null, new ThermalResult { Min = 35, Max = 61, Limit = 55, Pauses = 2 }).Reasons.Any(r => r.Text.Contains("pausou 2 vezes")));

// Apelido
var nickFile = Path.Combine(Path.GetTempPath(), "PoolDiskApelido-" + Guid.NewGuid().ToString("N"), "apelidos.json"); var nicks = new NickStore(nickFile);
nicks.Set("A", "  PS4  do\nJoão  "); nicks.Set("B", new string('x', 99)); nicks.Set("C", "sai"); nicks.Set("C", " ");
Check("Apelido: salva limpo, corta, apaga e volta depois de reabrir", new NickStore(nickFile).All() is { Count: 2 } saved2 && saved2["A"] == "PS4 do João" && saved2["B"].Length == 40);
File.WriteAllText(nickFile, "{quebrado"); var broken2 = new NickStore(nickFile);
Check("Apelido: arquivo danificado é guardado, não apagado", broken2.All().Count == 0 && Directory.GetFiles(Path.GetDirectoryName(nickFile)!, "*.danificado").Length == 1); Directory.Delete(Path.GetDirectoryName(nickFile)!, true);
string Ident(string protocol, string serial) => $$"""{"device":{"protocol":"{{protocol}}"},"model_name":"WD 10","serial_number":"{{serial}}"}""";
Check("Apelido: não confia no serial do adaptador USB", SmartReader.ParseIdentity(Ident("SCSI", "123")) is null && SmartReader.ParseIdentity(Ident("ATA", "")) is null && SmartReader.ParseIdentity("x") is null);
Check("Apelido: mesma chave da análise", SmartReader.ParseIdentity(Ident("ATA", "S-1")) == HistoryStore.KeyOf(new Report { Disk = r1.Disk, Verdict = r1.Verdict, Smart = new() { Model = "WD 10", Serial = "S-1" } }));

// Teste completo de leitura
{
    const long gb = 100L * (4 << 20); // 100 blocos
    ReadResult Full(Func<long, int, (int, double)> read, DiskKind kind = DiskKind.Hdd, List<string>? cells = null, CancellationToken stop = default, HeatPause? cool = null, long size = gb + 512) =>
        ReadTester.Run(size, kind, read, _ => { }, (i, s) => cells?.Add($"{i}{s}"), stop, cool);
    var asked = 0L; var good = Full((_, n) => { asked += n; return (0, 25); });
    Check("Leitura: passa por todos os bytes, até o último setor", good is { Clean: true, Bad: 0, StoppedEarly: false } && good.Read == gb + 512 && asked == gb + 512);
    var bads = new List<string>(); long hole = 50L * (4 << 20) + 3 * 65536;
    var one = Full((at, n) => at <= hole && at + n > hole ? (23, 900) : (0, 25), cells: bads);
    Check("Leitura: acha o pedaço exato do defeito e marca no mapa", one is { Bad: 1, Clean: false } && one.BadAt[0] == hole && one.Map.Count(c => c == 'x') == 1 && bads.Count(c => c.EndsWith("bad")) == 1);
    var dead = 0; var gone = Full((_, _) => { dead++; return (1117, 900); });
    Check("Leitura: disco morto para cedo pra não forçar", gone is { StoppedEarly: true, Bad: 64 } && dead == 65);
    Check("Leitura: falha que passa na segunda vez é lentidão, não defeito", Full((_, n) => n > 65536 ? (121, 900) : (0, 1)) is { Bad: 0, Slow: 100 });
    var blank = Full((at, _) => (0, at < gb / 2 ? 25 : 2));
    Check("Leitura: área vazia do HD não conta como testada", blank is { Clean: false, Bad: 0 } && blank.SkippedBytes > gb * .45 && Full((_, _) => (0, 2), DiskKind.Ssd).Clean);
    using var halt2 = new CancellationTokenSource(); var step2 = 0;
    Check("Leitura: parar funciona", Full((_, _) => { if (++step2 == 10) halt2.Cancel(); return (0, 25); }, stop: halt2.Token) is { Stopped: true, Clean: false } && step2 == 10);
    var lost = false; try { Full((_, _) => (1167, 1)); } catch (AppException) { lost = true; } Check("Leitura: desconectar não vira defeito", lost);
    Verdict With(ReadResult f, SurfaceResult? s = null) => VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), s ?? ok, DiskKind.Hdd, fullRead: f);
    Check("Leitura: 1 defeito é cuidado, 2 é ruim, limpo não tira ponto", With(one).Level == Level.Cuidado && With(gone).Level == Level.Ruim && With(good).Score == 100);
    var read1 = Rep("0", 1); read1.FullRead = good; good.Size = good.Read = read1.Disk.Size;
    Check("Leitura: disco inteiro lido vale como prova por 7 dias", HistoryStore.Proven([read1], Wiped(2, true)) == read1.When);
}

// Estabilidade
{
    const long big = 1L << 40; var t = 0d;
    StabilityResult Steady(Func<int, long, (int, double, ulong)> read, double secs = 60, CancellationToken stop = default) { t = 0; var n = 0; return StabilityTester.Run(big, DiskKind.Hdd, secs, (at, _) => { t += .02; return read(n++, at); }, _ => { }, (_, _) => { }, () => t, stop); }
    Check("Estabilidade: conexão boa passa e respeita o tempo", Steady((_, at) => (0, 10, (ulong)at)) is { Clean: true, Reads: > 2000, Ran: 60 });
    Check("Estabilidade: desconectar vira resultado, não some", Steady((n, at) => n == 500 ? (1167, 1, 0) : (0, 10, (ulong)at)) is { Disconnected: true, Clean: false, Ran: > 5 and < 15 });
    Check("Estabilidade: cabo ruim para depois de 20 falhas", Steady((n, at) => (n % 3 == 1 ? 1117 : 0, 10, (ulong)at)) is { Failed: 20 });
    Check("Estabilidade: conta travada", Steady((n, at) => (0, n is 100 or 200 or 300 or 301 ? 5000 : 10, (ulong)at)) is { Hangs: >= 3, WorstMs: 5000 });
    var lastAt = -1L; var same = 0; StabilityResult Twist(int odd) => Steady((_, at) => { same = at == lastAt ? same + 1 : 0; lastAt = at; return (0, 10, (ulong)(odd == 1 ? same == 1 ? 7 : 5 : same >= 1 ? 7 : 5)); });
    Check("Estabilidade: dado trocado no caminho é pego, e arquivo gravado por outro programa não", Twist(1).Mismatches > 100 && Twist(2).Mismatches == 0);
    using var quit3 = new CancellationTokenSource(); Check("Estabilidade: parar funciona", Steady((n, at) => { if (n == 50) quit3.Cancel(); return (0, 10, 1); }, stop: quit3.Token) is { Stopped: true });
    Verdict St(StabilityResult x) => VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, stability: x);
    Check("Estabilidade: problema de conexão é cuidado, nunca vermelho sozinho", St(new() { Reads = 9, Ran = 60, Disconnected = true }).Level == Level.Cuidado && St(new() { Reads = 9, CrcAdded = 4, Failed = 20 }).Level == Level.Cuidado && St(new() { Reads = 9 }).Score == 100);
}

// Autoteste
{
    string AtaTest(int status, int entries, int type = 1) => """{"device":{"protocol":"ATA"},"temperature":{"current":40},"ata_smart_data":{"self_test":{"status":{"value":#S},"polling_minutes":{"short":1,"extended":195}},"capabilities":{"self_tests_supported":true}},"ata_smart_self_test_log":{"standard":{"table":[#T]}}}"""
        .Replace("#S", $"{status}").Replace("#T", string.Join(",", Enumerable.Range(0, entries).Select(i => """{"type":{"value":#K},"lifetime_hours":#H,"lba":777}""".Replace("#K", $"{type}").Replace("#H", $"{i}"))));
    string NvmeTest(int op, int pct, int? result) => """{"device":{"protocol":"NVMe"},"nvme_optional_admin_commands":{"self_test":true},"nvme_self_test_log":{"current_self_test_operation":{"value":#O},"current_self_test_completion_percent":#P#T}}"""
        .Replace("#O", $"{op}").Replace("#P", $"{pct}").Replace("#T", result is null ? "" : ""","table":[{"self_test_code":{"value":2},"self_test_result":{"value":#R}}]""".Replace("#R", $"{result}"));
    async Task<(SelfTestResult? R, string Error, List<string> Sent, List<double> Pct)> Self(bool full, string[] answers, int hot = 60, int cancelAt = -1)
    {
        var sent = new List<string>(); var pct = new List<double>(); var n = 0; using var stop = new CancellationTokenSource();
        Task<string?> Smart(string[] o, CancellationToken c) { if (o[0] is "-t" or "-X") { sent.Add(string.Join(" ", o)); return Task.FromResult<string?>("{}"); } if (n == cancelAt) stop.Cancel(); return Task.FromResult<string?>(answers[Math.Min(n++, answers.Length - 1)]); }
        try { return (await SelfTester.RunAsync(Smart, full, hot, (p, _) => pct.Add(p), stop.Token, (_, c) => { c.ThrowIfCancellationRequested(); return Task.CompletedTask; }), "", sent, pct); }
        catch (Exception e) when (e is AppException or OperationCanceledException) { return (null, e is AppException ? e.Message : "parou", sent, pct); }
    }
    var good = await Self(false, [AtaTest(0, 1), AtaTest(249, 1), AtaTest(241, 1), AtaTest(0, 2)]);
    Check("Autoteste: SATA passa, começa uma vez só e não cancela", good is { R: { Passed: true, Full: false }, Sent: ["-t short"] } && good.Pct.Count == 2 && good.Pct.All(p => p <= 99));
    Check("Autoteste: falha de leitura reprova e diz onde", (await Self(true, [AtaTest(0, 1), AtaTest(249, 1, 2), AtaTest(0x79, 2, 2)])).R is { Passed: false, Full: true, FailedAt: 777 });
    Check("Autoteste: interrompido não vira resultado", (await Self(false, [AtaTest(0, 1), AtaTest(249, 1), AtaTest(0x29, 2)])).R is { Passed: null });
    Check("Autoteste: adaptador que ignora o comando é avisado", (await Self(false, [AtaTest(0, 1)])).Error.Contains("não começou"));
    Check("Autoteste: parar manda o disco parar", await Self(false, [AtaTest(0, 1), AtaTest(249, 1)], cancelAt: 4) is { Error: "parou", Sent: ["-t short", "-X"] });
    Check("Autoteste: já rodando, só acompanha", await Self(false, [AtaTest(245, 1, 2), AtaTest(0, 2, 2)]) is { R: { Passed: true, Full: true }, Sent: [] });
    Check("Autoteste: quente demais, para", await Self(false, [AtaTest(0, 1), AtaTest(249, 1)], hot: 40) is { Sent: ["-t short", "-X"] } h && h.Error.Contains("40"));
    Check("Autoteste: NVMe passa e reprova", (await Self(true, [NvmeTest(0, 0, null), NvmeTest(2, 50, null), NvmeTest(0, 0, 0)])) is { R: { Passed: true }, Pct: [50] } && (await Self(true, [NvmeTest(0, 0, null), NvmeTest(2, 50, null), NvmeTest(0, 0, 7)])).R is { Passed: false });
    Check("Autoteste reprovado é vermelho", VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, selfTest: new() { Passed = false }).Level == Level.Ruim);
}

// Resgate, com discos de memória
{
    const int mb = 1 << 20;
    (RescueResult? R, FakeRescue D, RescueState S, string Error) Save(FakeRescue d, RescueState? s = null, int stopAt = -1)
    {
        using var stop = new CancellationTokenSource(); d.OnRead = n => { if (n == stopAt) stop.Cancel(); }; s ??= new();
        try { return (Rescuer.Run(d, s, _ => { }, (i, c) => d.Map[i] = c, stop.Token, x => d.Saved = System.Text.Json.JsonSerializer.Serialize(x)), d, s, ""); }
        catch (Exception e) when (e is AppException or RescueLostException) { return (null, d, s, e.GetType().Name + e.Message); }
    }
    bool Same(FakeRescue d) { for (var i = 0; i < d.Source.Length; i += 4096) { var bad = d.Bad.Any(b => b >= i && b < i + 4096); var got = d.Target.AsSpan(i, 4096); if (bad ? got.ContainsAnyExcept((byte)0) : !got.SequenceEqual(d.Source.AsSpan(i, 4096))) return false; } return true; }
    var clean = Save(new(100 * mb));
    Check("Resgate: disco bom sai idêntico e conferido", clean.R is { Lost: 0, Wrong: 0, Checked: > 10 } && clean.R.Copied == 100 * mb && Same(clean.D));
    long[] holes = [5 * mb + 100, 5 * mb + 9000, 61 * mb, 100 * mb - 1];
    var hurt = Save(new(100 * mb, holes));
    Check("Resgate: perde só os pedaços de 4 KB com defeito, e eles ficam em zeros", hurt.R is { Lost: 4 * 4096, Wrong: 0 } && Same(hurt.D) && hurt.D.Map[20] == "bad" && hurt.D.Map[200] == "ok" && !hurt.D.Map.Contains("slow"));
    var sameEnd = true;
    foreach (var halfway in Enumerable.Range(1, 12).Select(i => 1 + i * (hurt.D.Reads - 1) / 13).Append(hurt.D.Reads))
    {
        var cut = Save(new(100 * mb, holes), null, halfway);
        var fromFile = System.Text.Json.JsonSerializer.Deserialize<RescueState>(cut.D.Saved)!;
        var end = Save(new(100 * mb, holes) { Target = cut.D.Target }, fromFile);
        sameEnd &= cut.R is { Stopped: true } && end.R is { Stopped: false, Lost: 4 * 4096, Wrong: 0 } && Same(end.D);
        if (!sameEnd) Console.WriteLine($"  parada {halfway}: {cut.R?.Stopped} {end.R?.Lost} {end.R?.Wrong} {Same(end.D)}");
        if (!sameEnd) break;
    }
    Check("Resgate: parar em qualquer passada e continuar dá o mesmo resultado", sameEnd);
    var half = Save(new(100 * mb), null, 10); half.D.Target[600] ^= 1; // o Windows mexeu na tabela da cópia parada
    var healed = Save(new(100 * mb) { Target = half.D.Target }, System.Text.Json.JsonSerializer.Deserialize<RescueState>(half.D.Saved)!);
    Check("Resgate: ao continuar, refaz a tabela de partições da cópia", healed.R is { Stopped: false, Wrong: 0 } && Same(healed.D));
    GC.Collect(); // esses discos de memória são grandes
    {
        // Uma área ruim de 16 MB: nas passadas 2 e 3 falha centenas de vezes seguidas, e isso não é o disco parado.
        long[] zone = [.. Enumerable.Range(0, 4096).Select(i => 40L * mb + i * 4096L)];
        var rough = Save(new(100 * mb, zone));
        Check("Resgate: área ruim grande não é confundida com disco parado", rough.R is { Lost: 16 * mb, Wrong: 0 } && rough.Error == "" && Same(rough.D));
        var dying = new FakeRescue(100 * mb, zone); var coldState = new RescueState(); string fell = "";
        dying.OnRead = n => { if (dying.DeadAfter < 0 && coldState.Next >= 100 * mb) dying.DeadAfter = n + 3; }; // a 1ª passada acabou: o disco morre 3 leituras depois
        try { Rescuer.Run(dying, coldState, _ => { }, (_, _) => { }, default, _ => { }); } catch (AppException e) { fell = e.Message; }
        var tried = dying.Reads - dying.DeadAfter; var lostSoFar = coldState.Lost.Sum(x => x.Length);
        var cooled = new FakeRescue(100 * mb, zone) { Target = dying.Target }; var end = Save(cooled, coldState);
        Check($"Resgate: disco que para de responder nas passadas de insistir é largado logo ({tried} leituras), sem dar o resto por perdido", fell.Contains("parou de responder") && tried is > 0 and <= 30 && lostSoFar <= 2 * 65536);
        Check("Resgate: depois de esfriar, continuar termina igual", end.R is { Lost: 16 * mb, Wrong: 0 } && Same(cooled));
    }
    Check("Resgate: destino com análise velha é recusado, menos pra continuar uma cópia", Rescuer.Distrust(null, false, DateTime.Now)?.Contains("Analise") == true && Rescuer.Distrust(Rep("0", 1), false, new DateTime(2026, 1, 1, 20, 0, 0)) is null
        && Rescuer.Distrust(Rep("0", 1), false, new DateTime(2026, 1, 3, 10, 0, 0))?.Contains("01/01/2026") == true && Rescuer.Distrust(Rep("0", 1), true, new DateTime(2026, 6, 1)) is null && Rescuer.Distrust(Rep("50", 1), true, new DateTime(2026, 1, 1, 11, 0, 0))?.Contains("vermelho") == true);
    var gone = Save(new(100 * mb) { GoneAt = 12 });
    Check("Resgate: disco ruim desconectou, guarda o ponto", gone.Error.StartsWith("RescueLost") && System.Text.Json.JsonSerializer.Deserialize<RescueState>(gone.D.Saved)!.Next > 20 * mb);
    Check("Resgate: erro no destino para na hora", Save(new(100 * mb) { TargetBadAt = 40 * mb }).Error.Contains("destino deu erro"));
    Check("Resgate: destino que grava errado é pego", Save(new(100 * mb) { Lies = true }).R is { Wrong: > 0 });
    DiskInfo Dk(int n, long size, bool sys = false) => new($"{n}|M{n}|S{n}|{size}", n, "M" + n, "S" + n, size, "SATA", DiskKind.Hdd, sys, []);
    bool Denied(DiskInfo a, DiskInfo b, bool sure = true, RescueState? s = null) { try { Rescuer.Check(a, b, sure, s); return false; } catch (AppException) { return true; } }
    Check("Resgate: travas do destino", !Denied(Dk(1, 100), Dk(2, 100)) && Denied(Dk(1, 100), Dk(1, 100)) && Denied(Dk(1, 100), Dk(2, 99)) && Denied(Dk(1, 100), Dk(2, 100, true)) && Denied(Dk(1, 100, true), Dk(2, 100)) && Denied(Dk(1, 100), Dk(2, 100), false)
        && Denied(Dk(1, 100), Dk(2, 100), true, new() { Size = 100, Target = "M3|S3|100" }) && !Denied(Dk(1, 100), Dk(7, 100) with { Id = "7|M2|S2|100" }, false, new() { Size = 100, Target = "M2|S2|100" }));
}

// QR code
{
    var full = Rep("0", 3); full.Smart!.Hours = 25381; var text = LabelQr.Text(full, "PS4 do João");
    Check("QR: texto curto, sem acento, com apelido, serial e veredito", text.StartsWith("PS4 do Joao\n") && text.Contains("SN " + full.Smart.Serial) && text.Contains(full.Verdict.Headline) && text.All(c => c is '\n' or >= ' ' and <= '~') && text.Length < 190);
    var m = LabelQr.Matrix(text); Check($"QR: quadrado de {m.Length}, com margem branca", m.All(r => r.Length == m.Length) && m.Length <= 65 && !m[0].Contains('1') && m[4][4] == '1');
}

// Preparar disco
{
    bool No(Action a) { try { a(); return false; } catch (AppException) { return true; } }
    var free = new DiskInfo("x", 9, "T", "S", 1L << 40, "SATA", DiskKind.Hdd, false, []);
    Preparer.Check(free, "NTFS", false);
    Check("Preparar: recusa Windows, disco com partição, formato estranho e MBR acima de 2 TB", No(() => Preparer.Check(free with { IsSystem = true }, "NTFS", false)) && No(() => Preparer.Check(free with { Letters = ["E"] }, "NTFS", false))
        && No(() => Preparer.Check(free, "FAT", false)) && No(() => Preparer.Check(free with { Size = 3L << 40 }, "NTFS", true)));
    var raw = new byte[64 << 20]; bool IsZero(long at, int n) => !raw.AsSpan((int)at, n).ContainsAnyExcept((byte)0);
    Preparer.RequireEmpty(raw.Length, IsZero); raw[^1] = 1; var tail = No(() => Preparer.RequireEmpty(raw.Length, IsZero)); raw[^1] = 0; raw[600] = 1;
    Check("Preparar: recusa disco que parece vazio mas tem dado nas pontas", tail && No(() => Preparer.RequireEmpty(raw.Length, IsZero)));
    Check("Preparar: nome sai limpo e no tamanho certo", Preparer.Label(" Jogos: do \"João\" ", "NTFS") == "Jogos do João" && Preparer.Label("PS4 do João Pedro", "exFAT") == "PS4 do João" && Preparer.Label(null, "NTFS") == "");
}

// Atualização
string Rel(string tag, string? digest = null, string? url = null, string? file = null) => $$"""{"tag_name":"{{tag}}","body":"novidade","assets":[{"name":"{{file ?? $"PoolDiskAudit-{tag.TrimStart('v')}.zip"}}","size":10,"digest":"{{digest ?? "sha256:" + new string('a', 64)}}","browser_download_url":"{{url ?? Updater.Downloads + "v/x.zip"}}"}]}""";
var v070 = new Version(0, 7, 0);
Check("Atualização: acha a mais nova, comparando número e não texto", Updater.Parse(Rel("v0.10.0"), v070) is { Notes: "novidade", Size: 10 } && Updater.Parse(Rel("v0.7.0"), v070) is null && Updater.Parse(Rel("v0.6.9"), v070) is null);
Check("Atualização: recusa sem SHA-256, de outro endereço ou com outro nome", Updater.Parse(Rel("v0.8.0", ""), v070) is null && Updater.Parse(Rel("v0.8.0", null, "https://github.com/outro/x.zip"), v070) is null && Updater.Parse(Rel("v0.8.0", null, null, "x.zip"), v070) is null && Updater.Parse(Rel("teste"), v070) is null);
var up = Directory.CreateTempSubdirectory("PoolDiskAtualiza-").FullName; var novo = Path.Combine(up, Updater.WorkFolder, "novo");
void Seed() { Updater.Clean(up); Directory.CreateDirectory(Path.Combine(novo, "sub")); File.WriteAllText(Path.Combine(up, "a.txt"), "velho"); File.WriteAllText(Path.Combine(up, "b.txt"), "velho"); File.WriteAllText(Path.Combine(novo, "a.txt"), "novo"); File.WriteAllText(Path.Combine(novo, "b.txt"), "novo"); File.WriteAllText(Path.Combine(novo, "sub", "c.txt"), "novo"); }
string Is(string f) => File.ReadAllText(Path.Combine(up, f)); Seed();
var back2 = Updater.Swap(up, novo); var swapped = Is("a.txt") == "novo" && Is("sub/c.txt") == "novo"; back2();
Check("Atualização: troca os arquivos e sabe desfazer", swapped && Is("a.txt") == "velho" && Is("b.txt") == "velho" && !File.Exists(Path.Combine(up, "sub", "c.txt")));
Seed(); var failedSwap = false;
using (File.Open(Path.Combine(up, "b.txt"), FileMode.Open, FileAccess.Read, FileShare.None)) try { Updater.Swap(up, novo); } catch (IOException) { failedSwap = true; }
Check("Atualização: se um arquivo travar, volta tudo", failedSwap && Is("a.txt") == "velho" && Is("b.txt") == "velho");
Seed(); var back3 = Updater.Swap(up, novo); var stuckUndo = false;
using (File.Open(Path.Combine(up, "a.txt"), FileMode.Open, FileAccess.Read, FileShare.None)) try { back3(); } catch (IOException) { stuckUndo = true; }
var undone = Updater.Repair(up);
Check("Atualização: desfazer que trava no meio é terminado na próxima abertura", stuckUndo && undone && Is("a.txt") == "velho" && Is("b.txt") == "velho");
{
    Seed(); var mark = Path.Combine(up, Updater.WorkFolder, "no-meio"); File.WriteAllText(mark, "1"); var refused = false;
    try { Updater.DownloadAsync(Updater.Parse(Rel("v0.10.0"), v070)!, up, _ => { }).GetAwaiter().GetResult(); } catch (AppException) { refused = true; } catch (Exception) { }
    Check("Atualização: não baixa outra por cima de uma troca que ficou pela metade", refused && File.Exists(mark) && File.Exists(Path.Combine(novo, "a.txt"))); File.Delete(mark);
}
Directory.Delete(up, true);

// Velocidade ao vivo: 100 MB/s por 60 s e depois 50 MB/s, com o mesmo tanto ainda por conferir
Live last = null!; var meter = new Meter(l => last = l, "Zerando", 10_000_000_000, 0, 50, 10_000_000_000);
long sent = 0; for (var sec = 1; sec <= 100; sec++) { sent += sec <= 60 ? 100_000_000 : 50_000_000; meter.Tick(sent, sec); }
Check("Velocidade: mostra a do momento, a média e os extremos", last is { Mbps: 50, Average: 80, Pct: 40 } && meter is { Min: 50, Max: 100 });
Check("Velocidade: tempo que falta conta a conferência", Math.Abs(last.SecondsLeft - 240) < .01);

// Os números da tela têm que bater entre si e com o que o disco fez, recalculado aqui por fora
{
    string? Lies(List<Live> all, double truth)
    {
        double low = double.MaxValue, high = 0; var n = 0; if (all.Count < 5) return "quase não avisou";
        foreach (var l in all)
        {
            if (l.Hollow && l.Mbps != 0) return "deu velocidade em área vazia";
            if (!l.Hollow && l.Mbps is <= 0 or > 300) return $"{l.Mbps:0} MB/s não existe num HD";
            if (l.Low is not { } a || l.High is not { } b) continue; n++;
            if (a > l.Average + .01 || l.Average > b + .01) return $"média {l.Average:0} fora de {a:0} a {b:0}";
            if (!l.Hollow && (l.Mbps < a - .01 || l.Mbps > b + .01)) return $"momento {l.Mbps:0} fora de {a:0} a {b:0}";
            (low, high) = (a, b);
        }
        return n == 0 ? "nunca mostrou os extremos" : Math.Abs(all[^1].Average - truth) > truth * .05 ? $"média {all[^1].Average:0}, mas o disco fez {truth:0}" : null;
    }
    const long hd = 2_000_398_934_016; const int piece = RawIo.Size;
    // Os primeiros 30% têm dado. O resto está vazio e volta na hora, a 435 MB/s, como o HD do print.
    FakeQuick Mostly(double full) => new(hd) { Light = true, Delay = (at, _, _) => at < hd * full ? 0 : piece / 435e3 - piece / 1e3 / (180 - 95.0 * at / hd) - 2 };
    double Truth(double full) { double ms = 0; for (var i = 0; i < 1000; i++) ms += piece / 1e3 / (180 - 95.0 * full * i / 1000) + 2; return 1000.0 * piece / 1e3 / ms; }
    foreach (var full in new[] { .3, 1.0 })
    {
        var seenQ = new List<Live>(); var rq = QuickCheck.Run(Mostly(full), DiskKind.Hdd, 300, false, seenQ.Add, (_, _) => { }, default, null, null, new Random(3));
        var whyQ = Lies(seenQ, Truth(full)); Check($"Números: Teste rápido, {full:0%} com dado" + (whyQ is null ? "" : ": " + whyQ), whyQ is null);
        Check($"Números: resultado do Teste rápido, {full:0%} com dado", rq.RealMbps is > 50 and < 200 && Math.Abs(rq.RealMbps - Truth(full)) < 8 && (double)rq.RealVisits!.Value / rq.Visits is var part && Math.Abs(part - full) < .05);
        var seenS = new List<Live>(); var rs = FullAudit.Sweep(Mostly(full), DiskKind.Hdd, 1200, seenS.Add, (_, _) => { }, default, null, null, new Random(3));
        var whyS = Lies(seenS, rs.Mbps); Check($"Números: varredura, {full:0%} com dado" + (whyS is null ? "" : ": " + whyS), whyS is null && Math.Abs(rs.Mbps - Truth(full)) < 8 && seenS.Exists(l => l.Hollow) == full < 1);
    }
    var allEmpty = new List<Live>(); var re = QuickCheck.Run(Mostly(0), DiskKind.Hdd, 60, false, allEmpty.Add, (_, _) => { }, default, null, null, new Random(3));
    Check("Números: disco todo vazio não inventa velocidade", re is { RealMbps: 0, ReadMbps: 0, RealVisits: 0 } && allEmpty.Count > 5 && allEmpty.All(l => l is { Hollow: true, Mbps: 0, Average: 0, Low: null, Solid: 0 or null }));
    var sweepEmpty = new List<Live>(); FullAudit.Sweep(Mostly(0), DiskKind.Hdd, 1200, sweepEmpty.Add, (_, _) => { }, default, null, null, new Random(3));
    Check("Números: varredura de disco vazio continua avisando", sweepEmpty.Count > 100 && sweepEmpty.All(l => l is { Hollow: true, Average: 0 }));

    double clockC = 0; var seenC = new List<Live>();
    var rc = StabilityTester.Run(hd, DiskKind.Hdd, 120, (at, count) => { var ms = at < hd * .3 ? 9 + count / 180e3 : count / 435e3; clockC += ms / 1000; return (0, ms, (ulong)at); }, seenC.Add, (_, _) => { }, () => clockC, default);
    var pair = ((1 << 20) + (64 << 10)) / 1e3 / (18 + ((1 << 20) + (64 << 10)) / 180e3); var whyC = Lies(seenC, pair);
    Check("Números: cabo e conexão" + (whyC is null ? "" : ": " + whyC), whyC is null && Math.Abs((double)rc.Instant / rc.Reads - .7) < .03 && seenC[^1].Solid is > 0);

    // Leitura do disco inteiro: 200 MB/s por 60 s, área vazia a 435 por 60 s, e 100 MB/s por 60 s
    List<Live> Full(bool platter, out Meter m, double before = 0, long at0 = 0) { var all = new List<Live>(); m = new Meter(all.Add, "Lendo tudo", 50_000_000_000, 0, 100, 0, at0) { Platter = platter, Before = before }; var b = at0; for (var i = 1; i <= 360; i++) { b += i <= 120 ? 100_000_000 : i <= 240 ? 217_500_000 : 50_000_000; m.Tick(b, i * .5); } return all; }
    var mixed = Full(true, out var mm); var whyM = Lies(mixed, 150);
    Check("Números: Teste completo com área vazia no meio" + (whyM is null ? "" : ": " + whyM), whyM is null && mixed[^1] is { Average: 150, Low: 100, High: 200 } && mm.HollowBytes == 120 * 217_500_000L && mixed.Count(l => l.Hollow) == 120);
    Check("Números: gravação não confunde o cache com área vazia", Full(false, out _).All(l => !l.Hollow && l.Mbps > 0));
    Check("Números: continuar mantém a média de antes", Math.Abs(Full(true, out _, 100, 10_000_000_000)[^1].Average - (10_000 + 18_000) / 220.0) < .01);
    var tape = new SpeedTrace(); foreach (var l in mixed) tape.Add(l); Check("Números: o gráfico guardado não leva área vazia", tape is { Min: 100, Max: 200 } && tape.Count.Sum() == 240 && tape.Shrink(20).Max() <= 200);

    Report Old(params double[] v) => new() { Disk = new("x", 1, "ST2000DM008", "A", hd, "SATA", DiskKind.Hdd, false, []), Speed = [.. v.Select((x, i) => new SpeedPoint(i * 25, x))], Verdict = VerdictEngine.Evaluate(null, null, DiskKind.Hdd) };
    Check("Números: histórico antigo mostra a velocidade do prato, e não 432", HistoryStore.Rows([Old(226.9, 426.6, 428.5, 430.7, 431.8)])[0].Read == 226.9 && HistoryStore.Rows([Old(430, 431)])[0].Read is null);
    Check("Números: comparar discos ignora área vazia", DiskCompare.Run(Old(226.9, 426.6, 428.5, 430.7, 431.8), Old(228, 212, 187, 153, 110), "a", "b").Rows.First(x => x.Name == "Velocidade de leitura") is { A: "227 MB/s", B: "228 MB/s", Better: 0 });
}

// Teste rápido por trechos: grava um bloco grande em cada 5% do disco e volta lendo. Roda sozinho com --trechos, e --sem-trechos pula.
if (!args.Contains("--sem-trechos")) Trechos();
void Trechos()
{
    const long two = 2_000_398_934_016, mb64 = 64L << 20;
    QuickResult Chunks(Action<FakeBlocks> sick, long size = two, long amount = mb64, double secs = 300, bool write = true, DiskKind kind = DiskKind.Hdd, ILoad? pc = null, List<Live>? seen = null, CancellationToken ct = default, Action<FakeBlocks>? look = null, Dictionary<int, string>? map = null)
    { var d = new FakeBlocks(size); sick(d); var r = BlockCheck.Run(d, kind, secs, write, amount, l => seen?.Add(l), (i, s) => { if (map is not null) map[i] = s; }, ct, pc, null, new Random(5)); look?.Invoke(d); return r; }
    var good = new List<Live>(); var cells20 = new Dictionary<int, string>(); long first20 = long.MaxValue, last20 = 0;
    var fine20 = Chunks(_ => { }, amount: 256L << 20, seen: good, map: cells20, look: d => (first20, last20) = (d.First, d.Last));
    Check("Trechos: HD bom grava e lê os 20, e tudo volta igual", fine20 is { Clean: true, Regions: 20, RealVisits: 20, Wrote: true, Enough: false } && fine20.WroteBytes == 20 * (256L << 20) && fine20.ReadBytes == fine20.WroteBytes && fine20.Parts!.All(p => p is { State: "ok", WriteMbps: > 50, ReadMbps: > 50 }));
    Check("Trechos: um em cada 5%, e as pontas ficam intactas", first20 >= BlockCheck.Edge && last20 <= two - BlockCheck.Edge && fine20.Parts!.Select((p, i) => p.At >= two / 20.0 * i - 3e8 && p.At + p.Bytes <= two / 20.0 * (i + 1) + 3e8).All(x => x));
    Check("Trechos: o mapa pinta os 400 quadrinhos", cells20.Count == 400 && cells20.Values.All(v => v == "ok"));
    string? Odd(List<Live> all) { foreach (var l in all) { if (l.Mbps > 300) return $"{l.Mbps:0} MB/s"; if (l.Low > l.Average + .01 || l.Average > l.High + .01 || l.High is { } h && l.Mbps > h + .01) return $"média {l.Average:0} fora de {l.Low:0} a {l.High:0}"; } return all.Count < 40 ? "quase não avisou" : all.Zip(all.Skip(1)).Any(x => x.Second.Pct < x.First.Pct - .01) ? "andou pra trás" : null; }
    var odd20 = Odd(good); Check("Trechos: números ao vivo batem entre si" + (odd20 is null ? "" : ": " + odd20), odd20 is null);
    Check("Trechos: a média do resultado é a que o disco fez", Math.Abs(fine20.ReadMbps - fine20.Parts!.Count / fine20.Parts.Sum(p => 1 / p.ReadMbps)) < 1);
    Check("Trechos: a memória do HD não infla a gravação", fine20.WriteMbps < fine20.ReadMbps * 1.05 && fine20.WriteMbps > fine20.ReadMbps * .8);

    // O HD do print: vazio, responde a 435 MB/s o que nunca foi gravado
    var empty20 = Chunks(d => d.Empty = true); Check("Trechos: HD vazio trabalha de verdade quando grava", empty20 is { Clean: true, Hollow: false, RealVisits: 20, ReadMbps: > 80 and < 200 });
    var hollow20 = Chunks(d => d.Empty = true, write: false, look: d => last20 = d.Writes); Check("Trechos: só ler nunca grava, e num HD vazio não inventa velocidade", last20 == 0 && hollow20 is { Hollow: true, RealVisits: 0, ReadMbps: 0, WriteMbps: 0, Clean: true } && hollow20.Parts!.All(p => p.State == "vazio"));

    // Cabe no tempo prometido
    foreach (var (secs, speed) in new[] { (300.0, 1.0), (600.0, 1.0), (300.0, .25) })
    {
        var d = new FakeBlocks(two) { Blind = true, Slow = speed }; var r = BlockCheck.Run(d, DiskKind.Hdd, secs, true, BlockCheck.Amount(secs, true), _ => { }, (_, _) => { }, default, null, null, new Random(5));
        Check($"Trechos: cabe em {secs / 60:0} min num HD de {170 * speed:0} MB/s (levou {d.Clock / 60:0.0}, leu {r.ReadBytes / 1e9:0} GB)", d.Clock <= secs * 1.05 && d.Clock > secs * .6 && r.Parts!.All(p => p.ReadMbps > 0 && p.WriteMbps > 0) && r.ReadBytes >= (speed == 1 ? .95 : .2) * r.Parts!.Count * BlockCheck.Amount(secs, true));
    }

    // Cada defeito, no lugar certo
    bool In(long at, int part) => at >= two / 20 * part && at < two / 20 * (part + 1);
    var slow20 = Chunks(d => d.Delay = (at, w, n) => !w && In(at, 9) ? 60 : 0); Check("Trechos: lento num lugar só é achado, e diz onde", slow20 is { Clean: false, SlowParts: 1, Stalls: 0 } && BlockCheck.Places(slow20) == "entre 45% e 50%");
    var slowW = Chunks(d => d.Delay = (at, w, n) => w && (In(at, 3) || In(at, 4)) ? 90 : 0); Check("Trechos: gravação lenta também, juntando os vizinhos", slowW.SlowParts == 2 && BlockCheck.Places(slowW) == "entre 15% e 25%");
    var passing = Chunks(d => { var hits = 0; d.Delay = (at, w, n) => !w && In(at, 9) && hits++ < 16 ? 60 : 0; }); Check("Trechos: queda passageira não condena o lugar", passing.Clean);
    Check("Trechos: lento com o PC ocupado não culpa o disco", Chunks(d => d.Delay = (at, w, n) => In(at, 9) ? 60 : 0, pc: new FakeLoad { Always = new(200, 500, .2) }) is { SlowParts: 0, Stalls: 0 });
    var lag = Chunks(d => d.Delay = (at, w, n) => w ? 60 : 0); Check("Trechos: grava a menos da metade da leitura", lag is { WriteLags: true, SlowParts: 0, Clean: false });
    var stuck20 = Chunks(d => d.Delay = (at, w, n) => n % 90 == 89 ? 9000 : 0, secs: 600); Check("Trechos: travada que vai e volta é achada e termina antes", stuck20 is { Stalls: >= 3, Enough: true } && stuck20.Gone > stuck20.Again);
    Check("Trechos: dado trocado", Chunks(d => d.Garble = at => In(at, 12)) is { Mismatches: >= 10, Enough: true } crossed && BlockCheck.Places(crossed) == "entre 60% e 65%");
    Check("Trechos: gravou no lugar errado", Chunks(d => d.Shift = at => In(at, 2) ? at + (4L << 20) : at) is { Mismatches: > 0 });
    Check("Trechos: erro de gravação conta uma vez, e não vira dado trocado", Chunks(d => d.Fail = (at, w) => w && In(at, 7) ? 23 : 0) is { WriteErrors: >= 10, Mismatches: 0 });
    Check("Trechos: disco que some para na hora", Chunks(d => d.DieAt = 100) is { Disconnected: true, Clean: false } gone20 && gone20.Parts!.Count(p => p.State == "pulado") > 5);
    using (var quit = new CancellationTokenSource()) Check("Trechos: parar no meio para mesmo", Chunks(d => d.OnWrite = n => { if (n == 37) quit.Cancel(); }, ct: quit.Token, look: d => last20 = d.Writes) is { Stopped: true } && last20 == 37);
    Check("Trechos: SSD não perde ponto porque o cache de gravação encheu", Chunks(d => d.Delay = (at, w, n) => w && n > 100 ? 80 : 0, size: 512_110_190_592, kind: DiskKind.Ssd) is { Clean: true });
    var tiny20 = false; try { Chunks(_ => { }, size: 1L << 28); } catch (AppException) { tiny20 = true; } Check("Trechos: disco pequeno demais avisa", tiny20);

    // O que a pessoa lê, e o botão do próximo passo
    var bom = new[] { ('o', 400) }; SmartData Sm() => SmartReader.Parse(Ata(7200, true, R("0")))!;
    var said20 = VerdictEngine.Evaluate(Sm(), ok, DiskKind.Hdd, quick: slow20); var rows20 = string.Join(" ", said20.Reasons.Select(r => r.Title + " " + r.Text));
    Check("Trechos: problema num trecho pede o Teste completo e fica amarelo", said20.Level == Level.Cuidado && rows20.Contains("entre 45% e 50%") && rows20.Contains("Teste completo"));
    var after20 = VerdictEngine.Evaluate(Sm(), ok, DiskKind.Hdd, quick: slow20, fullRead: new() { Size = two, Read = two, When = DateTime.Now.AddHours(1) }); Check("Trechos: depois do Teste completo, para de pedir", !after20.Reasons.Any(r => r.Text.Contains("Faça o Teste completo")));
    var before20 = VerdictEngine.Evaluate(Sm(), ok, DiskKind.Hdd, quick: slow20, fullRead: new() { Size = two, Read = two, When = DateTime.Now.AddDays(-2) }); Check("Trechos: Teste completo mais velho que o problema não vale", before20.Reasons.Any(r => r.Text.Contains("Faça o Teste completo")));
    Check("Trechos: HD bom continua verde", VerdictEngine.Evaluate(Sm(), ok, DiskKind.Hdd, quick: fine20) is { Level: Level.Bom, Score: 100 });
    var filled = BlockCheck.Fill(DiskKind.Hdd, [new(0, 226.9), new(25, 426.6, true), new(50, 428.5, true), new(75, 430, true), new(100, 431, true)], fine20);
    Check("Trechos: a velocidade medida entra no lugar da área vazia", filled is { Count: 5 } && filled[0].Mbps == 226.9 && filled.Skip(1).All(p => p.Real(DiskKind.Hdd) && p.Mbps > 50));

    var notes20 = new[] { slow20, lag, fine20 }.Select(q => { var s = new SpeedScore { Points = 100, Mbps = 200, Expected = 130 }; SpeedGrade.Settle(s, q, null); return s.Overall; }).ToArray();
    Check("Trechos: a nota de velocidade não fica em 100 com trecho lento ou gravação arrastada", notes20[0] is < 80 && notes20[1] is < 50 && notes20[2] is null);
    Check("Trechos: grava os 20 e 40 GB que a tela promete", BlockCheck.Amount(300, true) / BlockCheck.Block * BlockCheck.Block * 20 / 1e9 is > 19.9 and <= 20 && BlockCheck.Amount(600, true) / 1e9 == 2);

    Report Noted(QuickResult? q, bool dry) => new() { Disk = new("x", 1, "HD", "A", two, "SATA", DiskKind.Hdd, false, []), Quick = q, Speed = [new(0, 227), new(50, dry ? 430 : 200, dry)], Verdict = VerdictEngine.Evaluate(null, null, DiskKind.Hdd), Notes = ["O diagnóstico rápido só leu, sem gravar, porque o disco não está limpo.", "Nas áreas vazias o HD responde sem ler o prato, então lá não dá pra medir.", "Outro aviso."] };
    Check("Trechos: aviso velho que o teste desmentiu some, e o resto fica", BlockCheck.Tidy(Noted(fine20, false)).Notes.SequenceEqual(["Outro aviso."]));
    var still = Noted(hollow20, true); hollow20.ReadOnlyWhy = "é o disco do Windows"; BlockCheck.TellOnlyRead(still); BlockCheck.Tidy(still); Check("Trechos: aviso que ainda vale continua, sem repetir", still.Notes.Count == 3 && still.Notes[0].EndsWith("é o disco do Windows."));
    var noteDir = Path.Combine(Path.GetTempPath(), "pda-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(noteDir); File.WriteAllText(Path.Combine(noteDir, "HD_1.json"), System.Text.Json.JsonSerializer.Serialize(new List<Report> { Noted(fine20, false) }, AppJson.Options));
    Check("Trechos: resultado já salvo também volta sem o aviso velho", new HistoryStore(noteDir).Load("HD_1") is [{ Notes: ["Outro aviso."] }]); Directory.Delete(noteDir, true);

    // Onde pode gravar
    DiskLayout Lay(params PartInfo[] p) => new("GPT", two, false, false, [.. p]); var msr = new PartInfo(1 << 20, 16L << 20, "Reservada", "", "", "", null);
    Check("Trechos: a reservada do GPT não atrapalha", BlockCheck.Blocked(Lay(msr)) is null && BlockCheck.Blocked(Lay()) is null);
    Check("Trechos: qualquer outra partição bloqueia a gravação, mesmo sem letra", new[] { "Dados", "Linux", "Recuperação", "Dinâmica", "Inicialização", "Estendida" }.All(k => BlockCheck.Blocked(Lay(msr, new PartInfo(300L << 20, 1L << 30, k, "", "", "", null))) is not null) && BlockCheck.Blocked(Lay(msr with { Length = 400L << 20 })) is not null);
    // A tabela e o conteúdo entram de fora, pra cada trava ser testada sozinha: lendo o disco de verdade, todo caso recusava por não achar o disco.
    DiskInfo Unit(bool system = false, string[]? letters = null, DiskKind kind = DiskKind.Hdd) => new("x", 99, "a", "b", two, "SATA", kind, system, letters ?? []);
    DiskLayout Never(DiskInfo _) => throw new InvalidOperationException("não era pra ler"); void Dirty(DiskInfo _) => throw new AppException("tem dados"); void Blank(DiskInfo _) { }
    var bare = new DiskLayout("RAW", two, false, false, []);
    Check("Trechos: disco do Windows, com letra ou pendrive nunca grava, cada um pelo seu motivo", BlockCheck.WhyNotWrite(Unit(system: true), Never, Blank)!.Contains("Windows")
        && BlockCheck.WhyNotWrite(Unit(letters: ["E"]), Never, Blank)!.Contains("tem partição") && BlockCheck.WhyNotWrite(Unit(kind: DiskKind.Flash), Never, Blank)!.Contains("pendrive")
        && BlockCheck.WhyNotWrite(Unit(), _ => Lay(msr, new PartInfo(300L << 20, 1L << 30, "Linux", "", "", "", null)), Blank)!.Contains("tem partição")
        && BlockCheck.WhyNotWrite(Unit(), _ => throw new AppException("x"), Blank)!.Contains("não consegui conferir"));
    Check("Trechos: disco livre grava, com tabela vazia ou sem tabela e zerado", BlockCheck.WhyNotWrite(Unit(), _ => Lay(msr), Dirty) is null && BlockCheck.WhyNotWrite(Unit(), _ => Lay(), Dirty) is null && BlockCheck.WhyNotWrite(Unit(), _ => bare, Blank) is null);
    Check("Trechos: disco sem tabela mas com dados não grava", BlockCheck.WhyNotWrite(Unit(), _ => bare, Dirty) == BlockCheck.NoTable);

    // Conferir se apagou mesmo: dado do app não é resto de ninguém
    var left = new byte[1 << 20]; new Random(1).NextBytes(left); BlockCheck.Stamp(left, 8 << 20, 77);
    Check("Trechos: reconhece o dado de teste do app", BlockCheck.Ours(left, 8 << 20) && !BlockCheck.Ours(left, 0) && !BlockCheck.Ours(new byte[65536], 0));
    Array.Clear(left, 4096 * 3, 4096); var zeroMix = BlockCheck.Ours(left, 8 << 20); left[4096 * 3 + 9] = 1; Check("Trechos: um setor de outra coisa no meio já conta como resto", zeroMix && !BlockCheck.Ours(left, 8 << 20));
}

// Temperatura: leituras simuladas, limite de 55 °C
var heats = new List<Heat>(); var hot = new ThermalWatch(55, heats.Add);
int[] degrees = [40, 54, 55, 54, 55, 60, 52]; for (var i = 0; i < degrees.Length; i++) hot.Add(degrees[i], i * 30);
Check("Temperatura: apita só quando piora, sem repetir no limite", string.Join("", heats.Select(h => h.Alarm ? 1 : 0)) == "0010010");
Check("Temperatura: níveis certos, com folga pra voltar", string.Join("", heats.Select(h => (int)h.Level)) == "0011120");
Check("Temperatura: resumo", hot.Result is { Min: 40, Max: 60, SecondsOver: 30 });
var many = new ThermalWatch(55, _ => { }); for (var i = 0; i < 1500; i++) many.Add(i == 777 ? 58 : 40, i * 30);
Check("Temperatura: 12 horas cabem no gráfico sem perder o pico", many.Result!.Points is { Length: < 120 } mp && mp.Max() == 58);
var fails = 0; Heat? lastHeat = null; var broken = new ThermalWatch(55, h => lastHeat = h);
broken.Start(_ => { fails++; throw new AppException("x"); }, TimeSpan.FromMilliseconds(1)); await Task.Delay(300);
Check("Temperatura: adaptador que falha para de ser consultado", await broken.StopAsync() is null && fails == 3 && lastHeat is { C: null });
var stuck = new ThermalWatch(55, _ => { }); stuck.Start(async ct => { await Task.Delay(-1, ct); return 1; }, TimeSpan.FromSeconds(1)); await Task.Delay(50);
Check("Temperatura: leitura travada não segura o fim do trabalho", await Task.WhenAny(stuck.StopAsync(), Task.Delay(3000)) is Task<ThermalResult?>);
Verdict Hot(int max, double over) => VerdictEngine.Evaluate(SmartReader.Parse(Ata(7200, true, R("0"))), ok, DiskKind.Hdd, null, null, new ThermalResult { Min = 35, Max = max, Limit = 55, SecondsOver = over });
Check("Temperatura: normal não muda a nota", Hot(54, 0).Score == 100);
Check("Temperatura: pico curto só desconta, calor longo ou crítico dá amarelo", Hot(56, 60) is { Level: Level.Bom, Score: 95 } && Hot(56, 600).Level == Level.Cuidado && Hot(60, 0).Level == Level.Cuidado);
Check("Temperatura: relatório antigo continua abrindo", System.Text.Json.JsonSerializer.Deserialize<Report>(System.Text.Json.JsonSerializer.Serialize(Rep("0", 1), AppJson.Options).Replace("\"thermal\":null,", ""), AppJson.Options) is { Thermal: null });

// Relato: nada pessoal pode sair
var fb = Rep("3", 1, "SERIAL-XYZ"); fb.Disk = fb.Disk with { Serial = "OUTRO-SERIAL" };
var (ft, fbody) = Feedback.Build("0.3.0", fb.Disk, fb, null, "Ruim");
Check("Relato de veredito tem SMART e opinião, sem serial", fbody.Contains("Reallocated_Sector_Ct = 3") && ft.Contains("é Ruim") && !(ft + fbody).Contains("SERIAL-XYZ") && !(ft + fbody).Contains("OUTRO-SERIAL"));
var (et, ebody) = Feedback.Build("0.3.0", fb.Disk, null, $"Falha em C:\\Users\\Fulano de Tal\\x.txt no {Environment.MachineName} de {Environment.UserName} serial OUTRO-SERIAL\n at X() in D:\\a b\\c.cs:line 3", null);
Check("Relato de erro esconde caminho, PC, usuário e serial", !new[] { "Fulano", "c.cs", Environment.MachineName, "OUTRO-SERIAL" }.Any(x => (et + ebody).Contains(x, StringComparison.OrdinalIgnoreCase)));
Check("Relato grande demais não é cortado escondido", Feedback.Url("a", new string('ç', 4000)) is null && Feedback.Url("a b", "c&d")!.EndsWith("title=a%20b&body=c%26d"));

if (args.Contains("--real"))
    foreach (var d in DiskDetector.List())
    {
        Console.WriteLine($"\nDisco {d.Number}: {d.Model} | {d.Bus} | {d.Kind} | {d.Size / 1e9:0} GB | {string.Join(",", d.Letters)} | Windows: {d.IsSystem}");
        var r = await Analyzer.RunAsync(d.Id, _ => { }, default);
        Console.WriteLine($"  {r.Verdict.Level} nota {r.Verdict.Score}, vida {r.Verdict.LifePercent}% ({r.Verdict.LifeText}), {r.Smart?.Hours} h, {r.Smart?.Temperature} C, {r.Smart?.WrittenTb:0.0} TB");
        Console.WriteLine($"  superfície {r.Surface?.Tested}/{r.Surface?.Planned} ruins {r.Surface?.Bad} lentos {r.Surface?.Slow}; velocidade {string.Join(" ", r.Speed.Select(p => $"{p.Mbps:0}"))}");
        foreach (var n in r.Notes) Console.WriteLine($"  nota: {n}");
    }

// Pendrive: falso, com defeito, bom, e a formatação FAT32
{
    static FlashResult Stick(FakeStick s, bool full) => FlashTester.Run(s, full, () => { }, _ => { }, (_, _) => { }, default, 4096);
    foreach (var entire in new[] { false, true })
    {
        var pass = Stick(new FakeStick(4096, 4096, 0), entire); Check($"Pendrive bom passa ({entire})", pass is { Passed: true, Fake: false } && pass.Full == entire && (!entire || pass.Tested == pass.Size && !pass.Map.Contains('-')));
        foreach (var kind in new[] { 1, 2, 3 }) foreach (var real in new long[] { 512, 1024, 700 })
        {
            var lie = Stick(new FakeStick(4096, real, kind), entire);
            Check($"Pendrive falso tipo {kind}, {real} de 4096 ({entire}): {lie.Real / 4096}", lie is { Passed: false, Fake: true, Real: > 0 } && lie.Real / 4096 >= real * .85 && lie.Real / 4096 <= real * 1.02);
        }
    }
    var crawl = new FakeStick(4096, 4096, 0) { Ms = 5000 }; var crawled = Stick(crawl, false);
    Check($"Pendrive muito lento testa menos pontos ({crawl.Writes})", crawled is { Passed: true, Fewer: true } && crawl.Writes <= 45);
    foreach (var (kind, real) in new[] { (1, 512L), (1, 1024L), (2, 512L), (2, 700L), (3, 512L), (3, 700L) })
    { var lazy = Stick(new FakeStick(4096, real, kind) { Ms = 5000 }, false); Check($"Falso e lento tipo {kind}, {real}: {lazy.Real / 4096}", lazy is { Passed: false, Fake: true, Real: > 0 } && lazy.Real / 4096 >= real * .4 && lazy.Real / 4096 <= real * 1.02); }
    var worn = Stick(new FakeStick(4096, 4096, 0) { Bad = i => i == 2001 }, true); Check("Um ponto ruim no completo não vira falso", worn is { Passed: false, Fake: false, Wrong: 1, Faults: [{ Sectors: 1, Reread: true, Again: true }] } && worn.Map.Count(c => c == 'x') == 1);
    var hits = 0; var flaky = Stick(new FakeStick(4096, 4096, 0) { Bad = i => i == 2001 && hits++ == 0 }, true);
    Check("Ponto que falhou uma vez só ainda reprova, mas o app conta", flaky is { Passed: false, Wrong: 1, Faults: [{ Reread: true, Again: false }] });
    Check("Pendrive com falha explica a repetição", FlashVerdict.Of(new Report { Disk = new("p", 9, "Pen", "", 4096 * 4096, "USB", DiskKind.Flash, false, ["F"]), Verdict = null!, Flash = flaky }) is { Level: Level.Ruim } told && told.Reasons[0].Text.Contains("perdeu o dado"));
    var vanish = false; try { Stick(new FakeStick(4096, 4096, 0) { GoneAfter = 900 }, true); } catch (AppException e) { vanish = e.Message.Contains("sumiu"); } Check("Pendrive que some avisa", vanish);
    var lockd = false; try { Stick(new FakeStick(4096, 4096, 0) { WriteError = 19 }, false); } catch (AppException e) { lockd = e.Message == FlashFormatter.Locked; } Check("Pendrive travado avisa", lockd);
    using (var halt = new CancellationTokenSource()) { var halting = new FakeStick(4096, 4096, 0) { Every = n => { if (n == 700) halt.Cancel(); } }; Check("Parar o teste de pendrive", FlashTester.Run(halting, true, () => { }, _ => { }, (_, _) => { }, halt.Token, 4096) is { Stopped: true, Passed: false }); }

    DiskInfo pen = new("p", 9, "Pen", "4C530001230415", 64_000_000_000, "USB", DiskKind.Flash, false, ["F"]);
    Report Of(FlashResult? f, DiskInfo? d = null) => new() { Disk = d ?? pen, Verdict = null!, Flash = f };
    Check("Pendrive sem teste não é aprovado", FlashVerdict.Of(Of(null)).Level == Level.Desconhecido);
    Check("Pendrive falso é ruim", FlashVerdict.Of(Of(new() { Fake = true, Real = 8_000_000_000, Wrong = 9, Tested = 1 })) is { Level: Level.Ruim, Score: <= 30 });
    Check("Pendrive bom", FlashVerdict.Of(Of(new() { Tested = 64_000_000_000, Full = true, WriteMbps = 20, ReadMbps = 90 })) is { Level: Level.Bom, Score: 100 });
    Check("Pendrive travado pede cuidado", FlashVerdict.Of(new Report { Disk = pen, Verdict = null!, Protected = "x" }).Level == Level.Cuidado);
    Check("Serial próprio do pendrive", pen.OwnSerial && HistoryStore.KeyOf(Of(null)) is not null && HistoryStore.KeyOf(Of(null, pen with { Serial = "123456789" })) is null && HistoryStore.KeyOf(Of(null, pen with { Serial = "0000000000" })) is null && HistoryStore.KeyOf(Of(null, pen with { Kind = DiskKind.Ssd })) is null);
    foreach (var (d2, isAta, sure2) in new[] { (pen with { Bus = "SATA" }, false, true), (pen with { IsSystem = true }, false, true), (pen, false, false), (pen with { Kind = DiskKind.Hdd }, true, true) })
    { var blocked = false; try { FlashTester.Check(d2, isAta ? new SmartData() : null, sure2); } catch (AppException) { blocked = true; } Check($"Trava do pendrive {d2.Bus} {isAta} {sure2}", blocked); }

    foreach (var gb in new[] { .06, .5, 4, 15, 31, 64, 256, 1000 })
    {
        var len = (long)(gb * 1e9) >> 20 << 20; var plan = FlashFormatter.PlanFat32(len, "FOTOS"); var vol = new PlanSource(len, plan);
        var opened = Fat32.Open(vol, 0); var bt = plan.Parts[^1].Data; uint n32(int a) => BitConverter.ToUInt32(bt, a);
        long resv = BitConverter.ToUInt16(bt, 14), fats = n32(36), secs = n32(32), cl = (secs - resv - 2 * fats) / bt[13];
        Check($"FAT32 de {gb} GB", opened is not null && secs * 512 == len && fats * 128 >= cl + 2 && cl >= 65525 && (resv + 2 * fats) % 2048 == 0 && (resv + 2 * fats) * 512 + cl * bt[13] * 512 <= len);
    }
    Check("Nome em FAT32", FlashFormatter.Label("Música do João!", "FAT32") == "MUSICA DO J");
    var mbr = FlashFormatter.Mbr(8L << 30, 0x0C); Check("Tabela do pendrive", mbr[450] == 0x0C && BitConverter.ToUInt32(mbr, 454) == 2048 && BitConverter.ToUInt32(mbr, 458) == (8L << 30) / 512);
}

// Sumiços: o que os registros do Windows contam
{
    var t0 = new DateTime(2026, 12, 30, 13, 0, 0); DiskEvent Ev(double min, DiskEventKind k, int n, string sn = "", int busType = 11) => new(t0.AddMinutes(min), k, n, "M" + sn, sn, busType);
    const DiskEventKind In = DiskEventKind.Chegou, Out = DiskEventKind.Saiu, Yank = DiskEventKind.Arrancado, Off = DiskEventKind.Desligou;
    var dr = DropStore.Join([Ev(0, Off, -1), Ev(.1, In, 0, "AAA111"), Ev(25, Out, 0, "AAA111"), Ev(25.02, Yank, 0), Ev(25.3, In, 0, "AAA111"), Ev(60, Out, 0, "AAA111"), Ev(61.5, Off, -1), Ev(62, In, 0, "AAA111")]);
    Check("Sumiço: conta uma vez só e sabe quando voltou", dr.Count == 2 && dr[0].Back == t0.AddMinutes(25.3)); Check("Sumiço: ligar o PC de novo não é voltar", dr[1].Back is null);
    Check("Sumiço: só o aviso de arrancado já conta", DropStore.Join([Ev(0, In, 2, "BBB222"), Ev(5, Yank, 2), Ev(5.5, In, 2, "BBB222")]) is [{ Serial: "BBB222", Back: not null }]);
    Check("Sumiço: desligar o PC não conta", DropStore.Join([Ev(0, In, 0, "AAA111"), Ev(9.5, Out, 0, "AAA111"), Ev(10, Off, -1)]).Count == 0);
    Check("Sumiço: formatar e ligar não contam", DropStore.Join([Ev(0, In, 0, "AAA111"), Ev(4, In, 0, "AAA111"), Ev(8, In, 0, "AAA111")]).Count == 0);
    Check("Sumiço: USB, virtual e sem serial ficam de fora", DropStore.Join([Ev(0, Out, 0, "U", 7), Ev(1, Out, 1, "V", 15), Ev(2, Out, 3, "", 11), Ev(3, Yank, 9)]).Count == 0);
    var file = Path.Combine(Path.GetTempPath(), "pd-sumicos-" + Guid.NewGuid().ToString("N") + ".json");
    try
    {
        var book = new DropStore(file); DiskInfo inner = new("i", 1, "MAAA111", " AAA111 ", 1_000_000_000_000, "SATA", DiskKind.Hdd, false, []);
        book.Merge(dr); book.Merge(dr); Check("Sumiço: não repete ao ler de novo", book.Of(inner).Count == 2 && book.Of(inner with { Bus = "USB" }).Count == 0);
        var soon = t0.AddHours(3); Check("Sumiço: dois sem explicação pedem cuidado", DropStore.Tell(book.Of(inner), soon) is { Level: Level.Cuidado });
        book.Mine("AAA111", dr[0].Gone); Check("Sumiço: fui eu que tirei", new DropStore(file).Of(inner).Count(d => d.Mine) == 1 && DropStore.Tell(book.Of(inner), soon) is { Level: Level.Desconhecido });
        Check("Sumiço: velho não pesa", DropStore.Tell(book.Of(inner), t0.AddDays(12)) is { Level: Level.Desconhecido } && DropStore.Tell(book.Of(inner), t0.AddDays(40)) is null);
        book.Releasing(); book.Merge([new("AAA111", "M", DateTime.Now.AddSeconds(4), null)]); Check("Sumiço: o que o app soltou não conta", book.Of(inner)[0].Mine);
        Report Weigh(Level lv, int sc, bool pend) => new() { Disk = pend ? inner with { Kind = DiskKind.Flash } : inner, Verdict = new(lv, sc, "x", "y", null, null, []), When = soon, CopyCheck = new() { Files = 3, Bytes = 9, Wrong = 1 } };
        var hurt = Weigh(Level.Bom, 95, false); Extras.Apply(hurt, []); Check("Cópia estragada em disco pede cuidado", hurt.Verdict is { Level: Level.Cuidado, Score: 65 });
        var hurtPen = Weigh(Level.Bom, 95, true); Extras.Apply(hurtPen, []); Check("Cópia estragada em pendrive reprova", hurtPen.Verdict is { Level: Level.Ruim, Score: 20 });
        var worse = Weigh(Level.Ruim, 10, false); Extras.Apply(worse, []); Check("Cópia não melhora disco ruim", worse.Verdict is { Level: Level.Ruim, Score: 10, Headline: "x" });
        var fineCopy = Weigh(Level.Bom, 95, false); fineCopy.CopyCheck = new() { Files = 3, Bytes = 9 }; Extras.Apply(fineCopy, []); Check("Cópia boa não muda a nota", fineCopy.Verdict is { Level: Level.Bom, Score: 95 });
        Check("Etiqueta de disco ruim diz NAO USAR", LabelQr.Text(worse, null).StartsWith("NAO USAR") && !LabelQr.Text(fineCopy, null).Contains("NAO USAR"));
        foreach (var (dd, name) in new[] { (inner with { IsSystem = true }, "Windows"), (inner with { Bus = "NVMe" }, "NVMe"), (inner with { Bus = "USB", Number = 60 }, "não deixa") }) Check("Soltar recusa: " + name, HotSwap.WhyNot(dd)?.Contains(name) == true);
    }
    finally { File.Delete(file); }
}

Check("Soltar: porta SATA fixa não bloqueia", HotSwap.WhyNot(new("i", 60, "M", "S", 1_000_000_000_000, "SATA", DiskKind.Hdd, false, [])) is null);
// Tudo que o app pede precisa virar botão na tela
{
    var home = new[] { "..", "../../../..", "." }.Select(x => Path.Combine(x, "src")).First(x => File.Exists(Path.Combine(x, "PoolDiskAudit.csproj")));
    // Botão que manda um comando que ninguém atende não faz nada: não pode existir
    var wired = Directory.GetFiles(Path.Combine(home, "wwwroot"), "*.js").SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), "cmd: ?([^,}]+)").SelectMany(m => System.Text.RegularExpressions.Regex.Matches(m.Groups[1].Value, "'(\\w+)'").Select(x => x.Groups[1].Value))).Distinct().ToList();
    var served = System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(home, "MainForm.cs")), "(?:case|or) \"(\\w+)\"").Select(m => m.Groups[1].Value).ToHashSet(); var dead = wired.Where(c => !served.Contains(c)).ToList();
    Check($"Botões: os {wired.Count} comandos da tela têm destino. {string.Join(", ", dead)}", wired.Count > 40 && dead.Count == 0);
    List<PartInfo> somePlain = [new(1, 9, "Dados", "FAT32", "XBOX360", "E", 0), new(20, 9, "Dados", "RAW", "", "F", null), new(40, 9, "Linux", "", "", "", null)];
    Check("Explorador: só chama de aberto pelo Windows o que tem letra e formato", Explorer.Plain(new("MBR", 99, false, false, somePlain)) is [{ Letter: "E" }]);
    var twice = new[] { "common.js", "app.js", "parts.js", "explorer.js" }.Where(f => File.Exists(Path.Combine(home, "wwwroot", f))).SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(home, "wwwroot", f)), @"(?m)^(?:const|let|(?:async )?function) +([\w$]+)").Select(m => m.Groups[1].Value)).GroupBy(n => n).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
    Check("Tela: nenhum nome repetido entre os arquivos " + string.Join(", ", twice), twice.Count == 0);
    {
        // A ordem importa: recusar o destino tem que vir antes de esquecer onde um resgate parou.
        var form = File.ReadAllText(Path.Combine(home, "MainForm.cs"));
        Check("Guardar defeito: o veredito usa o guardado antes do teste de agora", new[] { "FullRead", "Erase", "Capacity", "Stability", "SelfTest", "Rescue" }.All(f => form.Contains($"kept.{f} ?? report.{f}")));
        bool First(string from, string refusal) { var at = form.IndexOf(from, StringComparison.Ordinal); var no = at < 0 ? -1 : form.IndexOf(refusal, at, StringComparison.Ordinal); var wipe = at < 0 ? -1 : form.IndexOf("_rescues.DeleteTo(", at, StringComparison.Ordinal); return no > 0 && wipe > no; }
        Check("Clone, pendrive de instalação e Levar o Windows recusam o destino antes de esquecer os pontos de parada", First("var isoSure", "cannotBoot") && First("case \"winMove\"", "cannotMove") && First("case \"clone\"", "cannotClone"));
        var node = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(p => Path.Combine(p.Trim('"'), "node.exe")).FirstOrDefault(File.Exists);
        if (node is null) Console.WriteLine("AVISO: sem o Node.js instalado, os 3 testes da tela (cartões e certificado) não rodaram.");
        else
        {
            var script = Path.Combine(Path.GetTempPath(), "pda-tela-" + Guid.NewGuid().ToString("N") + ".js");
            File.WriteAllText(script, """
                const fs = require('fs'), vm = require('vm'); const [, , common, paper] = process.argv;
                const mk = () => { const e = { children: [], textContent: '', hidden: false, append(...c) { e.children.push(...c); } }; return e; };
                const els = {}; const document = { createElement: mk, getElementById: id => els[id] ??= mk() };
                const window = { chrome: { webview: { addEventListener() { }, postMessage() { } } } };
                const ctx = vm.createContext({ document, window });
                vm.runInContext(fs.readFileSync(common, 'utf8') + '\n' + fs.readFileSync(paper, 'utf8') + '\n;globalThis.api = { metricItems, certificate };', ctx);
                const cards = r => Object.fromEntries(ctx.api.metricItems({ disk: { kind: 'hdd', size: 1e12 }, ...r }).map(e => [e.children[0].textContent, e.children[1].textContent]));
                const out = {
                  sample: cards({ erase: { passed: true }, leftover: {}, quick: { realVisits: 0 }, rescue: { wrong: 3 }, fullRead: { bad: 0, read: 25e10, size: 1e12 } }),
                  whole: cards({ erase: { passed: true, fullCheck: true }, leftover: { full: true }, quick: { realVisits: 20 }, rescue: {}, fullRead: { bad: 0, read: 1e12, size: 1e12 } }),
                };
                try {
                  ctx.api.certificate({ report: { when: '2027-01-01T10:00:00', disk: { kind: 'flash', model: 'PENDRIVE X', serial: 'ABC123', size: 32e9 }, erase: { size: 32e9, when: '2027-01-01T09:00:00', fullCheck: true, checked: 0, writeErrors: 0, readErrors: 0 } }, when: '2027-01-01T10:00:00' });
                  out.paper = els.disk.children.map(r => r.children.map(c => c.textContent).join('=')).join('|');
                } catch (e) { out.paper = 'ERRO ' + e.message; }
                console.log(JSON.stringify(out));
                """);
            var run = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(node) { ArgumentList = { script, Path.Combine(home, "wwwroot", "common.js"), Path.Combine(home, "wwwroot", "paper.js") }, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, StandardOutputEncoding = System.Text.Encoding.UTF8 })!;
            var said = run.StandardOutput.ReadToEnd(); var wrong = run.StandardError.ReadToEnd(); run.WaitForExit(); File.Delete(script); if (wrong.Length > 0) Console.WriteLine("   node: " + wrong.Trim());
            string Card(string set, string name) { try { return System.Text.Json.JsonDocument.Parse(said).RootElement.GetProperty(set).TryGetProperty(name, out var v) ? v.GetString() ?? "" : ""; } catch (Exception) { return "?"; } }
            Check("Cartões: amostra, área vazia, leitura parada e cópia que não conferiu não saem como resultado cheio", Card("sample", "Apagamento") == "Zerado, conferido por amostra" && Card("sample", "Restos") == "Só zeros na amostra" && Card("sample", "Teste rápido") == "Só achou área vazia"
                && Card("sample", "Resgate") == "Copiou, mas a conferência não bateu" && Card("sample", "Leitura completa") == "Sem defeito, parou em 25%");
            Check("Cartões: resultado inteiro continua dizendo que foi inteiro", Card("whole", "Apagamento") == "Zerado e conferido" && Card("whole", "Restos") == "Só zeros" && Card("whole", "Teste rápido") == "Passou" && Card("whole", "Resgate") == "Copiou tudo" && Card("whole", "Leitura completa") == "Sem defeito");
            var paper = ""; try { paper = System.Text.Json.JsonDocument.Parse(said).RootElement.GetProperty("paper").GetString() ?? ""; } catch (Exception) { }
            Check("Certificado de apagamento sai pra pendrive, que não tem SMART", paper.Contains("Modelo=PENDRIVE X") && paper.Contains("Número de série=ABC123"));
        }
    }
    var js = File.ReadAllText(Path.Combine(home, "wwwroot/app.js")); var table = js[js.IndexOf("const asks = [")..]; table = table[..table.IndexOf("];")];
    var ways = System.Text.RegularExpressions.Regex.Matches(table, @"\[/(.+?)/, '(\w+)'\]").Select(m => new System.Text.RegularExpressions.Regex(m.Groups[1].Value)).ToList();
    var begs = new System.Text.RegularExpressions.Regex(@"\b([Uu]se|[Cc]lique em|[Ff]aça (o|a|outro)|[Rr]epita (o|a)|[Rr]ode( o)?|direto em|mas) (?=[A-Z][a-zá-ú]+ )"); var loose = new System.Text.RegularExpressions.Regex(@"\b(repita|zere)[.:,]");
    var asked = 0; var missing = new List<string>();
    foreach (var f in Directory.GetFiles(Path.Combine(home, "Core"), "*.cs").Append(Path.Combine(home, "MainForm.cs")))
        foreach (var lit in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), "\"((?:[^\"\\\\\n]|\\\\.)*)\"").Select(m => m.Groups[1].Value))
            if (loose.IsMatch(lit) || begs.IsMatch(lit)) { asked++; if (loose.IsMatch(lit) || !ways.Any(w => w.IsMatch(lit))) missing.Add(Path.GetFileName(f) + ": " + lit); }
    foreach (var m in missing) Console.WriteLine("   pede sem botão: " + m);
    Check($"Todo pedido tem botão ({asked} textos, {ways.Count} ações)", ways.Count >= 14 && asked >= 10 && missing.Count == 0);
}

// Revisão da 0.31.0: cada erro achado virou um teste
{
    var mine31 = new DiskInfo("x", 5, "WDC A", "S-1", 1000, "SATA", DiskKind.Hdd, false, []);
    Check("Disco certo: só o mesmo modelo, serial e tamanho", DiskDetector.Matches(mine31, "WDC A", "S-1", 1000) && !DiskDetector.Matches(mine31, "WDC A", "S-2", 1000) && !DiskDetector.Matches(mine31, "WDC B", "S-1", 1000) && !DiskDetector.Matches(mine31, "WDC A", "S-1", 1001));
    Check("Disco do Windows: sem saber qual é, bloqueia todos", DiskDetector.IsSystem([], 5) && DiskDetector.IsSystem([2], 2) && !DiskDetector.IsSystem([2], 5));
    Check("Teste de pendrive: nunca em HD por adaptador USB", new[] { DiskKind.Hdd, DiskKind.Ssd, DiskKind.Desconhecido }.All(k => { try { FlashTester.Check(mine31 with { Bus = "USB", Kind = k, Size = 1L << 38 }, null, true); return false; } catch (AppException) { return true; } }));
    Check("Serial de enfeite não vira histórico", new[] { "0000000000", "123456789", "AAAAAAAA", "", null }.All(x => HistoryStore.KeyOf("SSD", x) is null) && HistoryStore.KeyOf("SSD", "AA3301B7") is not null);
    var mbr4k = FlashFormatter.Mbr(4L << 40, 7, 4096); Check("Tabela em disco de setor 4K", BitConverter.ToUInt32(mbr4k, 454) * 4096L == 1 << 20 && BitConverter.ToUInt32(mbr4k, 458) * 4096L == 4L << 40);

    var dead0 = SmartReader.Parse("""{"model_name":"X","smart_status":{"passed":false}}"""); Check("Disco que só diz que vai falhar é vermelho", dead0 is not null && VerdictEngine.Evaluate(dead0, null, DiskKind.Hdd).Level == Level.Ruim && SmartReader.Parse("""{"model_name":"X","smart_status":{"passed":true}}""") is null);
    Verdict Past(int id, string name) { var s = SmartReader.Parse(Ata(7200, true, (5, "Reallocated_Sector_Ct", 100, "0")))!; s.Attributes.Add(new(id, name, 40, 40, 45, "60", true)); return VerdictEngine.Evaluate(s, null, DiskKind.Hdd); }
    Check("Calor agora não é defeito do disco", Past(190, "Airflow_Temperature_Cel").Level != Level.Ruim && Past(10, "Spin_Retry_Count").Level == Level.Ruim);
    SmartData Seek7(string raw) => new() { Model = "TOSHIBA", Passed = true, Kind = DiskKind.Hdd, Attributes = [new(7, "Seek_Error_Rate", 90, 90, 45, raw, false)] };
    Check("Agulha: erros/movimentos usa só os erros", Knock.Seeks(Seek7("3/812514227")) == 3 && Knock.Seeks(Seek7("812514227")) == 0);

    Check("Área vazia: velocidade impossível, ou alta e tudo zero", FullAudit.IsHollow(DiskKind.Hdd, 401, false) && FullAudit.IsHollow(DiskKind.Hdd, 260, true) && !FullAudit.IsHollow(DiskKind.Hdd, 260, false) && !FullAudit.IsHollow(DiskKind.Hdd, 180, true) && !FullAudit.IsHollow(DiskKind.Ssd, 500, true));

    // Arquivo achado pelo formato: em pedaços, o meio vira lixo
    var wav31 = new byte[8192]; "RIFF"u8.CopyTo(wav31); BitConverter.TryWriteBytes(wav31.AsSpan(4), 8184); "WAVEfmt "u8.CopyTo(wav31.AsSpan(8)); BitConverter.TryWriteBytes(wav31.AsSpan(16), 16); "data"u8.CopyTo(wav31.AsSpan(36)); BitConverter.TryWriteBytes(wav31.AsSpan(40), 8192 - 44);
    var wavBad31 = (byte[])wav31.Clone(); wavBad31[37] = 200; Check("RIFF: inteiro passa, com lixo no meio não", Carver.WholeRiff(new MemorySource(wav31), 0, 8192) && !Carver.WholeRiff(new MemorySource(wavBad31), 0, 8192));
    uint Crc(byte[] b) { var c = uint.MaxValue; foreach (var x in b) { c ^= x; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? c >> 1 ^ 0xEDB88320 : c >> 1; } return ~c; }
    var seven31 = new byte[4096]; var index731 = new byte[64]; new Random(3).NextBytes(index731); BitConverter.TryWriteBytes(seven31.AsSpan(12), 1000L); BitConverter.TryWriteBytes(seven31.AsSpan(20), 64L); BitConverter.TryWriteBytes(seven31.AsSpan(28), Crc(index731)); index731.CopyTo(seven31, 1032);
    var sevenOk = Carver.WholeSeven(new MemorySource(seven31), 0); seven31[1040] ^= 1; Check("7z: confere a soma do índice", sevenOk && !Carver.WholeSeven(new MemorySource(seven31), 0));
    var jpg31 = new byte[4096]; new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.CopyTo(jpg31, 0); var src7 = new MemorySource(jpg31);
    Check("Apagado: o começo tem que combinar com o nome", Recoverer.Looks(src7, 0, "a.JPG") == true && Recoverer.Looks(src7, 0, "a.pdf") == false && Recoverer.Looks(src7, 0, "a.txt") is null);

    // Cópia cortada por fora não pode contar o final como salvo
    var dir31 = Directory.CreateTempSubdirectory("pda31").FullName; var full31 = new byte[8 << 20]; new Random(4).NextBytes(full31);
    var inf31 = new CopyInfo { Path = Path.Combine(dir31, "a.img"), Model = "T", Key = "k", Size = full31.Length };
    ImageResult Pull(Dying d) { using var m = ImageRescue.Start(inf31, d, default); m.RestMs = 0; return m.Run((_, _) => { }, _ => { }); }
    Pull(new Dying(full31)); using (var cutFile = File.OpenWrite(inf31.Path)) cutFile.SetLength(3 << 20); Pull(new Dying(full31));
    Check("Salvar disco: cópia cortada é completada de novo", File.ReadAllBytes(inf31.Path).AsSpan().SequenceEqual(full31));
    using (var longFile = File.OpenWrite(inf31.Path)) longFile.SetLength(9 << 20); var refused31 = false; try { Pull(new Dying(full31)); } catch (AppException) { refused31 = true; }
    Check("Salvar disco: arquivo maior que o disco não é cortado", refused31 && new FileInfo(inf31.Path).Length == 9 << 20); Directory.Delete(dir31, true);

    // Luz caiu no meio da troca de versão
    var app31 = Directory.CreateTempSubdirectory("pda31u").FullName; var work31 = Path.Combine(app31, Updater.WorkFolder); Directory.CreateDirectory(Path.Combine(work31, "velho"));
    File.WriteAllText(Path.Combine(app31, "a.dll"), "novo"); File.WriteAllText(Path.Combine(work31, "velho", "a.dll"), "velho"); File.WriteAllText(Path.Combine(work31, "velho", "b.dll"), "velho"); File.WriteAllText(Path.Combine(work31, "no-meio"), "");
    Updater.Clean(app31); var safe31 = Directory.Exists(work31); var fixed31 = Updater.Repair(app31);
    Check("Atualização: luz caiu no meio, volta a versão antiga inteira", safe31 && fixed31 && File.ReadAllText(Path.Combine(app31, "a.dll")) == "velho" && File.ReadAllText(Path.Combine(app31, "b.dll")) == "velho" && !Updater.Repair(app31)); Directory.Delete(app31, true);
}

// Copiar e conferir, com arquivos de verdade numa pasta temporária
{
    var room = Path.Combine(Path.GetTempPath(), "pd-copia-" + Guid.NewGuid().ToString("N")); string orig = Path.Combine(room, "de"), into = Path.Combine(room, "pra"); Directory.CreateDirectory(Path.Combine(orig, "fotos", "ferias")); Directory.CreateDirectory(into);
    try
    {
        void Make(string n, int len) { var b = new byte[len]; Random.Shared.NextBytes(b); File.WriteAllBytes(Path.Combine(orig, n), b); }
        Make(@"fotos\a.jpg", 5_000_123); Make(@"fotos\ferias\b com acento é.jpg", 4 << 20); Make("vazio.txt", 0); Make("c.bin", 777);
        (CopyCheckResult Result, string Folder, List<string> Bad) Go(Action<string>? change = null, string format = "exFAT", long free = 1L << 40, CancellationToken stop = default) => CopyCheck.Run(CopyCheck.Plan([Path.Combine(orig, "fotos"), Path.Combine(orig, "vazio.txt"), Path.Combine(orig, "c.bin")]), into, format, free, _ => { }, stop, change);
        var (cc, cf, cb) = Go(); Check("Cópia conferida: tudo igual", cc is { Clean: true, Files: 4, Wrong: 0 } && cb.Count == 0 && File.ReadAllBytes(Path.Combine(cf, "fotos", "a.jpg")).SequenceEqual(File.ReadAllBytes(Path.Combine(orig, "fotos", "a.jpg"))) && File.Exists(Path.Combine(cf, "fotos", "ferias", "b com acento é.jpg")));
        Thread.Sleep(1100); var (cw, _, wrongs) = Go(p => { if (p.EndsWith("a.jpg")) { using var f = File.OpenWrite(p); f.Position = 4_999_000; f.WriteByte(1); f.WriteByte(2); f.WriteByte(3); } }); Check("Cópia conferida: acha 3 bytes trocados", cw is { Clean: false, Wrong: 1 } && wrongs is [var one] && one.EndsWith("a.jpg"));
        Thread.Sleep(1100); var (cs, _, _) = Go(p => { if (p.EndsWith("c.bin")) File.WriteAllBytes(p, new byte[700]); }); Check("Cópia conferida: acha arquivo cortado", cs.Wrong == 1);
        var full = ""; try { Go(free: 1000); } catch (AppException e) { full = e.Message; } Check("Cópia conferida: avisa que não cabe", full.StartsWith("Não cabe"));
        var tall = ""; try { CopyCheck.Run([("x", "x", 5L << 30)], into, "FAT32", 1L << 40, _ => { }, default); } catch (AppException e) { tall = e.Message; } Check("Cópia conferida: FAT32 não leva 4 GB", tall.Contains("FAT32"));
        Check("Cópia conferida: nomes iguais não se atropelam", CopyCheck.Plan([Path.Combine(orig, "c.bin"), Path.Combine(orig, "c.bin")]).Select(x => x.To).SequenceEqual(["c.bin", "c (2).bin"]));
        Check("Cópia conferida: originais intactos", Directory.GetFiles(orig, "*", SearchOption.AllDirectories).Length == 4);
    }
    finally { Directory.Delete(room, true); }
}

// Mover: a luz cai em qualquer ponto, e a memória do disco grava só uma parte do que faltava
{
    const int U = 4096; var rnd = new Random(7); var lost = 0; var cuts = 0; var turnedBack = 0; var dir = Directory.CreateTempSubdirectory("pda-mover").FullName;
    try
    {
        for (var round = 0; round < 240; round++)
        {
            var units = rnd.Next(20, 90); var length = units * U - rnd.Next(0, 7) * 512; var shift = rnd.Next(1, units + 20) * U; var left = rnd.Next(2) == 0; var (a, b) = left ? ((long)shift + U, (long)U) : ((long)U, (long)U + shift);
            var disk = new CutDisk(U * 3 + units * U + shift, rnd); var map = new byte[(units + 7) / 8]; rnd.NextBytes(map); map[0] |= 1; var want = new byte[length]; rnd.NextBytes(want); want.CopyTo(disk.Bytes, (int)a);
            var diary = new MoveStore(dir); var sums = Mover.Scan(disk, a, length, map, (_, _) => { }, default, U)!; diary.Begin(new() { Disk = "x", From = a, To = b, Length = length, Map = map }, sums);
            var finished = false;
            for (var tries = 0; tries < 60 && !finished; tries++)
            {
                var (_, _, done, rev) = diary.Load("x")!.Value; if (tries > 0 && done < units && rnd.Next(4) == 0) { diary.Save("x", units - done, !rev); (done, rev) = (units - done, !rev); turnedBack++; }
                var (f, t2) = rev ? (b, a) : (a, b); disk.Fuse = int.MaxValue; if (!Mover.Holds(disk, t2, length, t2 < f, map, sums, done, U)) { lost++; break; }
                disk.Fuse = tries > 40 ? int.MaxValue : rnd.Next(1, 60);
                try { finished = Mover.Go(disk, f, t2, length, map, sums, done, d => diary.Save("x", d, rev), (_, _) => { }, default, U); if (finished) for (var u = 0; u < units; u++) if ((map[u >> 3] & (1 << (u & 7))) != 0) { var n = Math.Min(U, length - u * U); if (!disk.Bytes.AsSpan((int)t2 + u * U, n).SequenceEqual(want.AsSpan(u * U, n))) { lost++; break; } } }
                catch (CutDisk.Dark) { cuts++; disk.Drop(); }
            }
            if (!finished) lost++; diary.Delete("x");
        }
        Check($"Mover: {cuts} quedas de luz e {turnedBack} voltas atrás, nenhum byte perdido", lost == 0 && cuts > 200 && turnedBack > 30);
        var bad = new CutDisk(64 * U, rnd) { Broken = 20 * U }; string? told = null; try { Mover.Scan(bad, 10 * U, 30 * U, Shape.All(30L << 20), (_, _) => { }, default, U); } catch (AppException e) { told = e.Message; }
        Check("Mover: pedaço que não lê é achado antes de mexer", told?.Contains("Não mexi em nada") == true);
        {
            var busy = new MoveStore(dir); busy.Begin(new() { Disk = "w", Length = 1 }, []); busy.Save("w", 3, false); var wPos = Directory.GetFiles(dir, "*.pos").Single();
            var grip = File.Open(wPos, FileMode.Open, FileAccess.Read, FileShare.None); var letGo = Task.Run(() => { Thread.Sleep(400); grip.Dispose(); });
            var wrote7 = false; try { busy.Save("w", 7, false); wrote7 = true; } catch (Exception e) when (e is IOException or AppException) { }
            letGo.Wait(); Check("Mover: diário preso por outro programa por um instante não para a mudança", wrote7 && busy.Load("w") is { Done: 7 }); busy.Delete("w");
        }
        var torn = new MoveStore(dir); torn.Begin(new() { Disk = "y", Length = 1 }, []); torn.Save("y", 5, false); torn.Save("y", 9, true); var pos = Directory.GetFiles(dir, "*.pos")[0]; var raw = File.ReadAllBytes(pos); raw[8] ^= 0xFF; File.WriteAllBytes(pos, raw);
        Check("Mover: diário rasgado volta pro ponto anterior", torn.Load("y") is { Done: 5, Back: false }); torn.Delete("y"); Check("Mover: diário some no final", !torn.Has("y") && Directory.GetFiles(dir).Length == 0);
    }
    finally { Directory.Delete(dir, true); }
    byte[] Boot(string name, int at, Action<byte[]> more) { var x = new byte[4096]; System.Text.Encoding.ASCII.GetBytes(name).CopyTo(x, at); x[510] = 0x55; x[511] = 0xAA; BitConverter.TryWriteBytes(x.AsSpan(11), (ushort)512); x[13] = 8; more(x); return x; }
    var ntfs = Shape.Of(Boot("NTFS    ", 3, x => BitConverter.TryWriteBytes(x.AsSpan(40), 100L * 2048 - 1)), 100 << 20)!;
    var bits = new byte[ntfs.Clusters / 8 + 1]; bits[0] = 1; bits[50 * 256 / 8] = 1; var used = ntfs.Used(bits, ntfs.Clusters, 100 << 20);
    Check("Mover: copia só onde tem arquivo, e o final do NTFS", ntfs is { System: "NTFS", Cluster: 4096 } && used[0] == 1 && used[50 / 8] == 1 << 2 && used[99 / 8] == 1 << 3 && Cloner.Bytes(used) == 3 << 20);
    Check("Mover: BitLocker e formato estranho recusados", Shape.Of(Boot("-FVE-FS-", 3, _ => { }), 1 << 30) is null && Shape.Of(new byte[4096], 1 << 30) is null);
    var fat = Shape.Of(Boot("FAT32   ", 82, x => { x[14] = 32; x[16] = 2; BitConverter.TryWriteBytes(x.AsSpan(36), 1000u); BitConverter.TryWriteBytes(x.AsSpan(32), 1000000u); }), 1L << 30);
    Check("Mover: FAT32 conta a partir da área dos arquivos", fat is { System: "FAT32", DataAt: 2032 * 512, Clusters: (1000000 - 2032) / 8 });
    byte[] Line(bool gpt, long at, long len, byte type) { var x = new byte[144]; x[0] = (byte)(gpt ? 1 : 0); BitConverter.TryWriteBytes(x.AsSpan(8), at); BitConverter.TryWriteBytes(x.AsSpan(16), len); if (gpt) Guid.NewGuid().ToByteArray().CopyTo(x, 48); x[32] = type; return x; }
    var head = new byte[48]; head[0] = 1; var gt = DiskTable.With(DiskTable.With(head, Line(true, 50 << 20, 10 << 20, 9)), Line(true, 1 << 20, 10 << 20, 9)); var id0 = DiskTable.Entry(gt, 50 << 20)![48..64];
    var gm = DiskTable.With(DiskTable.Without(gt, 50 << 20), DiskTable.At(DiskTable.Entry(gt, 50 << 20)!, 20 << 20));
    Check("Mover: na tabela muda só o lugar, a identidade fica", DiskTable.Rows(gt).Count == 2 && DiskTable.Rows(gm).Count == 2 && DiskTable.Entry(gm, 50 << 20) is null && DiskTable.Entry(gm, 20 << 20)![48..64].SequenceEqual(id0) && DiskTable.Overlaps(gm, 25 << 20, 26 << 20) && !DiskTable.Overlaps(gm, 30 << 20, 60 << 20));
    Check("Clonar: a cópia ganha identidade própria", !DiskTable.Twin(DiskTable.Entry(gt, 50 << 20)!, true, "NTFS", 1 << 20)[48..64].SequenceEqual(id0) && DiskTable.Twin(DiskTable.Entry(gt, 50 << 20)!, false, "FAT32", 1 << 20)[32] == 0x0C);
    var mt = new byte[48]; for (var i = 1; i <= 4; i++) mt = DiskTable.With(mt, Line(false, (long)i << 30, 1 << 30, 7)); var five = false; try { DiskTable.With(mt, Line(false, 9L << 30, 1 << 30, 7)); } catch (AppException) { five = true; }
    Check("Mover: no MBR as outras não mudam de lugar na tabela", five && DiskTable.Rows(DiskTable.Without(mt, 2L << 30)).Count == 3 && DiskTable.Without(mt, 2L << 30).Length == mt.Length && BitConverter.ToInt64(DiskTable.Without(mt, 2L << 30), 48 + 2 * 144 + 8) == 3L << 30);
}
// Ferramentas do disco inteiro
{
    const long M = 1 << 20; string Nope(Action a) { try { a(); return ""; } catch (AppException e) { return e.Message; } }
    PartInfo Pt(long at, long mb, string sys, string letter, string kind = "Dados", string? guard = null) => new(at * M, mb * M, kind, sys, "", letter, 10 * M, guard);
    var old = new DiskLayout("GPT", 10_000 * M, false, false, [Pt(1, 100, "", "", "Inicialização", "Essa partição é do sistema."), Pt(200, 1000, "NTFS", "E"), Pt(3000, 500, "exFAT", "F"), Pt(5000, 400, "", "", "Linux")]);
    PartStep Give(string op, string l) => new(op, 6000 * M, 100 * M, "NTFS", "X", l);
    Check("letra usada por outro disco é recusada antes de começar", PartitionRunner.Taken(old, [Give("create", "G"), Give("create", "d")], "CDEF") == 'D' && PartitionRunner.Taken(old, [Give("create", "G")], "CDEF") is null && PartitionRunner.Taken(old, [Give("letter", "E")], "CDEF") is null && PartitionRunner.Taken(old, [Give("create", "")], "CDEF") is null);
    Check("Apagar todas: leva também as de inicialização", Partitions.Plan(old, new("clear")).Parts.Count == 0);
    Check("Apagar todas: nunca no disco do Windows", Nope(() => Partitions.Plan(old with { Windows = true }, new("clear"))).Contains("Windows"));
    Check("Apagar todas: respeita partição em uso", Nope(() => Partitions.Plan(old with { Parts = [Pt(1, 100, "NTFS", "E", guard: "Seus Documentos estão nela.")] }, new("clear"))).Contains("Documentos"));
    var packed = Partitions.Pack(old); Check("Encostar: move em ordem e pula o que não anda", packed.Count == 2 && packed[0].To == 101 * M && packed[1].To == 1101 * M && Partitions.PlanAll(old, packed).Parts.Exists(p => p.Start == 5000 * M));
    Check("Encostar: já encostado avisa", Nope(() => Partitions.Pack(Partitions.PlanAll(old, packed))).Contains("encostado")); Check("Encostar: não no Windows", Nope(() => Partitions.Pack(old with { Windows = true })).Length > 0);
    var plain = old with { Parts = [Pt(200, 1000, "NTFS", "E"), Pt(3000, 500, "FAT32", "F")] }; Check("Converter tabela: partições no mesmo lugar", Partitions.Plan(plain, new("table", System: "MBR")) is { Style: "MBR", Parts: [{ Start: 200 * M }, { Start: 3000 * M }] });
    Check("Converter tabela: com inicialização não", Nope(() => Partitions.Plan(old, new("table", System: "MBR"))).Contains("sistema")); Check("Converter tabela: MBR não passa de 2 TB", Nope(() => Partitions.Plan(plain with { Size = 3L << 40 }, new("table", System: "MBR"))).Contains("2 TB"));
    Check("Converter tabela: GPT pede 1 MB no final", Nope(() => Partitions.Plan(new("MBR", 1000 * M, false, false, [Pt(1, 999, "NTFS", "E")]), new("table", System: "GPT"))).Contains("1 MB"));
    Check("FAT32 em NTFS: só FAT32", Partitions.Plan(plain, new("ntfs", 3000 * M)).Parts[1].System == "NTFS" && Nope(() => Partitions.Plan(plain, new("ntfs", 200 * M))).Length > 0);
    Check("Linux: não formata por cima, mas apaga", Nope(() => Partitions.Plan(old, new("format", 5000 * M, System: "NTFS"))).Contains("Apague") && Partitions.Plan(old, new("delete", 5000 * M)).Parts.Count == 3);
    var tux = new Guid("0fc63daf-8483-4772-8e79-3d69d8477de4").ToByteArray(); var fromGpt = new byte[144]; fromGpt[0] = 1; tux.CopyTo(fromGpt, 32); var fromMbr = new byte[144]; fromMbr[32] = 0x83;
    Check("Linux: o tipo passa de uma tabela pra outra", DiskTable.Twin(fromGpt, false, "", M)[32] == 0x83 && DiskTable.Twin(fromMbr, true, "", M).AsSpan(32, 16).SequenceEqual(tux));

    DiskInfo Dk(double gb, DiskKind k = DiskKind.Hdd) => new("k", 60, "M", "S", (long)(gb * 1e9), "USB", k, false, []);
    Check("Aparelho: PlayStation é uma opção só, com as 3 pastas, em FAT32 até 2 TB", DeviceKit.All.Where(k => k.Group == "PlayStation").ToList() is [{ Name: "PLAYSTATIONS", Folders.Length: 3 } ps] && DeviceKit.SystemFor(ps, 31457280000) == "FAT32" && DeviceKit.SystemFor(ps, 2_000_398_934_016) == "FAT32" && DeviceKit.SystemFor(ps, 4_000_787_030_016) == "exFAT" && DeviceKit.WhyNot(ps, Dk(4000)) is null);
    Check("Aparelho: Nintendo saiu, e o Xbox 360 tem 2 modos", !DeviceKit.All.Any(k => k.Group == "Nintendo") && DeviceKit.All.Count(k => k.Name.StartsWith("Xbox 360")) == 2);
    Check("Aparelho: atualizar o Xbox 360 também recusa acima de 2 TB, antes de apagar", DeviceKit.WhyNot(DeviceKit.Find("x360up"), Dk(4000)) is not null && DeviceKit.WhyNot(DeviceKit.Find("x360up"), Dk(32)) is null);
    Check("Aparelho: Xbox de 128 GB pra cima, 360 até 2 TB", DeviceKit.WhyNot(DeviceKit.Find("xoneplay"), Dk(64)) is not null && DeviceKit.WhyNot(DeviceKit.Find("xoneplay"), Dk(128)) is null && DeviceKit.WhyNot(DeviceKit.Find("x360play"), Dk(4000)) is not null);
    Check("Aparelho: nenhum repetido, e FAT32 nunca passa de 2 TB", DeviceKit.All.Select(k => k.Id).Distinct().Count() == DeviceKit.All.Length && DeviceKit.All.Where(k => k.System == "FAT32").All(k => DeviceKit.WhyNot(k, Dk(3000)) is not null || k.Max == 0 && k.Id is "x360up"));

    // Partição perdida: uma FAT32 e uma NTFS de mentira, e um resto que só tem o primeiro setor
    var drum = new byte[600 * M]; void Fat(long at, long len, bool list) { var p = FlashFormatter.PlanFat32(len, "ACHEI"); foreach (var (o, data) in p.Parts) if (list || o == 0) data.CopyTo(drum, at + o); }
    Fat(20 * M, 100 * M, true); Fat(300 * M, 100 * M, false);
    void Nt(long at, long len) { var b = new byte[512]; "NTFS    "u8.CopyTo(b.AsSpan(3)); BitConverter.TryWriteBytes(b.AsSpan(11), (ushort)512); b[13] = 8; BitConverter.TryWriteBytes(b.AsSpan(40), len / 512 - 1); BitConverter.TryWriteBytes(b.AsSpan(48), 10L); (b[510], b[511]) = (0x55, 0xAA); b.CopyTo(drum, at); b.CopyTo(drum, at + len - 512); "FILE"u8.CopyTo(drum.AsSpan((int)(at + 40960))); }
    Nt(120 * M, 80 * M); Nt(450 * M, 149 * M); var reel = new Drum(drum); var bare = new DiskLayout("GPT", 600 * M, false, false, []);
    var spotted = LostParts.Scan(reel, bare, false, _ => { }, default); Check("Perdida: acha as duas coladas e a do final", spotted.Count == 3 && spotted[0] == new Lost(20 * M, 100 * M, "FAT32") && spotted[1] == new Lost(120 * M, 80 * M, "NTFS") && spotted[2] == new Lost(450 * M, 149 * M, "NTFS"));
    Check("Perdida: resto sem lista de arquivos não conta", !LostParts.Scan(reel, bare, true, _ => { }, default).Exists(x => x.Start == 300 * M)); Check("Perdida: não oferece o que já está na tabela", !LostParts.Scan(reel, bare with { Parts = [Pt(20, 100, "FAT32", "E")] }, true, _ => { }, default).Exists(x => x.Start == 20 * M));
    Check("Perdida: disco sem tabela também", LostParts.Scan(reel, bare with { Style = "RAW" }, false, _ => { }, default).Count == 3);
}
// Partições: a conta e o que não pode
{
    const long MB = 1L << 20, GB = 1L << 30;
    bool No(DiskLayout d, PartStep s, string why) { try { Partitions.Plan(d, s); return false; } catch (AppException e) { return e.Message.Contains(why); } }
    PartInfo Pt(long at, long len, string letter, string fs = "NTFS", long? used = null, string? guard = null, string kind = "Dados") => new(at, len, kind, fs, "", letter, used, guard);
    var blank = new DiskLayout("RAW", 100 * GB, false, false, []);
    Check("Partições: sem tabela não cria", No(blank, new("create", MB, GB, "NTFS"), "tabela") && blank.Gaps.Count == 0);
    var gpt = Partitions.Plan(blank, new("init", System: "GPT"));
    Check("Partições: GPT deixa o final livre pra cópia da tabela", gpt.Gaps is [{ Start: 16 * MB } g0] && g0.Start + g0.Length == 100 * GB - MB);
    Check("Partições: MBR recusa disco acima de 2 TB", No(blank with { Size = 3L << 40 }, new("init", System: "MBR"), "2 TB"));
    Check("Partições: não cria outra tabela por cima", No(gpt, new("init", System: "GPT"), "já tem"));
    var one = Partitions.Plan(gpt, new("create", 16 * MB, 40 * GB, "NTFS", "Um", "K"));
    Check("Partições: criar ocupa o espaço e marca como nova", one.Parts is [{ Kind: "Reservada" }, { Fresh: true, Letter: "K", Label: "Um" }] && one.Gaps[0].Start == 16 * MB + 40 * GB && No(gpt, new("create", MB, GB, "NTFS"), "não cabe") && one.Stamp != gpt.Stamp);
    Check("Partições: não cria em cima de outra", No(one, new("create", 20 * GB, GB, "NTFS"), "não cabe"));
    Check("Partições: não cria fora do disco", No(one, new("create", 99 * GB, 2 * GB, "NTFS"), "não cabe"));
    Check("Partições: não repete a letra", No(one, new("create", 50 * GB, GB, "NTFS", null, "K"), "já está em uso") && No(one, new("create", 50 * GB, GB, "NTFS", null, "C"), "D a Z"));
    Check("Partições: FAT32 até 32 GB", No(one, new("create", 50 * GB, 33 * GB, "FAT32"), "32 GB"));
    var full = new DiskLayout("GPT", 100 * GB, false, false, [Pt(MB, 40 * GB, "E", used: 10 * GB), Pt(MB + 40 * GB, 20 * GB, "F", "exFAT")]);
    Check("Partições: não diminui abaixo dos arquivos", No(full, new("resize", MB, 10 * GB), "não cabem"));
    Check("Partições: não cresce em cima da vizinha", No(full, new("resize", MB, 50 * GB), "espaço livre") && Partitions.Room(full, full.Parts[0]) == 40 * GB);
    Check("Partições: só NTFS muda de tamanho", No(full, new("resize", MB + 40 * GB, 30 * GB), "Só NTFS"));
    var split = Partitions.PlanAll(full, [new("resize", MB, 25 * GB), new("create", MB + 25 * GB, 15 * GB, "NTFS", "Nova")]);
    Check("Partições: dividir não mexe na vizinha", split.Parts.Count == 3 && split.Parts[2] == full.Parts[1] && split.Parts[0].Used == 10 * GB);
    var grown = Partitions.PlanAll(full, [new("delete", MB + 40 * GB), new("resize", MB, 60 * GB)]);
    Check("Partições: apagar a vizinha libera pra crescer", grown.Parts is [{ Length: 60 * GB }]);
    var win = new DiskLayout("GPT", 500 * GB, false, true, [Pt(MB, 200 * MB, "", "FAT32", null, "do sistema", "Inicialização"), Pt(GB, 300 * GB, "C", used: 100 * GB, guard: "É a partição do Windows."), Pt(400 * GB, 20 * GB, "H")]);
    Check("Partições: Windows não apaga nem formata nada", win.Parts.All(p => No(win, new("delete", p.Start), "") && No(win, new("format", p.Start, 0, "NTFS"), "")));
    Check("Partições: Windows não troca a letra do C:", No(win, new("letter", GB, 0, null, null, "K"), "Windows"));
    Check("Partições: C: pode encolher, a de sistema não", Partitions.Plan(win, new("resize", GB, 200 * GB)).Parts[1].Length == 200 * GB && No(win, new("resize", MB, 100 * MB), "sistema"));
    var mbr = new DiskLayout("MBR", 100 * GB, false, false, [.. Enumerable.Range(0, 4).Select(i => Pt(MB + i * 10 * GB, 10 * GB, ""))]);
    Check("Partições: MBR para em 4", No(mbr, new("create", 50 * GB, GB, "NTFS"), "4 partições") && No(mbr with { Extended = true }, new("resize", MB, 5 * GB), "estendida"));
    Check("Partições: não apaga partição que o Windows inventou", No(new("MBR", 32 * GB, false, false, [Pt(0, 32 * GB, "E", "")]), new("delete", 0), "Formatar pendrive com problema"));
    var tight = full with { Parts = [full.Parts[0] with { Start = MB + 5 * GB }, full.Parts[1] with { Start = 60 * GB }] };
    Check("Partições: anda só no espaço livre dos lados", Partitions.Span(tight, tight.Parts[0]) is (MB, 60 * GB) && No(tight, new("move", MB + 5 * GB, To: 70 * GB), "não cabe") && Partitions.Plan(tight, new("move", MB + 5 * GB, To: MB)).Parts[0] is { Start: MB, Was: MB + 5 * GB });
    Check("Partições: não move a do Windows nem a de sistema", win.Parts.All(p => No(win, new("move", p.Start, To: p.Start + 64 * MB), "")));
    var pair = full with { Parts = [Pt(MB, 40 * GB, "E", "NTFS") with { Used = 10 * GB }, Pt(MB + 40 * GB, 20 * GB, "F", "exFAT") with { Used = 5 * GB }] };
    Check("Partições: juntar soma as duas", Partitions.Plan(pair, new("merge", MB, To: MB + 40 * GB)).Parts is [{ Start: MB, Letter: "E", Used: 15 * GB } joined] && joined.Length == pair.Last - MB);
    Check("Partições: juntar só se couber e se a que fica é NTFS", No(pair with { Parts = [pair.Parts[0] with { Used = 38 * GB }, pair.Parts[1]] }, new("merge", MB, To: MB + 40 * GB), "não cabem") && No(pair, new("merge", MB + 40 * GB, To: MB), "NTFS"));
    var turned = pair with { Parts = [pair.Parts[0] with { System = "exFAT", Used = GB }, pair.Parts[1] with { System = "NTFS" }] };
    Check("Partições: juntar na da direita anda pro começo", Partitions.Plan(turned, new("merge", MB + 40 * GB, To: MB)).Parts is [{ Start: MB, Letter: "F" }]);
    byte[] Raw(int style, int sign, params (long At, long Len, byte[] Type)[] rows) { var b = new byte[48 + 144 * 8]; BitConverter.TryWriteBytes(b.AsSpan(0), style); BitConverter.TryWriteBytes(b.AsSpan(4), style == 0 ? 4 : rows.Length); BitConverter.TryWriteBytes(b.AsSpan(8), sign); for (var i = 0; i < rows.Length; i++) { BitConverter.TryWriteBytes(b.AsSpan(48 + 144 * i + 8), rows[i].At); BitConverter.TryWriteBytes(b.AsSpan(48 + 144 * i + 16), rows[i].Len); rows[i].Type.CopyTo(b, 48 + 144 * i + 32); } return b; }
    Check("Partições: disco em branco é sem tabela, não MBR", Partitions.Table(Raw(0, 0)).Style == "RAW" && Partitions.Table(Raw(0, 0, (MB, GB, [7]))).Style == "MBR" && Partitions.Table(Raw(0, 99)).Style == "MBR");
    var kinds = Partitions.Table(Raw(1, 0, (GB, GB, new Guid("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7").ToByteArray()), (MB, 100 * MB, new Guid("c12a7328-f81f-11d2-ba4b-00a0c93ec93b").ToByteArray()), (3 * GB, GB, new Guid("af9b60a0-1431-4f62-bc68-3311714a69ad").ToByteArray()))).Rows;
    Check("Partições: reconhece sistema e dinâmica, em ordem", kinds.Select(r => r.Kind).SequenceEqual(["Inicialização", "Dados", "Dinâmica"]));
}

{
    // Xbox 360 na memória: traz, copia, apaga, e corta a luz em cada gravação
    var home360 = Directory.CreateTempSubdirectory("pda360").FullName; var log360 = Path.Combine(home360, "x.mudanca"); var ram360 = new Fused(new byte[24 << 20]); Fatx.Format(new Ledger(ram360, 0, 24 << 20, null), 16384);
    Fatx Open360() { Ledger.Finish(ram360, 0, 24 << 20, log360); return Fatx.Open(new Ledger(ram360, 0, 24 << 20, log360))!; }
    var from360 = Directory.CreateDirectory(Path.Combine(home360, "Jogos")).FullName; File.WriteAllBytes(Path.Combine(from360, "a.bin"), [.. Enumerable.Range(0, 50000).Select(x => (byte)(x * 7))]); File.WriteAllText(Path.Combine(from360, "não.txt"), "x");
    var in360 = Explorer.In(Open360(), "/", [from360], _ => { }, default); Check("Xbox 360: traz pasta e avisa do nome que não aceita", in360 is { Files: 1, Folders: 1, Problems.Count: 1 });
    Explorer.In(Open360(), "/", [from360], _ => { }, default); Check("Xbox 360: nunca substitui", Open360().List("/").Select(x => x.Name).Order().SequenceEqual(["Jogos", "Jogos (2)"]));
    var out360 = Explorer.Out(Open360(), "/", ["Jogos"], home360, _ => { }, default); Check("Xbox 360: volta igual", File.ReadAllBytes(Path.Combine(out360.Folder!, "Jogos", "a.bin")).SequenceEqual(File.ReadAllBytes(Path.Combine(from360, "a.bin"))));
    Check("Xbox 360: apaga a pasta inteira", Explorer.Delete(Open360(), "/", ["Jogos (2)"], default) == 2 && Open360().List("/").Count == 1); var lost360 = 0;
    for (var c = 1; c <= 60; c++) { ram360.Fuse = c % 9; try { Open360().CopyIn("/", "n" + c, new MemoryStream(new byte[c * 900]), c * 900, DateTime.Now, _ => { }, default); } catch (AppException) { } ram360.Fuse = -1; if (Open360().List("/Jogos") is not [{ Name: "a.bin", Size: 50000 }]) lost360++; }
    Check("Xbox 360: 60 cortes de luz sem perder nada", lost360 == 0); Directory.Delete(home360, true);

    // Disco montado aqui na mão, pela conta que Velocity, xbox-winfsp, reversefs e QEMU-360 usam: (blocos + 1) x entrada, arredondado pra 4 KB
    foreach (var mb in new[] { 24, 32, 64, 100, 128, 1024, 1500 })
    {
        long size = (long)mb << 20; const int block = 16384; var entries = size / block + 1; var wide = entries >= 0xFFF0 ? 4 : 2; var data = 4096 + (entries * wide + 4095) / 4096 * 4096; var raw360 = new byte[size]; var root = raw360.AsSpan((int)data, block); root.Fill(0xFF);
        "XTAF"u8.CopyTo(raw360); raw360[10] = 0; raw360[11] = 32; raw360[15] = 1; void Fat(int c, uint v) { if (wide == 4) System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(raw360.AsSpan(4096 + c * 4), v); else System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(raw360.AsSpan(4096 + c * 2), (ushort)v); }
        Fat(0, 0xFFFFFFF8); Fat(1, 0xFFFFFFFF); Fat(2, 0xFFFFFFFF); root[0] = 4; root[1] = 0; "save"u8.CopyTo(root[2..]); root[44] = root[45] = root[46] = 0; root[47] = 2; root[48] = root[49] = root[50] = 0; root[51] = 5; "HELLO"u8.CopyTo(raw360.AsSpan((int)data + block));
        var real360 = Fatx.Open(new Ledger(new Fused(raw360), 0, size, null)); var text360 = new MemoryStream(); var names360 = real360?.List("/").Select(x => x.Name).ToList() ?? []; if (names360.Count == 1) real360!.CopyOut("/save", text360, _ => { }, default);
        Check($"Xbox 360: lê disco de {mb} MB feito pela conta dos outros programas", names360 is ["save"] && System.Text.Encoding.ASCII.GetString(text360.ToArray()) == "HELLO");
    }
    {
        // Espaço ocupado que não é de ninguém: não grava
        var odd360 = new Fused(new byte[32 << 20]); Fatx.Format(new Ledger(odd360, 0, 32 << 20, null), 16384); odd360.Bytes.AsSpan(4096 + 4, 400).Fill(0xFF); var refused = ""; var logOdd = Path.GetTempFileName(); try { Fatx.Open(new Ledger(odd360, 0, 32 << 20, logOdd))!.MakeFolder("/", "x"); } catch (AppException e) { refused = e.Message; } File.Delete(logOdd);
        Check("Xbox 360: não grava quando a conta não fecha", refused.Contains("só dá pra ler"));
    }

    var box = Partitions.Flat([(1, 100, "Dados"), (200, 500, "Estendida"), (210, 100, "Dados"), (320, 50, "Linux")]); Check("Estendida: some do desenho quando tem partição dentro", box.Count == 3 && box.All(r => r.Kind != "Estendida"));
    Check("Estendida: vazia aparece", Partitions.Flat([(1, 100, "Dados"), (200, 500, "Estendida")]).Count == 2);
    var isoFile = Path.GetTempFileName(); var iso = new byte[2 << 20]; "CD001"u8.CopyTo(iso.AsSpan(32769)); File.WriteAllBytes(isoFile, iso); Check("Imagem: ISO sem tabela copia arquivos", BootStick.Probe(isoFile).Kind == "arquivos"); iso[510] = 0x55; iso[511] = 0xAA; iso[450] = 0x17; File.WriteAllBytes(isoFile, iso); Check("Imagem: com tabela grava direto", BootStick.Probe(isoFile).Kind == "imagem");
    File.WriteAllBytes(isoFile, new byte[2 << 20]); var junk = ""; try { BootStick.Probe(isoFile); } catch (AppException e) { junk = e.Message; } Check("Imagem: recusa o que não é", junk.Length > 0); File.Delete(isoFile);
}

if (!args.Contains("--sem-linux")) Ext4Linux.Run(Check);
Console.WriteLine(failed == 0 ? "\nTudo certo." : $"\n{failed} falha(s).");
return failed;

/// <summary>Disco simulado. Modo 0 = honesto, 1 = dá a volta, 2 = descarta o que passa, 3 = dá erro ao passar.</summary>
sealed class FakeDisk(long claimed, long real, int mode) : IBlockStore
{
    private readonly Dictionary<long, byte[]> _data = [];
    public int BlockSize => 4096;
    public long Blocks => claimed;
    public int Write(long i, ReadOnlySpan<byte> d)
    {
        if (i >= real && mode == 3) return 1117;
        if (i < real || mode == 1) _data[i % real] = d.ToArray();
        return 0;
    }
    public int Read(long i, Span<byte> d)
    {
        if (_data.TryGetValue(mode == 1 ? i % real : i, out var x)) x.CopyTo(d); else d.Clear();
        return 0;
    }
}

/// <summary>Disco na memória cheio de dados. Pode ter um setor ruim ou fingir que grava.</summary>
sealed class MemoryDisk : IRawDisk
{
    private readonly int _badAt; private readonly bool _lies; private int _writes;
    public byte[] Data { get; }
    public Action<int>? OnWrite { get; init; }
    public Action<int>? OnRead { get; init; }
    public Func<long, int>? Delay { get; set; }
    public bool CanTrim { get; init; }
    public (long, long)[] Parts { get; init; } = [];
    public IReadOnlyList<(long Start, long Length)> Partitions => Parts;
    public int Writes => _writes;
    public int Reads { get; private set; }
    public bool Trim(long offset, long length) { if (CanTrim) Data.AsSpan((int)offset, (int)length).Clear(); return CanTrim; }
    public long Size => Data.Length;
    public MemoryDisk(int size, int badAt, bool lies) { Data = new byte[size]; Array.Fill(Data, (byte)0xA5); _badAt = badAt; _lies = lies; }
    public int WriteZeros(long offset, int count)
    {
        _writes++; OnWrite?.Invoke(_writes); if (Delay?.Invoke(offset) is > 0 and var wait) Thread.Sleep(wait);
        if (_badAt >= offset && _badAt < offset + count) return 1117;
        if (!_lies) Array.Clear(Data, (int)offset, count);
        return 0;
    }
    public int Read(long offset, int count, out bool allZero) { Reads++; OnRead?.Invoke(Reads); if (Delay?.Invoke(offset) is > 0 and var wait) Thread.Sleep(wait); allZero = !Data.AsSpan((int)offset, count).ContainsAnyExcept((byte)0); return 0; }
}

/// <summary>Disco ruim e destino na memória. O destino começa cheio de lixo, pra pegar área esquecida.</summary>
sealed class FakeRescue : IRescue
{
    private readonly byte[] _buffer = new byte[4 << 20]; private int _reads;
    public byte[] Source { get; }
    public byte[] Target { get; set; }
    public long[] Bad { get; }
    public Action<int>? OnRead { get; set; }
    public int GoneAt { get; init; } = -1;
    /// <summary>Depois de tantas leituras, o disco para de responder: tudo dá erro, sem desconectar.</summary>
    public int DeadAfter { get; set; } = -1;
    public long TargetBadAt { get; init; } = -1;
    public bool Lies { get; init; }
    public int Reads => _reads;
    public string Saved { get; set; } = "";
    public string?[] Map { get; } = new string?[400];
    public FakeRescue(int size, params long[] bad) { Source = new byte[size]; new Random(7).NextBytes(Source); Target = new byte[size]; Array.Fill(Target, (byte)0xEE); Bad = bad; }
    public long Size => Source.Length;
    public int Read(long at, int count, out double ms)
    {
        ms = 1; OnRead?.Invoke(++_reads);
        if (_reads == GoneAt) return 1167;
        if (DeadAfter >= 0 && _reads > DeadAfter) return 1117;
        if (Bad.Any(b => b >= at && b < at + count)) return 1117;
        Source.AsSpan((int)at, count).CopyTo(_buffer); return 0;
    }
    public ulong Hash(int count) => Sum(_buffer.AsSpan(0, count));
    public int Write(long at, int count) { if (TargetBadAt >= at && TargetBadAt < at + count) return 1117; if (!Lies) _buffer.AsSpan(0, count).CopyTo(Target.AsSpan((int)at)); return 0; }
    public int Zero(long at, int count) { Target.AsSpan((int)at, count).Clear(); return 0; }
    public int Flush() => 0;
    public int ReadBack(long at, int count, out ulong hash) { hash = Sum(Target.AsSpan((int)at, count)); return 0; }
    private static ulong Sum(ReadOnlySpan<byte> d) { var h = 17ul; foreach (var x in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(d)) h = h * 31 + x; return h; }
}

sealed class MemorySource(byte[] data) : RawSource
{
    public long BadAt = -1; public Action<long>? Before;
    public override long Size => data.Length;
    protected override int ReadAligned(long at, Span<byte> d) { Before?.Invoke(at); if (BadAt >= at && BadAt < at + d.Length) return 23; data.AsSpan((int)at, d.Length).CopyTo(d); return 0; }
}
sealed class FileSource(FileStream file) : RawSource // o VHD fixo é o disco inteiro mais 512 bytes no final
{
    public override long Size => file.Length - 512;
    protected override int ReadAligned(long at, Span<byte> d) { file.Position = at; file.ReadExactly(d); return 0; }
}
sealed class Dying(byte[] data) : IFragile
{
    public Dictionary<long, int> Bad = []; public bool Gone; public Action? Before; public long Bytes; public int Again; private readonly HashSet<long> _seen = [];
    public int Read(long at, Span<byte> d)
    {
        Before?.Invoke(); foreach (var (spot, error) in Bad) if (spot >= at && spot < at + d.Length) return error;
        for (var i = at; i < at + d.Length; i += 4096) if (!_seen.Add(i)) Again++;
        Bytes += d.Length; data.AsSpan((int)at, d.Length).CopyTo(d); return 0;
    }
    public bool Return() => !Gone;
    public void Dispose() { }
}
/// <summary>Disco só de zeros que trava (erro 995) em toda leitura que encosta num ponto marcado.</summary>
sealed class Sticky(Func<long, int, bool> stuck) : IFragile
{
    public int Read(long at, Span<byte> d) { if (stuck(at, d.Length)) return 995; d.Clear(); return 0; }
    public bool Return() => true;
    public void Dispose() { }
}
sealed class FakeLoad : ILoad { public LoadState Now; public LoadState? Always; public void Ours(long bytes) { } public LoadState Look() => Always ?? Now; }

/// <summary>HD de mentira: o tempo é calculado, e só guarda na memória o que está diferente do original.</summary>
sealed class FakeQuick(long size) : IQuickDisk
{
    private readonly byte[] _data = new byte[RawIo.Size]; private readonly Dictionary<long, byte[]> _changed = []; private double _ms; private long _n;
    public Func<long, bool, long, double> Delay = (_, _, _) => 0; public bool Garble; public bool Light; public Func<long, int> Fail = _ => 0; public long DieAtWrite = long.MaxValue; public Action<long>? OnWrite; public long Writes;
    public long Size => size; public Span<byte> Data => _data; public double Clock => _ms / 1000;
    public bool Restored => _changed.Count == 0;
    private static byte Mark(long at) => (byte)(at / 4096 % 251);
    private double Cost(long at, int count, bool write) => count / 1e3 / (180 - 95.0 * at / size) + 2 + Delay(at, write, _n++);
    public int Read(long at, int count, out double ms)
    {
        ms = Cost(at, count, false); _ms += ms; if (Writes >= DieAtWrite) return 1167; if (Fail(at) is > 0 and var no) return no; if (Light) { _data[0] = 1; return 0; }
        if (_changed.TryGetValue(at, out var x)) { x.CopyTo(_data, 0); if (Garble) _data[99] ^= 1; } else { Array.Clear(_data); _data[0] = Mark(at); }
        return 0;
    }
    public int Write(long at, int count, out double ms)
    {
        ms = Cost(at, count, true); _ms += ms; Writes++; OnWrite?.Invoke(Writes); if (Writes >= DieAtWrite) return 1167;
        if (_data[0] == Mark(at) && !_data.AsSpan(1).ContainsAnyExcept((byte)0)) _changed.Remove(at); else _changed[at] = [.. _data];
        return 0;
    }
}

/// <summary>HD simulado pro teste por trechos. Guarda só o endereço e a marca de cada bloco gravado, e tem 256 MB de memória própria, como os de verdade.</summary>
sealed class FakeBlocks(long size) : IQuickDisk
{
    private readonly byte[] _data = new byte[RawIo.Size]; private byte[]? _base; private readonly Dictionary<long, (long At, long Salt)> _kept = []; private double _ms, _cached; private long _n;
    public Func<long, bool, long, double> Delay = (_, _, _) => 0; public Func<long, bool> Garble = _ => false; public Func<long, long> Shift = at => at; public Func<long, bool, int> Fail = (_, _) => 0; public Action<long>? OnWrite;
    public bool Empty, Blind; public double Slow = 1; public long DieAt = long.MaxValue, Writes, First = long.MaxValue, Last;
    public long Size => size; public Span<byte> Data => _data; public double Clock => _ms / 1000;
    private double Plate(long at, int count) => count / 1e3 / ((210 - 105.0 * at / size) * Slow);
    public int Read(long at, int count, out double ms)
    {
        var known = _kept.TryGetValue(at, out var x); ms = (Empty && !known ? count / 435e3 : Plate(at, count)) + Delay(at, false, _n++); _ms += ms; if (Writes >= DieAt) return 1167; if (Fail(at, false) is > 0 and var no) return no;
        if (Blind) { BlockCheck.Stamp(_data, known ? x.At : at, known ? x.Salt : 0); return 0; }
        if (known) { _base!.CopyTo(_data, 0); BlockCheck.Stamp(_data, x.At, x.Salt); if (Garble(at)) _data[5000] ^= 1; } else { Array.Clear(_data); if (!Empty) _data[0] = 1; }
        return 0;
    }
    public int Write(long at, int count, out double ms)
    {
        // Até 256 MB ficam na memória do HD e voltam na hora. O resto espera o prato.
        var plate = Plate(at, count); var fast = count / 500e3; _cached += plate; var room = 256e6 / 1e3 / 170; ms = Math.Max(fast, _cached - room) + Delay(at, true, _n++); _cached = Math.Max(0, _cached - ms); _ms += ms;
        Writes++; OnWrite?.Invoke(Writes); if (Writes >= DieAt) return 1167; if (Fail(at, true) is > 0 and var no) return no;
        (First, Last) = (Math.Min(First, at), Math.Max(Last, at + count)); _base ??= [.. _data]; var to = Shift(at); _kept[to] = (BitConverter.ToInt64(_data, 8), BitConverter.ToInt64(_data, 16)); return 0;
    }
    public int Flush(out double ms) { ms = _cached; _cached = 0; _ms += ms; return 0; }
}

/// <summary>Pendrive na memória: 1 dá a volta, 2 finge que grava, 3 erra depois do tamanho real.</summary>
sealed class FakeStick(long claimed, long real, int mode) : IQuickDisk
{
    private readonly Dictionary<long, byte[]> _data = []; private readonly byte[] _buffer = new byte[4096]; private int _writes, _uses;
    public Func<long, bool>? Bad { get; init; }
    public double Ms { get; init; } = 1; public int Writes => _writes;
    public int GoneAfter { get; init; } = int.MaxValue;
    public int WriteError { get; init; }
    public Action<int>? Every { get; init; }
    public long Size => claimed * 4096;
    public Span<byte> Data => _buffer;
    public double Clock => _uses / 1000.0;
    public int Write(long at, int count, out double ms)
    {
        ms = Ms; _uses++; _writes++; Every?.Invoke(_writes); var i = at / 4096; if (_writes > GoneAfter) return 1167; if (WriteError != 0) return WriteError;
        if (i >= real && mode == 3) return 1117;
        if (i < real || mode == 1) { var d = _buffer.ToArray(); if (Bad?.Invoke(i) == true) d[77] ^= 1; _data[i % real] = d; }
        return 0;
    }
    public int Read(long at, int count, out double ms) { ms = 1; _uses++; var i = at / 4096; if (_data.TryGetValue(mode == 1 ? i % real : i, out var x)) x.CopyTo(_buffer, 0); else Array.Clear(_buffer); return 0; }
}
sealed class PlanSource(long size, FlashFormatter.Fat32Plan plan) : RawSource
{
    public override long Size => size;
    protected override int ReadAligned(long at, Span<byte> d)
    {
        d.Clear();
        foreach (var (pos, data) in plan.Parts) for (var i = 0; i < data.Length; i++) if (pos + i >= at && pos + i < at + d.Length) d[(int)(pos + i - at)] = data[i];
        return 0;
    }
}

/// <summary>Disco de mentira com memória própria: quando a luz cai, só uma parte do que estava nela chega no prato.</summary>
sealed class CutDisk(long size, Random rnd) : IBlocks
{
    public sealed class Dark : Exception;
    public byte[] Bytes = new byte[size]; public int Fuse = int.MaxValue; public long Broken = -1; private readonly byte[] _data = new byte[16 * 4096]; private readonly List<(long At, byte[] Data)> _wet = [];
    public Span<byte> Data => _data;
    private void Burn() { if (Fuse != int.MaxValue && --Fuse <= 0) throw new Dark(); }
    public int Read(long at, int count)
    {
        Burn(); if (Broken >= at && Broken < at + count) return 23; Bytes.AsSpan((int)at, count).CopyTo(_data);
        foreach (var (w, d) in _wet) { var (lo, hi) = (Math.Max(at, w), Math.Min(at + count, w + d.Length)); if (lo < hi) d.AsSpan((int)(lo - w), (int)(hi - lo)).CopyTo(_data.AsSpan((int)(lo - at))); }
        return 0;
    }
    public int Write(long at, int count) { Burn(); _wet.Add((at, _data[..count])); return 0; }
    public int Flush() { Burn(); foreach (var (w, d) in _wet) d.CopyTo(Bytes, (int)w); _wet.Clear(); return 0; }
    public void Drop() { foreach (var (w, d) in _wet) for (var i = 0; i < d.Length; i += 512) if (rnd.Next(2) == 0) d.AsSpan(i, Math.Min(512, d.Length - i)).CopyTo(Bytes.AsSpan((int)w + i)); _wet.Clear(); }
}

/// <summary>Memória que falta luz depois de algumas gravações, com a última pela metade.</summary>
sealed class Fused(byte[] d) : IBlocks
{
    public int Fuse = -1; public byte[] Bytes => d; private readonly byte[] _io = new byte[RawIo.Size]; public Span<byte> Data => _io; public int Flush() => Fuse == 0 ? 1 : 0;
    public int Read(long at, int n) { if (at < 0 || at + n > d.Length) return 38; d.AsSpan((int)at, n).CopyTo(_io); return 0; }
    public int Write(long at, int n) { if (Fuse == 0) return 1; if (at < 0 || at + n > d.Length) return 38; if (Fuse > 0 && --Fuse == 0) { _io.AsSpan(0, n / 1024 * 512).CopyTo(d.AsSpan((int)at)); return 1; } _io.AsSpan(0, n).CopyTo(d.AsSpan((int)at)); return 0; }
}

sealed class Drum(byte[] d) : IBlocks
{
    private readonly byte[] _io = new byte[RawIo.Size]; public Span<byte> Data => _io; public int Flush() => 0; public int Write(long at, int n) => 1;
    public int Read(long at, int n) { if (at < 0 || at + n > d.Length) return 1; d.AsSpan((int)at, n).CopyTo(_io); return 0; }
}
