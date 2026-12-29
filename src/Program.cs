using PoolDiskAudit.Core;

namespace PoolDiskAudit;

internal static class Program
{
    private static Mutex? _single;

    /// <summary>--atualizado: aberto pela versão antiga, que espera um sinal. --voltou: a nova não abriu e a antiga foi devolvida.</summary>
    [STAThread]
    private static void Main(string[] args)
    {
        if (!TakeSingle())
        {
            MessageBox.Show("O PoolDisk Audit já está aberto.", "PoolDisk Audit", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.Run(new MainForm(args is ["--atualizado", var signal, var pid] ? (signal, int.Parse(pid)) : null, args is ["--voltou"]));
    }

    private static bool TakeSingle()
    {
        _single = new Mutex(true, "PoolDiskAudit.Unico", out var first);
        return first;
    }

    /// <summary>Só na atualização, pra versão nova poder abrir enquanto esta espera.</summary>
    public static void ReleaseSingle() { _single?.Dispose(); _single = null; }
}
