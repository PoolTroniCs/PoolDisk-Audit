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

    private static readonly string GuideFile = Path.Combine(DataFolder, "guia-visto");
    private static readonly string MuteFile = Path.Combine(DataFolder, "sem-som");
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(8, 10, 18) };
    private readonly System.Windows.Forms.Timer _rescan = new() { Interval = 1200 };
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new();
    private readonly ConcurrentDictionary<string, Report> _reports = new();
    private readonly HistoryStore _history = new(Path.Combine(DataFolder, "Historico"));
    private readonly EraseStore _erases = new(Path.Combine(DataFolder, "Zeramentos"));
    private readonly RescueStore _rescues = new(Path.Combine(DataFolder, "Resgates"));
    private readonly MoveStore _moves = new(Path.Combine(DataFolder, "Mudancas"));
    private readonly NickStore _nicks = new(Path.Combine(DataFolder, "apelidos.json"));
    private readonly ConcurrentDictionary<string, string> _keys = new(); // disco conectado -> serial do SMART, vazio se não deu pra ler
    private readonly ConcurrentDictionary<string, HeatPause> _rests = new();
    private readonly SemaphoreSlim _identifying = new(1, 1);
    private readonly ConcurrentDictionary<string, Recovery> _found = new();
    private string? _saveTo =
#if DEBUG
        Environment.GetEnvironmentVariable("POOLDISK_SALVAR");
#else
        null;
#endif
    private readonly CopyStore _copies = new(Path.Combine(DataFolder, "copias.json"));
    private readonly ConcurrentDictionary<string, DiskInfo> _imaging = new(); // continua na lista mesmo se cair no meio
    private string? _imageTo;
    private readonly ReadStore _reads = new(Path.Combine(DataFolder, "Leituras"));
    private readonly ScanStore _scans = new(Path.Combine(DataFolder, "Buscas"));
    private const string PreviewHost = "https://previa.pooldisk/";
    private (string Url, byte[] Pdf)? _preview;
    private readonly DropStore _drops = new(Path.Combine(DataFolder, "sumicos.json"));
    private readonly WatchStore _watchFile = new(Path.Combine(DataFolder, "vigia.json"));
    private readonly WatchState _watch;
    private readonly System.Windows.Forms.Timer _watchTimer = new();
    private readonly Tray _tray;
    private readonly EventWaitHandle _openSignal = new(false, EventResetMode.AutoReset, Program.OpenSignal);
    private bool _hidden, _exit, _looking, _toldHide;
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

    public MainForm((string, int)? updated = null, bool wentBack = false, bool hidden = false)
    {
        _watch = _watchFile.Load();
        _hidden = hidden && _watch.On;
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
        _tray = new(Icon, ShowWindow, () => _ = LookAsync(true), Exit) { Visible = _watch.On };
        _watchTimer.Tick += async (_, _) => { _watchTimer.Interval = (int)Watchman.Every.TotalMilliseconds; await LookAsync(false); };
        _watchTimer.Interval = 60_000; _watchTimer.Enabled = _watch.On;
        var wait = ThreadPool.RegisterWaitForSingleObject(_openSignal, (_, _) => { try { BeginInvoke(ShowWindow); } catch (InvalidOperationException) { } }, null, -1, false);
        FormClosing += (_, e) =>
        {
            if (_watch.On && !_exit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true; Hide();
                if (!_toldHide) _tray.Say("Continuo de olho nos discos", _running.IsEmpty ? "Estou perto do relógio. Pra fechar de vez, clique com o botão direito e escolha Sair." : "O trabalho continua rodando. Estou perto do relógio: clique pra abrir.", false);
                _toldHide = true; return;
            }
            // O Windows vai desligar com disco trabalhando: segura e mostra o motivo na tela de desligamento. Quem decide forçar é o usuário.
            if (!_exit && e.CloseReason == CloseReason.WindowsShutDown && (_updating || !_running.IsEmpty)) { ShutdownBlockReasonCreate(Handle, "Tem disco trabalhando. Desligar agora pode deixar uma gravação pela metade."); e.Cancel = true; return; }
            if (e.CloseReason == CloseReason.WindowsShutDown) ShutdownBlockReasonDestroy(Handle);
            // Fechar no meio de uma gravação estraga o disco: pergunta, manda parar e espera cada um terminar direito.
            if (!_exit && e.CloseReason is (CloseReason.UserClosing or CloseReason.TaskManagerClosing) && (_updating || !_running.IsEmpty)) { e.Cancel = true; _ = LeaveAsync(); return; }
            foreach (var c in _running.Values) c.Cancel();
            wait.Unregister(null); _watchTimer.Stop(); _tray.Dispose();
        };
    }

    /// <summary>Aberto pelo Windows, começa escondido e nem carrega a tela.</summary>
    protected override void SetVisibleCore(bool value)
    {
        if (_hidden && value) { if (!IsHandleCreated) CreateHandle(); value = false; }
        base.SetVisibleCore(value);
    }

    private void ShowWindow()
    {
        _hidden = false; Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    private void Exit()
    {
        if (_updating || !_running.IsEmpty) { _ = LeaveAsync(); return; }
        _exit = true; Close();
    }

    private bool _leaving;
    private async Task LeaveAsync()
    {
        if (_leaving) return;
        if (_updating) { MessageBox.Show("O app está se atualizando. Ele fecha e abre sozinho.", "PoolDisk Audit", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        _leaving = true;
        try
        {
            if (MessageBox.Show("Tem disco trabalhando. Se sair, eu paro o trabalho e espero o disco terminar o que está gravando.\n\nSair mesmo assim?", "PoolDisk Audit", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            Text = "PoolDisk Audit: parando os trabalhos, espere...";
            foreach (var c in _running.Values) try { c.Cancel(); } catch (ObjectDisposedException) { }
            while (true)
            {
                for (var i = 0; i < 300 && !_running.IsEmpty; i++) await Task.Delay(100);
                if (_running.IsEmpty) break;
                if (MessageBox.Show("O disco ainda não parou. Fechar à força pode deixar uma mudança pela metade.\n\nEsperar mais um pouco?", "PoolDisk Audit", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) break;
            }
            _exit = true; Close();
        }
        finally { _leaving = false; if (!IsDisposed) Text = "PoolDisk Audit"; }
    }

    /// <summary>O Vigia: olha a saúde de cada disco livre e avisa o que piorou.</summary>
    private async Task LookAsync(bool asked)
    {
        if (_looking || _updating) return;
        _looking = true;
        try
        {
            var seen = await Task.Run(async () =>
            {
                var list = new List<(DiskInfo Disk, SmartData Smart)>();
                foreach (var disk in DiskDetector.List())
                    if (!_running.ContainsKey(disk.Id) && await SmartReader.GlanceAsync(disk, CancellationToken.None) is { } smart) list.Add((disk, smart));
                return list;
            });
            var nicks = _nicks.All(); var alerts = new List<WatchAlert>();
            foreach (var (disk, smart) in seen)
                if (HistoryStore.KeyOf(smart.Model, smart.Serial) is { } key) alerts.AddRange(Watchman.Look(_watch, key, nicks.GetValueOrDefault(key) ?? smart.Model ?? disk.Model, disk, smart, DateTime.Now));
            _watch.Last = DateTime.Now; _watchFile.Save(_watch);
            if (alerts.Count > 0) _tray.Say($"{alerts[0].Disk}: {alerts[0].Title}", alerts[0].Text + (alerts.Count > 1 ? $" E mais {alerts.Count - 1} avisos no app." : ""), true);
            else if (asked && !Visible) _tray.Say("Nada piorou", $"Olhei {seen.Count} {(seen.Count == 1 ? "disco" : "discos")} agora.", false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or AppException) { _lastError = e.ToString(); }
        finally { _looking = false; }
        SendWatch();
    }

    private void SendWatch(string? error = null) => Send(new { type = "watch", _watch.On, _watch.Last, _watch.Alerts, disks = _watch.Seen.Count, boot = BootTask.Exists, canBoot = BootTask.Allowed, error });

    private void SetWatch(bool on, bool boot)
    {
        try
        {
            _watch.On = on; _watchFile.Save(_watch);
            _tray.Visible = on; _watchTimer.Enabled = on;
            if (BootTask.Exists != (on && boot)) BootTask.Set(on && boot);
            SendWatch();
            if (on) _ = LookAsync(false);
        }
        catch (AppException e) { SendWatch(e.Message); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SendWatch("Não consegui guardar a escolha: " + e.Message); }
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
            _exit = true;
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
        core.FrameNavigationStarting += (_, e) => e.Cancel = e.Uri.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !e.Uri.StartsWith(PreviewHost, StringComparison.OrdinalIgnoreCase) || e.Uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        // Prévia de PDF: sai da memória, num endereço à parte, e só o leitor isolado do navegador abre.
        core.Settings.HiddenPdfToolbarItems = CoreWebView2PdfToolbarItems.Save | CoreWebView2PdfToolbarItems.SaveAs | CoreWebView2PdfToolbarItems.Print | CoreWebView2PdfToolbarItems.MoreSettings | CoreWebView2PdfToolbarItems.FullScreen;
        core.AddWebResourceRequestedFilter(PreviewHost + "*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) => e.Response = _preview is { } p && e.Request.Uri == p.Url
            ? _env.CreateWebResourceResponse(new MemoryStream(p.Pdf), 200, "OK", "Content-Type: application/pdf\nCache-Control: no-store") : _env.CreateWebResourceResponse(null, 404, "Not Found", "");
        core.WebMessageReceived += async (_, e) => await HandleAsync(e.WebMessageAsJson);
        core.SetVirtualHostNameToFolderMapping("app.pooldisk", WebFolder, CoreWebView2HostResourceAccessKind.Deny);
        core.ProcessFailed += (_, e) =>
        {
            _lastError = $"A tela parou: {e.ProcessFailedKind}, {e.Reason}";
            // O trabalho nos discos não depende da tela: ela volta e mostra o que ainda está rodando.
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited) { _reloaded = true; core.Reload(); }
            else if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
                MessageBox.Show(_running.IsEmpty ? "A tela do app parou de funcionar. Feche e abra ele de novo." : "A tela do app parou de funcionar, mas o disco continua trabalhando. Se fechar o app, eu paro o trabalho com segurança antes.", "PoolDisk Audit", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        };
        core.Navigate(Host + "index.html");
    }

    private bool _reloaded;
    private async Task HandleAsync(string message)
    {
        using var doc = JsonDocument.Parse(message);
        var command = doc.RootElement.GetProperty("cmd").GetString();
        var id = doc.RootElement.TryGetProperty("id", out var v) ? v.GetString() : null;
        // Com uma partição no meio do caminho, o disco parece vazio ali. Nada pode gravar nele até terminar.
        if (command is "prepare" or "revive" or "flash" or "fixFlash" or "capacity" or "erase" or "audit" or "quick" or "rescue" or "clone" or "kit" or "lostBack" or "iso" or "winMove" or "alienIn" or "alienChange")
            foreach (var one in new[] { command == "rescue" ? null : id, doc.RootElement.TryGetProperty("target", out var aim) ? aim.GetString() : null })
                if (one is not null && await Task.Run(() => DiskDetector.List().Find(d => d.Id == one)) is { } half && _moves.Has(RescueState.TargetOf(half)) && await Task.Run(() => _moves.Pending(half, Partitions.Read(half))) is not null)
                { Send(new { type = "error", id, message = $"O {half.Model} tem uma partição no meio da mudança. Termine na aba Partições antes." }); return; }
        switch (command)
        {
            case "ready":
                using (var user = WindowsIdentity.GetCurrent())
                    Send(new { type = "hello", version = Application.ProductVersion, first = FirstTime(), seen = SeenVersion(), sound = !File.Exists(MuteFile), admin = new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator) });
                await SendDisksAsync();
                if (_reloaded) { _reloaded = false; foreach (var (known, r) in _reports) if (!_running.ContainsKey(known)) { var (changed, shown) = Past(r); Send(new { type = "result", id = known, report = r, changes = changed, rows = shown, quiet = true }); SendResume(known, r); } }
                _ = Task.Run(FinishUpdate);
                if (_wentBack) Send(new { type = "update", state = "error", message = "A versão nova não abriu direito, então voltei pra que estava funcionando." });
                SendWatch();
                await CheckUpdateAsync(false);
                break;
            case "checkUpdate": await CheckUpdateAsync(true); break;
            case "update": await UpdateAsync(); break;
            case "watchSet": SetWatch(doc.RootElement.GetProperty("on").GetBoolean(), doc.RootElement.GetProperty("boot").GetBoolean()); break;
            case "watchNow": await LookAsync(true); break;
            case "compareSetup": Send(new { type = "compareSetup", disks = await Task.Run(_history.All), nicks = _nicks.All() }); break;
            case "compare":
                if (FindReport(doc.RootElement.GetProperty("a")) is not { } one || FindReport(doc.RootElement.GetProperty("b")) is not { } two) { Send(new { type = "error", message = "Não achei uma das análises. Abra a comparação de novo." }); break; }
                var (nameA, nameB) = (NameOf(one), NameOf(two));
                if (nameA == nameB) (nameA, nameB) = (nameA + Tail(one), nameB + Tail(two));
                Send(new { type = "compare", nameA, nameB, result = DiskCompare.Run(one, two, nameA, nameB) });
                break;
            case "certificate": await CertificateAsync(id is not null ? _reports.TryGetValue(id, out var owner) ? HistoryStore.KeyOf(owner) : null : doc.RootElement.GetProperty("key").GetString()); break;
            case "leftover" when id is not null:
                var deep = doc.RootElement.GetProperty("full").GetBoolean();
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco antes de verificar os restos.");
                    var disk = DiskDetector.Require(id) with { Kind = report.Disk.Kind };
                    using var hold = OpenSource(disk, ct); var source = hold.Source;
                    var (left, _) = await WatchedAsync(id, disk, report, "writeProgress", (tick, rest) => Leftovers.Check(source, deep, tick,
                        (index, state) => Send(new { type = "surface", id, index, total = Carver.Cells, state, keep = true }), ct, rest), deep);
                    if (left.Stopped) throw new AppException($"Você parou em {100.0 * left.Read / (deep ? left.Size : (long)Leftovers.Points << 16):0}%. " + (left.Data > 0 ? "Até ali, tem dado no disco." : "Até ali, só zeros. Parado no meio, não vale como prova."));
                    report.Leftover = left;
                    report.Notes.RemoveAll(n => n.StartsWith("Restos"));
                    var told = left.Tell(); report.Notes.RemoveAll(n => n.StartsWith("Restos: ")); report.Notes.Insert(0, $"{told.Title}. {told.Text}");
                    SaveAndSend(id, report);
                });
                break;
            case "refresh":
                await SendDisksAsync(); string? found = null;
                if (!_running.IsEmpty) found = "Lista atualizada. Procuro disco novo nas portas quando os trabalhos terminarem.";
                else if (Environment.IsPrivilegedProcess)
                    try
                    {
                        var fresh = await HotSwap.SearchAsync(); await SendDisksAsync();
                        found = fresh.Count == 0 ? "Nenhum disco novo. Se ligou um agora, confira os cabos. Em porta SATA fixa, ele só aparece depois de reiniciar." : "Achei: " + string.Join(", ", fresh.Select(d => d.Model)) + ".";
                    }
                    catch (TimeoutException) { found = "O Windows demorou demais pra responder. Algum disco pode estar travando ele."; }
                Send(new { type = "searched", text = found ?? "Lista atualizada." });
                break;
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
                    if (HistoryStore.KeyOf(report) is null) report.Notes.Add(report.Disk.Flash ? "O serial desse pendrive parece repetido de fábrica, então não guardo o resultado no histórico, pra não misturar com outro. O PDF funciona normal." : "Sem o serial do SMART, essa análise não entra no histórico. O PDF funciona normal.");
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
                    (report.WriteMbps, var heat) = await WatchedAsync(id, disk, report, "writeProgress", (tick, _) => DiskTester.WriteSpeed(disk, tick, ct), false, CruiseWork.Gravacao);
                    Judge(report, heat);
                    SaveAndSend(id, report);
                });
                break;
            case "read" when id is not null:
                var goOnReading = doc.RootElement.TryGetProperty("resume", out var again1) && again1.GetBoolean();
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco antes do teste completo.");
                    var disk = DiskDetector.Require(id) with { Kind = report.Disk.Kind };
                    // Só guarda o ponto com o serial do SMART: sem ele, não dá pra ter certeza que é o mesmo disco.
                    var place = HistoryStore.KeyOf(report); var half = place is null || !goOnReading ? null : _reads.Load(place, disk.Size); var kept = false;
                    if (half is not null) Send(new Dictionary<string, object?> { ["type"] = "trace", ["id"] = id, ["lendo tudo"] = half.Trace });
                    Action<HalfRead>? hold = place is null ? null : x => { try { _reads.Save(place, x); kept = true; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { kept = false; } }; // o teste segue igual
                    var (read, heat) = await WatchedAsync(id, disk, report, "writeProgress", (tick, rest) => ReadTester.RunOnDisk(disk, tick,
                        (index, state) => Send(new { type = "surface", id, index, total = ReadTester.Cells, state }), ct, rest, half, hold), true, CruiseWork.Leitura);
                    if (!read.Stopped && place is not null) _reads.Delete(place);
                    SendResume(id, report);
                    // Parou sem achar nada: não prova nada, então não entra no resultado. Defeito achado sempre entra.
                    if (read is { Stopped: true, Bad: 0 }) throw new AppException($"Você parou em {100.0 * read.Read / read.Size:0.#}%. Até ali, nenhum setor com defeito.{(read.Pace?.Areas is { Count: > 0 } slowOnes ? $" Trechos lentos: {string.Join("; ", slowOnes.Take(5).Select(a => $"{a.From / 1e9:N0} a {a.To / 1e9:N0} GB ({a.Mbps:N0} MB/s)"))}." : "")}{(kept ? " Guardei o ponto: dá pra continuar daqui." : place is null ? " Sem o serial do disco, não dá pra continuar depois." : " Parou cedo demais pra guardar o ponto.")}");
                    report.FullRead = read;
                    Judge(report, heat);
                    SaveAndSend(id, report);
                });
                break;
            case "partLoad" when id is not null:
                try { var calm = await SettledAsync(id); var (here, table) = await Task.Run(() => { var x = DiskDetector.Require(id); return (x, Partitions.Read(x)); }); var half = !calm ? null : await Task.Run(() => _moves.Pending(here, table)); Send(new { type = "parts", id, layout = table, free = FreeLetters(), half }); _ = Task.Run(PartitionRunner.WarmAsync); }
                catch (AppException e) { Send(new { type = "parts", id, error = e.Message }); }
                break;
            case "partPlan" when id is not null:
                try
                {
                    var asked = Steps(doc); var stamp = doc.RootElement.GetProperty("stamp").GetString();
                    var frames = new List<DiskLayout>(); var drawn = await Task.Run(() => Partitions.Read(DiskDetector.Require(id)));
                    if (drawn.Stamp != stamp) { Send(new { type = "partPlan", id, changed = true, error = "As partições desse disco mudaram. Li de novo e limpei o plano." }); break; }
                    var lines = new List<string>(); var real = new List<PartStep>();
                    foreach (var step in asked) foreach (var each in step.Op == "pack" ? Partitions.Pack(drawn) : [step]) { real.Add(each); lines.Add(PartitionRunner.Say(each, drawn)); drawn = Partitions.Plan(drawn, each); frames.Add(drawn); }
                    Send(new { type = "partPlan", id, layout = drawn, steps = real, says = lines, frames });
                }
                catch (AppException e) { Send(new { type = "partPlan", id, error = e.Message }); }
                break;
            case "partMin" when id is not null:
                var partFrom = doc.RootElement.GetProperty("start").GetInt64();
                try
                {
                    var least = await Task.Run(async () => { var d = DiskDetector.Require(id); var p = Partitions.Read(d).Parts.Find(x => x.Start == partFrom) ?? throw new AppException("Não achei essa partição."); return await PartitionRunner.SmallestAsync(d, p); });
                    Send(new { type = "partMin", id, start = partFrom, min = least });
                }
                catch (AppException e) { Send(new { type = "partMin", id, start = partFrom, error = e.Message }); }
                break;
            case "partCheck" when id is not null:
                var (looked, repair) = (doc.RootElement.GetProperty("start").GetInt64(), doc.RootElement.GetProperty("fix").GetBoolean());
                await RunAsync(id, async _ =>
                {
                    var d = DiskDetector.Require(id); var p = Partitions.Read(d).Parts.Find(x => x.Start == looked) ?? throw new AppException("Não achei essa partição.");
                    if (repair && p.Guard is { } why) throw new AppException(why);
                    if (repair) Healthy(id);
                    var fine = await PartitionRunner.CheckAsync(d, p, repair); var name = PartitionRunner.Name(p);
                    Send(new { type = "parted", id, good = fine, start = looked, broken = !fine && !repair, text = fine ? repair ? $"{name}: verifiquei e consertei o que dava." : $"{name}: não achei erro nos arquivos." : repair ? $"{name}: o Windows não conseguiu consertar tudo. Copie o que é importante." : $"{name}: achei erro no sistema de arquivos." });
                });
                break;
            case "partApply" when id is not null:
                var (todo, seenStamp, yes) = (Steps(doc), doc.RootElement.GetProperty("stamp").GetString()!, doc.RootElement.GetProperty("confirmed").GetBoolean());
                await RunAsync(id, async ct =>
                {
                    Healthy(id); var d = DiskDetector.Require(id);
                    _found.TryRemove(id, out Recovery? _);
                    try
                    {
                        var n = await PartitionRunner.ApplyAsync(d, seenStamp, todo, yes, (i, text) =>
                        {
                            // O disco vai mudar: zeramento, teste ou resgate parado não pode mais continuar em cima dele.
                            if (i == 0) { _rescues.DeleteTo(RescueState.TargetOf(d)); if (_reports.TryGetValue(id, out var r) && HistoryStore.KeyOf(r) is { } key) { _erases.Delete(key); _scans.Delete(key); } }
                            Send(new { type = "progress", id, stage = text, step = i, pct = 100.0 * i / todo.Count });
                        }, ct, _moves, (i, l) => Send(new { type = "partLive", id, step = i, live = l, pct = (100.0 * i + l.Pct) / todo.Count }));
                        Send(new { type = "parted", id, good = true, text = n == 1 ? "Mudança pronta." : $"As {n} mudanças ficaram prontas." });
                    }
                    finally { await SendDisksAsync(); }
                });
                break;
            case "kits" when id is not null:
                try { var d0 = DiskDetector.Require(id); Send(new { type = "kits", id, list = DeviceKit.All.Select(k => new { k.Id, k.Group, k.Name, k.About, k.Steps, system = DeviceKit.SystemFor(k, d0.Size), why = DeviceKit.WhyNot(k, d0) }) }); }
                catch (AppException e) { Send(new { type = "error", id, message = e.Message }); }
                break;
            case "kit" when id is not null:
                var (kitId, kitName, kitSure) = (doc.RootElement.GetProperty("kit").GetString()!, doc.RootElement.GetProperty("name").GetString(), doc.RootElement.GetProperty("confirmed").GetBoolean());
                await RunAsync(id, async _ =>
                {
                    Healthy(id); var d = DiskDetector.Require(id); var kit = DeviceKit.Find(kitId); _reports.TryGetValue(id, out var r);
                    if (r?.Flash is { Fake: true }) throw new AppException("Esse pendrive é falso: ele perde arquivo. Use Formatar pendrive com problema, que aproveita só a parte boa.");
                    if (DeviceKit.WhyNot(kit, d) is { } not) throw new AppException(not); Eraser.Check(d, kitSure);
                    _found.TryRemove(id, out Recovery? _); _rescues.DeleteTo(RescueState.TargetOf(d)); if (r is not null && HistoryStore.KeyOf(r) is { } key) { _erases.Delete(key); _scans.Delete(key); }
                    try
                    {
                        var letter = await DeviceKit.RunAsync(d, kit, kitName, kitSure, (stage, pct) => Send(new { type = "progress", id, stage, pct }));
                        Send(new { type = "kitDone", id, kit.Name, kit.Steps, letter });
                    }
                    finally { await SendDisksAsync(); }
                });
                break;
            case "alienFind" when id is not null:
                try { await IdleAsync(id); var (spots, plain) = await Task.Run(() => { var where = DiskDetector.Require(id); return (Explorer.Find(where, AlienFolder), Explorer.Plain(Partitions.Read(where))); }); Send(new { type = "alienSpots", id, spots, plain }); }
                catch (AppException e) { Send(new { type = "alienSpots", id, error = e.Message }); }
                catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { Send(new { type = "alienSpots", id, error = "Não consegui ler o disco: " + e.Message }); }
                break;
            case "alienList" when id is not null:
                var peekAt = AlienAt(doc);
                try
                {
                    await IdleAsync(id); var seen = await Task.Run(() => Explorer.Use(DiskDetector.Require(id), peekAt.Start, peekAt.Length, peekAt.Inside, false, AlienFolder, v => (Items: v.List(peekAt.Path), v.ReadOnly)));
                    Send(new { type = "alienList", id, start = peekAt.Start, path = peekAt.Path, items = seen.Items, readOnly = DiskDetector.Require(id).IsSystem ? "fica no disco do Windows." : seen.ReadOnly });
                }
                catch (AppException e) { Send(new { type = "alienList", id, error = e.Message }); }
                catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { Send(new { type = "alienList", id, error = "Não consegui ler o disco: " + e.Message }); }
                break;
            case "alienChange" when id is not null:
                var fixAt = AlienAt(doc); var (alienOp, alienName, alienNames, alienSure) = (doc.RootElement.GetProperty("op").GetString()!, doc.RootElement.GetProperty("name").GetString() ?? "", doc.RootElement.GetProperty("names").Deserialize<List<string>>() ?? [], doc.RootElement.GetProperty("confirmed").GetBoolean());
                await RunAsync(id, async ct =>
                {
                    try
                    {
                        Healthy(id); if (!alienSure) throw new AppException("Faltou confirmar.");
                        var text = await Task.Run(() => Explorer.Use(DiskDetector.Require(id), fixAt.Start, fixAt.Length, fixAt.Inside, true, AlienFolder, v =>
                        {
                            if (v.ReadOnly is { } only) throw new AppException(only);
                            switch (alienOp)
                            {
                                case "mkdir": v.MakeFolder(fixAt.Path, alienName); return "Pasta criada.";
                                case "rename": v.Rename(AlienVolume.Join(fixAt.Path, alienNames.Single()), alienName); return "Nome trocado.";
                                case "delete": var n = Explorer.Delete(v, fixAt.Path, alienNames, ct); return n == 1 ? "Apagado." : $"{n} itens apagados.";
                                default: throw new AppException("Não conheço essa mudança.");
                            }
                        }));
                        Send(new { type = "alienChanged", id, text });
                    }
                    catch (AppException e) { Send(new { type = "alienChanged", id, error = e.Message }); }
                    catch (Exception e) when (e is not OperationCanceledException) { _lastError = e.ToString(); Send(new { type = "alienChanged", id, error = "Deu um erro inesperado, e parei: " + e.Message }); }
                });
                break;
            case "alienTrust" when id is not null:
                var trustAt = AlienAt(doc);
                try { await IdleAsync(id); await Task.Run(() => Explorer.Trust(DiskDetector.Require(id), trustAt.Start, trustAt.Inside, AlienFolder)); Send(new { type = "alienChanged", id, text = "Certo, já dá pra gravar aqui." }); }
                catch (AppException e) { Send(new { type = "alienChanged", id, error = e.Message }); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception) { Send(new { type = "alienChanged", id, error = "Não consegui liberar: " + e.Message }); }
                break;
            case "alienOut" when id is not null:
                var outAt = AlienAt(doc); var outNames = doc.RootElement.GetProperty("names").Deserialize<List<string>>() ?? []; string? outTo = null;
#if DEBUG
                outTo = Environment.GetEnvironmentVariable("POOLDISK_SALVAR");
#endif
                if (outTo is null) { using var dialog = new FolderBrowserDialog { Description = "Onde guardar os arquivos", UseDescriptionForTitle = true, ShowNewFolderButton = true }; if (dialog.ShowDialog(this) != DialogResult.OK) break; outTo = dialog.SelectedPath; }
                Send(new { type = "alienCarry", id, @out = true });
                await RunAsync(id, async ct =>
                {
                    var d = DiskDetector.Require(id); Recoverer.CheckFolder(d, outTo);
                    var r = await Task.Factory.StartNew(() => Explorer.Use(d, outAt.Start, outAt.Length, outAt.Inside, false, AlienFolder, v => Explorer.Out(v, outAt.Path, outNames, outTo, l => Send(new { type = "partLive", id, live = l, pct = l.Pct }), ct)), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    Send(new { type = "alienDone", id, r.Problems, text = $"{(r.Stopped ? "Você parou. " : "")}{(r.Files == 1 ? "1 arquivo copiado" : $"{r.Files} arquivos copiados")} pra {r.Folder}." });
                });
                break;
            case "alienIn" when id is not null:
                var inAt = AlienAt(doc); var inPaths = Array.Empty<string>();
                if (doc.RootElement.GetProperty("folder").GetBoolean()) { using var dialog = new FolderBrowserDialog { Description = "Qual pasta trazer", UseDescriptionForTitle = true, Multiselect = true }; if (dialog.ShowDialog(this) == DialogResult.OK) inPaths = dialog.SelectedPaths; }
                else { using var dialog = new OpenFileDialog { Title = "Quais arquivos trazer", Multiselect = true, CheckFileExists = true }; if (dialog.ShowDialog(this) == DialogResult.OK) inPaths = dialog.FileNames; }
                if (inPaths.Length == 0) break;
                Send(new { type = "alienCarry", id, @out = false });
                await RunAsync(id, async ct =>
                {
                    Healthy(id); var d = DiskDetector.Require(id);
                    var r = await Task.Factory.StartNew(() => Explorer.Use(d, inAt.Start, inAt.Length, inAt.Inside, true, AlienFolder, v => Explorer.In(v, inAt.Path, inPaths, l => Send(new { type = "partLive", id, live = l, pct = l.Pct }), ct)), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    Send(new { type = "alienDone", id, r.Problems, text = $"{(r.Stopped ? "Você parou. " : "")}{(r.Files == 1 ? "1 arquivo entrou" : $"{r.Files} arquivos entraram")} no disco." });
                });
                break;
            case "isoPick" when id is not null:
                using (var dialog = new OpenFileDialog { Title = "Imagem do Windows ou do Linux", Filter = "Imagem de instalação|*.iso;*.img|Todos os arquivos|*.*", CheckFileExists = true })
                    if (dialog.ShowDialog(this) == DialogResult.OK)
                        try { var info = BootStick.Probe(dialog.FileName); if (BootStick.WhyNot(info, DiskDetector.Require(id)) is { } bad) throw new AppException(bad); _iso = info; Send(new { type = "iso", id, iso = new { info.Name, info.Size, info.Kind } }); }
                        catch (AppException e) { _iso = null; Send(new { type = "iso", id, error = e.Message }); }
                break;
            case "iso" when id is not null:
                var isoSure = doc.RootElement.GetProperty("confirmed").GetBoolean(); var isoFile = _iso;
                await RunAsync(id, async ct =>
                {
                    Healthy(id); var d = DiskDetector.Require(id); if (isoFile is null) throw new AppException("Escolha a imagem de novo."); _reports.TryGetValue(id, out var r);
                    if (r?.Flash is { Fake: true }) throw new AppException("Esse pendrive é falso: ele perde arquivo, e a instalação ia falhar.");
                    Eraser.Check(d, isoSure); if (BootStick.WhyNot(isoFile, d) is { } cannotBoot) throw new AppException(cannotBoot); // recusa antes de esquecer os pontos de parada
                    _found.TryRemove(id, out Recovery? _); _rescues.DeleteTo(RescueState.TargetOf(d)); if (r is not null && HistoryStore.KeyOf(r) is { } key) { _erases.Delete(key); _scans.Delete(key); }
                    try
                    {
                        var letter = await BootStick.RunAsync(isoFile, d, isoSure, l => Send(new { type = "partLive", id, live = l, pct = l.Pct }), ct);
                        Send(new { type = "kitDone", id, name = "Instalar " + isoFile.Name, letter, steps = new[] { "Deixe ele espetado no PC que vai receber a instalação e reinicie.", "Aperte F12, F11, F8 ou Esc assim que ligar, até abrir a lista de onde iniciar. A tecla muda de marca pra marca.", "Escolha o pendrive. Se aparecer duas vezes, prefira a que tem UEFI no nome.", "Na instalação, confira bem em qual disco vai instalar: ele pode ser apagado." } });
                    }
                    finally { await SendDisksAsync(); }
                });
                break;
            case "winSetup" when id is not null:
                try
                {
                    Send(await Task.Run(() =>
                    {
                        var d = DiskDetector.Require(id); var look = WindowsMover.See(d); if (look.Why is { } not) throw new AppException(not);
                        string? Bad(DiskInfo x) => _reports.TryGetValue(x.Id, out var r) && r.Verdict.Level == Level.Ruim ? "Está em vermelho" : _running.ContainsKey(x.Id) ? "Ocupado agora" : WindowsMover.WhyNot(d, look, x);
                        return (object)new { type = "winSetup", id, needs = look.Needs, spots = DiskDetector.List().Where(x => x.Number >= 0 && x.Id != id).Select(x => new { disk = x.Id, why = Bad(x) }).ToList() };
                    }));
                }
                catch (AppException e) { Send(new { type = "winSetup", id, error = e.Message }); }
                break;
            case "winMove" when id is not null:
                var (winTo, winSure) = (doc.RootElement.GetProperty("target").GetString()!, doc.RootElement.GetProperty("confirmed").GetBoolean());
                await RunAsync(id, async ct =>
                {
                    Healthy(id); if (_reports.TryGetValue(winTo, out var there) && there.Verdict.Level == Level.Ruim) throw new AppException("O destino está em vermelho. Não vou pôr o seu Windows num disco que pode falhar.");
                    var (from, to) = (DiskDetector.Require(id), DiskDetector.Require(winTo)); using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    Hold(winTo, id, "Recebendo o Windows", stop);
                    try
                    {
                        Eraser.Check(to, winSure); if (await Task.Run(() => WindowsMover.WhyNot(from, WindowsMover.See(from), to)) is { } cannotMove) throw new AppException(cannotMove); // recusa antes de esquecer os pontos de parada
                        _found.TryRemove(winTo, out Recovery? _); _rescues.DeleteTo(RescueState.TargetOf(to)); if (there is not null && HistoryStore.KeyOf(there) is { } key) { _erases.Delete(key); _scans.Delete(key); _reads.Delete(key); }
                        await WindowsMover.RunAsync(from, to, winSure, l => Send(new { type = "partLive", id, live = l, pct = l.Pct }), stop.Token);
                        Send(new { type = "kitDone", id, name = $"O Windows também está no {to.Model}", letter = "", steps = new[] { "Desligue o PC e tire o disco antigo. Com os dois ligados, o Windows pode confundir um com o outro.", "Ligue só com o disco novo. Se não iniciar sozinho, escolha ele na lista de início (F12, F11, F8 ou Esc).", "Confira seus programas e arquivos. Guarde o disco antigo sem mexer por uns dias, até ter certeza.", "A partição de recuperação do Windows não vai junto. Se precisar dela, use um pendrive de instalação." } });
                    }
                    finally { Free(winTo); await SendDisksAsync(); }
                });
                break;
            case "lostScan" when id is not null:
                var lostWhole = doc.RootElement.GetProperty("whole").GetBoolean();
                await RunAsync(id, async ct =>
                {
                    Healthy(id); var d = DiskDetector.Require(id); var layout = Partitions.Read(d);
                    if (d.IsSystem) throw new AppException("No disco do Windows eu não mexo na tabela.");
                    var list = await Task.Factory.StartNew(() => { using var io = new RawBlocks(d, false); return LostParts.Scan(io, layout, lostWhole, l => Send(new { type = "partLive", id, live = l, pct = l.Pct }), ct); }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    Send(new { type = "lost", id, list, whole = lostWhole, stopped = ct.IsCancellationRequested });
                });
                break;
            case "lostBack" when id is not null:
                var backs = doc.RootElement.GetProperty("list").Deserialize<List<Lost>>(AppJson.Options) ?? [];
                await RunAsync(id, async _ =>
                {
                    Healthy(id); var d = DiskDetector.Require(id);
                    try
                    {
                        _found.TryRemove(id, out Recovery? _); await Task.Run(() => LostParts.Restore(d, backs)); var shut = 0;
                        foreach (var x in backs) try { await PartitionRunner.SettleAsync(d, x.Start, ""); } catch (AppException) { shut++; }
                        Send(new { type = "parted", id, good = shut == 0, text = shut > 0 ? "Pus de volta na tabela, mas o Windows não abriu todas. Os arquivos podem estar estragados: use Recuperar arquivos." : backs.Count == 1 ? "Partição de volta. Abra ela e confira os arquivos." : $"{backs.Count} partições de volta. Abra e confira os arquivos." });
                    }
                    finally { await SendDisksAsync(); }
                });
                break;
            case "partResume" when id is not null:
                var undo = doc.RootElement.GetProperty("back").GetBoolean();
                await RunAsync(id, async ct =>
                {
                    var d = DiskDetector.Require(id);
                    try
                    {
                        var text = await PartitionRunner.ResumeAsync(d, _moves, undo, (_, stage) => Send(new { type = "progress", id, stage, pct = 0 }), (_, l) => Send(new { type = "partLive", id, live = l, pct = l.Pct }), ct);
                        Send(new { type = "parted", id, good = true, text });
                    }
                    finally { await SendDisksAsync(); }
                });
                break;
            case "partDrop" when id is not null && !_running.ContainsKey(id) && doc.RootElement.GetProperty("confirmed").GetBoolean():
                try { _moves.Delete(RescueState.TargetOf(DiskDetector.Require(id))); Send(new { type = "parted", id, good = false, text = "Desisti daquela mudança. O espaço dela ficou livre." }); await SendDisksAsync(); }
                catch (AppException e) { Send(new { type = "error", id, message = e.Message }); }
                break;
            case "cloneSetup" when id is not null:
                try
                {
                    long? wantedPart = doc.RootElement.TryGetProperty("start", out var fromPart) ? fromPart.GetInt64() : null;
                    Send(await Task.Run(() =>
                    {
                        var d = DiskDetector.Require(id); var from = Partitions.Read(d); var others = DiskDetector.List().Where(x => x.Number >= 0).ToList();
                        var part = wantedPart is null ? null : from.Parts.Find(p => p.Start == wantedPart) ?? throw new AppException("Não achei essa partição.");
                        if (part is not null && Cloner.WhyNot(part) is { } not) throw new AppException(not);
                        string? Bad(DiskInfo x) => _reports.TryGetValue(x.Id, out var r) && r.Verdict.Level == Level.Ruim ? "Está em vermelho" : _running.ContainsKey(x.Id) && x.Id != id ? "Ocupado agora" : _moves.Has(RescueState.TargetOf(x)) ? "Tem uma mudança parada nele" : null;
                        var spots = new List<object>();
                        foreach (var x in others)
                        {
                            if (part is null) { if (x.Id != id) spots.Add(new { disk = x.Id, why = Cloner.WhyNot(d, from, x) ?? Bad(x) }); continue; }
                            DiskLayout there; try { there = Partitions.Read(x); } catch (AppException) { continue; }
                            var why = Bad(x) ?? (there.Style == "RAW" ? "Sem tabela: crie uma nele antes" : there.Extended ? "Usa partição estendida" : there.Style == "MBR" && there.Parts.Count >= 4 ? "MBR já com 4 partições" : null);
                            var fits = there.Gaps.Where(g => g.Length >= part.Length).ToList();
                            if (why is null && fits.Count == 0) why = "Sem espaço livre que caiba";
                            if (why is not null) spots.Add(new { disk = x.Id, why }); else foreach (var g in fits) spots.Add(new { disk = x.Id, start = g.Start, length = g.Length });
                        }
                        return (object)new { type = "cloneSetup", id, start = wantedPart, spots };
                    }));
                }
                catch (AppException e) { Send(new { type = "cloneSetup", id, error = e.Message }); }
                break;
            case "clone" when id is not null:
                var (cloneTo, sureClone) = (doc.RootElement.GetProperty("target").GetString()!, doc.RootElement.GetProperty("confirmed").GetBoolean());
                long? cloneStart = doc.RootElement.TryGetProperty("start", out var cs) ? cs.GetInt64() : null; var cloneAt = doc.RootElement.TryGetProperty("at", out var ca) ? ca.GetInt64() : 0; var swap = doc.RootElement.TryGetProperty("swap", out var sw) && sw.GetBoolean();
                await RunAsync(id, async ct =>
                {
                    Healthy(id); if (_reports.TryGetValue(cloneTo, out var there) && there.Verdict.Level == Level.Ruim) throw new AppException("O destino está em vermelho. Não vou pôr seus arquivos num disco que pode falhar.");
                    var (from, to) = (DiskDetector.Require(id), DiskDetector.Require(cloneTo));
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct); var other = cloneTo != id;
                    if (other) Hold(cloneTo, id, "Recebendo o clone", stop);
                    try
                    {
                        void Tick(Live l) => Send(new { type = "partLive", id, live = l, pct = l.Pct });
                        // Primeiro confere se o clone vai mesmo acontecer. Só então esquece o que dependia do conteúdo antigo do destino: um clone recusado não pode levar junto o ponto de parada de um resgate.
                        if (cloneStart is not null) { if (!sureClone) throw new AppException("Faltou confirmar."); if (Partitions.Read(from).Parts.Find(p => p.Start == cloneStart) is null) throw new AppException("Não achei essa partição."); }
                        else { Eraser.Check(to, sureClone); if (await Task.Run(() => Cloner.WhyNot(from, Partitions.Read(from), to)) is { } cannotClone) throw new AppException(cannotClone); }
                        _found.TryRemove(cloneTo, out Recovery? _); _rescues.DeleteTo(RescueState.TargetOf(to)); if (there is not null && HistoryStore.KeyOf(there) is { } key) { _erases.Delete(key); _scans.Delete(key); if (cloneStart is null) { _reads.Delete(key); _rescues.Delete(key); } }
                        Task<bool> Work(Func<bool> f) => Task.Factory.StartNew(f, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        if (cloneStart is { } start)
                        {
                            if (!sureClone) throw new AppException("Faltou confirmar.");
                            var part = Partitions.Read(from).Parts.Find(p => p.Start == start) ?? throw new AppException("Não achei essa partição.");
                            if (!await Work(() => Cloner.Partition(from, part, to, cloneAt, Tick, stop.Token))) throw new AppException("Você parou o clone. O original está igual, e o destino continua com o espaço livre.");
                            await PartitionRunner.SettleAsync(to, cloneAt, ""); if (swap) await PartitionRunner.SwapAsync(from, start, to, cloneAt); var made = Partitions.Read(to).Parts.Find(p => p.Start == cloneAt);
                            Send(new { type = "parted", id, good = true, text = $"Clone pronto e conferido: {PartitionRunner.Name(part)} também está em {made?.Letter}: no {to.Model}." });
                        }
                        else
                        {
                            if (!await Work(() => Cloner.Disk(from, to, sureClone, Tick, stop.Token))) throw new AppException("Você parou o clone. O original está igual. O destino ficou sem partição: dá pra clonar de novo ou criar uma tabela.");
                            var (closed, kept) = (0, 0);
                            foreach (var p in Partitions.Read(to).Parts.Where(p => p.Kind == "Dados").ToList())
                            {
                                try { await PartitionRunner.SettleAsync(to, p.Start, ""); } catch (AppException) { closed++; continue; } // formato que o Windows não abre fica sem letra
                                if (swap) try { await PartitionRunner.SwapAsync(from, p.Start, to, p.Start); } catch (AppException) { kept++; }
                            }
                            Send(new { type = "parted", id, good = true, text = $"Clone pronto e conferido. O {to.Model} tem as mesmas partições, {(!swap ? "com letras próprias" : kept == 0 ? "e ficou com as letras do original" : $"mas não consegui passar a letra de {kept}: troque na aba Partições")}.{(closed > 0 ? $" {closed} sem letra: o Windows não abriu." : "")} Se sobrou espaço, dá pra aumentar a última." });
                        }
                    }
                    finally { if (other) Free(cloneTo); await SendDisksAsync(); }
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
                    if (HistoryStore.KeyOf(report) is { } key) { _erases.Delete(key); _scans.Delete(key); } // com partição nova, não dá mais pra continuar o zeramento
                    await SendDisksAsync();
                    Send(new { type = "prepared", id, letter, system });
                });
                break;
            case "reviveSetup" when id is not null && !_running.ContainsKey(id) && _reports.TryGetValue(id, out var weak):
                string? no = null; DiskMap? map = null; var needsRead = false;
                try { var all = AllOf(weak); map = Reviver.MapOf(all, weak.Disk.Size); needsRead = Reviver.NeedsRead(all, weak.Disk.Size); var hard = DiskDetector.Require(id); if (needsRead && !hard.IsSystem && hard.Letters.Length == 0) throw new AppException("O último zeramento conferiu só uma amostra. Falta ler o disco inteiro pra achar todos os pontos. O Teste completo faz isso, e só lê."); needsRead = false; Reviver.Check(hard, weak.Smart, map); if (hard.Letters.Length > 0) throw new AppException("Esse disco tem partição. Zere de novo antes, no Completo, com a Conferência completa marcada."); }
                catch (AppException e) { no = e.Message; }
                Send(new { type = "reviveSetup", id, no, read = needsRead, erase = !needsRead && (map is null || no?.Contains("tem partição") == true), weak = map?.Weak.Count ?? 0, zones = map?.Zones.Select(z => new { from = z.From, to = z.To }) ?? [], scattered = map?.Scattered == true, when = map?.When });
                break;
            case "revive" when id is not null:
                var agreed = doc.RootElement.GetProperty("confirmed").GetBoolean();
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco antes.");
                    var disk = DiskDetector.Require(id); _found.TryRemove(id, out Recovery? stale);
                    (report.Revive, var letter) = await Reviver.RunAsync(disk, report.Disk.Kind, report.Smart, Reviver.MapOf(AllOf(report), report.Disk.Size), agreed, pct => Send(new { type = "progress", id, pct, stage = "Regravando os pontos ruins" }), ct);
                    _rescues.DeleteTo(RescueState.TargetOf(disk));
                    if (HistoryStore.KeyOf(report) is { } key) { _erases.Delete(key); _scans.Delete(key); _reads.Delete(key); }
                    Judge(report, null); SaveAndSend(id, report);
                    await SendDisksAsync();
                    Send(new { type = "prepared", id, letter = string.Join(": e ", letter.ToCharArray()), system = "NTFS" });
                });
                break;
            case "heard" when id is not null && _running.TryGetValue(id, out var listening):
                var clicking = doc.RootElement.GetProperty("yes").GetBoolean();
                _heard[id] = clicking; // entra no resultado quando o trabalho terminar
                if (clicking) listening.Cancel();
                break;
            case "history": await SendHistoryAsync(); break;
            case "flash" when id is not null:
                var (wholeFlash, flashSystem, flashName, flashSure) = (doc.RootElement.GetProperty("full").GetBoolean(), doc.RootElement.GetProperty("system").GetString()!, doc.RootElement.GetProperty("name").GetString(), doc.RootElement.GetProperty("confirmed").GetBoolean());
                await RunAsync(id, async ct =>
                {
                    var disk = StartFlash(id, flashSure, out var before);
                    before ??= new Report { Disk = disk, Verdict = new(Level.Desconhecido, null, "", "", null, null, []) };
                    var (flash, heat) = await WatchedAsync(id, disk, before, "writeProgress", (tick, _) => FlashTester.RunOnDisk(disk, wholeFlash, tick,
                        (index, state) => Send(new { type = "surface", id, index, total = FlashTester.Cells, state, keep = true }), ct), false);
                    if (flash.Stopped) throw new AppException("Você parou. O que tinha nele já foi apagado, e ele ficou sem formato: clique em Formatar pendrive com problema pra voltar a usar.");
                    var notes = new List<string>(); Report report;
                    if (flash.Passed)
                    {
                        // Um erro ao formatar não pode jogar fora o resultado do teste.
                        try
                        {
                            var letter = await FlashFormatter.RunAsync(disk, flashSystem, flashName, null, (stage, pct) => Send(new { type = "progress", id, stage, pct }));
                            notes.Add(letter.Length > 0 ? $"Testado e formatado em {flashSystem}, letra {letter}:." : $"Testado e formatado em {flashSystem}. O Windows ainda não deu uma letra: tire e ligue de novo.");
                        }
                        catch (AppException e) { notes.Add("Passou no teste, mas não consegui formatar: " + e.Message); }
                        report = await AfterAsync(id, disk, before, ct);
                    }
                    else report = new Report { Disk = DiskDetector.List().FirstOrDefault(d => d.Id == id) ?? disk, Smart = before.Smart, Verdict = before.Verdict, Notes = ["Ele ficou sem formato. " + (flash.Fake ? "Se quiser usar só a parte que funciona, clique em Formatar pendrive com problema." : "Não formatei, porque ele não é confiável.")] };
                    report.Flash = flash; report.WriteMbps = flash.WriteMbps > 0 ? flash.WriteMbps : null; report.Notes.InsertRange(0, notes);
                    Judge(report, heat); _reports[id] = report; _keys[id] = HistoryStore.KeyOf(report) ?? "";
                    SaveAndSend(id, report);
                });
                await SendDisksAsync();
                break;
            case "fixFlash" when id is not null:
                var (fixSystem, fixName, fixSure) = (doc.RootElement.GetProperty("system").GetString()!, doc.RootElement.GetProperty("name").GetString(), doc.RootElement.GetProperty("confirmed").GetBoolean());
                await RunAsync(id, async _ =>
                {
                    var disk = StartFlash(id, fixSure, out var report);
                    // Falso: só os 95% do começo que ele guarda de verdade. O resto perderia arquivo sem avisar.
                    long? use = report?.Flash is { Fake: true } fake ? fake.Real is > 64 << 20 and var real ? real / 100 * 95 : throw new AppException("Ele quase não guarda nada. Não compensa formatar.") : null;
                    var letter = await FlashFormatter.RunAsync(disk, fixSystem, fixName, use, (stage, pct) => Send(new { type = "progress", id, stage, pct }));
                    if (report is not null)
                    {
                        report.Disk = DiskDetector.Require(id) with { Kind = report.Disk.Kind }; report.Protected = null; Judge(report, null); SaveAndSend(id, report);
                    }
                    await SendDisksAsync();
                    Send(new { type = "prepared", id, letter, system = fixSystem, use });
                });
                break;
            case "out" when id is not null:
                var leaving = DiskDetector.Require(id); var stuck = await Task.Run(() => HotSwap.WhyNot(leaving));
                if (stuck is null && _running.Keys.Any(k => k != id)) stuck = "Tem outro disco trabalhando. Espere ele terminar, pra uma troca não atrapalhar o trabalho.";
                Send(new { type = "out", id, state = stuck is not null ? "never" : leaving.Flash || HotSwap.Removable(leaving.Number) ? "ready" : "maybe", text = stuck });
                break;
            case "release" when id is not null:
                var (freed, state) = ("Não consegui soltar. Não tire ainda.", "fail");
                await RunAsync(id, async ct =>
                {
                    try
                    {
                        if (_running.Count > 1) throw new AppException("Tem outro disco trabalhando. Espere ele terminar.");
                        var disk = DiskDetector.Require(id); if (HotSwap.WhyNot(disk) is { } why) throw new AppException(why);
                        var gone = false;
                        if (disk.Flash)
                        {
                            await Task.Run(() => FlashFormatter.Eject(disk), CancellationToken.None);
                            for (var i = 0; i < 10 && !gone; i++) { gone = DiskDetector.List().All(d => d.Id != id); if (!gone) await Task.Delay(300, CancellationToken.None); }
                        }
                        if (!gone) // só diz que pode tirar quando ele saiu mesmo da lista
                        {
                            _drops.Releasing();
                            await HotSwap.ReleaseAsync(disk, (_, _) => { }, ct);
                            _drops.Releasing(); // vale a hora em que ele saiu mesmo
                        }
                        (freed, state) = (disk.Model, "done"); Send(new { type = "ejected", id, name = disk.Model });
                        await SendDisksAsync();
                    }
                    catch (AppException e) { freed = e.Message; throw; }
                });
                Send(new { type = "out", id, state, text = freed });
                break;
            case "open" when id is not null:
                // Só abre letra que é mesmo desse disco
                var wantedLetter = (doc.RootElement.GetProperty("letter").GetString() ?? "").TrimEnd(':');
                if ((await Task.Run(() => DiskDetector.Require(id))).Letters.Any(l => l[..1].Equals(wantedLetter, StringComparison.OrdinalIgnoreCase))) ShellOpen.Try($"{wantedLetter}:\\");
                else Send(new { type = "error", id, message = $"Não achei mais a letra {wantedLetter}: nesse disco." });
                break;
            case "explore" when id is not null:
                if ((await Task.Run(() => DiskDetector.Require(id))).Letters is [var root, ..]) ShellOpen.Try($"{root}:\\");
                break;
            case "dropMine" when id is not null:
                var dropped = await Task.Run(() => DiskDetector.Require(id)); _drops.Mine(dropped.Serial.Trim(), doc.RootElement.GetProperty("gone").GetDateTime());
                if (_reports.TryGetValue(id, out var forgiven) && !_running.ContainsKey(id)) { Judge(forgiven, null); SaveAndSend(id, forgiven); }
                SendDrops([dropped]);
                break;
            case "copyPick" when id is not null:
                var wantFolder = doc.RootElement.GetProperty("folder").GetBoolean(); string[] sources = [];
#if DEBUG
                if (Environment.GetEnvironmentVariable("POOLDISK_COPIAR") is { Length: > 0 } trial) { await CopyAsync(id, [trial]); break; }
#endif
                if (wantFolder) { using var dialog = new FolderBrowserDialog { Description = "Qual pasta copiar", UseDescriptionForTitle = true, Multiselect = true }; if (dialog.ShowDialog(this) == DialogResult.OK) sources = dialog.SelectedPaths; }
                else { using var dialog = new OpenFileDialog { Title = "Quais arquivos copiar", Multiselect = true, CheckFileExists = true }; if (dialog.ShowDialog(this) == DialogResult.OK) sources = dialog.FileNames; }
                if (sources.Length > 0) await CopyAsync(id, sources);
                break;
            case "capacity" when id is not null:
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco antes de testar a capacidade.");
                    if (report.Verdict.Level == Level.Ruim && !report.Disk.Flash) throw new AppException("Não vou gravar num disco em vermelho: isso pode terminar de matar ele.");
                    var disk = DiskDetector.Require(id);
                    (report.Capacity, var heat) = await WatchedAsync(id, disk, report, "writeProgress", (tick, rest) => CapacityTester.RunOnDisk(disk, tick, ct, rest), true, CruiseWork.Gravacao);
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
                    if (state is not null) Send(new { type = "trace", id, zerando = state.WriteTrace, conferindo = state.ReadTrace });
                    Eraser.Check(disk, confirmed, mode);
                    _found.TryRemove(id, out _); // a lista de arquivos deixa de valer
                    if (key is not null) { _scans.Delete(key); _reads.Delete(key); } // zerou: o que foi lido antes não vale mais
                    _rescues.DeleteTo(RescueState.TargetOf(disk));
                    Action<EraseState>? save = key is null ? null : s =>
                    {
                        try { _erases.Save(key, s); canResume = true; }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { canResume = false; } // o zeramento segue igual
                    };
                    var (erase, heat) = await WatchedAsync(id, disk, before, "eraseProgress", (tick, rest) => Eraser.RunOnDisk(disk, confirmed, full, tick, ct, mode, state, save, rest), mode != EraseMode.Rapido, mode == EraseMode.Rapido ? null : CruiseWork.Zerar);
                    if (erase is { Stopped: true, Quick: true })
                        throw new AppException(mode == EraseMode.Rapido ? "Você parou o modo rápido. A tabela de partições já foi apagada, e isso não volta."
                            : "Você parou no estágio 1. A tabela de partições já foi apagada, e isso não volta. O disco inteiro ainda não foi zerado: comece o completo de novo.");
                    if (erase.Stopped)
                        throw new AppException($"Você parou. Já tinham sido zerados {100.0 * erase.Erased / erase.Size:0.#}% do disco e a tabela de partições. " + (canResume ? "Dá pra continuar daqui depois, em Apagar disco inteiro." : "O que foi apagado não volta."));
                    if (key is not null) _erases.Delete(key);
                    var report = await AfterAsync(id, disk, before, ct);
                    report.Erase = erase;
                    Judge(report, heat);
                    if (erase.Quick) report.Notes.Insert(0, erase.ZeroPercent switch
                    {
                        _ when !erase.Passed => "O modo rápido falhou. Tente o completo.",
                        >= 100 => "Modo rápido: as partições sumiram e todos os pontos sorteados voltaram zerados. É amostra: só o completo confere o disco inteiro.",
                        var p => $"Modo rápido: as partições sumiram, mas {100 - p:0.#}% dos pontos sorteados ainda têm dado antigo, que pode ser recuperado. Pra apagar de verdade, use o completo."
                    });
                    else if (erase.Passed) report.Notes.Insert(0, $"Disco zerado em {erase.When:dd/MM/yyyy HH:mm}, com conferência {(erase.FullCheck ? "completa" : "por amostragem")} sem erro. Pra usar no PC, clique em Deixar pronto pro Windows.");
                    _reports[id] = report;
                    SaveAndSend(id, report);
                });
                if (_reports.TryGetValue(id, out var last)) SendResume(id, last);
                await SendDisksAsync();
                break;
            case "swap" when id is not null && !_running.ContainsKey(id) && _reports.TryGetValue(id, out var swapped):
                (swapped.Swapped, swapped.GoodThere) = (doc.RootElement.GetProperty("moved").GetBoolean(), doc.RootElement.GetProperty("good").GetBoolean());
                Judge(swapped, null); SaveAndSend(id, swapped);
                break;
            case "audit" when id is not null:
                await RunAsync(id, async ct =>
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    // Começa sempre de uma análise nova: o laudo precisa do SMART de agora.
                    var report = await Analyzer.RunAsync(id, Send, ct);
                    Judge(report, null); _reports[id] = report; _keys[id] = HistoryStore.KeyOf(report) ?? ""; SendNicks();
                    var disk = DiskDetector.Require(id) with { Kind = report.Disk.Kind }; var audit = new AuditResult(); var before = report.Smart;
                    try
                    {
                        if (before is null) audit.SelfWhy = "O adaptador não deixa falar com o SMART do disco.";
                        else
                        {
                            Send(new { type = "progress", id, pct = 1, stage = "Auditoria, etapa 1 de 4: o disco se testa por dentro" });
                            var self = await SelfTester.RunAsync((options, c) => SmartReader.CommandAsync(disk.Number, before.Adapter, options, c), false, VerdictEngine.HeatLimit(report.Disk.Kind, before) + ThermalWatch.CriticalMargin,
                                (pct, _) => Send(new { type = "progress", id, pct = 1 + pct * .04, stage = "Auditoria, etapa 1 de 4: o disco se testa por dentro" }), ct);
                            audit.SelfTest = self.Passed; if (self.Passed is null) audit.SelfWhy = "Foi interrompido antes do fim."; else report.SelfTest = self;
                        }
                    }
                    catch (AppException e) { audit.SelfWhy = e.Message; }
                    Send(new { type = "cells", id });
                    var place = HistoryStore.KeyOf(report); var paused = place is null ? null : _erases.Load(place);
                    if (paused is not null) _erases.Delete(place!); // mesma proteção do Teste rápido: se faltar luz no meio, não continua um zeramento antigo
                    var ((quick, sweep, stable), heat) = await WatchedAsync(id, disk, report, "writeProgress", (tick, rest) => FullAudit.RunOnDisk(disk, tick,
                        (index, state) => Send(new { type = "surface", id, index, total = FullAudit.MapCells, state, keep = true }), () => Send(new { type = "cells", id }), ct, rest), true);
                    if (paused is not null && !quick.Dirty) _erases.Save(place!, paused);
                    if (!quick.Disconnected && sweep?.Disconnected != true && stable?.Disconnected != true && before is not null && await SmartReader.ReadAsync(disk, CancellationToken.None) is { } after && after.Serial == before.Serial)
                    {
                        audit.SmartAfter = true; audit.Grew = [.. HistoryStore.Compare(new Report { Disk = disk, Smart = before, Verdict = report.Verdict }, new Report { Disk = disk, Smart = after, Verdict = report.Verdict }).Where(c => c.Level != Level.Bom)];
                        report.Smart = after;
                    }
                    if (quick.Dirty) report.Notes.Insert(0, "O disco caiu enquanto eu testava a gravação. Pode ter ficado um pedaço com dado de teste: zere antes de usar.");
                    report.Quick = quick.Visits > 0 ? quick : null; report.Stability = stable is { Stopped: false } || stable is { Clean: false } ? stable : null;
                    var stopped = ct.IsCancellationRequested;
                    if (!stopped) { audit.When = DateTime.Now; audit.Minutes = clock.Elapsed.TotalMinutes; audit.Sweep = sweep; report.Audit = audit; }
                    else { if (quick is { Stopped: true, Clean: true }) report.Quick = null; report.Notes.Insert(0, "Você parou a auditoria antes do fim, então não tem laudo."); }
                    Judge(report, heat); SaveAndSend(id, report); SendResume(id, report);
                    if (stopped) return;
                    BeginInvoke(async () => await LaudoAsync(report));
                });
                break;
            case "laudo": if (FindReport(doc.RootElement) is { Audit: not null } audited) await LaudoAsync(audited); break;
            case "quickSetup" when id is not null && !_running.ContainsKey(id):
                string? cannot; try { cannot = BlockCheck.WhyNotWrite(DiskDetector.Require(id)); } catch (AppException e) { Send(new { type = "error", message = e.Message }); break; }
                Send(new { type = "quickSetup", id, why = cannot });
                break;
            case "quick" when id is not null:
                var length = Math.Clamp(doc.RootElement.GetProperty("minutes").GetInt32(), 1, 30); var alsoWrite = doc.RootElement.GetProperty("write").GetBoolean(); var mayWrite = doc.RootElement.TryGetProperty("confirmed", out var agree) && agree.GetBoolean();
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco antes do diagnóstico rápido.");
                    var disk = DiskDetector.Require(id) with { Kind = report.Disk.Kind };
                    if (alsoWrite)
                    {
                        // Grava por cima e não devolve: vale a mesma trava do apagar, e esquece o que dependia do conteúdo antigo.
                        Eraser.Check(disk, mayWrite); if (BlockCheck.WhyNotWrite(disk) is { } refuse) throw new AppException($"Não vou gravar, porque {refuse}. Nada mudou nele.");
                        _found.TryRemove(id, out Recovery? _); _rescues.DeleteTo(RescueState.TargetOf(disk));
                        if (HistoryStore.KeyOf(report) is { } place) { _erases.Delete(place); _scans.Delete(place); }
                    }
                    var before = report.Smart?.CrcErrors is null ? null : await SmartReader.ReadAsync(disk, ct);
                    var (test, heat) = await WatchedAsync(id, disk, report, "writeProgress", (tick, rest) => BlockCheck.RunOnDisk(disk, length * 60, alsoWrite, tick,
                        (index, state) => Send(new { type = "surface", id, index, total = 400, state, keep = true }), ct, rest), true);
                    if (before is not null && !test.Disconnected && await SmartReader.ReadAsync(disk, CancellationToken.None) is { } after && after.Serial == before.Serial)
                        test.CrcAdded = Math.Max(0, after.CrcErrors - before.CrcErrors ?? 0);
                    SendResume(id, report);
                    if (test.Stopped && test.Clean) throw new AppException($"Você parou com {test.Ran / 60:0.#} min. Até ali, nenhum problema em {test.Regions} trechos.");
                    report.Quick = test;
                    if (BlockCheck.Fill(report.Disk.Kind, report.Speed, test) is { } measured) { report.Speed = measured; report.SpeedScore = SpeedGrade.Grade(report.Disk.Kind, disk.Bus, report.Smart, disk.Size, measured, test.BusyStalls > 0); }
                    BlockCheck.TellOnlyRead(report); BlockCheck.Tidy(report);
                    Judge(report, heat);
                    SaveAndSend(id, report);
                    if (test.Disconnected) Send(new { type = "error", message = $"{report.Smart?.Model ?? disk.Model} sumiu do Windows no diagnóstico rápido. Desligue o PC, troque os cabos e a porta, e repita o Teste rápido." });
                });
                break;
            case "stability" when id is not null:
                var minutes = Math.Clamp(doc.RootElement.GetProperty("minutes").GetInt32(), 1, 60);
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco antes do teste de cabo e conexão.");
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
                    if (test.Disconnected) Send(new { type = "error", message = $"{report.Smart?.Model ?? disk.Model} desconectou aos {test.Ran / 60:0.#} min do teste de cabo e conexão. Troque o cabo, a porta ou o adaptador e repita o Testar cabo e conexão." });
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
                    Hold(targetId, id, "Recebendo a cópia", stop);
                    _found.TryRemove(targetId, out _);
                    try
                    {
                        // O que estava no destino vai sumir, então os pontos de parada dele não servem mais.
                        if (HistoryStore.KeyOf(goal) is { } goalKey) { _erases.Delete(goalKey); _reads.Delete(goalKey); _rescues.Delete(goalKey); _scans.Delete(goalKey); }
                        if (state is null) _rescues.DeleteTo(RescueState.TargetOf(target));
                        var canResume = false;
                        Action<RescueState>? save = key is null ? null : s =>
                        {
                            try { if (s.Next > 0) { _rescues.Save(key, s); canResume = true; } }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { canResume = false; }
                        };
                        var (rescue, heat) = await WatchedAsync(id, source, report, "writeProgress", (tick, rest) => Rescuer.RunOnDisks(source, target, sure, state, tick,
                            (index, cell) => Send(new { type = "surface", id, index, total = Rescuer.Cells, state = cell, keep = true }), stop.Token, save, rest), true);
                        if (rescue.Stopped) throw new AppException($"Você parou o resgate com {100.0 * rescue.Copied / rescue.Size:0.##}% salvo. " + (canResume ? "Dá pra continuar daqui depois, em Copiar pra outro disco. Até lá, não use o disco de destino."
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
                    finally { Free(targetId); }
                });
                if (!_running.ContainsKey(targetId)) Send(new { type = "free", id = targetId }); // recusou antes de começar
                if (_reports.TryGetValue(id, out var rescued)) SendResume(id, rescued);
                await SendDisksAsync();
                break;
            case "imageSetup" when id is not null:
                var wants = await Task.Run(() => DiskDetector.List().Find(d => d.Id == id));
                if (wants is null) break;
                List<string> mates; using (var near = await Task.Run(() => new LoadWatch(wants))) mates = near.Mates;
                Send(new { type = "imageSetup", id, mates, working = !_running.IsEmpty, serial = wants.Serial.Length > 0, folder = _imageTo, copy = CopyStore.KeyOf(wants).Length > 0 ? _copies.For(wants) : null });
                break;
            case "imagePick" when id is not null:
                using (var dialog = new FolderBrowserDialog { Description = "Onde guardar a cópia do disco", UseDescriptionForTitle = true, ShowNewFolderButton = true })
                    if (dialog.ShowDialog(this) == DialogResult.OK)
                        try { var from = DiskDetector.Require(id); CopyStore.CheckPlace(from, dialog.SelectedPath, from.Size); _imageTo = dialog.SelectedPath; Send(new { type = "imageFolder", id, path = _imageTo }); }
                        catch (AppException e) { Send(new { type = "imageFolder", id, error = e.Message }); }
                break;
            case "image" when id is not null: await ImageAsync(id); break;
            case "imageForget" when id is not null && id.StartsWith(CopyStore.Prefix) && !_running.ContainsKey(id):
                _copies.Forget(id[CopyStore.Prefix.Length..]); await SendDisksAsync(); break;
            case "recoverOpen" when id is not null:
                await RunAsync(id, ct =>
                {
                    if (ReportOf(id) is not { } report) throw new AppException("Analise o disco antes de recuperar arquivos.");
                    using var hold = OpenSource(Require(id), ct); var source = hold.Source;
                    var last = -1;
                    var found = Recoverer.Open(source, report.Smart?.Model ?? report.Disk.Model, report.Verdict.Level == Level.Ruim,
                        (pct, stage) => { if ((int)pct != last) Send(new { type = "progress", id, pct = last = (int)pct, stage }); }, ct);
                    if (source is ImageRescue { Info: var copy }) found.Diagnosis.Insert(0, new(copy.Done && copy.Good == copy.Size ? Level.Bom : Level.Cuidado, $"Cópia com {Math.Floor(copy.Pct * 100) / 100:0.##}% do disco",
                        copy.Good == copy.Size ? "Está completa. O disco original não é mais preciso." : copy.Done ? "O resto não leu. Arquivo que passa por esses trechos vem com pedaço faltando." : "Ainda não terminou. Dá pra salvar o que já veio e continuar a cópia depois."));
                    if (HistoryStore.KeyOf(report) is { } key && _scans.Load(key, source.Size) is { } saved)
                    {
                        if (!Carver.StillThere(source, saved)) _scans.Delete(key); // o disco mudou depois da busca
                        else if (saved.Done) Recoverer.Scan(source, found, _ => { }, (_, _) => { }, ct, state: saved);
                        else found.Paused = saved;
                    }
                    _found[id] = found;
                    SendRecovery(id, found);
                    return Task.CompletedTask;
                });
                break;
            case "recoverScan" when id is not null:
                var goOn = doc.RootElement.GetProperty("resume").GetBoolean();
                await RunAsync(id, async ct =>
                {
                    if (ReportOf(id) is not { } report || !_found.TryGetValue(id, out var found)) throw new AppException("Abra a recuperação de novo.");
                    var disk = Require(id) with { Kind = report.Disk.Kind };
                    using var hold = OpenSource(disk, ct); var source = hold.Source;
                    var key = HistoryStore.KeyOf(report);
                    if (!goOn && key is not null) _scans.Delete(key);
                    Action<CarveResult>? save = key is null ? null : x => { try { _scans.Save(key, x); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }; // sem guardar, a busca segue igual
                    await WatchedAsync(id, disk, report, "writeProgress", (tick, rest) => Recoverer.Scan(source, found, tick,
                        (index, state) => Send(new { type = "surface", id, index, total = 400, state, keep = true }), ct, rest, goOn ? found.Paused : null, save), true);
                    SendRecovery(id, found);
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
                        try { Recoverer.CheckFolder(Require(id), dialog.SelectedPath); _saveTo = dialog.SelectedPath; Send(new { type = "recoverFolder", id, path = _saveTo }); }
                        catch (AppException e) { Send(new { type = "recoverFolder", id, error = e.Message }); }
                break;
            case "recoverSave" when id is not null:
                (SaveResult Saved, List<Reason> Diagnosis, Report Report)? done = null;
                var (wanted, withDeleted) = (Chosen(doc.RootElement), doc.RootElement.GetProperty("deleted").GetBoolean());
                await RunAsync(id, async ct =>
                {
                    if (ReportOf(id) is not { } report || !_found.TryGetValue(id, out var found)) throw new AppException("Abra a recuperação de novo.");
                    if (_saveTo is not { } to) throw new AppException("Escolha a pasta onde salvar.");
                    var disk = Require(id) with { Kind = report.Disk.Kind };
                    Recoverer.CheckFolder(disk, to); // confere de novo: a letra pode ter mudado de disco
                    using var hold = OpenSource(disk, ct); var source = hold.Source;
                    var folder = Path.Combine(to, Recoverer.SafeName($"Recuperados {report.Smart?.Model ?? disk.Model} {DateTime.Now:yyyy-MM-dd HH-mm-ss}"));
                    var (saved, _) = await WatchedAsync(id, disk, report, "writeProgress", (tick, rest) => Recoverer.Save(source, found.Tree, found.Tree.Files(wanted, withDeleted), folder, tick, ct, rest), true);
                    _lastPdf = saved.Summary; done = (saved, found.Diagnosis, report);
                    Send(new { type = "recoverSaved", id, saved });
                    Send(new { type = "pdf", path = saved.Summary, printed = $"{saved.Saved:N0} arquivos recuperados em {folder}." });
                });
                if (done is { } d)
                    try
                    {
                        _lastPdf = await PdfReport.PageAsync(_env!, Handle, Host, WebFolder, d.Saved.Folder, "recovery.html", "Relatório da recuperação.pdf",
                            new { report = d.Report, d.Diagnosis, d.Saved, when = DateTime.Now, version = Application.ProductVersion, nick = NickOf(d.Report) });
                        Send(new { type = "pdf", path = _lastPdf, printed = $"{d.Saved.Saved:N0} arquivos recuperados. O relatório em PDF está na mesma pasta: {d.Saved.Folder}." });
                    }
                    catch (Exception e) { _lastError = e.ToString(); } // os arquivos já estão salvos, e o resumo em texto continua lá
                break;
            case "pdf": await SavePdfAsync(doc.RootElement, id); break;
            case "labelSetup":
                var (paper, lastPrinter) = LoadLabelChoice();
                Send(new { type = "labelSetup", printers = await Task.Run(Printers), paper, printer = lastPrinter, disks = await Task.Run(_history.All), nicks = _nicks.All() });
                break;
            case "labels": await LabelsAsync(doc.RootElement); break;
            case "guideSeen":
                try { Directory.CreateDirectory(DataFolder); File.WriteAllText(GuideFile, Application.ProductVersion); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // só mostra de novo na próxima vez
                break;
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
        string? data = null, text = null, url = null; var name = "";
        if (!_running.ContainsKey(id) && _found.TryGetValue(id, out var found) && node > 0 && node < found.Tree.Count)
        {
            using var stop = _peek = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                name = found.Tree[node].Name;
                var bytes = await Task.Run(() =>
                {
                    using var hold = OpenSource(Require(id), stop.Token); var source = hold.Source;
                    return Recoverer.Peek(source, found.Tree[node], 25 << 20, stop.Token);
                });
                if (bytes is null) { }
                else if (Previewer.IsText(name)) text = await Task.Run(() => Previewer.Text(bytes, name));
                else if (!name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) data = Convert.ToBase64String(bytes);
                else if (bytes.AsSpan(0, Math.Min(1024, bytes.Length)).IndexOf("%PDF-"u8) >= 0) _preview = (url = $"{PreviewHost}{Guid.NewGuid():N}.pdf", bytes);
            }
            catch (Exception e) when (e is OperationCanceledException or AppException or Win32Exception or IOException) { } // sem prévia
            finally { _peek = null; }
        }
        Send(new { type = "recoverPeek", id, node, data, text, url });
    }

    private sealed record Held(RawSource Source) : IDisposable { public void Dispose() => (Source as IDisposable)?.Dispose(); }
    private Held OpenSource(DiskInfo disk, CancellationToken ct) => disk.Copy is { } copy && disk.Id.StartsWith(CopyStore.Prefix) ? new(ImageRescue.Open(copy, ct)) :
#if DEBUG
        Environment.GetEnvironmentVariable("POOLDISK_IMAGEM") is { Length: > 0 } image ? new(new ImageSource(image, ct)) :
#endif
        new(new DiskSource(disk, ct));

    private static IFragile OpenFragile(DiskInfo disk, CancellationToken ct) =>
#if DEBUG
        Environment.GetEnvironmentVariable("POOLDISK_FRAGIL") is { Length: > 0 } image ? new FakeFragile(image) :
#endif
        new SturdyDisk(disk, ct, 8);

    /// <summary>Uma cópia aparece na lista como se fosse um disco, mas só a recuperação de arquivos aceita ela: o resto do app exige disco de verdade.</summary>
    private static DiskInfo AsDisk(CopyInfo c) => new(CopyStore.Prefix + c.Path, -1, "Cópia: " + c.Model, c.Serial, c.Size, "Arquivo", c.Kind, false, []) { Copy = c };
    private DiskInfo Require(string id) => !id.StartsWith(CopyStore.Prefix) ? DiskDetector.Require(id)
        : _copies.Find(id[CopyStore.Prefix.Length..]) is { } c ? AsDisk(c) : throw new AppException("Não achei mais essa cópia. O arquivo pode ter sido movido ou o disco dele está desligado.");
    private Report? ReportOf(string id) => id.StartsWith(CopyStore.Prefix)
        ? _copies.Find(id[CopyStore.Prefix.Length..]) is { } c ? new() { Disk = AsDisk(c), Verdict = new(Level.Desconhecido, null, "Cópia de resgate", "", null, null, []) } : null
        : _reports.GetValueOrDefault(id);

    /// <summary>Salvar disco morrendo. Não analisa nem pede o SMART antes: num disco morrendo, cada comando conta.</summary>
    private async Task ImageAsync(string id)
    {
        string? copyId = null;
        await RunAsync(id, async ct =>
        {
            var disk = DiskDetector.Require(id);
            if (disk.IsSystem) throw new AppException("O disco do Windows está em uso. Ligue ele em outro PC pra copiar.");
#if DEBUG
            if (Environment.GetEnvironmentVariable("POOLDISK_FRAGIL") is { Length: > 0 } fake) (disk, _imageTo) = (disk with { Size = new FileInfo(fake).Length }, Environment.GetEnvironmentVariable("POOLDISK_SALVAR"));
#endif
            var info = CopyStore.KeyOf(disk).Length > 0 ? _copies.For(disk) : null;
            if (info is not null) CopyStore.CheckPlace(disk, Path.GetDirectoryName(info.Path)!, info.Done ? 0 : info.Size - info.Good);
            else info = CopyStore.New(disk, _imageTo ?? throw new AppException("Escolha a pasta onde guardar a cópia."));
            var before = info.Good;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (!_running.TryAdd(copyId = CopyStore.Prefix + info.Path, stop)) { copyId = null; throw new AppException("Essa cópia está sendo usada agora. Espere terminar."); }
            _found.TryRemove(copyId, out _); _imaging[id] = disk with { Copy = info };
            var last = -1; ImageResult done;
            using (var image = ImageRescue.Start(info, OpenFragile(disk, ct), ct))
            {
                CopyStore.Write(info); _copies.Add(info.Path);
                image.Cell = (index, state) => Send(new { type = "surface", id, index, total = ImageRescue.Cells, state, keep = true });
                done = await Task.Factory.StartNew(() => image.Run((pct, stage) => { if ((int)pct != last) Send(new { type = "progress", id, pct = last = (int)pct, stage }); },
                    live => Send(new { type = "writeProgress", id, live.Pct, live })), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            var pct = $"{Math.Floor(info.Pct * 100) / 100:0.##}%";
            Send(new { type = "imageDone", id, good = !done.Stopped && done.Missing == 0, message = done.Stopped
                ? $"Você parou com {pct} do disco copiado. O que já veio está salvo: dá pra continuar depois ou abrir a cópia agora."
                : $"Cópia pronta, com {pct} do disco. " + (done.Missing > 0 ? $"{done.Missing / 1024:N0} KB não leram" + (done.Falls > 0 ? $", e o disco travou {done.Falls} {(done.Falls == 1 ? "vez" : "vezes")}" : "") + ". " : "")
                  + $"Já pode desligar o PC e tirar o disco. Pra pegar os arquivos, abra \"Cópia: {info.Model}\" na lista." });
        });
        if (copyId is not null) _running.TryRemove(copyId, out _);
        _imaging.TryRemove(id, out _);
        await SendDisksAsync();
    }

    private void SendRecovery(string id, Recovery found) => Send(new { type = "recovery", id, found.Diagnosis, files = found.Tree.Count - 1, found.Scanned,
        paused = found.Paused is { } p ? new { Pct = 100.0 * p.Read / p.Size, p.When } : null });

    private string? NickOf(Report r) => HistoryStore.KeyOf(r) is { } key ? _nicks.All().GetValueOrDefault(key) : null;
    private string NameOf(Report r) => NickOf(r) ?? r.Smart?.Model ?? r.Disk.Model;
    private static string Tail(Report r) => $" (…{(r.Smart?.Serial ?? r.Disk.Serial) switch { { Length: > 4 } s => s[^4..], var s => s }})";

    private async Task CertificateAsync(string? key)
    {
        try
        {
            if (_env is null) return;
            if (key is null || Leftovers.Proof(_history.Load(key)) is not { } proof) throw new AppException("O certificado só sai depois de um zeramento completo que passou na conferência. O modo rápido não serve, porque não grava o disco inteiro.");
            _lastPdf = await PdfReport.PageAsync(_env, Handle, Host, WebFolder, Path.Combine(DataFolder, "Relatorios"), "certificate.html", $"Certificado_{PdfReport.NameOf(proof.Erased)}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.pdf",
                new { report = proof.Erased, after = proof.After, afterText = proof.After?.Tell(), when = DateTime.Now, version = Application.ProductVersion });
            Send(new { type = "pdf", path = _lastPdf });
        }
        catch (AppException e) { Send(new { type = "pdf", error = e.Message }); }
        catch (Exception e) { _lastError = e.ToString(); Send(new { type = "pdf", error = "Não consegui gerar o certificado: " + e.Message }); }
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
            if (await OpensAsync(Path.Combine(app, Updater.Exe))) { _exit = true; Close(); return; }
            await Task.Run(undo);
            Process.Start(new ProcessStartInfo(Path.Combine(app, Updater.Exe), "--voltou"));
            _exit = true; Close();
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

    /// <summary>Até que versão a pessoa já viu as novidades. Vazio em quem usa desde antes disso.</summary>
    private static string SeenVersion()
    {
        try { return File.Exists(GuideFile) ? File.ReadAllText(GuideFile).Trim() : ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Application.ProductVersion; } // melhor não mostrar do que mostrar toda vez
    }

    /// <summary>Quem já analisou algum disco sabe usar: o guia só abre sozinho pra quem está chegando.</summary>
    private static bool FirstTime()
    {
        var old = Path.Combine(DataFolder, "Historico");
        return !File.Exists(GuideFile) && !(Directory.Exists(old) && Directory.EnumerateFiles(old).Any());
    }

    private List<Report> AllOf(Report now) => [.. HistoryStore.KeyOf(now) is { } key ? _history.Load(key) : [], now];

    /// <summary>Diz pra tela se tem um zeramento parado nesse disco.</summary>
    private void SendResume(string id, Report report)
    {
        var state = HistoryStore.KeyOf(report) is { } key ? _erases.Load(key) : null;
        if (state?.Size != report.Disk.Size) state = null;
        var rescue = HistoryStore.KeyOf(report) is { } bad ? _rescues.Load(bad) : null;
        if (rescue?.Size != report.Disk.Size) rescue = null;
        var reading = HistoryStore.KeyOf(report) is { } mine ? _reads.Load(mine, report.Disk.Size) : null;
        Send(new { type = "resumeRead", id, read = reading is null ? null : new { reading.Pct, reading.When } });
        Send(new { type = "resumeRescue", id, rescue = rescue is null ? null : new { Pct = rescue.SavedPct(), rescue.When, rescue.Target, rescue.TargetName } });
        Send(new { type = "resume", id, resume = state is null ? null : new { state.Pct, state.When, state.FullCheck, state.Checking } });
    }

    /// <summary>Refaz o veredito com tudo que já foi testado. Se teve mais de um trabalho, vale o mais quente.</summary>
    /// <summary>O laudo da Auditoria com laudo. Sai sozinho no final dela, e dá pra gerar de novo pelo botão.</summary>
    private async Task LaudoAsync(Report report)
    {
        try
        {
            if (_env is null) return;
            _lastPdf = await PdfReport.PageAsync(_env, Handle, Host, WebFolder, Path.Combine(DataFolder, "Relatorios"), "laudo.html", $"Laudo_{PdfReport.NameOf(report)}_{report.Audit!.When:yyyy-MM-dd_HH-mm-ss}.pdf",
                new { report, version = Application.ProductVersion, nick = NickOf(report) });
            Send(new { type = "pdf", path = _lastPdf });
        }
        catch (AppException e) { Send(new { type = "pdf", error = e.Message }); }
        catch (Exception e) { _lastError = e.ToString(); Send(new { type = "pdf", error = "Não consegui gerar o laudo: " + e.Message }); }
    }

    private void Judge(Report report, ThermalResult? heat)
    {
        if (heat is not null && (report.Thermal is null || heat.Max >= report.Thermal.Max)) report.Thermal = heat;
        if (report.Disk.Flash || report.Flash is not null)
        {
            // Analisar de novo não apaga o que o teste de gravação provou. Só com serial próprio: sem ele, pode ser outro igual.
            try { if (HistoryStore.KeyOf(report) is { } own) report.Flash ??= _history.Load(own).LastOrDefault(r => r.Flash is { } f && r.When < report.When && (f.Fake || report.When - f.When < TimeSpan.FromDays(30)))?.Flash; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            _cruises.TryRemove(report.Disk.Id, out _); report.Verdict = FlashVerdict.Of(report); KeepCopy(report, []); Extras.Apply(report, []); return;
        }
        if (_cruises.TryRemove(report.Disk.Id, out var pace)) { report.Cruise = pace; if (pace.Tell() is { } slow) report.Notes.Insert(0, slow); }
        DateTime? proven = null; KnockResult? knock = null; List<Report> past = [];
        try
        {
            past = HistoryStore.KeyOf(report) is { } key ? _history.Load(key) : [];
            proven = HistoryStore.Proven(past, report); SpeedGrade.Against(report, past);
            // A sobrevida vale enquanto a partição dela existir: zerar ou preparar de novo acaba com ela.
            if (report.Erase is null && report.Disk.Letters.Length > 0 && past.LastOrDefault(r => r.When < report.When) is { Revive: { } life }) report.Revive ??= life;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // sem histórico, só não tem a prova
        knock = Knock.Look(report, past); report.TwoWay = TwoWay.Of(report, past);
        var (quick, quickWhen) = SpeedGrade.LastQuick(report, past); SpeedGrade.Settle(report.SpeedScore, quick, report.TwoWay);
        report.Culprit = null;
        try { if (past.Append(report).Any(r => r.Quick is { } bad && Culprit.Failed(bad))) report.Culprit = Culprit.Of(report, past, _history.Others(HistoryStore.KeyOf(report))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // Analisar de novo só refaz SMART, superfície e velocidade: o que os outros testes provaram de ruim continua valendo.
        var kept = HistoryStore.Keep(report, past);
        report.Verdict = VerdictEngine.Evaluate(report.Smart, report.Surface, report.Disk.Kind, report.Capacity ?? kept.Capacity, report.Erase ?? kept.Erase, report.Thermal, proven, report.When, report.FullRead ?? kept.FullRead, report.Stability ?? kept.Stability, report.SelfTest ?? kept.SelfTest, report.Rescue ?? kept.Rescue, report.SpeedScore, report.Revive, knock, report.TwoWay, quick, quickWhen, report.Culprit, report.Audit?.Sweep ?? kept.Sweep, report.Audit?.Grew, report.SpeedLost.Count, report.Dropped);
        if (kept.Note is { } carried) report.Verdict.Reasons.Add(carried);
        FullAudit.Conclude(report, proven);
        KeepCopy(report, past); Extras.Apply(report, _drops.Of(report.Disk));
    }

    /// <summary>Cópia que chegou estragada continua valendo por 30 dias: analisar de novo não conserta. Outra cópia limpa, sim.</summary>
    private void KeepCopy(Report report, List<Report> past)
    {
        if (report.CopyCheck is not null) return;
        var last = past.Append(_reports.GetValueOrDefault(report.Disk.Id)).Select(r => r?.CopyCheck).Where(c => c is { Files: > 0 } or { Failed: > 0 }).MaxBy(c => c!.When);
        if (last is { Wrong: > 0 } or { Failed: > 0 } && DateTime.Now - last.When < TimeSpan.FromDays(30)) report.CopyCheck = last;
    }

    private readonly ConcurrentDictionary<string, CruiseResult> _cruises = new();

    /// <summary>Confere as travas e esquece o que valia pro conteúdo antigo.</summary>
    private DiskInfo StartFlash(string id, bool confirmed, out Report? report)
    {
        var disk = DiskDetector.Require(id);
        if (!_reports.TryGetValue(id, out report) && !disk.Flash) throw new AppException("Analise o disco antes, pra eu saber se ele é mesmo um pendrive.");
        FlashTester.Check(disk, report?.Smart, confirmed);
        _found.TryRemove(id, out Recovery? _); _rescues.DeleteTo(RescueState.TargetOf(disk));
        if (report is not null && HistoryStore.KeyOf(report) is { } key) { _erases.Delete(key); _scans.Delete(key); _reads.Delete(key); }
        return disk;
    }
    private SpeedGoal? GoalOf(DiskInfo disk, Report last)
    {
        List<Report> own = [last], twins = [];
        try
        {
            var key = HistoryStore.KeyOf(last); if (key is not null) own.AddRange(_history.Load(key).Where(r => r.When != last.When));
            if (last.Smart?.Model is { Length: > 0 } model) twins = _history.Same(model, key);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // sem histórico, usa a ficha ou o tipo
        return SpeedGoal.For(last.Disk.Kind, disk.Bus, last.Smart, last.Smart?.Model ?? disk.Model, disk.Size, own, twins);
    }

    /// <summary>Roda um trabalho longo acompanhando a temperatura. Se a leitura falhar, o trabalho segue igual.</summary>
    private async Task<(T, ThermalResult?)> WatchedAsync<T>(string id, DiskInfo disk, Report last, string type, Func<Action<Live>, HeatPause?, T> work, bool canPause, CruiseWork? pace = null)
    {
        var cruise = pace is { } way && GoalOf(disk, last) is { } goal ? new Cruise(goal, last.Disk.Kind, disk.Bus, disk.Size, way) : null;
        _cruises.TryRemove(id, out _);
        if (cruise is not null) Send(new { type = "goal", id, curve = GoalOf(disk, last)!.Curve, mapped = pace != CruiseWork.Gravacao && (pace != CruiseWork.Zerar || last.Disk.Kind == DiskKind.Hdd) });
        var limit = VerdictEngine.HeatLimit(last.Disk.Kind, last.Smart);
        HeatPause? rest = null;
        rest = canPause ? new HeatPause(limit, on => Send(new { type = "pause", id, on, pauseAt = rest!.PauseAt, resumeAt = rest.ResumeAt })) : null;
        if (rest is not null) _rests[id] = rest;
        var watch = new ThermalWatch(limit, heat => { if (cruise is not null) cruise.Hot = heat.Level != HeatLevel.Normal; Send(new { type = "temp", id, heat }); rest?.See(heat.C); });
        var readable = last.Smart?.Temperature is not null;
        if (!readable && disk.Number >= 0) Send(new { type = "temp", id, heat = new Heat(null, 0, 0, HeatLevel.Normal, false, []) });
        try
        {
            var result = await Task.Factory.StartNew(() =>
            {
                RawIo.OnWait = seconds => Send(new { type = "waiting", id, seconds });
                try { return work(live =>
                {
                // Só começa depois que o disco já está trabalhando, pra não atrapalhar o preparo.
                if (readable) watch.Start(ct => SmartReader.TemperatureAsync(disk.Number, last.Smart!.Adapter, ct), TimeSpan.FromSeconds(30));
                if (cruise is not null) live = cruise.Tell(live);
                Send(new { type, id, live.Pct, live });
                }, rest); }
                finally { RawIo.OnWait = null; }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var heated = await watch.StopAsync();
            if (heated is not null && rest is not null) (heated.Pauses, heated.PausedSeconds) = (rest.Pauses, rest.Seconds);
            if (cruise is not null) _cruises[id] = cruise.Result;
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

    /// <summary>A análise do fim de um trabalho longo. Se ela falhar ou a pessoa parar, o que o trabalho provou não se perde.</summary>
    private async Task<Report> AfterAsync(string id, DiskInfo disk, Report before, CancellationToken ct)
    {
        try { return await Analyzer.RunAsync(id, Send, ct); }
        catch (Exception e) when (e is OperationCanceledException or AppException or IOException or Win32Exception)
        {
            return new Report { Disk = await Task.Run(() => DiskDetector.List().Find(d => d.Id == id)) ?? disk, Smart = before.Smart, Verdict = before.Verdict,
                Notes = ["O trabalho terminou, mas a análise do final não rodou" + (e is OperationCanceledException ? ", porque você parou" : ": " + e.Message.TrimEnd('.')) + ". A saúde mostrada é a de antes: analise de novo."] };
        }
    }

    /// <summary>Marca o disco que recebe o trabalho de outro, pra tela não oferecer nada nele.</summary>
    private void Hold(string target, string by, string stage, CancellationTokenSource stop)
    {
        if (!_running.TryAdd(target, stop)) throw new AppException("O disco de destino está ocupado com outro trabalho. Espere terminar.");
        Send(new { type = "hold", id = target, by, stage });
    }
    private void Free(string id) { _running.TryRemove(id, out _); Send(new { type = "free", id }); }

    /// <summary>Uma tarefa por disco; discos diferentes rodam juntos.</summary>
    private async Task RunAsync(string id, Func<CancellationToken, Task> work)
    {
        using var source = new CancellationTokenSource();
        // O trabalho anterior pode estar só terminando de fechar o disco. Se não for isso, avisa em vez de sumir com o clique.
        var mine = _running.TryAdd(id, source);
        for (var i = 0; !mine && i < 40; i++) { await Task.Delay(100); mine = _running.TryAdd(id, source); }
        if (!mine) { Send(new { type = "hold", id, stage = "Terminando outro trabalho", message = "Esse disco ainda está em outro trabalho. Espere terminar e tente de novo." }); return; }
        if (_leaving) { Free(id); Send(new { type = "error", id, message = "O app está fechando." }); return; }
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
        finally
        {
            if (_heard.TryRemove(id, out var yes) && _reports.TryGetValue(id, out var told))
                try { told.Heard = yes; Judge(told, null); SaveAndSend(id, told); if (yes) SendResume(id, told); } catch (Exception e) { _lastError = e.ToString(); }
            Free(id); if (_running.IsEmpty) _ = SetThreadExecutionState(0x80000000);
        }
    }
    private readonly ConcurrentDictionary<string, bool> _heard = new();

    private static readonly string AlienFolder = Path.Combine(DataFolder, "Exploracao");
    private IsoInfo? _iso;
    /// <summary>Espera o trabalho que está só fechando o disco.</summary>
    private async Task<bool> SettledAsync(string id) { for (var i = 0; i < 40 && _running.ContainsKey(id); i++) await Task.Delay(100); return !_running.ContainsKey(id); }
    private async Task IdleAsync(string id) { if (!await SettledAsync(id)) throw new AppException("Esse disco está trabalhando. Espere terminar."); }
    private static (long Start, long Length, bool Inside, string Path) AlienAt(JsonDocument doc) => (doc.RootElement.GetProperty("start").GetInt64(), doc.RootElement.GetProperty("length").GetInt64(), doc.RootElement.GetProperty("inside").GetBoolean(), doc.RootElement.GetProperty("path").GetString() ?? "/");
    private static List<PartStep> Steps(JsonDocument doc) => doc.RootElement.GetProperty("steps").Deserialize<List<PartStep>>(AppJson.Options) ?? [];
    private static string FreeLetters() { var used = DriveInfo.GetDrives().Select(d => d.Name[0]).ToHashSet(); return string.Concat("DEFGHIJKLMNOPQRSTUVWXYZ".Where(c => !used.Contains(c))); }
    private void Healthy(string id) { if (_reports.TryGetValue(id, out var r) && r.Verdict.Level == Level.Ruim) throw new AppException("Esse disco está em vermelho. Mexer nas partições pode terminar de matar ele. Use Salvar disco morrendo."); }

    private void Unexpected(Exception e, string? id)
    {
        _lastError = e.ToString();
        Send(new { type = "error", id, unexpected = true, message = "Deu um erro inesperado: " + e.Message });
    }

    /// <summary>Copia os arquivos escolhidos e confere. Os nomes dos que falharam só aparecem na tela.</summary>
    private Task CopyAsync(string id, string[] picked) => RunAsync(id, async ct =>
    {
        var disk = DiskDetector.Require(id);
        if (disk.IsSystem) throw new AppException("Escolha outro disco: não faço isso no disco do Windows.");
        if (disk.Letters is not [var letter, ..]) throw new AppException("Esse disco não aparece no Explorador. Prepare ou formate ele antes.");
        if (picked.Any(p => DiskDetector.DisksOfLetter(p[0]).Contains(disk.Number))) throw new AppException("Esses arquivos já estão nesse disco. Escolha arquivos de outro.");
        Send(new { type = "copyStart", id });
        if (!_reports.TryGetValue(id, out var report)) report = await Analyzer.RunAsync(id, Send, ct);
        if (report.Verdict is { Level: Level.Ruim } && !disk.Flash) throw new AppException("Não vou gravar num disco em vermelho: isso pode terminar de matar ele.");
        var drive = new DriveInfo(letter);
        Send(new { type = "progress", id, stage = "Contando os arquivos", pct = 0 });
        var files = CopyCheck.Plan(picked); var target = drive.Name;
#if DEBUG
        if (Environment.GetEnvironmentVariable("POOLDISK_SALVAR") is { Length: > 0 } apart) target = apart;
#endif
        var ((result, folder, bad), heat) = await WatchedAsync(id, disk, report, "writeProgress", (tick, _) => CopyCheck.Run(files, target, drive.DriveFormat, drive.AvailableFreeSpace, tick, ct), false);
        report.CopyCheck = result; Judge(report, heat); _reports[id] = report; SaveAndSend(id, report);
        var some = bad.Count == 0 ? "" : " Com problema: " + string.Join(", ", bad.Take(5)) + (bad.Count > 5 ? $" e mais {bad.Count - 5}." : ".");
        Send(new { type = "said", id, good = result.Clean, text = (result.Stopped ? "Você parou. " : "") + $"Conferidos: {result.Files}" + (result.Clean ? ", todos iguais." : $". Diferentes: {result.Wrong}. Com erro: {result.Failed}.") + some
            + (result.Unread > 0 ? $" {result.Unread} não deram pra ler na origem." : "") + $" Estão em {folder}." });
    });

    private void SendDrops(IEnumerable<DiskInfo> disks) { foreach (var d in disks) Send(new { type = "drops", id = d.Id, drops = _drops.Of(d) }); }

    /// <summary>Lê os sumiços nos registros do Windows. Demora um pouco, então não segura a lista de discos.</summary>
    private void RefreshDrops(List<DiskInfo> disks) => _ = Task.Run(() =>
    {
        try { _drops.Refresh(); SendDrops(disks); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _lastError = e.Message; }
    });

    private async Task SendDisksAsync()
    {
        var disks = await Task.Run(() =>
        {
            var copies = _copies.All();
            var real = DiskDetector.List().Select(d => CopyStore.KeyOf(d) is { Length: > 0 } key ? d with { Copy = copies.Find(c => c.Key == key) } : d).ToList();
            // Pendrive barato repete o serial, e no mesmo adaptador USB pode entrar outro disco: o que saiu não empresta o resultado pro próximo.
            foreach (var (gone, r) in _reports) if ((r.Disk.Flash || r.Disk.Bus == "USB") && !_running.ContainsKey(gone) && !real.Exists(d => d.Id == gone)) { _reports.TryRemove(gone, out Report? _); _keys.TryRemove(gone, out _); _found.TryRemove(gone, out Recovery? _); }
            real.AddRange(_imaging.Values.Where(x => !real.Exists(d => d.Id == x.Id)));
            return real.Concat(copies.Select(AsDisk)).ToList();
        });
        foreach (var gone in _found.Keys.Except(disks.Select(d => d.Id)).ToList()) if (!_running.ContainsKey(gone)) _found.TryRemove(gone, out _);
        foreach (var gone in _keys.Keys.Except(disks.Select(d => d.Id)).ToList()) _keys.TryRemove(gone, out _); // no mesmo adaptador pode entrar outro disco
        Send(new { type = "disks", disks, working = _running.Keys, xbox = await Task.Run(() => disks.Where(d => d.Number >= 0 && Explorer.FromXbox(d)).Select(d => d.Id).ToList()), moving = disks.Where(d => d.Number >= 0 && _moves.Has(RescueState.TargetOf(d))).Select(d => d.Id) });
        SendNicks(); RefreshDrops(disks.Where(d => d.Number >= 0).ToList());
        await Task.Run(() => Remember([.. disks.Where(d => d.Number >= 0 && !_imaging.ContainsKey(d.Id))]));
        _ = Task.Run(() => IdentifyAsync(disks.Where(d => d.Number >= 0 && !_imaging.ContainsKey(d.Id)).ToList()));
    }

    private HashSet<string> _listed = [];
    private readonly Lock _remembering = new();
    /// <summary>Disco que acabou de aparecer volta com a última análise dele. Não lê nada do disco.</summary>
    private void Remember(List<DiskInfo> disks)
    {
        lock (_remembering)
        {
            var before = _listed; _listed = [.. disks.Select(d => d.Id)];
            foreach (var d in disks.Where(d => !before.Contains(d.Id) && !_running.ContainsKey(d.Id)))
                try
                {
                    if (!_reports.TryGetValue(d.Id, out var r)) { if (_history.Last(d) is not { } old || !_reports.TryAdd(d.Id, old)) continue; r = old; }
                    if (HistoryStore.KeyOf(r) is { } key) _keys.TryAdd(d.Id, key);
                    var (changes, rows) = Past(r); Send(new { type = "result", id = d.Id, report = r, changes, rows, quiet = true }); SendResume(d.Id, r);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _lastError = e.Message; } // sem histórico, é só analisar
            SendNicks();
        }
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

    // Com o app na frente, disco que aparece não abre janela do Explorador: num disco morrendo, ela trava e ainda força leitura nele.
    private static readonly int CancelAutoPlay = (int)RegisterWindowMessage("QueryCancelAutoPlay");
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool ShutdownBlockReasonCreate(IntPtr window, string reason);
    [DllImport("user32.dll")] private static extern bool ShutdownBlockReasonDestroy(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ChangeWindowMessageFilterEx(IntPtr window, uint message, uint action, IntPtr info);

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == CancelAutoPlay) { m.Result = 1; return; }
        base.WndProc(ref m);
        if (m.Msg == 0x0219) { _rescan.Stop(); _rescan.Start(); } // plugou ou tirou algum dispositivo
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ChangeWindowMessageFilterEx(Handle, (uint)CancelAutoPlay, 1, 0); // o app roda como administrador e o Explorador não: sem isso o aviso não chega
        var dark = 1;
        _ = DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
