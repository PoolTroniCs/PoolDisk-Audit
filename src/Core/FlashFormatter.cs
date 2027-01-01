using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace PoolDiskAudit.Core;

/// <summary>
/// Refaz um pendrive do zero: tira a trava do Windows, limpa as pontas, cria a partição e formata.
/// O FAT32 é escrito aqui mesmo, porque o Windows costuma recusar acima de 32 GB. exFAT e NTFS ficam por conta do Windows.
/// </summary>
public static class FlashFormatter
{
    public const string Locked = "Ele está travado e não aceita gravação. Se tiver uma chavinha de trava, solte ela. Se não tiver, o próprio pendrive se travou porque a memória acabou: não tem conserto, só dá pra copiar os arquivos.";
    private const string Policy = "Uma regra do Windows neste PC proíbe gravar em pendrive (WriteProtect). O pendrive pode estar bom: teste em outro PC.";
    public const long Start = 1 << 20; // a partição começa em 1 MB
    private const int Sector = 512;
    public const string TooBig = "Esse disco passa de 2 TB, e esse jeito de formatar não alcança o resto dele. Não apaguei nada. Use a aba Partições, com tabela GPT.";

    /// <summary>Por que não dá pra gravar, ou nulo quando dá.</summary>
    public static string? WhyLocked(DiskInfo disk)
    {
        try
        {
            using var h = Native.Open($@"\\.\PhysicalDrive{disk.Number}", Native.GenericRead);
            if (Native.Ioctl(h, 0x70024, [], 0) is not null || System.Runtime.InteropServices.Marshal.GetLastPInvokeError() != 19) return null;
            if (Forbidden()) return Policy;
            return Native.Ioctl(h, 0x700F0, [], 16) is { } a && (a[8] & 2) != 0 ? "O Windows marcou ele como somente leitura. Formatar pendrive com problema tira essa marca, mas apaga tudo." : Locked;
        }
        catch (Win32Exception) { return null; }
    }
    private static bool Forbidden() => Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\StorageDevicePolicies", "WriteProtect", 0) is int and not 0;

    internal static void RequireWritable(Eraser.PhysicalDisk raw) { if (raw.ReadOnly) throw new AppException(Forbidden() ? Policy : Locked); }

    internal static T Guard<T>(Func<T> work)
    {
        try { return work(); }
        catch (Win32Exception e) when (e.NativeErrorCode == Native.ErrorAccessDenied) { throw new AppException("O Windows não deixou gravar. Abra o app como administrador e feche programas que usam o pendrive."); }
        catch (Win32Exception e) when (e.NativeErrorCode == 19) { throw new AppException(Locked); }
        catch (Win32Exception e) { throw new AppException($"Não consegui abrir o pendrive ({e.Message})."); }
    }

    public static string Label(string? name, string system)
    {
        var text = Preparer.Label(name, system == "FAT32" ? "exFAT" : system);
        if (system != "FAT32") return text;
        var plain = new string(text.Normalize(NormalizationForm.FormD).Where(c => c is >= ' ' and <= '~' and not '\'').ToArray()).ToUpperInvariant().Trim();
        return plain.Length > 11 ? plain[..11].TrimEnd() : plain;
    }

    /// <summary>O primeiro setor, com uma partição só.</summary>
    public static byte[] Mbr(long length, byte type, int sector = Sector)
    {
        var b = new byte[Sector];
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(440), (uint)Random.Shared.NextInt64(1, uint.MaxValue));
        new byte[] { 0, 0xFE, 0xFF, 0xFF, type, 0xFE, 0xFF, 0xFF }.CopyTo(b, 446);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(454), (uint)(Start / sector));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(458), (uint)Math.Min(uint.MaxValue, length / sector));
        (b[510], b[511]) = (0x55, 0xAA);
        return b;
    }

    /// <summary>Tudo que o FAT32 precisa ter gravado, como pedaços (posição na partição, dados). O resto das tabelas e a pasta raiz ficam zerados até ZeroUntil.</summary>
    public sealed record Fat32Plan(List<(long At, byte[] Data)> Parts, long ZeroUntil, int Cluster);

    public static Fat32Plan PlanFat32(long length, string label)
    {
        var sectors = length / Sector; var per = length <= 8L << 30 ? 8 : length <= 16L << 30 ? 16 : length <= 32L << 30 ? 32 : 64;
        long reserved, fat, clusters;
        while (true)
        {
            fat = (sectors - 32 + 128L * per) / (128L * per + 1);
            reserved = 32 + (2048 - (32 + 2 * fat) % 2048) % 2048; // os arquivos começam num múltiplo de 1 MB
            clusters = (sectors - reserved - 2 * fat) / per;
            if (clusters >= 65525 || per == 1) break;
            per /= 2;
        }
        if (clusters is < 65525 or > 0x0FFFFFF4 || sectors > uint.MaxValue) throw new AppException("O FAT32 não aceita esse tamanho. Use exFAT.");

        var name = Encoding.ASCII.GetBytes(label.PadRight(11)[..11]);
        var b = new byte[Sector]; void W16(int at, long v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), (ushort)v); void W32(int at, long v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), (uint)v);
        new byte[] { 0xEB, 0x58, 0x90 }.CopyTo(b, 0); "MSDOS5.0"u8.CopyTo(b.AsSpan(3));
        W16(11, Sector); b[13] = (byte)per; W16(14, reserved); b[16] = 2; b[21] = 0xF8; W16(24, 63); W16(26, 255);
        W32(28, Start / Sector); W32(32, sectors); W32(36, fat); W32(44, 2); W16(48, 1); W16(50, 6);
        b[64] = 0x80; b[66] = 0x29; W32(67, Random.Shared.NextInt64(1, uint.MaxValue)); (label.Length == 0 ? "NO NAME    "u8.ToArray() : name).CopyTo(b, 71); "FAT32   "u8.CopyTo(b.AsSpan(82));
        (b[510], b[511]) = (0x55, 0xAA);

        var info = new byte[Sector]; void I32(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(at), v);
        I32(0, 0x41615252); I32(484, 0x61417272); I32(488, (uint)(clusters - 1)); I32(492, 3); I32(508, 0xAA550000);
        var third = new byte[Sector]; (third[510], third[511]) = (0x55, 0xAA);
        var head = new byte[Sector]; new byte[] { 0xF8, 0xFF, 0xFF, 0x0F, 0xFF, 0xFF, 0xFF, 0x0F, 0xFF, 0xFF, 0xFF, 0x0F }.CopyTo(head, 0);

        long first = reserved * Sector, second = first + fat * Sector, data = second + fat * Sector;
        List<(long, byte[])> parts = [(Sector, info), (2 * Sector, third), (6 * Sector, b), (7 * Sector, info), (8 * Sector, third), (first, head), (second, head)];
        if (label.Length > 0) { var root = new byte[Sector]; name.CopyTo(root, 0); root[11] = 8; parts.Add((data, root)); }
        parts.Add((0, b)); // o setor de início por último: sem ele, a partição não vale
        return new(parts, data + per * Sector, per * Sector);
    }

    /// <summary>Limpa, cria a partição e formata. Devolve a letra, ou vazio se o Windows não deu uma.</summary>
    /// <param name="use">Só num falso: usa esse tanto do começo, em vez do tamanho que ele diz ter.</param>
    public static async Task<string> RunAsync(DiskInfo disk, string system, string? name, long? use, Action<string, double> stage)
    {
        if (system is not ("FAT32" or "exFAT" or "NTFS")) throw new AppException("Formato desconhecido.");
        var length = ((use is { } u ? Math.Min(u, disk.Size) : disk.Size) - Start - (1 << 20)) / (1 << 20) * (1 << 20);
        if (length < 32 << 20) throw new AppException("O espaço que sobrou é pequeno demais pra formatar.");
        var label = Label(name, system); var plan = system == "FAT32" ? PlanFat32(length, label) : null; // se não couber, falha antes de apagar
        await Task.Run(() =>
        {
            using var alone = Eraser.Alone();
            Guard(() =>
            {
                using var raw = new Eraser.PhysicalDisk(disk);
                if (system == "FAT32" && raw.SectorSize != Sector) throw new AppException("Esse pendrive usa setores diferentes. Use exFAT.");
                if (length / Math.Max(Sector, raw.SectorSize) > uint.MaxValue) throw new AppException(TooBig);
                stage("Destravando", 5); raw.SetOffline(false); RequireWritable(raw);
                raw.Prepare(disk);
                void Must(int error)
                {
                    if (error == 0) return;
                    throw new AppException(error == 19 ? Locked : Native.IsDisconnected(error) ? "O pendrive sumiu no meio. Ligue direto numa porta do PC e tente de novo."
                        : "Ele não aceitou gravar nem o começo. A memória ou o chip está com defeito: não tem conserto por programa.");
                }
                void Zero(long from, long to) { for (var at = from; at < to; at += RawIo.Size) Must(raw.WriteZeros(at, (int)Math.Min(RawIo.Size, to - at))); }
                stage("Limpando", 15);
                var edge = Math.Min(disk.Size, 16L << 20);
                Zero(0, Math.Min(disk.Size, Math.Max(edge, Start + (plan?.ZeroUntil + 4095 & ~4095L ?? 0))));
                if (use is null) Zero(disk.Size - (1 << 20), disk.Size); // cópia da tabela GPT, que confunde o Windows
                stage("Formatando", 60);
                void Put(long at, byte[] data)
                {
                    long page = at & ~4095L; Must(raw.ReadHash(page, 4096, out _)); data.CopyTo(raw.Data[(int)(at - page)..]); Must(raw.Write(page, 4096));
                }
                foreach (var (at, data) in plan?.Parts ?? []) Put(Start + at, data);
                Put(0, Mbr(length, plan is null ? (byte)7 : (byte)0x0C, Math.Max(Sector, raw.SectorSize)));
                Must(raw.FlushAll());
                // Lê de volta: pendrive ruim diz que gravou e não gravou.
                Must(raw.ReadHash(0, 4096, out _)); if (raw.Data[510] != 0x55 || raw.Data[446 + 4] != (plan is null ? 7 : 0x0C)) throw new AppException("Ele disse que gravou, mas não guardou nada. A memória morreu: não tem conserto.");
                return 0;
            });
        });
        stage("Esperando o Windows", 80);
        if (system != "FAT32") await FormatAsync(disk, system, label, length);
        for (var i = 0; i < 40; i++)
        {
            if (DiskDetector.List().FirstOrDefault(d => d.Id == disk.Id)?.Letters is [var l, ..] || disk.Bus == "Outro" && DiskDetector.Virtual(disk.Number).Letters is [var _, ..] v && (l = v[0]) != "")
                try { if (new DriveInfo(l) is { IsReady: true } d && d.DriveFormat.Equals(system, StringComparison.OrdinalIgnoreCase)) return l; } catch (IOException) { }
            await Task.Delay(500);
        }
        return "";
    }

    private static async Task FormatAsync(DiskInfo disk, string system, string label, long length)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(Script)))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.Environment.Remove("PSModulePath"); DiskDetector.Same(disk);
        foreach (var (k, v) in new[] { ("PD_N", disk.Number.ToString()), ("PD_SIZE", disk.Size.ToString()), ("PD_LEN", length.ToString()), ("PD_FS", system), ("PD_LABEL", label) }) info.Environment[k] = v;
        using var p = Process.Start(info) ?? throw new AppException("Não consegui abrir o PowerShell do Windows.");
        var errors = p.StandardError.ReadToEndAsync(); var output = await p.StandardOutput.ReadToEndAsync(); await errors; await p.WaitForExitAsync();
        var lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (!lines.Contains("PRONTO")) throw new AppException($"O Windows não conseguiu formatar ({lines.LastOrDefault(l => l.StartsWith("ERRO="))?[5..] ?? "sem resposta"}). Tente FAT32, que eu mesmo escrevo.");
    }

    // Só formata se achar exatamente a partição que acabou de ser criada.
    private const string Script = """
        $ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        try {
          $n = [uint32]$env:PD_N; $p = $null
          for ($i = 0; $i -lt 20 -and -not $p; $i++) {
            Update-Disk -Number $n; $d = Get-Disk -Number $n
            if ($d.IsSystem -or $d.IsBoot) { throw 'esse é o disco do Windows.' }
            if ([math]::Abs([decimal]$d.Size - [decimal]$env:PD_SIZE) -gt 16MB) { throw 'o pendrive mudou de lugar. Clique em Atualizar lista e tente de novo.' }
            $p = @(Get-Partition -DiskNumber $n -ErrorAction SilentlyContinue)
            if ($p.Count -ne 1 -or $p[0].Offset -ne 1MB -or $p[0].Size -ne [uint64]$env:PD_LEN) { $p = $null; Start-Sleep -Milliseconds 500 }
          }
          if (-not $p) { throw 'o Windows não viu a partição nova. Tire, ligue de novo e repita.' }
          $f = @{ Partition = $p[0]; FileSystem = $env:PD_FS; Confirm = $false; Force = $true }
          if ($env:PD_LABEL) { $f.NewFileSystemLabel = $env:PD_LABEL }
          $null = Format-Volume @f
          $now = Get-Partition -DiskNumber $n -PartitionNumber $p[0].PartitionNumber
          if (-not "$($now.DriveLetter)".Trim([char]0, ' ')) { Add-PartitionAccessPath -DiskNumber $n -PartitionNumber $p[0].PartitionNumber -AssignDriveLetter }
          'PRONTO'
        } catch { 'ERRO=' + ("$_" -replace '\s+', ' ') }
        """;

    /// <summary>Fecha tudo e solta, pra poder tirar sem estragar arquivo.</summary>
    public static void Eject(DiskInfo disk)
    {
        if (disk.IsSystem || !disk.Flash) throw new AppException("Isso é só pra pendrive e cartão.");
        var open = new List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
        try
        {
            foreach (var (path, disks) in DiskDetector.Volumes().Where(v => v.Disks.Contains(disk.Number)))
            {
                if (disks.Length > 1) throw new AppException("Uma partição dele também usa outro disco. Não vou soltar.");
                Microsoft.Win32.SafeHandles.SafeFileHandle v;
                try { v = Native.Open(path, Native.GenericRead | Native.GenericWrite); } catch (Win32Exception) { v = Native.Open(path, Native.GenericRead); } // travado contra gravação
                open.Add(v);
                Native.FlushFileBuffers(v); var tries = 0;
                while (Native.Ioctl(v, 0x90018, [], 0) is null) { if (++tries == 75) throw new AppException("Tem algum programa usando ele. Feche as janelas e os arquivos dele e tente de novo."); Thread.Sleep(200); }
            }
            foreach (var v in open) Native.Ioctl(v, 0x90020, [], 0);
            foreach (var v in open) Native.Ioctl(v, 0x2D4808, [], 0);
        }
        catch (Win32Exception e) { throw new AppException($"Não consegui soltar ({e.Message})."); }
        finally { foreach (var v in open) v.Dispose(); }
    }
}
