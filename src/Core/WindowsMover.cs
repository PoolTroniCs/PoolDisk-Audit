using System.ComponentModel;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace PoolDiskAudit.Core;

/// <summary>Copia o Windows que está rodando pra outro disco, que passa a ligar sozinho. O disco atual só é lido.</summary>
public static class WindowsMover
{
    private const long Mb = DiskLayout.Mb, Boot = 300 * Mb, First = 1 * Mb + Boot + 16 * Mb;

    public sealed record Look(PartInfo? Windows, long Needs, string? Why);
    /// <summary>O que vai ser copiado e quanto o destino precisa ter.</summary>
    /// <param name="letter">Só nos testes: outro Windows que não o que está ligado.</param>
    public static Look See(DiskInfo source, string? letter = null)
    {
        var own = letter is null; var d = Partitions.Read(source); letter ??= Environment.SystemDirectory[..1]; var w = d.Parts.Find(p => p.Letter == letter);
        var why = w is null || own && !source.IsSystem ? "O Windows não está nesse disco." : w.System != "NTFS" ? "O Windows não está em NTFS." : d.Style != "GPT" ? "Esse Windows liga do jeito antigo (MBR). Ainda não levo esse tipo."
            : Protected(letter) ? "O Windows está protegido com BitLocker. Desligue a proteção nas Configurações do Windows, espere terminar e tente de novo." : null;
        return new(w, w is null ? 0 : First + w.Length + 2 * Mb, why);
    }
    private static bool Protected(string letter)
    {
        // 1 = protegido, 3 = criptografando, 5 = descriptografando. 0 e 2: sem proteção.
        try { var shell = Type.GetTypeFromProgID("Shell.Application"); dynamic x = Activator.CreateInstance(shell!)!; return x.NameSpace(letter + @":\").Self.ExtendedProperty("System.Volume.BitLockerProtection") is int n && n is not (0 or 2); } catch (Exception e) when (e is System.Runtime.InteropServices.COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or ArgumentNullException) { return false; }
    }
    public static string? WhyNot(DiskInfo source, Look look, DiskInfo target) => source.Number == target.Number ? "O destino não pode ser o próprio disco." : target.IsSystem ? "Esse disco já tem o Windows que está ligado." : look.Why ?? (target.Size < look.Needs ? $"Precisa de pelo menos {PartitionRunner.Size(look.Needs)}. Dá pra diminuir a {look.Windows!.Letter}: na aba Partições antes." : target.Flash ? "Pendrive e cartão são lentos demais e o Windows não gosta. Use HD ou SSD." : null);

    public static async Task RunAsync(DiskInfo source, DiskInfo target, bool confirmed, Action<Live> report, CancellationToken ct, string? windows = null)
    {
        Eraser.Check(target, confirmed); var look = See(source, windows); if (WhyNot(source, look, target) is { } why) throw new AppException(why); var w = look.Windows!;
        report(BootStick.Step("Tirando uma foto do Windows", 1)); using var foto = await Task.Run(() => new VolumeShot(w.Letter + @":\")); string? efi = null; var hive = false; const string hiveName = "PoolDiskNovo"; var letter = "";
        try
        {
            if (!await Task.Factory.StartNew(() => Copy(source, w, target, foto.Device, report, ct), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)) throw new AppException("Você parou. O disco novo ficou vazio, e o seu Windows não mudou.");
            report(BootStick.Step("Preparando pra ligar", 95)); await PartitionRunner.SettleAsync(target, First, ""); var made = Partitions.Read(target); var part = made.Parts.Find(p => p.Start == First)!; letter = part.Letter; if (letter.Length == 0) throw new AppException("O Windows não deu letra pra cópia. Reinicie o PC e tente de novo.");
            var room = Partitions.Room(made, part) / Mb * Mb; if (room - part.Length >= 8 * Mb)
                try { await PartitionRunner.ApplyAsync(target, made.Stamp, [new("resize", First, room)], true, (_, _) => { }, default); }
                catch (AppException) { } // esticar a partição é opcional: se o Windows recusar, a cópia ainda precisa ganhar o boot

            // A cópia tem que achar a si mesma como C:, e não procurar o disco antigo.
            byte[] self; using (var io = new RawBlocks(target, false)) self = DiskTable.Entry(DiskTable.Read(io.Handle), First)!.AsSpan(48, 16).ToArray();
            BootStick.Tool(Path.Combine(Environment.SystemDirectory, "reg.exe"), $"load HKLM\\{hiveName} \"{letter}:\\Windows\\System32\\config\\SYSTEM\""); hive = true;
            using (var k = Registry.LocalMachine.OpenSubKey(hiveName + @"\MountedDevices", true) ?? throw new AppException("A cópia veio sem a lista de letras do Windows."))
            {
                foreach (var n in k.GetValueNames()) k.DeleteValue(n); byte[] mine = [.. "DMIO:ID:"u8, .. self]; k.SetValue($@"\DosDevices\{w.Letter}:", mine, RegistryValueKind.Binary);
            }
            Unload(); hive = false;

            efi = "ZYXWVUTSRQPONMLKJIHGFED".First(c => !DriveInfo.GetDrives().Any(x => x.Name[0] == c)) + ":"; var volume = ""; for (var i = 0; i < 40 && volume.Length == 0; i++) { volume = Partitions.VolumeAt(target.Number, Mb) ?? ""; if (volume.Length == 0) await Task.Delay(250); }
            if (volume.Length == 0) throw new AppException("O Windows não mostrou a partição de início do disco novo."); BootStick.Tool(Mountvol, $"{efi} {volume}\\");
            BootStick.Tool(Path.Combine(Environment.SystemDirectory, "bcdboot.exe"), $"{letter}:\\Windows /s {efi} /f UEFI /nofirmwaresync"); // sem isso, ele se poria em primeiro na ordem de início deste PC
            if (!File.Exists(efi + @"\EFI\Boot\bootx64.efi") && !File.Exists(efi + @"\EFI\Boot\bootaa64.efi")) throw new AppException("O Windows não criou o arquivo que liga o disco novo.");
        }
        finally
        {
            if (hive) try { Unload(); } catch (AppException) { }
            if (efi is not null) try { BootStick.Tool(Mountvol, efi + " /D"); } catch (AppException) { }
        }
        void Unload() { GC.Collect(); GC.WaitForPendingFinalizers(); BootStick.Tool(Path.Combine(Environment.SystemDirectory, "reg.exe"), "unload HKLM\\" + hiveName); }
    }
    private static string Mountvol => Path.Combine(Environment.SystemDirectory, "mountvol.exe");

    private static bool Copy(DiskInfo source, PartInfo w, DiskInfo target, string device, Action<Live> report, CancellationToken ct)
    {
        using var alone = Eraser.Alone(); using var shot = new Snapshot(device); var shape = Shape.Of(shot, 0, w.Length) ?? throw new AppException("Não reconheci o formato do Windows (pode ser BitLocker). Não mexi em nada.");
        using (var a = new RawBlocks(source, false)) using (var old = new Eraser.PhysicalDisk(target)) { if (old.SectorSize != a.Sector || a.Sector != 512) throw new AppException("Os dois discos usam tamanhos de setor diferentes, e a cópia não ligaria."); old.Prepare(target); }
        using var write = new RawBlocks(target, true); foreach (var edge in new[] { 0, (target.Size - Mover.Unit) / 4096 * 4096 }) { write.Data[..Mover.Unit].Clear(); if (write.Write(edge, Mover.Unit) != 0) throw new AppException("O destino deu erro ao gravar."); }
        var map = shape.Used(shot.Handle, w.Length); var total = Math.Max(1, Cloner.Bytes(map)); var done = 0L; var meter = new Meter(report, "Copiando e conferindo o Windows", total, 2, 92);
        if (!Cloner.Copy(shot, 0, write, First, w.Length, map, n => meter.Tick(Math.Min(total, done += n)), ct)) return false; shape.Address(write, First, w.Length);
        // Partição de início, vazia: o bcdboot preenche
        var plan = FlashFormatter.PlanFat32(Boot, "SYSTEM"); for (long at = Mb; at < Mb + Math.Min(Boot, plan.ZeroUntil + Mb); at += Mb) { write.Data[..(int)Mb].Clear(); if (write.Write(at, (int)Mb) != 0) throw new AppException("O destino deu erro ao gravar."); }
        foreach (var (at, data) in plan.Parts) { var page = (Mb + at) & ~4095L; if (write.Read(page, 4096) != 0) throw new AppException("O destino deu erro ao ler."); data.CopyTo(write.Data[(int)(Mb + at - page)..]); if (write.Write(page, 4096) != 0) throw new AppException("O destino deu erro ao gravar."); }
        write.Flush(); DiskTable.New(write.Handle, true); var table = DiskTable.Read(write.Handle);
        byte[] Row(long at, long length, string type) { var r = new byte[144]; r[0] = 1; BitConverter.TryWriteBytes(r.AsSpan(16), length); new Guid(type).ToByteArray().CopyTo(r, 32); return DiskTable.Twin(r, true, "", at); }
        foreach (var r in new[] { Row(Mb, Boot, "c12a7328-f81f-11d2-ba4b-00a0c93ec93b"), Row(Mb + Boot, 16 * Mb, "e3c9e316-0b5c-4db8-817d-f92df00215ae"), Row(First, w.Length, "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7") }) table = DiskTable.With(table, r);
        DiskTable.Write(write.Handle, table); write.Flush(); return true;
    }

    private sealed class Snapshot : IBlocks, IDisposable
    {
        private readonly RawIo _io = new(CancellationToken.None, 120); public SafeFileHandle Handle { get; }
        public Snapshot(string device) { try { Handle = Native.Open(device, Native.GenericRead, flags: Native.NoBuffering); } catch (Win32Exception e) { _io.Dispose(); throw new AppException($"Não consegui abrir a foto do Windows ({e.Message}). Não mexi em nada."); } Native.Ioctl(Handle, 0x90083, [], 0); } // deixa ler até o último setor
        public Span<byte> Data => _io.Data; public int Read(long at, int count) => _io.Transfer(Handle, at, count, out _); public int Write(long at, int count) => 5; public int Flush() => 0; public void Dispose() { _io.Dispose(); Handle.Dispose(); }
    }
}
