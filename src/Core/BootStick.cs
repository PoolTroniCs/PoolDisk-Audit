using System.ComponentModel;
using System.Diagnostics;

namespace PoolDiskAudit.Core;

/// <param name="Kind">"imagem" grava igual, setor por setor; "arquivos" copia o conteúdo, como o instalador do Windows pede.</param>
public sealed record IsoInfo(string Path, string Name, long Size, string Kind, string Label);

/// <summary>Faz pendrive de instalação a partir de um arquivo ISO ou IMG.</summary>
public static class BootStick
{
    public static IsoInfo Probe(string path)
    {
        try
        {
            using var f = File.OpenRead(path); var b = new byte[65536]; if (f.Length < 1 << 20) throw new AppException("Esse arquivo é pequeno demais pra ser uma imagem de instalação."); f.ReadExactly(b);
            var iso = b.AsSpan(32769, 5).SequenceEqual("CD001"u8); var label = iso ? System.Text.Encoding.ASCII.GetString(b, 32808, 32).Trim(' ', '\0') : "";
            var table = b[510] == 0x55 && b[511] == 0xAA && Enumerable.Range(0, 4).Any(i => b[446 + 16 * i + 4] != 0) || b.AsSpan(512, 8).SequenceEqual("EFI PART"u8); // feito pra gravar direto
            if (!iso && !table && !b.AsSpan(32768, 32768).ToArray().Any(x => x != 0)) throw new AppException("Isso não parece uma imagem de instalação.");
            if (!iso && !table) throw new AppException("Não reconheci esse arquivo. Escolha um .iso ou .img de instalação.");
            return new(path, Path.GetFileName(path), f.Length, table ? "imagem" : "arquivos", label);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new AppException("Não consegui abrir esse arquivo: " + e.Message); }
    }

    internal static Live Step(string text, double pct) => new(text, pct, 0, 0, 0, 0, -1);
    public static string? WhyNot(IsoInfo iso, DiskInfo disk) => disk.IsSystem ? "Esse é o disco do Windows." : iso.Kind == "arquivos" && disk.Size > 2L << 40 ? "Esse disco passa de 2 TB, e o formato que todo PC inicia não chega lá. Use um pendrive ou disco menor." : iso.Size + (iso.Kind == "arquivos" ? 256L << 20 : 0) > disk.Size ? "A imagem não cabe nesse pendrive." : disk.Letters.Contains(iso.Path[..1].ToUpperInvariant()) ? "A imagem está nesse mesmo disco, que vai ser apagado. Copie ela pra outro lugar." : null;

    /// <returns>A letra, ou vazio quando o Windows não abre.</returns>
    public static async Task<string> RunAsync(IsoInfo iso, DiskInfo disk, bool confirmed, Action<Live> report, CancellationToken ct, int splitMb = 3800)
    {
        Eraser.Check(disk, confirmed); if (WhyNot(iso, disk) is { } why) throw new AppException(why);
        if (iso.Kind == "imagem") { await Task.Factory.StartNew(() => Image(iso, disk, report, ct), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default); return ""; }
        var from = await MountAsync(iso.Path);
        try
        {
            if (!File.Exists(from + @"efi\boot\bootx64.efi") && !File.Exists(from + @"efi\boot\bootaa64.efi") && !File.Exists(from + "bootmgr")) throw new AppException("Essa imagem não tem como iniciar um PC. Não apaguei nada.");
            var files = Directory.GetFiles(from, "*", SearchOption.AllDirectories).Select(f => new FileInfo(f)).ToList(); var big = files.Find(f => f.Length > uint.MaxValue || f.Name.Equals("install.wim", StringComparison.OrdinalIgnoreCase) && f.Length > (long)splitMb << 20);
            if (big is not null && !big.Name.EndsWith(".wim", StringComparison.OrdinalIgnoreCase)) throw new AppException($"O arquivo {big.Name} passa de 4 GB, e o formato que todo PC inicia não aceita. Baixe a imagem no site da Microsoft. Não apaguei nada.");
            report(Step("Formatando", 1)); var letter = await FlashFormatter.RunAsync(disk, "FAT32", iso.Label.Length > 0 ? iso.Label : "INSTALAR", null, (s, p) => report(Step(s, p / 20)));
            if (letter.Length == 0) throw new AppException("Formatei o pendrive, mas o Windows não deu letra pra ele. Tire, ligue de novo e tente outra vez.");
            var to = letter + @":\";
            await Task.Factory.StartNew(() => Files(from, to, files, big, splitMb, report, ct), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            // Pra PC antigo, sem UEFI: código de início na partição e no disco, e ela marcada como ativa
            if (File.Exists(to + "bootmgr") && Path.Combine(Environment.SystemDirectory, "bootsect.exe") is var tool && File.Exists(tool)) { Tool(tool, $"/nt60 {letter}: /mbr /force"); using var io = new RawBlocks(disk, true); if (io.Read(0, 4096) == 0 && io.Data[510] == 0x55) { io.Data[446] = 0x80; io.Write(0, 4096); io.Flush(); } }
            return letter;
        }
        finally { await UnmountAsync(iso.Path); }
    }

    private static void Image(IsoInfo iso, DiskInfo disk, Action<Live> report, CancellationToken ct)
    {
        using var alone = Eraser.Alone(); using (var old = new Eraser.PhysicalDisk(disk)) old.Prepare(disk);
        using var f = new FileStream(iso.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan); using var io = new RawBlocks(disk, true); var meter = new Meter(report, "Gravando a imagem", iso.Size * 2, 0, 100); var sums = new List<(long At, int N, ulong Hash)>(); var first = new byte[RawIo.Size]; var moved = 0L;
        const string dead = "O pendrive deu erro ao gravar. Teste ele com Testar pendrive."; const string half = "Você parou. O pendrive ficou pela metade: faça de novo ou use Formatar pendrive com problema.";
        io.Data[..(1 << 20)].Clear(); if (io.Write(disk.Size / 4096 * 4096 - (1 << 20), 1 << 20) != 0) throw new AppException(dead); // resto de tabela antiga
        for (long at = 0; at < iso.Size; at += RawIo.Size)
        {
            if (ct.IsCancellationRequested) throw new AppException(half); var real = (int)Math.Min(RawIo.Size, iso.Size - at); var n = (real + 4095) / 4096 * 4096; f.ReadExactly(io.Data[..real]); io.Data[real..n].Clear(); sums.Add((at, n, StabilityTester.Hash(io.Data[..n])));
            if (at == 0) io.Data[..n].CopyTo(first); else if (io.Write(at, n) != 0) throw new AppException(dead); meter.Tick(moved += real); // o começo vai por último: pela metade, ele não finge estar pronto
        }
        first.AsSpan(0, sums[0].N).CopyTo(io.Data); if (io.Write(0, sums[0].N) != 0 || io.Flush() != 0) throw new AppException(dead);
        var check = new Meter(report, "Conferindo a imagem", iso.Size, 50, 50); moved = 0; foreach (var (at, n, hash) in sums) { if (ct.IsCancellationRequested) throw new AppException("Gravei tudo, mas você parou a conferência. Se ele não iniciar, faça de novo."); if (io.Read(at, n) != 0 || StabilityTester.Hash(io.Data[..n]) != hash) throw new AppException("O pendrive não guardou igual. Ele não serve pra isso: teste com Testar pendrive."); check.Tick(moved += n); }
        Native.Ioctl(io.Handle, 0x70140, [], 0);
    }

    private static void Files(string from, string to, List<FileInfo> files, FileInfo? big, int splitMb, Action<Live> report, CancellationToken ct)
    {
        if (new DriveInfo(to).AvailableFreeSpace < files.Sum(f => f.Length + 32768)) throw new AppException("A imagem não cabe nesse pendrive.");
        var small = files.Where(f => f != big).ToList(); var total = Math.Max(1, small.Sum(f => f.Length)); var share = (int)(90.0 * total / (total + (big?.Length ?? 0))); using var io = new RawIo(ct, 60); var meter = new Meter(report, "Copiando a instalação", total * 2, 5, share); var moved = 0L; var sums = new List<(string To, long Size, ulong Hash)>();
        const string half = "Você parou. O pendrive ficou pela metade: faça de novo ou use Formatar pendrive com problema.";
        try
        {
            foreach (var f in small)
            {
                var target = to + f.FullName[from.Length..]; Directory.CreateDirectory(Path.GetDirectoryName(target)!); ulong hash = 0; using var i = f.Open(FileMode.Open, FileAccess.Read, FileShare.Read); using var o = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1);
                for (int n; (n = i.ReadAtLeast(io.Data, io.Data.Length, false)) > 0;) { if (ct.IsCancellationRequested) throw new AppException(half); hash = hash * 31 + StabilityTester.Hash(io.Data[..n]); o.Write(io.Data[..n]); meter.Tick(moved += n); }
                o.Flush(true); sums.Add((target, f.Length, hash));
            }
            foreach (var (path, size, hash) in sums)
            {
                using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, (FileOptions)0x20000000); ulong got = 0; for (long at = 0; at < size;) { if (ct.IsCancellationRequested) throw new AppException(half); var n = RandomAccess.Read(h, io.Data, at); if (n == 0) break; got = got * 31 + StabilityTester.Hash(io.Data[..n]); at += n; meter.Tick(moved += n); }
                if (got != hash) throw new AppException($"O arquivo {Path.GetFileName(path)} não chegou igual. Esse pendrive não serve pra isso: teste com Testar pendrive.");
            }
            if (big is null) return; report(Step("Dividindo o arquivo grande do Windows", 5 + share)); // o FAT32 só vai até 4 GB por arquivo, e o instalador aceita em partes
            Tool(Path.Combine(Environment.SystemDirectory, "dism.exe"), $"/English /Split-Image /ImageFile:\"{big.FullName}\" /SWMFile:\"{to}{Path.GetDirectoryName(big.FullName)![from.Length..]}\\{Path.GetFileNameWithoutExtension(big.Name)}.swm\" /FileSize:{splitMb} /CheckIntegrity", ct, half);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new AppException("Erro ao copiar: " + e.Message); }
    }

    private static async Task<string> MountAsync(string path)
    {
        var text = await PowerAsync("$i = Mount-DiskImage -ImagePath $env:PDA_ISO -Access ReadOnly -PassThru; for ($k = 0; $k -lt 40; $k++) { $l = ($i | Get-DiskImage | Get-Volume).DriveLetter; if ($l) { break }; Start-Sleep -Milliseconds 250 }; \"LETRA=$l\"", path);
        var at = text.IndexOf("LETRA=", StringComparison.Ordinal); if (at >= 0 && at + 6 < text.Length && char.IsAsciiLetter(text[at + 6])) return text[at + 6] + @":\"; await UnmountAsync(path); throw new AppException("O Windows não conseguiu abrir essa imagem. Ela pode estar incompleta: baixe de novo.");
    }
    private static async Task UnmountAsync(string path) { try { await PowerAsync("Dismount-DiskImage -ImagePath $env:PDA_ISO | Out-Null", path); } catch (AppException) { } }
    internal static async Task<string> PowerAsync(string script, string path = "")
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes("$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; " + script))) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.Environment.Remove("PSModulePath"); info.Environment["PDA_ISO"] = path; using var p = Process.Start(info) ?? throw new AppException("Não consegui abrir o PowerShell do Windows."); var errors = p.StandardError.ReadToEndAsync(); var text = await p.StandardOutput.ReadToEndAsync(); await errors; await p.WaitForExitAsync(); return text;
    }
    internal static string Tool(string exe, string args, CancellationToken ct = default, string? stopped = null)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }) ?? throw new AppException($"Não consegui abrir {Path.GetFileName(exe)}."); var text = p.StandardOutput.ReadToEndAsync(); var errors = p.StandardError.ReadToEndAsync();
            while (!p.WaitForExit(300)) if (ct.IsCancellationRequested) { p.Kill(true); p.WaitForExit(); throw new AppException(stopped ?? "Você parou."); }
            return p.ExitCode == 0 ? text.Result : throw new AppException($"O {Path.GetFileName(exe)} do Windows falhou: {(text.Result + errors.Result).Trim().Split('\n')[^1].Trim()}");
        }
        catch (Win32Exception e) { throw new AppException($"Não consegui abrir {Path.GetFileName(exe)}: {e.Message}"); }
    }
}
