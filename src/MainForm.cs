using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using PoolDiskAudit.Core;

namespace PoolDiskAudit;

internal sealed class MainForm : Form
{
    private const string Host = "https://app.pooldisk/";
    private static readonly string WebFolder = Path.Combine(AppContext.BaseDirectory, "wwwroot");
    private static readonly string DataFolder =
#if DEBUG
        Environment.GetEnvironmentVariable("POOLDISK_DADOS") ??
#endif
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PoolDisk Audit");

    private static readonly string MuteFile = Path.Combine(DataFolder, "sem-som");
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(8, 10, 18) };
    private readonly System.Windows.Forms.Timer _rescan = new() { Interval = 1200 };
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new();
    private readonly ConcurrentDictionary<string, Report> _reports = new();
    private readonly HistoryStore _history = new(Path.Combine(DataFolder, "Historico"));
    private readonly EraseStore _erases = new(Path.Combine(DataFolder, "Zeramentos"));
    private readonly RescueStore _rescues = new(Path.Combine(DataFolder, "Resgates"));
    private readonly NickStore _nicks = new(Path.Combine(DataFolder, "apelidos.json"));
    private readonly ConcurrentDictionary<string, string> _keys = new(); // disco conectado -> serial do SMART, vazio se não deu pra ler
    private readonly ConcurrentDictionary<string, HeatPause> _rests = new();
    private readonly SemaphoreSlim _identifying = new(1, 1);
    private readonly ConcurrentDictionary<string, Recovery> _found = new();
    private string? _saveTo;
    private CancellationTokenSource? _peek;
    private CoreWebView2Environment? _env;
    private string? _lastPdf, _lastError;

    private static readonly Updater Updates =
#if DEBUG
        Environment.GetEnvironmentVariable("POOLDISK_ATUALIZA") is { Length: > 0 } fake ? new(fake + "latest", fake) :
#endif
        new();
    private readonly (string Signal, int OldPid)? _updated;
    private readonly bool _wentBack;
    private NewVersion? _next;
    private volatile bool _updating;

    public MainForm((string, int)? updated = null, bool wentBack = false)
    {
        (_updated, _wentBack) = (updated, wentBack);
        Text = "PoolDisk Audit";
        BackColor = Color.FromArgb(8, 10, 18);
        ClientSize = new Size(1280, 820);
        MinimumSize = new Size(1000, 660);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Controls.Add(_web);
        _rescan.Tick += async (_, _) => { _rescan.Stop(); await SendDisksAsync(); };
        Application.ThreadException += (_, e) => Unexpected(e.Exception, null);
        Load += async (_, _) => await StartAsync();
        FormClosing += (_, _) => { foreach (var c in _running.Values) c.Cancel(); };
    }

    /// <summary>
    /// Pasta de cache nova a cada abertura. Se o app for encerrado à força, o WebView2 antigo continua vivo um tempo;
    /// usando a mesma pasta, o app novo se liga nele e a tela não carrega.
    /// </summary>
    private static string NewSessionFolder()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PoolDiskAudit", "WebView2");
        Directory.CreateDirectory(root);
        foreach (var old in Directory.GetDirectories(root, "sessao-*"))
            try { Directory.Delete(old, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // ainda em uso: fica pra próxima
        return Path.Combine(root, "sessao-" + Guid.NewGuid().ToString("N"));
    }

    private async Task StartAsync()
    {
        try
        {
            var data = NewSessionFolder();
            _env = await CoreWebView2Environment.CreateAsync(null, data);
            await _web.EnsureCoreWebView2Async(_env);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show("Falta o Microsoft Edge WebView2 Runtime neste Windows. Instale pelo site da Microsoft e abra o app de novo.", "PoolDisk Audit");
            Close();
            return;
        }

        var core = _web.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
#if !DEBUG
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
#endif
        // O app roda como administrador, então a tela só abre os próprios arquivos.
        core.NavigationStarting += (_, e) => e.Cancel = !e.Uri.StartsWith(Host, StringComparison.OrdinalIgnoreCase);
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.WebMessageReceived += async (_, e) => await HandleAsync(e.WebMessageAsJson);
        core.SetVirtualHostNameToFolderMapping("app.pooldisk", WebFolder, CoreWebView2HostResourceAccessKind.Deny);
        core.Navigate(Host + "index.html");
    }

    private async Task HandleAsync(string message)
    {
        using var doc = JsonDocument.Parse(message);
        var command = doc.RootElement.GetProperty("cmd").GetString();
        var id = doc.RootElement.TryGetProperty("id", out var v) ? v.GetString() : null;
        switch (command)
        {
            case "ready":
                using (var user = WindowsIdentity.GetCurrent())
                    Send(new { type = "hello", version = Application.ProductVersion, sound = !File.Exists(MuteFile), admin = new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator) });
                await SendDisksAsync();
                _ = Task.Run(FinishUpdate);
                if (_wentBack) Send(new { type = "update", state = "error", message = "A versão nova não abriu direito, então voltei pra que estava funcionando." });
                await CheckUpdateAsync(false);
                break;
            case "checkUpdate": await CheckUpdateAsync(true); break;
            case "update": await UpdateAsync(); break;
            case "refresh": await SendDisksAsync(); break;
            case "heatGo" when id is not null: if (_rests.TryGetValue(id, out var rest)) rest.Force(); break;
            case "nick":
                try
                {
                    var nickKey = id is null ? doc.RootElement.GetProperty("key").GetString() : KeyOf(id);
                    if (string.IsNullOrEmpty(nickKey)) throw new AppException("Não consegui ler o serial desse disco, então não tenho como lembrar o apelido dele.");
                    _nicks.Set(nickKey, doc.RootElement.GetProperty("name").GetString());
                    SendNicks();
                    if (id is null) await SendHistoryAsync();
                }
                catch (AppException e) { Send(new { type = "error", message = e.Message }); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Send(new { type = "error", message = "Não consegui salvar o apelido: " + e.Message }); }
                break;
            case "cancel" when id is not null: if (_running.TryGetValue(id, out var c)) c.Cancel(); break;
            case "analyze" when id is not null:
                await RunAsync(id, async ct =>
                {
                    var report = await Analyzer.RunAsync(id, Send, ct);
                    Judge(report, null);
                    _reports[id] = report;
                    _keys[id] = HistoryStore.KeyOf(report) ?? "";
                    SendNicks();
                    if (HistoryStore.KeyOf(report) is null) report.Notes.Add("Sem o serial do SMART, essa análise não entra no histórico. O PDF funciona normal.");
                    SaveAndSend(id, report);
                    SendResume(id, report);
                });
                break;
            case "write" when id is not null:
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco antes de testar a gravação.");
                    if (report.Verdict.Level == Level.Ruim) throw new AppException("Não vou gravar num disco em vermelho: isso pode terminar de matar ele.");
                    var disk = DiskDetector.Require(id);
                    (report.WriteMbps, var heat) = await WatchedAsync(id, disk, report, "writeProgress", (tick, _) => DiskTester.WriteSpeed(disk, tick, ct), false);
                    Judge(report, heat);
                    SaveAndSend(id, report);
                });
                break;
            case "read" when id is not null:
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco antes do teste completo.");
                    var disk = DiskDetector.Require(id) with { Kind = report.Disk.Kind };
                    var (read, heat) = await WatchedAsync(id, disk, report, "writeProgress", (tick, rest) => ReadTester.RunOnDisk(disk, tick,
                        (index, state) => Send(new { type = "surface", id, index, total = ReadTester.Cells, state }), ct, rest), true);
                    // Parou sem achar nada: não prova nada, então não entra no resultado. Defeito achado sempre entra.
                    if (read is { Stopped: true, Bad: 0 }) throw new AppException($"Você parou em {100.0 * read.Read / read.Size:0.#}%. Até ali, nenhum defeito. Esse teste não continua de onde parou.");
                    report.FullRead = read;
                    Judge(report, heat);
                    SaveAndSend(id, report);
                });
                break;
            case "prepare" when id is not null:
                var system = doc.RootElement.GetProperty("system").GetString()!;
                var mbr = doc.RootElement.GetProperty("mbr").GetBoolean();
                var label = doc.RootElement.GetProperty("name").GetString();
                await RunAsync(id, async _ =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco antes de preparar.");
                    if (report.Verdict.Level == Level.Ruim) throw new AppException("Esse disco está em vermelho. Não vou preparar pra uso um disco que pode perder seus arquivos.");
                    var disk = DiskDetector.Require(id);
                    _found.TryRemove(id, out Recovery? old);
                    var letter = await Preparer.RunAsync(disk, system, mbr, label);
                    _rescues.DeleteTo(RescueState.TargetOf(disk));
                    if (HistoryStore.KeyOf(report) is { } key) _erases.Delete(key); // com partição nova, não dá mais pra continuar o zeramento
                    await SendDisksAsync();
                    Send(new { type = "prepared", id, letter, system });
                });
                break;
            case "history": await SendHistoryAsync(); break;
            case "capacity" when id is not null:
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco antes de testar a capacidade.");
                    if (report.Verdict.Level == Level.Ruim) throw new AppException("Não vou gravar num disco em vermelho: isso pode terminar de matar ele.");
                    var disk = DiskDetector.Require(id);
                    (report.Capacity, var heat) = await WatchedAsync(id, disk, report, "writeProgress", (tick, rest) => CapacityTester.RunOnDisk(disk, tick, ct, rest), true);
                    Judge(report, heat);
                    SaveAndSend(id, report);
                });
                break;
            case "erase" when id is not null:
                var confirmed = doc.RootElement.GetProperty("confirmed").GetBoolean();
                var full = doc.RootElement.GetProperty("full").GetBoolean();
                var mode = Enum.Parse<EraseMode>(doc.RootElement.GetProperty("mode").GetString()!, true);
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var before)) throw new AppException("Analise o disco antes de apagar, pra gente comparar o antes e depois.");
                    var disk = DiskDetector.Require(id);
                    // Só guarda onde parou com o serial do SMART: sem ele, não dá pra ter certeza que é o mesmo disco.
                    var key = HistoryStore.KeyOf(before);
                    var state = key is null || mode != EraseMode.Continuar ? null : _erases.Load(key);
                    var canResume = state is not null;
                    Eraser.Check(disk, confirmed, mode);
                    _found.TryRemove(id, out _); // a lista de arquivos deixa de valer
                    _rescues.DeleteTo(RescueState.TargetOf(disk));
                    Action<EraseState>? save = key is null ? null : s =>
                    {
                        try { _erases.Save(key, s); canResume = true; }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { canResume = false; } // o zeramento segue igual
                    };
                    var (erase, heat) = await WatchedAsync(id, disk, before, "eraseProgress", (tick, rest) => Eraser.RunOnDisk(disk, confirmed, full, tick, ct, mode, state, save, rest), mode != EraseMode.Rapido);
                    if (erase is { Stopped: true, Quick: true })
                        throw new AppException(mode == EraseMode.Rapido ? "Você parou o modo rápido. A tabela de partições já foi apagada, e isso não volta."
                            : "Você parou no estágio 1. A tabela de partições já foi apagada, e isso não volta. O disco inteiro ainda não foi zerado: comece o completo de novo.");
                    if (erase.Stopped)
                        throw new AppException($"Você parou. Já tinham sido zerados {100.0 * erase.Erased / erase.Size:0.#}% do disco e a tabela de partições. " + (canResume ? "Dá pra continuar daqui depois, em Zerar disco." : "O que foi apagado não volta."));
                    if (key is not null) _erases.Delete(key);
                    var report = await Analyzer.RunAsync(id, Send, ct);
                    report.Erase = erase;
                    Judge(report, heat);
                    if (erase.Quick) report.Notes.Insert(0, erase.ZeroPercent switch
                    {
                        _ when !erase.Passed => "O modo rápido falhou. Tente o completo.",
                        >= 100 => "Modo rápido: as partições sumiram e todos os pontos sorteados voltaram zerados. É amostra: só o completo confere o disco inteiro.",
                        var p => $"Modo rápido: as partições sumiram, mas {100 - p:0.#}% dos pontos sorteados ainda têm dado antigo, que pode ser recuperado. Pra apagar de verdade, use o completo."
                    });
                    else if (erase.Passed) report.Notes.Insert(0, $"Disco zerado em {erase.When:dd/MM/yyyy HH:mm}, com conferência {(erase.FullCheck ? "completa" : "por amostragem")} sem erro. Pra usar no PC, clique em Preparar disco.");
                    _reports[id] = report;
                    SaveAndSend(id, report);
                });
                if (_reports.TryGetValue(id, out var last)) SendResume(id, last);
                await SendDisksAsync();
                break;
            case "stability" when id is not null:
                var minutes = Math.Clamp(doc.RootElement.GetProperty("minutes").GetInt32(), 1, 60);
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco antes do teste de estabilidade.");
                    var disk = DiskDetector.Require(id) with { Kind = report.Disk.Kind };
                    var before = report.Smart?.CrcErrors is null ? null : await SmartReader.ReadAsync(disk, ct);
                    var (test, heat) = await WatchedAsync(id, disk, report, "writeProgress", (tick, rest) => StabilityTester.RunOnDisk(disk, minutes * 60, tick,
                        (index, state) => Send(new { type = "surface", id, index, total = 400, state, keep = true }), ct, rest), true);
                    if (before is not null && !test.Disconnected && await SmartReader.ReadAsync(disk, CancellationToken.None) is { } after && after.Serial == before.Serial)
                        test.CrcAdded = Math.Max(0, after.CrcErrors - before.CrcErrors ?? 0);
                    if (test.Stopped && test is { Failed: 0, Mismatches: 0, Hangs: 0, CrcAdded: 0 })
                        throw new AppException($"Você parou com {test.Ran / 60:0.#} min. Até ali, nenhum problema em {test.Reads:N0} leituras.");
                    report.Stability = test;
                    Judge(report, heat);
                    SaveAndSend(id, report);
                    // O disco sai da lista quando desconecta, então o aviso vai no topo da tela pra não se perder.
                    if (test.Disconnected) Send(new { type = "error", message = $"{report.Smart?.Model ?? disk.Model} desconectou aos {test.Ran / 60:0.#} min do teste de estabilidade. Troque o cabo, a porta ou o adaptador e repita." });
                });
                break;
            case "selfTest" when id is not null:
                var longTest = doc.RootElement.GetProperty("full").GetBoolean();
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco antes do autoteste.");
                    var disk = DiskDetector.Require(id);
                    var test = await SelfTester.RunAsync((options, c) => SmartReader.CommandAsync(disk.Number, report.Smart?.Adapter, options, c), longTest,
                        VerdictEngine.HeatLimit(report.Disk.Kind, report.Smart) + ThermalWatch.CriticalMargin, (pct, stage) => Send(new { type = "progress", id, pct, stage }), ct);
                    if (test.Passed is null) throw new AppException("O autoteste foi interrompido antes do fim, então não vale como resultado. Deixe o disco sem uso e tente de novo.");
                    if (await SmartReader.ReadAsync(disk, CancellationToken.None) is { } smart && smart.Serial == report.Smart?.Serial) report.Smart = smart;
                    report.SelfTest = test;
                    Judge(report, null);
                    SaveAndSend(id, report);
                });
                break;
            case "rescue" when id is not null:
                var targetId = doc.RootElement.GetProperty("target").GetString()!;
                var sure = doc.RootElement.GetProperty("confirmed").GetBoolean();
                var again = doc.RootElement.GetProperty("resume").GetBoolean();
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco ruim antes do resgate.");
                    if (!_reports.TryGetValue(targetId, out var goal)) throw new AppException("Analise o disco de destino antes, pra eu saber se ele está bom.");
                    if (goal.Verdict.Level == Level.Ruim) throw new AppException("O destino está em vermelho. Não vou salvar seus arquivos num disco que pode falhar.");
                    var (source, target) = (DiskDetector.Require(id) with { Kind = report.Disk.Kind }, DiskDetector.Require(targetId));
                    var key = HistoryStore.KeyOf(report);
                    var state = again && key is not null ? _rescues.Load(key) : null;
                    if (again && state is null) throw new AppException("Não achei onde esse resgate parou. Comece de novo.");
                    Rescuer.Check(source, target, sure, state);
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    if (!_running.TryAdd(targetId, stop)) throw new AppException("O disco de destino está ocupado com outro trabalho. Espere terminar.");
                    _found.TryRemove(targetId, out _);
                    try
                    {
                        // O que estava no destino vai sumir, então os pontos de parada dele não servem mais.
                        if (HistoryStore.KeyOf(goal) is { } goalKey) { _erases.Delete(goalKey); _rescues.Delete(goalKey); }
                        if (state is null) _rescues.DeleteTo(RescueState.TargetOf(target));
                        var canResume = false;
                        Action<RescueState>? save = key is null ? null : s =>
                        {
                            try { if (s.Next > 0) { _rescues.Save(key, s); canResume = true; } }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { canResume = false; }
                        };
                        var (rescue, heat) = await WatchedAsync(id, source, report, "writeProgress", (tick, rest) => Rescuer.RunOnDisks(source, target, sure, state, tick,
                            (index, cell) => Send(new { type = "surface", id, index, total = Rescuer.Cells, state = cell, keep = true }), stop.Token, save, rest), true);
                        if (rescue.Stopped) throw new AppException($"Você parou o resgate com {100.0 * rescue.Copied / rescue.Size:0.##}% salvo. " + (canResume ? "Dá pra continuar daqui depois, em Resgatar. Até lá, não use o disco de destino."
                            : "Sem o serial do disco ruim, não dá pra continuar depois."));
                        if (key is not null) _rescues.Delete(key);
                        report.Rescue = rescue;
                        report.Notes.RemoveAll(n => n.StartsWith("Resgate"));
                        report.Notes.Insert(0, $"Resgate pro {rescue.TargetName}: {(rescue.Lost == 0 ? "copiei tudo" : $"copiei {Math.Floor(1e4 * rescue.Copied / rescue.Size) / 100:0.##}%, e {rescue.Lost / 1024:N0} KB não leram e ficaram em zeros")}. "
                            + (rescue.Wrong > 0 ? $"ATENÇÃO: {rescue.Wrong} de {rescue.Checked} pontos da cópia não bateram. Não confie nesse destino." : "Pra usar a cópia, desligue o PC, tire o disco ruim e deixe só o novo: com os dois ligados, o Windows pode confundir um com o outro."));
                        Judge(report, heat);
                        SaveAndSend(id, report);
                    }
                    catch (RescueLostException e) { Send(new { type = "error", message = e.Message }); throw new AppException(e.Message); }
                    finally { _running.TryRemove(targetId, out _); }
                });
                Send(new { type = "rescueEnd", id, target = targetId });
                if (_reports.TryGetValue(id, out var rescued)) SendResume(id, rescued);
                await SendDisksAsync();
                break;
            case "recoverOpen" when id is not null:
                await RunAsync(id, ct =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco antes de recuperar arquivos.");
                    using var source = new DiskSource(DiskDetector.Require(id), ct);
                    var last = -1;
                    var found = Recoverer.Open(source, report.Smart?.Model ?? report.Disk.Model, report.Verdict.Level == Level.Ruim,
                        (pct, stage) => { if ((int)pct != last) Send(new { type = "progress", id, pct = last = (int)pct, stage }); }, ct);
                    _found[id] = found;
                    Send(new { type = "recovery", id, found.Diagnosis, files = found.Tree.Count - 1 });
                    return Task.CompletedTask;
                });
                break;
            case "recoverScan" when id is not null:
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report) || !_found.TryGetValue(id, out var found)) throw new AppException("Abra a recuperação de novo.");
                    var disk = DiskDetector.Require(id) with { Kind = report.Disk.Kind };
                    using var source = new DiskSource(disk, ct);
                    await WatchedAsync(id, disk, report, "writeProgress", (tick, rest) => Recoverer.Scan(source, found, tick,
                        (index, state) => Send(new { type = "surface", id, index, total = 400, state, keep = true }), ct, rest), true);
                    Send(new { type = "recovery", id, found.Diagnosis, files = found.Tree.Count - 1 });
                });
                break;
            case "recoverList" when id is not null && !_running.ContainsKey(id):
                if (!_found.TryGetValue(id, out var opened)) { Send(new { type = "recoverGone", id }); break; }
                var q = doc.RootElement;
                var type = q.GetProperty("kind").GetString();
                var (inside, text, gone, picked) = (q.GetProperty("folder").GetInt32(), q.GetProperty("search").GetString(), q.GetProperty("deleted").GetBoolean(), Chosen(q));
                if (inside < 0 || inside >= opened.Tree.Count) inside = 0;
                var (page, total, chosen) = await Task.Run(() => { var (items, n) = opened.Tree.List(inside, text, gone, 500, type); return (items, n, opened.Tree.Files(picked, gone)); });
                Send(new { type = "recoverList", id, folder = inside, total, path = opened.Tree.PathOf(inside).Select(n => new { n.Id, n.Name }),
                    items = page.Select(n => new { n.Id, n.Name, n.Folder, n.Deleted, n.Size, n.When, n.Blocked, over = opened.Tree.PathOf(n.Parent).Select(p => p.Id), where = string.IsNullOrWhiteSpace(text) && string.IsNullOrEmpty(type) ? null : string.Join(" \\ ", opened.Tree.PathOf(n.Parent).Skip(1).Select(p => p.Name)) }),
                    files = chosen.Count, size = chosen.Where(f => f.Blocked is null).Sum(f => f.Size) });
                break;
            case "recoverAll" when id is not null && !_running.ContainsKey(id) && _found.TryGetValue(id, out var whole): // marcar tudo que o filtro mostra
                var a = doc.RootElement;
                var (at, find, old2, only) = (a.GetProperty("folder").GetInt32(), a.GetProperty("search").GetString(), a.GetProperty("deleted").GetBoolean(), a.GetProperty("kind").GetString());
                if (at < 0 || at >= whole.Tree.Count) break;
                Send(new { type = "recoverAll", id, ids = await Task.Run(() => whole.Tree.List(at, find, old2, int.MaxValue, only).Items.Where(n => !n.Folder && n.Blocked is null).Select(n => n.Id).ToList()) });
                break;
            case "recoverPeek" when id is not null: await PeekAsync(id, doc.RootElement.GetProperty("node").GetInt32()); break;
            case "recoverPick" when id is not null:
                using (var dialog = new FolderBrowserDialog { Description = "Onde salvar os arquivos recuperados", UseDescriptionForTitle = true, ShowNewFolderButton = true })
                    if (dialog.ShowDialog(this) == DialogResult.OK)
                        try { Recoverer.CheckFolder(DiskDetector.Require(id), dialog.SelectedPath); _saveTo = dialog.SelectedPath; Send(new { type = "recoverFolder", id, path = _saveTo }); }
                        catch (AppException e) { Send(new { type = "recoverFolder", id, error = e.Message }); }
                break;
            case "recoverSave" when id is not null:
                var (wanted, withDeleted) = (Chosen(doc.RootElement), doc.RootElement.GetProperty("deleted").GetBoolean());
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report) || !_found.TryGetValue(id, out var found)) throw new AppException("Abra a recuperação de novo.");
                    if (_saveTo is not { } to) throw new AppException("Escolha a pasta onde salvar.");
                    var disk = DiskDetector.Require(id) with { Kind = report.Disk.Kind };
                    Recoverer.CheckFolder(disk, to); // confere de novo: a letra pode ter mudado de disco
                    using var source = new DiskSource(disk, ct);
                    var folder = Path.Combine(to, Recoverer.SafeName($"Recuperados {report.Smart?.Model ?? disk.Model} {DateTime.Now:yyyy-MM-dd HH-mm-ss}"));
                    var (saved, _) = await WatchedAsync(id, disk, report, "writeProgress", (tick, rest) => Recoverer.Save(source, found.Tree, found.Tree.Files(wanted, withDeleted), folder, tick, ct, rest), true);
                    _lastPdf = saved.Summary;
                    Send(new { type = "recoverSaved", id, saved });
                    Send(new { type = "pdf", path = saved.Summary, printed = $"{saved.Saved:N0} arquivos recuperados em {folder}." });
                });
                break;
            case "pdf": await SavePdfAsync(doc.RootElement, id); break;
            case "labelSetup":
                var (paper, lastPrinter) = LoadLabelChoice();
                Send(new { type = "labelSetup", printers = await Task.Run(Printers), paper, printer = lastPrinter, disks = await Task.Run(_history.All), nicks = _nicks.All() });
                break;
            case "labels": await LabelsAsync(doc.RootElement); break;
            case "sound":
                try
                {
                    Directory.CreateDirectory(DataFolder);
                    if (doc.RootElement.GetProperty("on").GetBoolean()) File.Delete(MuteFile); else File.WriteAllText(MuteFile, "");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // vale só até fechar
                break;
            case "screenError": _lastError = "Erro na tela: " + doc.RootElement.GetProperty("text").GetString(); break;
            case "feedback":
                var about = id is null ? null : (await Task.Run(DiskDetector.List)).FirstOrDefault(d => d.Id == id);
                var says = doc.RootElement.TryGetProperty("says", out var opinion) ? opinion.GetString() : null;
                var (title, body) = Feedback.Build(Application.ProductVersion, about, id is null ? null : _reports.GetValueOrDefault(id), _lastError, says);
                Send(new { type = "feedback", title, body });
                break;
            case "sendFeedback":
                var url = Feedback.Url(doc.RootElement.GetProperty("title").GetString()!, doc.RootElement.GetProperty("body").GetString()!);
                Send(new { type = "feedbackSent", ok = url is not null && ShellOpen.Try(url) });
                break;
            case "copy": try { Clipboard.SetText(doc.RootElement.GetProperty("text").GetString()!); } catch (ExternalException) { } break;
            case "openPdf" when File.Exists(_lastPdf): ShellOpen.Try(_lastPdf!); break;
            case "showPdf" when File.Exists(_lastPdf): ShellOpen.Try("explorer.exe", $"/select,\"{_lastPdf}\""); break;
        }
    }

    /// <summary>Manda a foto pra tela, que decodifica na área isolada do navegador. Aqui, como administrador, ninguém abre a imagem.</summary>
    private async Task PeekAsync(string id, int node)
    {
        string? data = null;
        if (!_running.ContainsKey(id) && _found.TryGetValue(id, out var found) && node > 0 && node < found.Tree.Count)
        {
            using var stop = _peek = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                data = await Task.Run(() =>
                {
                    using var source = new DiskSource(DiskDetector.Require(id), stop.Token);
                    return Recoverer.Peek(source, found.Tree[node], 25 << 20, stop.Token) is { } b ? Convert.ToBase64String(b) : null;
                });
            }
            catch (Exception e) when (e is OperationCanceledException or AppException or Win32Exception or IOException) { } // sem prévia
            finally { _peek = null; }
        }
        Send(new { type = "recoverPeek", id, node, data });
    }

    private static List<int> Chosen(JsonElement message) => message.GetProperty("chosen").EnumerateArray().Select(x => x.GetInt32()).ToList();

    private async Task CheckUpdateAsync(bool asked)
    {
        try
        {
            _next = await Updates.CheckAsync(Version.Parse(Application.ProductVersion));
            if (_next is not null) Send(new { type = "update", state = "available", version = _next.Version.ToString(), _next.Notes, _next.Size, asked });
            else if (asked) Send(new { type = "update", state = "none" });
        }
        catch (Exception) { if (asked) Send(new { type = "update", state = "error", message = "Não consegui consultar o GitHub. Veja a internet e tente de novo." }); } // sozinho, falha calado
    }

    /// <summary>Baixa, confere, troca e abre a versão nova. Se ela não der sinal de vida, devolve a antiga.</summary>
    private async Task UpdateAsync()
    {
        if (_next is not { } next || _updating) return;
        _updating = true; // a partir daqui nenhum trabalho começa
        var app = AppContext.BaseDirectory;
        try
        {
            if (!_running.IsEmpty) throw new AppException("Tem um disco trabalhando. Espere terminar pra atualizar.");
            var last = -1;
            var fresh = await Task.Run(() => Updater.DownloadAsync(next, app, pct => { if ((int)pct != last) Send(new { type = "update", state = "progress", pct = last = (int)pct }); }));
            Send(new { type = "update", state = "opening" });
            var undo = await Task.Run(() => Updater.Swap(app, fresh));
            if (await OpensAsync(Path.Combine(app, Updater.Exe))) { Close(); return; }
            await Task.Run(undo);
            Process.Start(new ProcessStartInfo(Path.Combine(app, Updater.Exe), "--voltou"));
            Close();
        }
        catch (Exception e)
        {
            _updating = false;
            if (e is not AppException) _lastError = e.ToString();
            Send(new { type = "update", state = "error", message = e switch
            {
                AppException => e.Message,
                HttpRequestException or OperationCanceledException => "O download falhou. Nada foi trocado, tente de novo.",
                _ => "Não consegui atualizar, e a versão atual continua valendo: " + e.Message
            } });
        }
    }

    /// <summary>Abre a versão nova e espera a tela dela carregar.</summary>
    private static async Task<bool> OpensAsync(string exe)
    {
        var name = "PoolDiskAudit." + Guid.NewGuid().ToString("N");
        using var signal = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        Program.ReleaseSingle();
        Process? started = null;
        try
        {
            started = Process.Start(new ProcessStartInfo(exe, $"--atualizado {name} {Environment.ProcessId}"));
            if (started is null) return false;
            for (var i = 0; i < 200; i++)
            {
                if (await Task.Run(() => signal.WaitOne(200))) return true;
                if (started.HasExited) return false;
            }
        }
        catch (Win32Exception) { return false; }
        try { started.Kill(true); await started.WaitForExitAsync(); } catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
        return false;
    }

    /// <summary>Avisa a versão antiga que deu certo, espera ela sair e apaga as sobras.</summary>
    private void FinishUpdate()
    {
        if (_updated is { } from)
        {
            if (EventWaitHandle.TryOpenExisting(from.Signal, out var signal)) using (signal) signal.Set();
            try { using var old = Process.GetProcessById(from.OldPid); old.WaitForExit(20000); } catch (ArgumentException) { } // já saiu
        }
        if (!_updating) Updater.Clean(AppContext.BaseDirectory);
        Updater.TellWindows(AppContext.BaseDirectory, Application.ProductVersion);
    }

    /// <summary>Diz pra tela se tem um zeramento parado nesse disco.</summary>
    private void SendResume(string id, Report report)
    {
        var state = HistoryStore.KeyOf(report) is { } key ? _erases.Load(key) : null;
        if (state?.Size != report.Disk.Size) state = null;
        var rescue = HistoryStore.KeyOf(report) is { } bad ? _rescues.Load(bad) : null;
        if (rescue?.Size != report.Disk.Size) rescue = null;
        Send(new { type = "resumeRescue", id, rescue = rescue is null ? null : new { Pct = rescue.SavedPct(), rescue.When, rescue.Target, rescue.TargetName } });
        Send(new { type = "resume", id, resume = state is null ? null : new { state.Pct, state.When, state.FullCheck, state.Checking } });
    }

    /// <summary>Refaz o veredito com tudo que já foi testado. Se teve mais de um trabalho, vale o mais quente.</summary>
    private void Judge(Report report, ThermalResult? heat)
    {
        if (heat is not null && (report.Thermal is null || heat.Max >= report.Thermal.Max)) report.Thermal = heat;
        DateTime? proven = null;
        try { proven = HistoryStore.Proven(HistoryStore.KeyOf(report) is { } key ? _history.Load(key) : [], report); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // sem histórico, só não tem a prova
        report.Verdict = VerdictEngine.Evaluate(report.Smart, report.Surface, report.Disk.Kind, report.Capacity, report.Erase, report.Thermal, proven, report.When, report.FullRead, report.Stability, report.SelfTest, report.Rescue);
    }

    /// <summary>Roda um trabalho longo acompanhando a temperatura. Se a leitura falhar, o trabalho segue igual.</summary>
    private async Task<(T, ThermalResult?)> WatchedAsync<T>(string id, DiskInfo disk, Report last, string type, Func<Action<Live>, HeatPause?, T> work, bool canPause)
    {
        var limit = VerdictEngine.HeatLimit(last.Disk.Kind, last.Smart);
        HeatPause? rest = null;
        rest = canPause ? new HeatPause(limit, on => Send(new { type = "pause", id, on, pauseAt = rest!.PauseAt, resumeAt = rest.ResumeAt })) : null;
        if (rest is not null) _rests[id] = rest;
        var watch = new ThermalWatch(limit, heat => { Send(new { type = "temp", id, heat }); rest?.See(heat.C); });
        var readable = last.Smart?.Temperature is not null;
        if (!readable) Send(new { type = "temp", id, heat = new Heat(null, 0, 0, HeatLevel.Normal, false, []) });
        try
        {
            var result = await Task.Factory.StartNew(() => work(live =>
            {
                // Só começa depois que o disco já está trabalhando, pra não atrapalhar o preparo.
                if (readable) watch.Start(ct => SmartReader.TemperatureAsync(disk.Number, last.Smart!.Adapter, ct), TimeSpan.FromSeconds(30));
                Send(new { type, id, live.Pct, live });
            }, rest), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var heated = await watch.StopAsync();
            if (heated is not null && rest is not null) (heated.Pauses, heated.PausedSeconds) = (rest.Pauses, rest.Seconds);
            return (result, heated);
        }
        finally { _rests.TryRemove(id, out _); await watch.StopAsync(); }
    }

    /// <summary>Guarda no histórico e manda pra tela já com a comparação. Se não der pra salvar, o resultado aparece do mesmo jeito.</summary>
    private void SaveAndSend(string id, Report report)
    {
        string? warning = null;
        var (changes, rows) = (new List<Reason>(), new List<HistoryRow>());
        try { _history.Save(report); (changes, rows) = Past(report); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { warning = "Não consegui salvar no histórico: " + e.Message; }
        Send(new { type = "result", id, report, changes, rows, warning });
    }

    /// <summary>O que já se sabia desse disco até a data da análise.</summary>
    private (List<Reason>, List<HistoryRow>) Past(Report report)
    {
        if (HistoryStore.KeyOf(report) is not { } key) return ([], []);
        var list = _history.Load(key).Where(r => r.When <= report.When).ToList();
        var before = list.LastOrDefault(r => r.When < report.When);
        return (before is null ? [] : HistoryStore.Compare(before, report), HistoryStore.Rows(list));
    }

    private Report? FindReport(JsonElement item)
    {
        if (item.TryGetProperty("id", out var id) && id.GetString() is { } connected) return _reports.GetValueOrDefault(connected);
        var when = item.GetProperty("when").GetDateTime();
        return item.GetProperty("key").GetString() is { } key ? _history.Load(key).FirstOrDefault(r => r.When == when) : null;
    }

    private static string[] Printers()
    {
        try { return [.. System.Drawing.Printing.PrinterSettings.InstalledPrinters.Cast<string>().Order()]; }
        catch (Win32Exception) { return []; } // serviço de impressão desligado
    }

    private static readonly string LabelFile = Path.Combine(DataFolder, "etiqueta.json");
    private static (string Paper, string Printer) LoadLabelChoice()
    {
        try { return JsonSerializer.Deserialize<string[]>(File.ReadAllText(LabelFile)) is [var paper, var printer] ? (paper, printer) : ("rolo", ""); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return ("rolo", ""); }
    }

    private async Task LabelsAsync(JsonElement message)
    {
        try
        {
            if (_env is null) return;
            var copies = Math.Clamp(message.GetProperty("copies").GetInt32(), 1, 50);
            var paper = message.GetProperty("paper").GetString() == "a4" ? "a4" : "rolo";
            var printer = message.GetProperty("printer").GetString() ?? "";
            var nicks = _nicks.All();
            var labels = new List<LabelItem>();
            foreach (var item in message.GetProperty("items").EnumerateArray())
            {
                var report = FindReport(item) ?? throw new AppException("Não achei uma das análises. Abra a janela de etiquetas de novo.");
                var nick = HistoryStore.KeyOf(report) is { } key ? nicks.GetValueOrDefault(key) : null;
                labels.AddRange(Enumerable.Repeat(new LabelItem(report, nick, LabelQr.Matrix(LabelQr.Text(report, nick))), copies));
            }
            if (labels.Count is 0 or > 500) throw new AppException("Escolha de 1 a 500 etiquetas por vez.");
            try { File.WriteAllText(LabelFile, JsonSerializer.Serialize(new[] { paper, printer })); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // só não lembra a escolha
            var path = await PdfReport.LabelsAsync(_env, Handle, Host, WebFolder, Path.Combine(DataFolder, "Relatorios"), labels, paper == "a4", printer.Length == 0 ? null : printer);
            if (path is not null) _lastPdf = path;
            Send(new { type = "pdf", path, printed = path is null ? $"{(labels.Count == 1 ? "1 etiqueta enviada" : labels.Count + " etiquetas enviadas")} pra {printer}." : null });
        }
        catch (AppException e) { Send(new { type = "pdf", error = e.Message }); }
        catch (Exception e) { _lastError = e.ToString(); Send(new { type = "pdf", error = "Não consegui fazer as etiquetas: " + e.Message }); }
    }

    private async Task SavePdfAsync(JsonElement message, string? id)
    {
        try
        {
            var report = FindReport(message);
            if (report is null || _env is null) throw new AppException("Não achei essa análise pra gerar o PDF.");
            var (changes, rows) = Past(report);
            _lastPdf = await PdfReport.SaveAsync(_env, Handle, Host, WebFolder, Path.Combine(DataFolder, "Relatorios"), report, changes, rows, Application.ProductVersion,
                HistoryStore.KeyOf(report) is { } nickOf ? _nicks.All().GetValueOrDefault(nickOf) : null);
            Send(new { type = "pdf", path = _lastPdf });
        }
        catch (AppException e) { Send(new { type = "pdf", error = e.Message }); }
        catch (Exception e) { _lastError = e.ToString(); Send(new { type = "pdf", error = "Não consegui gerar o PDF: " + e.Message }); }
    }

    /// <summary>Uma tarefa por disco; discos diferentes rodam juntos.</summary>
    private async Task RunAsync(string id, Func<CancellationToken, Task> work)
    {
        using var source = new CancellationTokenSource();
        if (!_running.TryAdd(id, source)) return;
        try { _peek?.Cancel(); } catch (ObjectDisposedException) { } // solta o disco pro trabalho novo
        if (_updating)
        {
            _running.TryRemove(id, out _);
            Send(new { type = "error", id, message = "O app está se atualizando. Espere ele abrir de novo." });
            return;
        }
        _ = SetThreadExecutionState(0x80000001); // não deixa o PC dormir no meio do teste
        try { await Task.Run(() => work(source.Token)); }
        catch (OperationCanceledException) { Send(new { type = "canceled", id }); }
        catch (AppException e) { _lastError = e.Message; Send(new { type = "error", id, message = e.Message }); }
        catch (Exception e) { Unexpected(e, id); }
        finally { _running.TryRemove(id, out _); if (_running.IsEmpty) _ = SetThreadExecutionState(0x80000000); }
    }

    private void Unexpected(Exception e, string? id)
    {
        _lastError = e.ToString();
        Send(new { type = "error", id, unexpected = true, message = "Deu um erro inesperado: " + e.Message });
    }

    private async Task SendDisksAsync()
    {
        var disks = await Task.Run(DiskDetector.List);
        foreach (var gone in _found.Keys.Except(disks.Select(d => d.Id)).ToList()) if (!_running.ContainsKey(gone)) _found.TryRemove(gone, out _);
        foreach (var gone in _keys.Keys.Except(disks.Select(d => d.Id)).ToList()) _keys.TryRemove(gone, out _); // no mesmo adaptador pode entrar outro disco
        Send(new { type = "disks", disks });
        SendNicks();
        _ = Task.Run(() => IdentifyAsync(disks));
    }

    private string? KeyOf(string id) => _keys.TryGetValue(id, out var key) ? key : _reports.TryGetValue(id, out var r) ? HistoryStore.KeyOf(r) : null;

    private void SendNicks()
    {
        try
        {
            var all = _nicks.All();
            Send(new { type = "nicks", nicks = _keys.Where(k => all.ContainsKey(k.Value)).ToDictionary(k => k.Key, k => all[k.Value]) });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // sem apelido, o app segue igual
    }

    private async Task SendHistoryAsync() => Send(new { type = "history", disks = await Task.Run(_history.All), nicks = _nicks.All() });

    /// <summary>Reconhece os discos com apelido assim que são ligados. Sem nenhum apelido salvo, nem consulta os discos.</summary>
    private async Task IdentifyAsync(List<DiskInfo> disks)
    {
        await _identifying.WaitAsync();
        try
        {
            if (_nicks.All().Count == 0) return;
            foreach (var disk in disks)
            {
                if (_keys.ContainsKey(disk.Id) || _running.ContainsKey(disk.Id)) continue;
                var key = await SmartReader.IdentityAsync(disk, CancellationToken.None) ?? "";
                if (DiskDetector.List().Any(d => d.Id == disk.Id)) _keys.TryAdd(disk.Id, key); // pode ter saído no meio
            }
            SendNicks();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or AppException) { }
        finally { _identifying.Release(); }
    }

    private void Send(object message)
    {
        if (IsDisposed || !IsHandleCreated) return;
        var json = JsonSerializer.Serialize(message, AppJson.Options);
        try { BeginInvoke(() => { if (!IsDisposed) _web.CoreWebView2?.PostWebMessageAsJson(json); }); }
        catch (InvalidOperationException) { } // a janela fechou no meio
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == 0x0219) { _rescan.Stop(); _rescan.Start(); } // plugou ou tirou algum dispositivo
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        var dark = 1;
        _ = DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
