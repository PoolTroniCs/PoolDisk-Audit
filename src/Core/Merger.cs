using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PoolDiskAudit.Core;

/// <summary>Leva os arquivos da partição vizinha pra uma pasta nova da que fica, e compara um por um. Quem chama só apaga a vizinha se isto terminar.</summary>
public static unsafe class Merger
{
    private static readonly string[] Skip = ["System Volume Information", "$RECYCLE.BIN"];
    private sealed record Item(string Path, long Size, DateTime When);

    public static void Carry(PartInfo gone, PartInfo keep, Action<Live> report, CancellationToken ct) => Carry(gone.Letter + ":\\", keep.Letter + ":\\", gone.System == "NTFS", $"De {gone.Letter}" + (gone.Label.Length > 0 ? " - " + gone.Label : ""), report, ct);

    public static string Carry(string from, string into, bool ntfs, string name, Action<Live> report, CancellationToken ct)
    {
        const string safe = "Não apaguei nada.";
        var list = List(from); var total = Math.Max(1, list.Sum(i => i.Size)); var drive = new DriveInfo(into);
        if (list.Sum(i => i.Size + 8192) + (256L << 20) > drive.AvailableFreeSpace) throw new AppException($"os arquivos não cabem na que fica. {safe}");
        name = string.Concat(name.Split(Path.GetInvalidFileNameChars())).Trim(' ', '.'); var folder = Path.Combine(into, name);
        for (var i = 2; Directory.Exists(folder) || File.Exists(folder); i++) folder = Path.Combine(into, $"{name} ({i})");
        Directory.CreateDirectory(folder); var good = false;
        try
        {
            // O robocopy do Windows leva junto data, permissão e os dados escondidos do NTFS.
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "robocopy.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (var a in new[] { from, folder, "/E", ntfs ? "/COPY:DATSO" : "/COPY:DAT", "/DCOPY:DAT", "/R:1", "/W:1", "/NP", "/NFL", "/NDL", "/NJH", "/NJS", "/XD" }.Concat(Skip.Select(s => Path.Combine(from, s)))) info.ArgumentList.Add(a);
            using (var p = Process.Start(info) ?? throw new AppException("não consegui abrir o robocopy do Windows. " + safe))
            {
                p.OutputDataReceived += (_, _) => { }; p.BeginOutputReadLine(); var free = drive.AvailableFreeSpace; var meter = new Meter(report, "Levando os arquivos", total, 0, 50, total);
                while (!p.WaitForExit(400))
                {
                    if (ct.IsCancellationRequested) { p.Kill(); p.WaitForExit(); throw new AppException("você parou. " + safe); }
                    meter.Tick(Math.Clamp(free - drive.AvailableFreeSpace, 0, total));
                }
                if (p.ExitCode >= 8) throw new AppException($"o Windows não conseguiu copiar todos os arquivos. {safe}");
            }
            var check = new Meter(report, "Comparando um por um", total, 50, 50); var at = 0L; const int size = 4 << 20;
            void* a1 = NativeMemory.AlignedAlloc(size, 4096), b1 = NativeMemory.AlignedAlloc(size, 4096);
            try
            {
                foreach (var i in list)
                {
                    var copy = Path.Combine(folder, Path.GetRelativePath(from, i.Path));
                    if (!File.Exists(copy) || new FileInfo(copy).Length != i.Size) throw new AppException($"faltou um arquivo na cópia ({Path.GetFileName(i.Path)}). {safe}");
                    using var x = File.OpenHandle(i.Path, FileMode.Open, FileAccess.Read, FileShare.Read, (FileOptions)0x20000000); using var y = File.OpenHandle(copy, FileMode.Open, FileAccess.Read, FileShare.Read, (FileOptions)0x20000000);
                    for (long o = 0; o < i.Size;)
                    {
                        if (ct.IsCancellationRequested) throw new AppException("você parou. " + safe);
                        var n = RandomAccess.Read(x, new Span<byte>(a1, size), o); var m = RandomAccess.Read(y, new Span<byte>(b1, size), o);
                        if (n == 0 || n != m || !new Span<byte>(a1, n).SequenceEqual(new(b1, n))) throw new AppException($"um arquivo não chegou igual ({Path.GetFileName(i.Path)}). {safe}");
                        o += n; check.Tick(at += n);
                    }
                }
            }
            finally { NativeMemory.AlignedFree(a1); NativeMemory.AlignedFree(b1); }
            if (!List(from).SequenceEqual(list)) throw new AppException($"alguém mexeu nos arquivos enquanto eu copiava. {safe}");
            File.SetAttributes(folder, FileAttributes.Directory); good = true; return folder; // a raiz de um disco é escondida, e a pasta herdaria isso
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception) { throw new AppException($"não consegui ler ou gravar um arquivo ({e.Message}) {safe}"); }
        finally { if (!good) Clean(folder); }
    }

    /// <summary>A pasta foi criada agora mesmo por nós: se não terminou, some.</summary>
    private static void Clean(string folder)
    {
        try { foreach (var f in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(folder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static List<Item> List(string root)
    {
        var list = new List<Item>(); var all = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        void Walk(string folder, bool top)
        {
            foreach (var x in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", all))
            {
                if (top && Skip.Contains(x.Name, StringComparer.OrdinalIgnoreCase)) continue;
                if (x.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new AppException($"tem atalho especial do Windows nela ({x.Name}), e juntar quebraria ele. Não mexi em nada.");
                if (x is FileInfo f) list.Add(new(f.FullName, f.Length, f.LastWriteTimeUtc)); else Walk(x.FullName, false);
            }
        }
        try { Walk(root, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new AppException($"o Windows não deixou ler tudo nela ({e.Message}) Não mexi em nada."); }
        return [.. list.OrderBy(i => i.Path, StringComparer.Ordinal)];
    }
}
