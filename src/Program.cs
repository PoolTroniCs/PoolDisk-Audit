using PoolDiskAudit.Core;

namespace PoolDiskAudit;

internal static class Program
{
    private static Mutex? _single;
    public const string OpenSignal = "PoolDiskAudit.Abrir";

    /// <summary>--atualizado: aberto pela versão antiga, que espera um sinal. --voltou: a nova não abriu e a antiga foi devolvida. --vigia: aberto pelo Windows, fica perto do relógio.</summary>
    [STAThread]
    private static void Main(string[] args)
    {
        if (!TakeSingle())
        {
            if (args is ["--vigia"]) return;
            // Já tem um aberto, talvez escondido perto do relógio: manda ele aparecer.
            try { if (EventWaitHandle.TryOpenExisting(OpenSignal, out var show)) using (show) { AllowSetForegroundWindow(-1); show.Set(); return; } }
            catch (UnauthorizedAccessException) { }
            MessageBox.Show("O PoolDisk Audit já está aberto.", "PoolDisk Audit", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        // Faltou luz no meio de uma atualização: devolve a versão antiga inteira e abre de novo com ela.
        if (args is not ["--atualizado", ..] && Updater.Repair(AppContext.BaseDirectory))
        {
            ReleaseSingle(); System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, Updater.Exe), "--voltou")); return;
        }
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.Run(new MainForm(args is ["--atualizado", var signal, var pid] ? (signal, int.Parse(pid)) : null, args is ["--voltou"], args is ["--vigia"]));
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int process);

    private static bool TakeSingle()
    {
        _single = new Mutex(true, "PoolDiskAudit.Unico", out var first);
        return first;
    }

    /// <summary>Só na atualização, pra versão nova poder abrir enquanto esta espera.</summary>
    public static void ReleaseSingle() { _single?.Dispose(); _single = null; }
}
