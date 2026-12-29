using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;

namespace PoolDiskAudit;

/// <summary>
/// Faz o app abrir com o Windows, já escondido perto do relógio. Usa o Agendador de Tarefas porque o app precisa de administrador.
/// Só vale pra versão instalada: numa pasta comum, outro programa poderia trocar o arquivo e ganhar essa permissão.
/// </summary>
internal static class BootTask
{
    private const string Name = "PoolDisk Audit Vigia"; // o desinstalador apaga por este nome

    public static bool Allowed
    {
        get
        {
            using var user = WindowsIdentity.GetCurrent();
            var safe = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + Path.DirectorySeparatorChar;
            return Application.ExecutablePath.StartsWith(safe, StringComparison.OrdinalIgnoreCase) && new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public static bool Exists { get { try { return Folder().GetTask(Name) is not null; } catch (Exception e) when (Known(e)) { return false; } } }

    public static void Set(bool on)
    {
        try
        {
            if (!on) { if (Exists) Folder().DeleteTask(Name, 0); return; }
            if (!Allowed) throw new Core.AppException("Pra abrir junto com o Windows, use a versão instalada.");
            using var me = WindowsIdentity.GetCurrent();
            Folder().RegisterTask(Name, Xml(me.Name, Application.ExecutablePath), 6 /* cria ou troca */, null, null, 3 /* sessão do usuário */);
        }
        catch (Exception e) when (Known(e)) { throw new Core.AppException("O Windows não deixou mudar a abertura automática: " + e.Message); }
    }

    private static bool Known(Exception e) => e is COMException or FileNotFoundException or UnauthorizedAccessException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    private static dynamic Folder()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        service.Connect();
        return service.GetFolder("\\");
    }

    internal static string Xml(string user, string exe) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo><Description>Abre o Vigia do PoolDisk Audit perto do relógio.</Description></RegistrationInfo>
          <Triggers><LogonTrigger><UserId>{SecurityElement.Escape(user)}</UserId><Delay>PT1M</Delay></LogonTrigger></Triggers>
          <Principals><Principal id="A"><UserId>{SecurityElement.Escape(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
          <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>
          <Actions Context="A"><Exec><Command>{SecurityElement.Escape(exe)}</Command><Arguments>--vigia</Arguments></Exec></Actions>
        </Task>
        """;
}

/// <summary>O ícone perto do relógio.</summary>
internal sealed class Tray : IDisposable
{
    private readonly NotifyIcon _icon;
    public Tray(Icon? icon, Action open, Action look, Action exit)
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Abrir", null, (_, _) => open());
        menu.Items.Add("Olhar os discos agora", null, (_, _) => look());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Sair", null, (_, _) => exit());
        _icon = new() { Icon = icon ?? SystemIcons.Application, Text = "PoolDisk Audit: vigiando os discos", ContextMenuStrip = menu };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) open(); };
        _icon.BalloonTipClicked += (_, _) => open();
    }
    public bool Visible { get => _icon.Visible; set => _icon.Visible = value; }
    public void Say(string title, string text, bool alert)
    {
        if (_icon.Visible) _icon.ShowBalloonTip(10_000, title.Length > 60 ? title[..60] : title, text.Length > 250 ? text[..247] + "..." : text, alert ? ToolTipIcon.Warning : ToolTipIcon.Info);
    }
    public void Dispose() { _icon.Visible = false; _icon.ContextMenuStrip?.Dispose(); _icon.Dispose(); }
}
