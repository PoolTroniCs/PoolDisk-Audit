using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using PoolDiskAudit.Core;

namespace PoolDiskAudit;

/// <summary>Monta o relatório numa página escondida e salva em PDF.</summary>
internal static class PdfReport
{
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    public static async Task<string> SaveAsync(CoreWebView2Environment env, nint window, string site, string wwwroot, string folder,
        Report report, List<Reason> changes, List<HistoryRow> rows, string version, bool label, string? nick)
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
                if (e.TryGetWebMessageAsString() == "loaded")
                    core.PostWebMessageAsJson(JsonSerializer.Serialize(new { report, changes, rows, version, nick }, AppJson.Options));
                else ready.TrySetResult();
            };
            core.Navigate(site + (label ? "label.html" : "report.html"));
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(20));

            Directory.CreateDirectory(folder);
            var name = HistoryStore.Clean($"{report.Smart?.Model ?? report.Disk.Model}_{report.Smart?.Serial ?? "sem-serial"}");
            var path = Path.Combine(folder, $"{(label ? "Etiqueta" : "PoolDiskAudit")}_{name}_{report.When:yyyy-MM-dd_HH-mm-ss}.pdf");
            var settings = env.CreatePrintSettings();
            (settings.PageWidth, settings.PageHeight) = label ? (60 / 25.4, 40 / 25.4) : (8.27, 11.69); // 60 x 40 mm ou A4
            settings.MarginTop = settings.MarginBottom = settings.MarginLeft = settings.MarginRight = label ? 2 / 25.4 : 0.5;
            settings.ShouldPrintBackgrounds = true;
            settings.ShouldPrintHeaderAndFooter = false;
            if (!await core.PrintToPdfAsync(path, settings))
                throw new AppException("Não consegui salvar o PDF. Se ele estiver aberto, feche e tente de novo.");
            return path;
        }
        catch (TimeoutException) { throw new AppException("O relatório demorou demais pra montar. Tente de novo."); }
        finally { controller?.Close(); OneAtATime.Release(); }
    }
}
