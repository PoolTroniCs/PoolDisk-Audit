// Instalador do PoolDisk Audit. Usa só o .NET Framework que já vem no Windows, pra não precisar de nada antes.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Instalador do PoolDisk Audit")]
[assembly: AssemblyProduct("PoolDisk Audit")]
[assembly: AssemblyCompany("PoolTroniCs")]

static class Instalador
{
#if TESTE
    // Versão de teste: mesma lógica, mas numa pasta separada, sem administrador.
    static readonly string Root = Environment.GetEnvironmentVariable("POOLDISK_TESTE");
    static readonly string Folder = Path.Combine(Root, "PoolDiskAudit"), Menu = Path.Combine(Root, "menu"), Desk = Path.Combine(Root, "mesa"), Trash = Path.Combine(Root, "lixo");
    static readonly RegistryKey Hive = Registry.CurrentUser;
    const string KeyName = "PoolDiskAudit-Teste";
#else
    static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PoolDiskAudit");
    static readonly string Menu = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
    static readonly string Desk = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
    static readonly string Trash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
    static readonly RegistryKey Hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
    const string KeyName = "PoolDiskAudit";
#endif
    const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\";
    const string Exe = "PoolDiskAudit.exe", Remover = "Desinstalar.exe", Link = "PoolDisk Audit.lnk", AppName = "PoolDisk Audit";
    const string DotNet = "https://dotnet.microsoft.com/download/dotnet/10.0", WebView = "https://developer.microsoft.com/microsoft-edge/webview2/";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool MoveFileEx(string from, string to, int flags);

    [STAThread]
    static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        var quiet = args.Contains("/silencioso");
        try
        {
            if (args.Contains("/desinstalar"))
            {
                if (!quiet && MessageBox.Show("Remover o PoolDisk Audit deste PC?\n\nSeu histórico, relatórios e apelidos continuam em Documentos\\PoolDisk Audit.",
                    AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return 2;
                Remove();
                if (!quiet) MessageBox.Show("O PoolDisk Audit foi removido.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            if (quiet) { Install(args.Contains("/atalho")); return 0; }
            Application.Run(new Janela());
            return 0;
        }
        catch (Exception e)
        {
            if (quiet) Console.Error.WriteLine(e.Message); else MessageBox.Show(e.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    public static string Version()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        return v.Major + "." + v.Minor + "." + v.Build;
    }

    public static string Installed()
    {
        var exe = Path.Combine(Folder, Exe);
        return File.Exists(exe) ? FileVersionInfo.GetVersionInfo(exe).ProductVersion : null;
    }

    public static bool HasDotNet()
    {
        var shared = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"dotnet\shared\Microsoft.WindowsDesktop.App");
        return Directory.Exists(shared) && Directory.GetDirectories(shared, "10.*").Length > 0;
    }

    public static bool HasWebView()
    {
        const string client = @"Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        foreach (var path in new[] { @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\" + client, @"HKEY_LOCAL_MACHINE\SOFTWARE\" + client, @"HKEY_CURRENT_USER\Software\" + client })
        {
            var pv = Registry.GetValue(path, "pv", null) as string;
            if (!string.IsNullOrEmpty(pv) && pv != "0.0.0.0") return true;
        }
        return false;
    }

    static void RequireClosed()
    {
#if !TESTE
        Mutex running;
        if (!Mutex.TryOpenExisting("PoolDiskAudit.Unico", out running)) return;
        running.Dispose();
        throw new InvalidOperationException("O PoolDisk Audit está aberto. Se tiver um disco trabalhando, espere terminar. Depois feche o app e tente de novo. Se o Vigia estiver ligado, clique com o botão direito no ícone perto do relógio e escolha Sair.");
#endif
    }

    public static void Install(bool desktop)
    {
        RequireClosed();
        Directory.CreateDirectory(Folder);
        var inside = Path.GetFullPath(Folder) + "\\";
        using (var data = Assembly.GetExecutingAssembly().GetManifestResourceStream("pacote.zip"))
        using (var zip = new ZipArchive(data))
            foreach (var entry in zip.Entries)
            {
                var target = Path.GetFullPath(Path.Combine(Folder, entry.FullName.Replace('/', '\\')));
                if (!target.StartsWith(inside, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("O pacote está danificado. Baixe de novo.");
                if (target.EndsWith("\\")) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                entry.ExtractToFile(target, true);
            }

        var remover = Path.Combine(Folder, Remover);
        File.Copy(Assembly.GetExecutingAssembly().Location, remover, true);
        Shortcut(Menu);
        if (desktop) Shortcut(Desk);
        using (var k = Hive.CreateSubKey(Uninstall + KeyName))
        {
            k.SetValue("DisplayName", AppName);
            k.SetValue("DisplayVersion", Version());
            k.SetValue("Publisher", "PoolTroniCs");
            k.SetValue("DisplayIcon", Path.Combine(Folder, Exe));
            k.SetValue("InstallLocation", Folder);
            k.SetValue("URLInfoAbout", "https://github.com/PoolTroniCs/PoolDisk-Audit");
            k.SetValue("UninstallString", "\"" + remover + "\" /desinstalar");
            k.SetValue("QuietUninstallString", "\"" + remover + "\" /desinstalar /silencioso");
            k.SetValue("EstimatedSize", (int)(Directory.GetFiles(Folder, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1024), RegistryValueKind.DWord);
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
    }

    static void Shortcut(string where)
    {
        Directory.CreateDirectory(where);
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic link = shell.CreateShortcut(Path.Combine(where, Link));
        link.TargetPath = Path.Combine(Folder, Exe);
        link.WorkingDirectory = Folder;
        link.Description = "Analisa a saúde de HD, SSD e NVMe";
        link.Save();
    }

    /// <summary>Tira só o que é do app. Se alguém guardou outro arquivo na pasta, ele fica.</summary>
    static void Remove()
    {
        RequireClosed();
        foreach (var where in new[] { Menu, Desk }) File.Delete(Path.Combine(where, Link));
        if (Directory.Exists(Folder))
        {
            foreach (var dir in new[] { "runtimes", "tools", "wwwroot", "_atualizacao" })
                if (Directory.Exists(Path.Combine(Folder, dir))) Directory.Delete(Path.Combine(Folder, dir), true);
            foreach (var mask in new[] { "PoolDiskAudit.*", "Microsoft.Web.WebView2.*", "*.dll" })
                foreach (var file in Directory.GetFiles(Folder, mask)) File.Delete(file);

            // Um programa aberto não consegue se apagar, mas dá pra tirar da pasta e apagar quando o PC reiniciar.
            var me = Path.Combine(Folder, Remover);
            if (File.Exists(me))
            {
                Directory.CreateDirectory(Trash);
                var gone = Path.Combine(Trash, "PoolDiskAudit-" + Guid.NewGuid().ToString("N") + ".tmp");
                File.Move(me, gone);
                MoveFileEx(gone, null, 4);
            }
            if (Directory.GetFileSystemEntries(Folder).Length == 0) { Directory.SetCurrentDirectory(Path.GetTempPath()); Directory.Delete(Folder); }
        }
        Hive.DeleteSubKeyTree(Uninstall + KeyName, false);
#if !TESTE
        try // a abertura junto com o Windows, se o Vigia foi ligado
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
            service.Connect();
            service.GetFolder("\\").DeleteTask("PoolDisk Audit Vigia", 0);
        }
        catch (Exception) { } // não estava ligada
#endif
    }

    sealed class Janela : Form
    {
        static readonly Color Back = ColorTranslator.FromHtml("#070910"), Cyan = ColorTranslator.FromHtml("#19e3ff"), White = ColorTranslator.FromHtml("#eef4ff"),
            Dim = ColorTranslator.FromHtml("#93a1c4"), Care = ColorTranslator.FromHtml("#ffc02e"), Good = ColorTranslator.FromHtml("#2bff9e");
        readonly Label _text, _missing;
        readonly CheckBox _desktop;
        readonly Button _go;
        bool _done;

        public Janela()
        {
            AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Instalar PoolDisk Audit"; BackColor = Back; ForeColor = White; Font = new Font("Segoe UI", 10);
            ClientSize = new Size(520, 350); FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen;
            Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
            Controls.Add(new PictureBox { Image = new Icon(Icon, 64, 64).ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom, Bounds = new Rectangle(24, 24, 64, 64) });
            Controls.Add(new Label { Text = AppName, Font = new Font("Bahnschrift", 20, FontStyle.Bold), Bounds = new Rectangle(102, 20, 400, 38) });
            Controls.Add(new Label { Text = "versão " + Version() + ", by PoolTroniCs", ForeColor = Cyan, Bounds = new Rectangle(104, 60, 400, 24) });

            var old = Installed();
            _text = new Label { Bounds = new Rectangle(24, 108, 472, 66), Text = (old == null ? "Vai instalar em:" : old == Version() ? "Essa versão já está aqui. Vou reinstalar em:" : "Já tem a versão " + old + " aqui. Vou trocar por esta em:") + "\n" + Folder };
            _desktop = new CheckBox { Text = "Criar atalho na Área de Trabalho", Checked = true, Bounds = new Rectangle(26, 178, 470, 28) };
            _missing = new Label { Bounds = new Rectangle(24, 214, 472, 62), ForeColor = Dim, Text = "O histórico e os relatórios ficam em Documentos. Pra remover, use Aplicativos Instalados do Windows." };
            var cancel = Make("Cancelar", 256, Back, White); cancel.Click += delegate { Close(); };
            _go = Make(old == null ? "Instalar" : "Atualizar", 378, Cyan, Back); _go.Click += delegate { Click(); };
            Controls.AddRange(new Control[] { _text, _desktop, _missing, cancel, _go });
            CancelButton = cancel; AcceptButton = _go;
        }

        static Button Make(string text, int x, Color back, Color fore)
        {
            var b = new Button { Text = text, Bounds = new Rectangle(x, 292, 116, 38), BackColor = back, ForeColor = fore, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 10, FontStyle.Bold) };
            b.FlatAppearance.BorderColor = Cyan;
            return b;
        }

        new void Click()
        {
            if (_done)
            {
                var need = !HasDotNet() ? DotNet : !HasWebView() ? WebView : null;
                if (need == null) Process.Start(new ProcessStartInfo(Path.Combine(Folder, Exe)) { WorkingDirectory = Folder });
                else Process.Start(new ProcessStartInfo("explorer.exe", "\"" + need + "\"")); // pelo Explorador, pra o navegador não abrir como administrador
                Close();
                return;
            }
            _go.Enabled = false; Cursor = Cursors.WaitCursor; Update();
            try
            {
                Install(_desktop.Checked);
                _done = true; _desktop.Visible = false;
                _text.ForeColor = Good; _text.Text = "Pronto! O PoolDisk Audit está instalado.\nEle aparece no Menu Iniciar.";
                _missing.ForeColor = Care;
                if (!HasDotNet()) { _missing.Text = "Falta o .NET 10 Desktop Runtime x64, da Microsoft. É grátis. Sem ele o app não abre."; _go.Text = "Baixar .NET"; }
                else if (!HasWebView()) { _missing.Text = "Falta o WebView2 Runtime, da Microsoft. É grátis. Sem ele a tela não aparece."; _go.Text = "Baixar"; }
                else { _missing.Text = ""; _go.Text = "Abrir agora"; }
                ((Button)CancelButton).Text = "Fechar";
            }
            catch (Exception e) { MessageBox.Show(this, e.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally { _go.Enabled = true; Cursor = Cursors.Default; }
        }
    }
}
