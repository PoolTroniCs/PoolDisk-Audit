using Microsoft.Win32.SafeHandles;

namespace PoolDiskAudit.Core;

/// <param name="Inside">Fica dentro de arquivos num pendrive (Xbox 360 antigo), e não direto no disco.</param>
/// <param name="Why">Por que não abre. Nulo quando abre.</param>
public sealed record Spot(long Start, long Length, string System, string Label, long? Free, string? ReadOnly, string? Why, bool Inside = false);
public sealed record CarryResult(int Files, int Folders, long Bytes, List<string> Problems, string? Folder, bool Stopped);

/// <summary>Navega em Linux e Xbox 360: abre, copia pro PC e traz do PC.</summary>
public static class Explorer
{
    // Onde o Xbox 360 guarda cada parte do HD dele, e os pontos usados dentro de um pendrive.
    private static readonly (long At, long Length)[] Xbox = [(0x130EB0000, 0), (0x80080000, 0xA0E30000), (0x120EB0000, 0x10000000), (0x80000, 0x80000000), (0x10C080000, 0xCE30000), (0x118EB0000, 0x8000000), (0x20000000, 0), (0x8000400, 0x47FF000), (0x8115200, 0x8000000), (0x12000400, 0xDFFFC00), (0, 0)];

    private static string LogOf(string folder, DiskInfo disk, long start, bool inside) => Path.Combine(Directory.CreateDirectory(folder).FullName, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{RescueState.TargetOf(disk)}|{start}|{inside}")))[..24] + ".mudanca");

    private static AlienVolume? Any(Ledger l) => (AlienVolume?)ExtVolume.Open(l) ?? Fatx.Open(l);

    /// <summary>As partições que o próprio Windows abre. Servem pra explicar quando aqui não tem nada pra mostrar.</summary>
    public static List<PartInfo> Plain(DiskLayout d) => [.. d.Parts.Where(p => p.Letter.Length > 0 && p.System is not ("" or "RAW"))];

    /// <summary>Pendrive que um Xbox 360 já configurou: tem a pasta escondida dele.</summary>
    public static bool FromXbox(DiskInfo d) => d.Bus == "USB" && d.Letters.Any(l => { try { return File.Exists(l[..1] + @":\Xbox360\Data0000"); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } });

    public static List<Spot> Find(DiskInfo disk, string logs)
    {
        var d = Partitions.Read(disk); var list = new List<Spot>();
        var places = d.Style == "RAW" || d.Parts.Count == 0 ? [(0L, disk.Size)] : d.Parts.Where(p => p.Kind == "Linux" || p.Kind == "Dados" && p.System is "" or "RAW").Select(p => (p.Start, p.Length)).ToList();
        using (var io = new RawBlocks(disk, false))
        {
            foreach (var (at, length) in places) if (Look(io, at, length) is { } s) list.Add(s);
            if (d.Style == "RAW" || d.Parts.Count == 0) foreach (var (at, size) in Xbox) if (at < disk.Size && !list.Exists(x => x.Start == at) && io.Read(at / 4096 * 4096, 4096) == 0 && io.Data.Slice((int)(at % 4096), 4).SequenceEqual("XTAF"u8) && Look(io, at, size == 0 ? disk.Size - at : size) is { } x) list.Add(x);
        }
        if (Joined.In(disk) is { } files) using (files)
            foreach (var (at, size) in Xbox) if (at + 4096 < files.Length && files.Read(at, 512) == 0 && files.Data[..4].SequenceEqual("XTAF"u8) && Look(files, at, size == 0 ? files.Length - at : Math.Min(size, files.Length - at)) is { } x) list.Add(x with { Inside = true });
        return [.. list.Select(s => disk.IsSystem && s.Why is null ? s with { ReadOnly = "Fica no disco do Windows, então aqui só dá pra ler." } : s)];
        Spot? Look(IBlocks io, long at, long length)
        {
            try
            {
                if (File.Exists(LogOf(logs, disk, at, io is Joined))) Use(disk, at, length, io is Joined, false, logs, _ => 0); // termina o que ficou no meio
                if (Any(new(io, at, length, null)) is { } v) return new(at, length, v.System, v.Label, v.Free, v.ReadOnly, null);
                if (io.Read(at, 1 << 17) != 0) return new(at, length, "?", "", null, null, "O começo dela não lê. Pode ser defeito no disco."); var b = io.Data;
                var name = b[..4].SequenceEqual("XFSB"u8) ? "XFS" : b.Slice(0x10040, 8).SequenceEqual("_BHRfS_M"u8) ? "Btrfs" : b[..4].SequenceEqual("LUKS"u8) ? "LUKS" : b.Slice(512, 8).SequenceEqual("LABELONE"u8) ? "LVM" : b.Slice(4086, 10).SequenceEqual("SWAPSPACE2"u8) ? "swap" : null;
                return name is null ? null : new(at, length, name, "", null, null, name switch { "LUKS" => "Está criptografado pelo Linux. Só abre com a senha, no próprio Linux.", "swap" => "É a memória de apoio do Linux. Não tem arquivos.", "LVM" => "O Linux juntou essa partição com outras (LVM). Isso eu ainda não abro.", _ => $"É {name}, outro formato do Linux. Esse eu ainda não abro." });
            }
            catch (AppException e) { return new(at, length, "?", "", null, null, e.Message); }
        }
    }

    /// <summary>A pessoa disse que já verificou o disco no aparelho dele. Volta a poder gravar.</summary>
    public static void Trust(DiskInfo disk, long start, bool inside, string logs) => File.Delete(LogOf(logs, disk, start, inside) + ".velho");

    public static T Use<T>(DiskInfo disk, long start, long length, bool inside, bool write, string logs, Func<AlienVolume, T> work)
    {
        if (write && disk.IsSystem) throw new AppException("No disco do Windows eu só leio.");
        var log = LogOf(logs, disk, start, inside); var touch = write || File.Exists(log) && !disk.IsSystem; var io = inside ? (IBlocks)(Joined.In(disk, touch) ?? throw new AppException("Não achei mais os arquivos do Xbox nesse pendrive.")) : new RawBlocks(disk, touch); LockedVolume? held = null;
        try
        {
            if (!inside && touch && Partitions.VolumeAt(disk.Number, start) is not null) held = LockedVolume.Take(disk, start);
            if (touch) Ledger.Finish(io, start, length, log);
            var v = Any(new(io, start, length, touch ? log : null)) ?? throw new AppException("Não reconheço mais esse formato. Abra o Explorador de novo.");
            if (File.Exists(log + ".velho")) v.Forbid(AlienVolume.Doubt); return work(v);
        }
        finally { held?.Dispose(); (io as IDisposable)?.Dispose(); }
    }

    /// <summary>Copia arquivos e pastas pra uma pasta nova no PC.</summary>
    public static CarryResult Out(AlienVolume v, string folder, IReadOnlyList<string> names, string into, Action<Live> report, CancellationToken ct)
    {
        var files = new List<(string From, string To, long Size, DateTime? When)>(); var folders = new List<string>(); var problems = new List<string>(); var stopped = false;
        var root = Path.Combine(into, Recoverer.SafeName($"Do {v.System} {DateTime.Now:yyyy-MM-dd HH-mm-ss}"));
        void Walk(string path, string to, int deep)
        {
            ct.ThrowIfCancellationRequested(); if (deep > 60) { problems.Add($"{path}: pasta dentro de pasta demais"); return; }
            List<AlienItem> items; try { items = v.List(path); } catch (AppException e) { problems.Add($"{path}: {e.Message}"); return; }
            Add(path, items, to, deep);
        }
        void Add(string path, IEnumerable<AlienItem> items, string to, int deep)
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // no Linux "A" e "a" são dois arquivos
            foreach (var i in items)
            {
                var from = AlienVolume.Join(path, i.Name); if (i.Blocked is { } why) { problems.Add($"{from}: {why}"); continue; }
                var name = Recoverer.SafeName(i.Name); for (var n = 2; !used.Add(name); n++) name = Recoverer.SafeName($"{Path.GetFileNameWithoutExtension(i.Name)} ({n}){Path.GetExtension(i.Name)}");
                var target = Path.Combine(to, name); if (i.Folder) { folders.Add(target); Walk(from, target, deep + 1); } else files.Add((from, target, i.Size, i.When));
            }
        }
        try
        {
            var chosen = names.ToHashSet(); Add(folder, v.List(folder).Where(i => chosen.Contains(i.Name)), root, 0); var total = files.Sum(f => f.Size);
            if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(into))!).AvailableFreeSpace < total + (64L << 20)) throw new AppException("Não cabe nessa pasta. Escolha um disco com mais espaço.");
            Directory.CreateDirectory(root); foreach (var f in folders) Directory.CreateDirectory(f); var meter = new Meter(report, "Copiando pro PC", Math.Max(1, total), 0, 100); var done = 0L; var ok = 0;
            foreach (var f in files)
            {
                try { using (var o = new FileStream(f.To, FileMode.CreateNew, FileAccess.Write)) v.CopyOut(f.From, o, n => meter.Tick(Math.Min(total, done += n)), ct); if (f.When is { Year: > 1980 } w) File.SetLastWriteTime(f.To, w); ok++; }
                catch (OperationCanceledException) { File.Delete(f.To); stopped = true; break; }
                catch (AppException e) { File.Delete(f.To); problems.Add($"{f.From}: {e.Message}"); }
            }
            return new(ok, folders.Count, done, problems, root, stopped);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new AppException("Não consegui gravar nessa pasta: " + e.Message); }
    }

    /// <summary>Traz arquivos e pastas do PC. Nunca substitui: se já existe, entra com outro nome.</summary>
    public static CarryResult In(AlienVolume v, string folder, IReadOnlyList<string> paths, Action<Live> report, CancellationToken ct)
    {
        if (v.ReadOnly is { } why) throw new AppException(why); var problems = new List<string>(); var items = new List<(FileInfo? File, string To)>(); var all = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        var here = v.List(folder).Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        void Walk(DirectoryInfo d, string to) { items.Add((null, to)); foreach (var x in d.EnumerateFileSystemInfos("*", all)) Put(x, AlienVolume.Join(to, x.Name)); }
        void Put(FileSystemInfo x, string to) { if (v.WhyName(AlienVolume.Split(to)[^1]) is { } no) problems.Add($"{x.Name}: {no}"); else if (x is DirectoryInfo d) Walk(d, to); else items.Add(((FileInfo)x, to)); }
        try
        {
            foreach (var p in paths)
            {
                FileSystemInfo x = Directory.Exists(p) ? new DirectoryInfo(p) : new FileInfo(p); var name = x.Name;
                for (var n = 2; !here.Add(name); n++) name = x is DirectoryInfo ? $"{x.Name} ({n})" : $"{Path.GetFileNameWithoutExtension(x.Name)} ({n}){x.Extension}"; Put(x, AlienVolume.Join(folder, name));
            }
            var total = items.Sum(i => i.File?.Length ?? 0); if (v.Free is { } free && free < total + (4L << 20)) throw new AppException("Não cabe nesse disco."); var meter = new Meter(report, "Copiando e conferindo", Math.Max(1, total), 0, 100); long done = 0; int files = 0, folders = 0;
            foreach (var (f, to) in items)
            {
                var i = to.LastIndexOf('/'); var (at, name) = (i <= 0 ? "/" : to[..i], to[(i + 1)..]);
                try { ct.ThrowIfCancellationRequested(); if (f is null) { v.MakeFolder(at, name); folders++; continue; } using var s = f.Open(FileMode.Open, FileAccess.Read, FileShare.Read); v.CopyIn(at, name, s, s.Length, f.LastWriteTime, n => meter.Tick(Math.Min(total, done += n)), ct); files++; }
                catch (OperationCanceledException) { return new(files, folders, done, problems, null, true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problems.Add($"{name}: {e.Message}"); }
                catch (AppException e) { return new(files, folders, done, [.. problems, $"Parei em {name}: {e.Message}"], null, false); } // disco cheio ou com defeito: não insiste
            }
            return new(files, folders, done, problems, null, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new AppException("Não consegui ler os arquivos do PC: " + e.Message); }
    }

    /// <summary>Apaga arquivos e pastas com tudo dentro. Não tem lixeira.</summary>
    public static int Delete(AlienVolume v, string folder, IReadOnlyList<string> names, CancellationToken ct)
    {
        var n = 0; foreach (var name in names) Down(AlienVolume.Join(folder, name), v.List(folder).Find(i => i.Name == name)?.Folder == true, 0); return n;
        void Down(string path, bool isFolder, int deep) { ct.ThrowIfCancellationRequested(); if (deep > 60) throw new AppException("Tem pasta dentro de pasta demais."); if (isFolder) foreach (var i in v.List(path)) Down(AlienVolume.Join(path, i.Name), i.Folder, deep + 1); v.Remove(path); n++; }
    }

    /// <summary>No pendrive, o Xbox 360 guarda o disco dele em arquivos Data0000, Data0001... seguidos.</summary>
    private sealed class Joined : IBlocks, IDisposable
    {
        private readonly List<(long At, long Size, SafeFileHandle File)> _files = []; private readonly RawIo _io = new(CancellationToken.None, 60); public long Length { get; private set; } public Span<byte> Data => _io.Data;
        public static Joined? In(DiskInfo disk, bool write = false)
        {
            foreach (var l in disk.Letters)
            {
                var folder = l[..1] + @":\Xbox360"; var j = new Joined();
                try { if (!Directory.Exists(folder)) continue; foreach (var f in Directory.GetFiles(folder, "Data????").Order(StringComparer.OrdinalIgnoreCase)) { var s = File.OpenHandle(f, FileMode.Open, write ? FileAccess.ReadWrite : FileAccess.Read, FileShare.Read, (FileOptions)0x20000000); var size = RandomAccess.GetLength(s); j._files.Add((j.Length, size, s)); j.Length += size; } if (j.Length > 0) return j; j.Dispose(); } // sem a memória do Windows no meio: a conferência tem que ler do pendrive
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { j.Dispose(); if (write) throw new AppException("Outro programa está usando esse pendrive. Feche ele e tente de novo."); }
            }
            return null;
        }
        private int Do(long at, int count, bool write)
        {
            if (at < 0 || at + count > Length) return 38;
            try { for (var done = 0; done < count;) { var (from, size, f) = _files.Last(x => x.At <= at + done); var o = at + done - from; var n = (int)Math.Min(count - done, size - o); if (n <= 0) return 38; var part = Data.Slice(done, n); if (write) RandomAccess.Write(f, part, o); else if (RandomAccess.Read(f, part, o) != n) return 38; done += n; } return 0; } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return 1; }
        }
        public int Read(long at, int count) => Do(at, count, false); public int Write(long at, int count) => Do(at, count, true);
        public int Flush() { try { foreach (var f in _files) RandomAccess.FlushToDisk(f.File); return 0; } catch (IOException) { return 1; } }
        public void Dispose() { _files.ForEach(f => f.File.Dispose()); _io.Dispose(); }
    }
}
