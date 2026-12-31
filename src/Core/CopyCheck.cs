using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PoolDiskAudit.Core;

/// <summary>Copiou arquivos pro disco e leu de volta. Não guarda os nomes: isso vai pro histórico e pro PDF.</summary>
public sealed class CopyCheckResult
{
    public DateTime When { get; set; } = DateTime.Now;
    public int Files { get; set; }
    public long Bytes { get; set; }
    /// <summary>Voltaram diferentes do original.</summary>
    public int Wrong { get; set; }
    /// <summary>Deram erro ao gravar ou ler no destino.</summary>
    public int Failed { get; set; }
    /// <summary>Não deram pra ler na origem: não é culpa do destino.</summary>
    public int Unread { get; set; }
    public double WriteMbps { get; set; }
    public double ReadMbps { get; set; }
    public bool Stopped { get; set; }
    public bool Clean => !Stopped && Files > 0 && Wrong + Failed == 0;
}

/// <summary>Copia pra uma pasta nova e confere lendo do disco, e não da memória do Windows. Nunca apaga nem substitui nada.</summary>
public static unsafe class CopyCheck
{
    private const int Chunk = 4 << 20;
    private const FileOptions NoBuffering = (FileOptions)0x20000000;

    /// <summary>Cada arquivo escolhido e onde ele fica dentro da pasta nova.</summary>
    public static List<(string From, string To, long Size)> Plan(IEnumerable<string> picked)
    {
        var list = new List<(string, string, long)>(); var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deep = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Offline };
        foreach (var path in picked)
        {
            var folder = Directory.Exists(path); var top = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) ?? path;
            foreach (var file in folder ? Directory.EnumerateFiles(path, "*", deep) : [path])
            {
                var to = Path.GetRelativePath(top, file); var name = to;
                for (var n = 2; !used.Add(name); n++) name = Path.Combine(Path.GetDirectoryName(to) ?? "", $"{Path.GetFileNameWithoutExtension(to)} ({n}){Path.GetExtension(to)}");
                list.Add((file, name, new FileInfo(file).Length));
            }
        }
        return list;
    }

    /// <param name="changed">Só pros testes: mexe no arquivo entre gravar e conferir.</param>
    public static (CopyCheckResult Result, string Folder, List<string> Bad) Run(List<(string From, string To, long Size)> files, string root, string format, long free, Action<Live> report, CancellationToken ct, Action<string>? changed = null)
    {
        if (files.Count == 0) throw new AppException("Não achei nenhum arquivo aí.");
        var total = files.Sum(f => f.Size);
        if (total > free - Math.Max(8L << 20, files.Count * 32768L)) throw new AppException($"Não cabe: são {total / 1e9:N1} GB e tem {free / 1e9:N1} GB livres.");
        if (format.StartsWith("FAT", StringComparison.OrdinalIgnoreCase) && files.Any(f => f.Size > uint.MaxValue)) throw new AppException("Tem arquivo de 4 GB ou mais, e esse formato (FAT32) não aceita. Tire ele da lista ou use um disco em exFAT.");
        var folder = Path.Combine(root, $"Copia conferida {DateTime.Now:yyyy-MM-dd HH-mm-ss}"); Directory.CreateDirectory(folder);

        var r = new CopyCheckResult(); var bad = new List<string>(); var done = new List<(string To, long Size, byte[] Hash)>();
        var memory = NativeMemory.AlignedAlloc(Chunk, 4096); Span<byte> buffer = new(memory, Chunk); double wrote = 0, read = 0; long at = 0;
        try
        {
            var meter = new Meter(report, "Copiando seus arquivos", Math.Max(1, total), 0, 50, total);
            foreach (var (from, to, size) in files)
            {
                if (ct.IsCancellationRequested) break;
                var target = Path.Combine(folder, to); FileStream source;
                try { source = new(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { r.Unread++; at += size; continue; }
                using (source) using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!); long length = 0;
                        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1); var broken = false;
                        while (!ct.IsCancellationRequested)
                        {
                            int n; try { n = source.Read(buffer); } catch (IOException) { broken = true; break; }
                            if (n == 0) break;
                            hash.AppendData(buffer[..n]); var clock = Stopwatch.GetTimestamp(); output.Write(buffer[..n]); output.Flush(true); wrote += Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
                            length += n; at += n; meter.Tick(Math.Min(at, total));
                        }
                        if (broken) r.Unread++; else if (!ct.IsCancellationRequested) done.Add((to, length, hash.GetHashAndReset()));
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        if (!Directory.Exists(root)) throw new AppException("O disco sumiu no meio da cópia. Tire, ligue direto numa porta do PC e tente de novo.");
                        r.Failed++; bad.Add(to);
                    }
            }
            foreach (var x in done) changed?.Invoke(Path.Combine(folder, x.To));
            var bytes = Math.Max(1, done.Sum(d => d.Size)); at = 0; meter = new Meter(report, "Conferindo a cópia", bytes, 50, 50);
            foreach (var (to, size, hash) in done)
            {
                if (ct.IsCancellationRequested) break;
                using var check = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                try
                {
                    using var input = File.OpenHandle(Path.Combine(folder, to), FileMode.Open, FileAccess.Read, FileShare.Read, NoBuffering); long offset = 0;
                    while (!ct.IsCancellationRequested)
                    {
                        var clock = Stopwatch.GetTimestamp(); var n = RandomAccess.Read(input, buffer, offset); read += Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
                        if (n == 0) break;
                        check.AppendData(buffer[..n]); offset += n; at += n; meter.Tick(Math.Min(at, bytes)); if (n < Chunk) break;
                    }
                    if (ct.IsCancellationRequested) break;
                    r.Files++; r.Bytes += size;
                    if (offset != size || !check.GetHashAndReset().AsSpan().SequenceEqual(hash)) { r.Wrong++; bad.Add(to); }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (!Directory.Exists(root)) throw new AppException("O disco sumiu na hora de conferir. Tire, ligue direto numa porta do PC e tente de novo.");
                    r.Failed++; bad.Add(to);
                }
            }
        }
        finally { NativeMemory.AlignedFree(memory); }
        r.Stopped = ct.IsCancellationRequested;
        if (wrote > 0) r.WriteMbps = done.Sum(d => d.Size) / 1e3 / wrote; if (read > 0) r.ReadMbps = r.Bytes / 1e3 / read;
        return (r, folder, bad);
    }
}

/// <summary>O que não vem do disco em si, mas do uso: sumiços e cópia conferida. Entra por cima do veredito pronto.</summary>
public static class Extras
{
    public static void Apply(Report r, List<Drop> drops)
    {
        var add = new List<Reason>(); if (DropStore.Tell(drops, r.When) is { } gone) add.Add(gone);
        if (r.CopyCheck is { } c && c.Files + c.Failed > 0)
            add.Add(c.Wrong + c.Failed > 0
                ? new(r.Disk.Flash ? Level.Ruim : Level.Cuidado, $"{c.Wrong + c.Failed} arquivo(s) não chegaram iguais", $"Copiei e li de volta: {c.Wrong} voltaram diferentes e {c.Failed} deram erro. " + (r.Disk.Flash ? "Não confie nele." : "Pode ser o disco, o cabo, o adaptador ou a memória do PC. Não guarde nada importante até descobrir."))
                : new(Level.Bom, "Cópia conferida", $"{c.Files} arquivo(s), {c.Bytes / 1e9:0.##} GB: todos voltaram iguais. Vale pro que foi copiado, não pro disco inteiro."));
        if (add.Count == 0) return;
        var v = r.Verdict; var worst = add.Max(x => x.Level); var reasons = v.Reasons.Concat(add).OrderByDescending(x => x.Level).ToList();
        if (worst <= v.Level || worst < Level.Cuidado) { r.Verdict = v with { Reasons = reasons }; return; }
        r.Verdict = v with
        {
            Level = worst, Reasons = reasons, Score = v.Score is null && worst == Level.Cuidado ? null : Math.Min(v.Score ?? 100, worst == Level.Ruim ? 20 : 65),
            Headline = worst == Level.Ruim ? "Não use mais" : "Toma cuidado", Advice = worst == Level.Ruim ? "Salve o que for importante agora e troque." : "Copie o que é importante pra outro lugar."
        };
    }
}
