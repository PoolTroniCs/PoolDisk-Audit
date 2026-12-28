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
        var windows = Path.GetPathRoot(Environment.SystemDirectory)![..1];
        var disks = new List<DiskInfo>();
        for (var n = 0; n < 64; n++)
            if (Read(n, letters.GetValueOrDefault(n, []), windows) is { } d) disks.Add(d);
        return disks;
    }

    /// <summary>O Windows reaproveita os números. Confere se ainda é o mesmo disco antes de mexer nele.</summary>
    public static DiskInfo Require(string id) => List().FirstOrDefault(d => d.Id == id)
        ?? throw new AppException("Esse disco não está mais conectado.");

    private static DiskInfo? Read(int n, string[] letters, string windows)
    {
        try
        {
            using var h = Native.Open($@"\\.\PhysicalDrive{n}", 0);
            var d = Native.Ioctl(h, QueryProperty, new byte[12], 4096);
            var g = Native.Ioctl(h, GeometryEx, [], 256);
            if (d is null || g is null) return null;

            var bus = BitConverter.ToInt32(d, 28);
            var size = BitConverter.ToInt64(g, 24);
            if (size <= 0 || bus is 12 or 13 or 14 or 15) return null; // leitor vazio, cartão SD ou disco virtual

            var model = $"{Text(d, 12)} {Text(d, 16)}".Trim();
            var serial = Text(d, 24);
            var kind = DiskKind.Desconhecido;
            if (bus == 17) kind = DiskKind.Nvme;
            else if (Native.Ioctl(h, QueryProperty, [7, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], 12) is { } seek)
                kind = seek[8] != 0 ? DiskKind.Hdd : DiskKind.Ssd;

            return new DiskInfo($"{n}|{model}|{serial}|{size}", n, model.Length > 0 ? model : $"Disco {n}", serial, size,
                bus switch { 3 or 11 => "SATA", 7 => "USB", 8 => "RAID", 10 => "SAS", 17 => "NVMe", _ => "Outro" },
                kind, letters.Contains(windows), letters);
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
            try
            {
                using var h = Native.Open($@"\\.\{letter}:", 0);
                if (Native.Ioctl(h, VolumeExtents, [], 1024) is not { } e) continue;
                for (int i = 0, count = Math.Min(BitConverter.ToInt32(e, 0), 40); i < count; i++)
                {
                    var disk = BitConverter.ToInt32(e, 8 + i * 24);
                    if (!map.TryGetValue(disk, out var list)) map[disk] = list = [];
                    if (!list.Contains(letter)) list.Add(letter);
                }
            }
            catch (Win32Exception) { }
        }
        return map.ToDictionary(p => p.Key, p => p.Value.ToArray());
    }
}
