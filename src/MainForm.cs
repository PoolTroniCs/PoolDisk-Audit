using System.Collections.Concurrent;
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
    private CoreWebView2Environment? _env;
    private string? _lastPdf, _lastError;

    public MainForm()
    {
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
                break;
            case "refresh": await SendDisksAsync(); break;
            case "cancel" when id is not null: if (_running.TryGetValue(id, out var c)) c.Cancel(); break;
            case "analyze" when id is not null:
                await RunAsync(id, async ct =>
                {
                    var report = await Analyzer.RunAsync(id, Send, ct);
                    Judge(report, null);
                    _reports[id] = report;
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
                    (report.WriteMbps, var heat) = await WatchedAsync(id, disk, report, "writeProgress", tick => DiskTester.WriteSpeed(disk, tick, ct));
                    Judge(report, heat);
                    SaveAndSend(id, report);
                });
                break;
            case "history": Send(new { type = "history", disks = await Task.Run(_history.All) }); break;
            case "capacity" when id is not null:
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco antes de testar a capacidade.");
                    if (report.Verdict.Level == Level.Ruim) throw new AppException("Não vou gravar num disco em vermelho: isso pode terminar de matar ele.");
                    var disk = DiskDetector.Require(id);
                    (report.Capacity, var heat) = await WatchedAsync(id, disk, report, "writeProgress", tick => CapacityTester.RunOnDisk(disk, tick, ct));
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
                    Action<EraseState>? save = key is null ? null : s =>
                    {
                        try { _erases.Save(key, s); canResume = true; }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { canResume = false; } // o zeramento segue igual
                    };
                    var (erase, heat) = await WatchedAsync(id, disk, before, "eraseProgress", tick => Eraser.RunOnDisk(disk, confirmed, full, tick, ct, mode, state, save));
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
                    else if (erase.Passed) report.Notes.Insert(0, $"Disco zerado em {erase.When:dd/MM/yyyy HH:mm}, com conferência {(erase.FullCheck ? "completa" : "por amostragem")} sem erro. Pra usar de novo, crie uma partição no Windows.");
                    _reports[id] = report;
                    SaveAndSend(id, report);
                });
                if (_reports.TryGetValue(id, out var last)) SendResume(id, last);
                await SendDisksAsync();
                break;
            case "pdf" or "label": await SavePdfAsync(doc.RootElement, id, command == "label"); break;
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

    /// <summary>Diz pra tela se tem um zeramento parado nesse disco.</summary>
    private void SendResume(string id, Report report)
    {
        var state = HistoryStore.KeyOf(report) is { } key ? _erases.Load(key) : null;
        if (state?.Size != report.Disk.Size) state = null;
        Send(new { type = "resume", id, resume = state is null ? null : new { state.Pct, state.When, state.FullCheck, state.Checking } });
    }

    /// <summary>Refaz o veredito com tudo que já foi testado. Se teve mais de um trabalho, vale o mais quente.</summary>
    private void Judge(Report report, ThermalResult? heat)
    {
        if (heat is not null && (report.Thermal is null || heat.Max >= report.Thermal.Max)) report.Thermal = heat;
        DateTime? proven = null;
        try { proven = HistoryStore.Proven(HistoryStore.KeyOf(report) is { } key ? _history.Load(key) : [], report); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // sem histórico, só não tem a prova
        report.Verdict = VerdictEngine.Evaluate(report.Smart, report.Surface, report.Disk.Kind, report.Capacity, report.Erase, report.Thermal, proven, report.When);
    }

    /// <summary>Roda um trabalho longo acompanhando a temperatura. Se a leitura falhar, o trabalho segue igual.</summary>
    private async Task<(T, ThermalResult?)> WatchedAsync<T>(string id, DiskInfo disk, Report last, string type, Func<Action<Live>, T> work)
    {
        var watch = new ThermalWatch(VerdictEngine.HeatLimit(last.Disk.Kind, last.Smart), heat => Send(new { type = "temp", id, heat }));
        var readable = last.Smart?.Temperature is not null;
        if (!readable) Send(new { type = "temp", id, heat = new Heat(null, 0, 0, HeatLevel.Normal, false, []) });
        try
        {
            var result = await Task.Factory.StartNew(() => work(live =>
            {
                // Só começa depois que o disco já está trabalhando, pra não atrapalhar o preparo.
                if (readable) watch.Start(ct => SmartReader.TemperatureAsync(disk.Number, last.Smart!.Adapter, ct), TimeSpan.FromSeconds(30));
                Send(new { type, id, live.Pct, live });
            }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return (result, await watch.StopAsync());
        }
        finally { await watch.StopAsync(); }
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

    private async Task SavePdfAsync(JsonElement message, string? id, bool label)
    {
        try
        {
            Report? report = null;
            if (id is not null) _reports.TryGetValue(id, out report);
            else if (message.GetProperty("key").GetString() is { } key)
            {
                var when = message.GetProperty("when").GetDateTime();
                report = _history.Load(key).FirstOrDefault(r => r.When == when);
            }
            if (report is null || _env is null) throw new AppException("Não achei essa análise pra gerar o PDF.");
            var (changes, rows) = Past(report);
            _lastPdf = await PdfReport.SaveAsync(_env, Handle, Host, WebFolder, Path.Combine(DataFolder, "Relatorios"), report, changes, rows, Application.ProductVersion, label);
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

    private async Task SendDisksAsync() => Send(new { type = "disks", disks = await Task.Run(DiskDetector.List) });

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
