using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PoolDiskAudit.Core;

/// <summary>
/// Trocar disco SATA com o PC ligado. O Windows só conta se trata a porta como fixa ou removível; a BIOS ele não mostra.
/// Então porta "fixa" não prova que a troca não funciona: o app solta do mesmo jeito, e avisa o que não dá pra prometer.
/// </summary>
public static partial class HotSwap
{
    private const uint RemovalPolicy = 0x20, StorageNumber = 0x2D1080, Lock = 0x90018, Dismount = 0x90020, Rescan = 0x4101C;
    private const int Vetoed = 0x17;
    private static readonly Guid DiskInterface = new("53f56307-b6bf-11d0-94f2-00a0c91efb8b");

    /// <summary>Por que esse disco não pode sair com o PC ligado, ou nulo quando pode.</summary>
    public static string? WhyNot(DiskInfo disk) => disk.IsSystem ? "É o disco do Windows: nunca pode sair com o PC ligado."
        : disk.Bus == "NVMe" ? "NVMe na placa-mãe: só com o PC desligado."
        : disk.Flash || disk.Bus == "SATA" || Removable(disk.Number) ? null : "O Windows não deixa soltar esse disco com o PC ligado.";

    /// <summary>O Windows espera que o disco dessa porta possa sair.</summary>
    public static bool Removable(int number) => Node(number) is { } node && Policy(node) is 2 or 3;

    private static unsafe uint? Policy(uint node) { uint value = 0, size = 4; return CM_Get_DevNode_Registry_PropertyW(node, RemovalPolicy, out _, &value, ref size, 0) == 0 ? value : null; }

    /// <summary>O dispositivo do Windows por trás de um PhysicalDrive.</summary>
    private static unsafe uint? Node(int number)
    {
        var guid = DiskInterface;
        if (CM_Get_Device_Interface_List_SizeW(out var length, &guid, null, 0) != 0 || length < 2) return null;
        var names = new char[length]; fixed (char* p = names) if (CM_Get_Device_Interface_ListW(&guid, null, p, length, 0) != 0) return null;
        foreach (var path in new string(names).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var h = Native.Open(path, 0);
                if (Native.Ioctl(h, StorageNumber, [], 12) is not { } n || BitConverter.ToInt32(n, 4) != number) continue;
            }
            catch (Win32Exception) { continue; }
            var key = new PropertyKey { Id = new("78c34fc8-104a-4aca-9ea4-524d52996e57"), Pid = 256 }; var id = stackalloc char[400]; var size = 800u;
            if (CM_Get_Device_Interface_PropertyW(path, &key, out _, id, ref size, 0) != 0) return null;
            return CM_Locate_DevNodeW(out var node, new string(id), 0) == 0 ? node : null;
        }
        return null;
    }

    /// <summary>Fecha os arquivos e pede pro Windows soltar.</summary>
    public static async Task ReleaseAsync(DiskInfo disk, Action<string, double> stage, CancellationToken ct)
    {
        if (WhyNot(disk) is { } why) throw new AppException(why);
        var node = Node(disk.Number) ?? throw new AppException("O Windows não achou esse disco. Clique em Atualizar lista.");
        var open = new List<SafeFileHandle>();
        try
        {
            stage("Fechando os arquivos", 20);
            foreach (var (path, disks) in DiskDetector.Volumes().Where(v => v.Disks.Contains(disk.Number)))
            {
                if (disks.Length > 1) throw new AppException("Uma partição dele também usa outro disco. Não vou soltar.");
                var v = Native.Open(path, Native.GenericRead | Native.GenericWrite); open.Add(v);
                Native.FlushFileBuffers(v); var tries = 0;
                while (Native.Ioctl(v, Lock, [], 0) is null)
                {
                    if (++tries == 25) throw new AppException("Tem algum programa usando esse disco. Feche as janelas e os arquivos dele e tente de novo. Não tire ainda.");
                    await Task.Delay(200, ct);
                }
            }
            foreach (var v in open) Native.Ioctl(v, Dismount, [], 0);
            using (var whole = Native.Open($@"\\.\PhysicalDrive{disk.Number}", Native.GenericRead | Native.GenericWrite)) Native.FlushFileBuffers(whole);
        }
        catch (Win32Exception e) { throw new AppException($"Não consegui fechar o disco ({e.Message}). Não tire ainda."); }
        finally { foreach (var v in open) v.Dispose(); }

        // HD parado aguenta melhor ser desligado. Se ele não aceitar, segue: a tela ainda espera ele parar.
        if (disk.Bus == "SATA" && disk.Kind != DiskKind.Ssd)
            try { await SmartReader.CommandAsync(disk.Number, null, ["-s", "standby,now"], ct).WaitAsync(TimeSpan.FromSeconds(15), ct); } catch (Exception e) when (e is AppException or TimeoutException or Win32Exception) { }

        stage("Esperando o Windows soltar", 70);
        var (result, veto) = await Task.Run(() => Policy(node) is 2 or 3 ? Eject(node) : Remove(node), ct);
        if (result != 0) throw new AppException(result == Vetoed && veto is 5 or 6 ? "Algum programa ainda usa esse disco. Feche tudo e tente de novo. Não tire ainda."
            : "O Windows não deixou soltar esse disco. Não tire ainda: desligue o PC pra trocar.");
        // Só diz que pode tirar quando ele saiu mesmo da lista.
        for (var i = 0; i < 20; i++) { if (DiskDetector.List().All(d => d.Id != disk.Id)) return; await Task.Delay(500, CancellationToken.None); }
        throw new AppException("O Windows aceitou soltar, mas o disco continua na lista. Não tire ainda: desligue o PC pra trocar.");
    }

    /// <summary>Porta fixa: o Windows não "ejeta", mas aceita desligar o disco. Fica desligado até alguém procurar discos.</summary>
    private static unsafe (int, int) Remove(uint node)
    {
        var name = stackalloc char[260]; var r = CM_Query_And_Remove_SubTreeW(node, out var veto, name, 260, 1 | 2 /* sem janela, sem religar sozinho */);
        return (r, veto);
    }
    private static unsafe (int, int) Eject(uint node) { var name = stackalloc char[260]; var r = CM_Request_Device_EjectW(node, out var veto, name, 260, 0); return (r, veto); }

    /// <summary>Religa disco interno que foi solto e continua ligado, mesmo que o app tenha sido fechado no meio. Não mexe no que alguém desativou no Windows.</summary>
    private static unsafe void Restart()
    {
        const string disks = "{4d36e967-e325-11ce-bfc1-08002be10318}"; const uint present = 0x300; // discos presentes
        if (CM_Get_Device_ID_List_SizeW(out var length, disks, present) != 0 || length < 2) return;
        var names = new char[length]; fixed (char* p = names) if (CM_Get_Device_ID_ListW(disks, p, length, present) != 0) return;
        foreach (var id in new string(names).Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(x => x.StartsWith("SCSI\\", StringComparison.OrdinalIgnoreCase)))
            if (CM_Locate_DevNodeW(out var node, id, 0) == 0 && CM_Get_DevNode_Status(out var status, out var problem, node, 0) == 0 && (status & 8) == 0 && problem != 22) CM_Setup_DevNode(node, 0);
    }

    /// <summary>Manda o Windows procurar disco novo em todas as portas. Devolve os que apareceram.</summary>
    public static async Task<List<DiskInfo>> SearchAsync()
    {
        var before = DiskDetector.List().Select(d => d.Id).ToHashSet();
        await Task.Run(() =>
        {
            for (var n = 0; n < 32; n++)
                try { using var port = Native.Open($@"\\.\Scsi{n}:", Native.GenericRead | Native.GenericWrite); Native.Ioctl(port, Rescan, [], 0); } catch (Win32Exception) { }
            if (CM_Locate_DevNodeW(out var root, null, 0) == 0) CM_Reenumerate_DevNode(root, 1);
            Restart();
        }).WaitAsync(TimeSpan.FromSeconds(60));
        for (var i = 0; i < 16; i++)
        {
            if (DiskDetector.List().Where(d => !before.Contains(d.Id)).ToList() is { Count: > 0 } fresh) return fresh;
            await Task.Delay(500); // HD leva uns segundos pra começar a girar
        }
        return [];
    }

    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Id; public uint Pid; }

    [LibraryImport("cfgmgr32.dll")] private static unsafe partial int CM_Get_Device_Interface_List_SizeW(out uint length, Guid* guid, char* id, uint flags);
    [LibraryImport("cfgmgr32.dll")] private static unsafe partial int CM_Get_Device_Interface_ListW(Guid* guid, char* id, char* buffer, uint length, uint flags);
    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)] private static unsafe partial int CM_Get_Device_Interface_PropertyW(string path, PropertyKey* key, out uint type, void* buffer, ref uint size, uint flags);
    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)] private static unsafe partial int CM_Locate_DevNodeW(out uint node, string? id, uint flags);
    [LibraryImport("cfgmgr32.dll")] private static unsafe partial int CM_Get_DevNode_Registry_PropertyW(uint node, uint property, out uint type, void* buffer, ref uint size, uint flags);
    [LibraryImport("cfgmgr32.dll")] private static unsafe partial int CM_Request_Device_EjectW(uint node, out int veto, char* name, uint length, uint flags);
    [LibraryImport("cfgmgr32.dll")] private static unsafe partial int CM_Query_And_Remove_SubTreeW(uint node, out int veto, char* name, uint length, uint flags);
    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial int CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);
    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)] private static unsafe partial int CM_Get_Device_ID_ListW(string filter, char* buffer, uint length, uint flags);
    [LibraryImport("cfgmgr32.dll")] private static partial int CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);
    [LibraryImport("cfgmgr32.dll")] private static partial int CM_Setup_DevNode(uint node, uint flags);
    [LibraryImport("cfgmgr32.dll")] private static unsafe partial int CM_Reenumerate_DevNode(uint node, uint flags);
}
