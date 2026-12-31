using System.ComponentModel;
using System.Text;

namespace PoolDiskAudit.Core;

/// <summary>Lista os discos físicos. Abre sem permissão de leitura nem gravação: só consulta as propriedades.</summary>
public static class DiskDetector
{
    private const uint QueryProperty = 0x2D1400, GeometryEx = 0x700A0, VolumeExtents = 0x560000;

    public static List<DiskInfo> List()
    {
        var letters = LettersByDisk();
        var system = SystemDisks();
        var disks = new List<DiskInfo>();
        for (var n = 0; n < 64; n++)
            if (Read(n, letters.GetValueOrDefault(n, []), system) is { } d) disks.Add(d);
        return disks;
    }

    /// <summary>O Windows reaproveita os números. Confere se ainda é o mesmo disco antes de mexer nele.</summary>
    public static DiskInfo Require(string id) => List().FirstOrDefault(d => d.Id == id)
        ?? throw new AppException("Esse disco não está mais conectado.");

    /// <summary>Só pros testes: aceita apenas disco virtual (VHD), nunca um disco de verdade.</summary>
    public static DiskInfo Virtual(int number) => Read(number, LettersByDisk().GetValueOrDefault(number, []), SystemDisks(), true)
        ?? throw new AppException("Esse número não é de um disco virtual.");

    /// <summary>Volumes, com ou sem letra, e em quais discos cada um está.</summary>
    public static List<(string Path, int[] Disks)> Volumes() =>
        Native.VolumeNames().Select(v => (v, DisksOf(v))).Where(v => v.Item2.Length > 0).ToList();

    /// <summary>Discos do Windows e da partição de inicialização, que às vezes fica em outro disco.</summary>
    private static HashSet<int> SystemDisks()
    {
        // Se o Windows não responder, o conjunto fica vazio e todo disco conta como sendo do sistema: na dúvida, não grava em nenhum.
        var disks = new HashSet<int>(DisksOf($@"\\.\{Path.GetPathRoot(Environment.SystemDirectory)![..1]}:"));
        if (Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\Setup", "SystemPartition", null) is string boot)
            disks.UnionWith(DisksOf(@"\\?\GLOBALROOT" + boot));
        return disks;
    }

    /// <summary>Em quais discos físicos essa letra está. Vazio se for rede ou não der pra saber.</summary>
    public static int[] DisksOfLetter(char letter) => DisksOf($@"\\.\{letter}:");

    private static int[] DisksOf(string volume)
    {
        try
        {
            using var h = Native.Open(volume, 0);
            if (Native.Ioctl(h, VolumeExtents, [], 1024) is not { } e) return [];
            return Enumerable.Range(0, Math.Min(BitConverter.ToInt32(e, 0), 40)).Select(i => BitConverter.ToInt32(e, 8 + i * 24)).Distinct().ToArray();
        }
        catch (Win32Exception) { return []; }
    }

    /// <summary>Confere, no disco que acabou de ser aberto, se ele ainda é o que a pessoa escolheu. O número pode ter passado pra outro.</summary>
    internal static void Same(Microsoft.Win32.SafeHandles.SafeFileHandle h, DiskInfo disk, bool write)
    {
        var d = Native.Ioctl(h, QueryProperty, new byte[12], 4096); var g = Native.Ioctl(h, GeometryEx, [], 256);
        if (d is null || g is null) throw new AppException("O disco não respondeu quando fui conferir se era ele mesmo. Não mexi em nada.");
        var model = $"{Text(d, 12)} {Text(d, 16)}".Trim(); if (model.Length == 0) model = $"Disco {disk.Number}";
        if (!Matches(disk, model, Text(d, 24), BitConverter.ToInt64(g, 24))) throw new AppException("Nesse lugar agora tem outro disco. Não mexi em nada: clique em Atualizar lista e escolha o disco de novo.");
        if (write && IsSystemNow(disk.Number)) throw new AppException("Esse é o disco do Windows, ou o Windows não me disse qual é o dele. Não gravei nada.");
    }
    internal static bool Matches(DiskInfo disk, string model, string serial, long size) => disk.Model == model && disk.Serial == serial && disk.Size == size;
    /// <summary>A mesma conferência pra quando quem grava é o próprio Windows, por fora.</summary>
    internal static void Same(DiskInfo disk, bool write = true) { using var h = Native.Open($@"\\.\PhysicalDrive{disk.Number}", 0); Same(h, disk, write); }
    private static bool IsSystemNow(int n) => IsSystem(SystemDisks(), n);
    internal static bool IsSystem(HashSet<int> system, int n) => system.Count == 0 || system.Contains(n);

    private static DiskInfo? Read(int n, string[] letters, HashSet<int> system, bool onlyVirtual = false)
    {
        try
        {
            using var h = Native.Open($@"\\.\PhysicalDrive{n}", 0);
            var d = Native.Ioctl(h, QueryProperty, new byte[12], 4096);
            var g = Native.Ioctl(h, GeometryEx, [], 256);
            if (d is null || g is null) return null;

            var bus = BitConverter.ToInt32(d, 28);
            var size = BitConverter.ToInt64(g, 24);
            if (size <= 0 || bus is 12 or 13 && d[10] == 0 || onlyVirtual != bus is 14 or 15) return null; // leitor vazio, memória soldada na placa ou disco virtual

            var model = $"{Text(d, 12)} {Text(d, 16)}".Trim();
            var serial = Text(d, 24);
            var kind = DiskKind.Desconhecido;
            if (bus == 17) kind = DiskKind.Nvme;
            else if (bus is 12 or 13 || bus == 7 && d[10] != 0) kind = DiskKind.Flash; // mídia removível
            else if (Native.Ioctl(h, QueryProperty, [7, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], 12) is { } seek)
                kind = seek[8] != 0 ? DiskKind.Hdd : DiskKind.Ssd;

            return new DiskInfo($"{n}|{model}|{serial}|{size}", n, model.Length > 0 ? model : $"Disco {n}", serial, size,
                bus switch { 3 or 11 => "SATA", 7 => "USB", 12 or 13 => "SD", 8 => "RAID", 10 => "SAS", 17 => "NVMe", _ => "Outro" },
                kind, IsSystem(system, n), letters) { Port = bus is 7 or 14 or 15 ? null : Native.Ioctl(h, 0x41018, [], 8) is { } a ? $"{a[4]}/{a[5]}/{a[6]}" : null };
        }
        catch (Win32Exception) { return null; }
    }

    private static string Text(byte[] d, int field)
    {
        var start = BitConverter.ToInt32(d, field);
        if (start <= 0 || start >= d.Length) return "";
        var end = Array.IndexOf(d, (byte)0, start);
        return Encoding.ASCII.GetString(d, start, (end < 0 ? d.Length : end) - start).Trim();
    }

    private static Dictionary<int, string[]> LettersByDisk()
    {
        var map = new Dictionary<int, List<string>>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
            var letter = drive.Name[..1];
            foreach (var disk in DisksOf($@"\\.\{letter}:"))
            {
                if (!map.TryGetValue(disk, out var list)) map[disk] = list = [];
                list.Add(letter);
            }
        }
        return map.ToDictionary(p => p.Key, p => p.Value.ToArray());
    }
}
