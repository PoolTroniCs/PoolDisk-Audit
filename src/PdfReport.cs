using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using PoolDiskAudit.Core;

namespace PoolDiskAudit;

/// <summary>Uma etiqueta pronta pra desenhar.</summary>
internal sealed record LabelItem(Report Report, string? Nick, string[] Qr);

/// <summary>Monta relatório e etiquetas numa página escondida, e salva em PDF ou manda pra impressora.</summary>
internal static class PdfReport
{
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    public static Task<string> SaveAsync(CoreWebView2Environment env, nint window, string site, string wwwroot, string folder,
        Report report, List<Reason> changes, List<HistoryRow> rows, string version, string? nick) =>
        RenderAsync(env, window, site, wwwroot, "report.html", new { report, changes, rows, version, nick }, 8.27, 11.69, .5,
            (core, settings) => ToFileAsync(core, settings, folder, $"PoolDiskAudit_{NameOf(report)}_{report.When:yyyy-MM-dd_HH-mm-ss}.pdf"));

    /// <summary>Relatório da recuperação e certificado: uma página A4 própria pra cada um.</summary>
    public static Task<string> PageAsync(CoreWebView2Environment env, nint window, string site, string wwwroot, string folder, string page, string name, object data) =>
        RenderAsync(env, window, site, wwwroot, page, data, 8.27, 11.69, .5, (core, settings) => ToFileAsync(core, settings, folder, name));

    /// <summary>Sem impressora, salva em PDF e devolve o caminho. Com impressora, imprime e devolve nulo.</summary>
    public static Task<string?> LabelsAsync(CoreWebView2Environment env, nint window, string site, string wwwroot, string folder, List<LabelItem> labels, bool sheet, string? printer)
    {
        var (width, height) = sheet ? (210 / 25.4, 297 / 25.4) : (60 / 25.4, 40 / 25.4);
        return RenderAsync<string?>(env, window, site, wwwroot, "label.html", new { labels, paper = sheet ? "a4" : "rolo" }, width, height, 0, async (core, settings) =>
        {
            if (printer is null)
                return await ToFileAsync(core, settings, folder, labels.DistinctBy(l => l.Report).Count() == 1 ? $"Etiqueta_{NameOf(labels[0].Report)}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.pdf"
                    : $"Etiquetas_{labels.Count}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.pdf");
            settings.PrinterName = printer;
            settings.MediaSize = CoreWebView2PrintMediaSize.Custom; // usa a largura e a altura daqui
            var status = await core.PrintAsync(settings);
            return status switch
            {
                CoreWebView2PrintStatus.Succeeded => null,
                CoreWebView2PrintStatus.PrinterUnavailable => throw new AppException("A impressora não respondeu. Veja se está ligada e com papel."),
                _ => throw new AppException("A impressora recusou. Salve em PDF e imprima por ele.")
            };
        });
    }

    public static string NameOf(Report r) => HistoryStore.Clean($"{r.Smart?.Model ?? r.Disk.Model}_{r.Smart?.Serial ?? (r.Disk.OwnSerial ? r.Disk.Serial : "sem-serial")}");

    private static async Task<string> ToFileAsync(CoreWebView2 core, CoreWebView2PrintSettings settings, string folder, string name)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        if (!await core.PrintToPdfAsync(path, settings)) throw new AppException("Não consegui salvar o PDF. Se ele estiver aberto, feche e tente de novo.");
        return path;
    }

    private static async Task<T> RenderAsync<T>(CoreWebView2Environment env, nint window, string site, string wwwroot, string page, object data,
        double width, double height, double margin, Func<CoreWebView2, CoreWebView2PrintSettings, Task<T>> output)
    {
        await OneAtATime.WaitAsync();
        CoreWebView2Controller? controller = null;
        try
        {
            controller = await env.CreateCoreWebView2ControllerAsync(window);
            controller.IsVisible = false;
            controller.DefaultBackgroundColor = Color.White; // senão a margem herda o fundo escuro da tela
            var core = controller.CoreWebView2;
            core.SetVirtualHostNameToFolderMapping("app.pooldisk", wwwroot, CoreWebView2HostResourceAccessKind.Deny);
            core.NavigationStarting += (_, e) => e.Cancel = !e.Uri.StartsWith(site, StringComparison.OrdinalIgnoreCase);

            var ready = new TaskCompletionSource();
            core.WebMessageReceived += (_, e) =>
            {
                if (e.TryGetWebMessageAsString() == "loaded") core.PostWebMessageAsJson(JsonSerializer.Serialize(data, AppJson.Options));
                else ready.TrySetResult();
            };
            core.Navigate(site + page);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(20));

            var settings = env.CreatePrintSettings();
            (settings.PageWidth, settings.PageHeight) = (width, height);
            settings.MarginTop = settings.MarginBottom = settings.MarginLeft = settings.MarginRight = margin;
            settings.ShouldPrintBackgrounds = true;
            settings.ShouldPrintHeaderAndFooter = false;
            return await output(core, settings);
        }
        catch (TimeoutException) { throw new AppException("O relatório demorou demais pra montar. Tente de novo."); }
        finally { controller?.Close(); OneAtATime.Release(); }
    }
}
