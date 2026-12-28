using System.Runtime.InteropServices;

namespace PoolDiskAudit;

/// <summary>
/// Abre sites e arquivos pelo Explorer. O app roda como administrador, e abrir direto
/// deixaria o navegador ou o leitor de PDF com essa permissão também.
/// </summary>
internal static class ShellOpen
{
    public static bool Try(string target, string arguments = "")
    {
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"), true)!; // ShellWindows
            dynamic windows = Activator.CreateInstance(type)!;
            var handle = 0;
            dynamic desktop = windows.FindWindowSW(0, null, 8 /* área de trabalho */, ref handle, 1 /* devolve o objeto */);
            desktop.Document.Application.ShellExecute(target, arguments, "", "open", 1);
            return true;
        }
        catch (Exception e) when (e is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return false; }
    }
}
