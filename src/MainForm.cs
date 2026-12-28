using System.Collections.Concurrent;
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

    private readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(8, 10, 18) };
    private readonly System.Windows.Forms.Timer _rescan = new() { Interval = 1200 };
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new();
    private readonly ConcurrentDictionary<string, Report> _reports = new();
    private readonly HistoryStore _history = new(Path.Combine(DataFolder, "Historico"));
    private CoreWebView2Environment? _env;
    private string? _lastPdf;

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
                    Send(new { type = "hello", version = Application.ProductVersion, admin = new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator) });
                await SendDisksAsync();
                break;
            case "refresh": await SendDisksAsync(); break;
            case "cancel" when id is not null: if (_running.TryGetValue(id, out var c)) c.Cancel(); break;
            case "analyze" when id is not null:
                await RunAsync(id, async ct =>
                {
                    var report = await Analyzer.RunAsync(id, Send, ct);
                    _reports[id] = report;
                    if (HistoryStore.KeyOf(report) is null) report.Notes.Add("Sem o serial do SMART, essa análise não entra no histórico. O PDF funciona normal.");
                    SaveAndSend(id, report);
                });
                break;
            case "write" when id is not null:
                await RunAsync(id, async ct =>
                {
                    if (!_reports.TryGetValue(id, out var report)) throw new AppException("Analise o disco antes de testar a gravação.");
                    if (report.Verdict.Level == Level.Ruim) throw new AppException("Não vou gravar num disco em vermelho: isso pode terminar de matar ele.");
                    var disk = DiskDetector.Require(id);
                    var mbps = await Task.Factory.StartNew(() => DiskTester.WriteSpeed(disk,
                        p => Send(new { type = "writeProgress", id, pct = p * 100 }), ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    report.WriteMbps = mbps;
                    SaveAndSend(id, report);
                });
                break;
            case "history": Send(new { type = "history", disks = await Task.Run(_history.All) }); break;
            case "pdf": await SavePdfAsync(doc.RootElement, id); break;
            case "openPdf" when File.Exists(_lastPdf): Process.Start("explorer.exe", $"\"{_lastPdf}\"")?.Dispose(); break;
            case "showPdf" when File.Exists(_lastPdf): Process.Start("explorer.exe", $"/select,\"{_lastPdf}\"")?.Dispose(); break;
        }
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

    private async Task SavePdfAsync(JsonElement message, string? id)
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
            _lastPdf = await PdfReport.SaveAsync(_env, Handle, Host, WebFolder, Path.Combine(DataFolder, "Relatorios"), report, changes, rows, Application.ProductVersion);
            Send(new { type = "pdf", path = _lastPdf });
        }
        catch (AppException e) { Send(new { type = "pdf", error = e.Message }); }
        catch (Exception e) { Send(new { type = "pdf", error = "Não consegui gerar o PDF: " + e.Message }); }
    }

    /// <summary>Uma tarefa por disco; discos diferentes rodam juntos.</summary>
    private async Task RunAsync(string id, Func<CancellationToken, Task> work)
    {
        using var source = new CancellationTokenSource();
        if (!_running.TryAdd(id, source)) return;
        try { await Task.Run(() => work(source.Token)); }
        catch (OperationCanceledException) { Send(new { type = "canceled", id }); }
        catch (AppException e) { Send(new { type = "error", id, message = e.Message }); }
        catch (Exception e) { Send(new { type = "error", id, message = "Deu um erro inesperado: " + e.Message }); }
        finally { _running.TryRemove(id, out _); }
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

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
