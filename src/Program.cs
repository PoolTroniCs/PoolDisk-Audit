namespace PoolDiskAudit;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var single = new Mutex(true, "PoolDiskAudit.Unico", out var first);
        if (!first)
        {
            MessageBox.Show("O PoolDisk Audit já está aberto.", "PoolDisk Audit", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.Run(new MainForm());
    }
}
