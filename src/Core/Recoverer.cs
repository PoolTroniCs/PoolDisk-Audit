using System.Text;
using System.Text.RegularExpressions;
using static PoolDiskAudit.Core.RawSource;

namespace PoolDiskAudit.Core;

/// <summary>Uma recuperação aberta: o que o diagnóstico disse e tudo que foi achado até agora.</summary>
public sealed class Recovery
{
    public List<Reason> Diagnosis { get; } = [];
    public RecoverTree Tree { get; } = new();
    public bool Scanned { get; set; }
    /// <summary>Busca por tipo que parou no meio e pode continuar.</summary>
    public CarveResult? Paused { get; set; }
    internal HashSet<long> Opened { get; } = [];
}

public sealed record SaveGroup(string Name, int Files, long Bytes);
public sealed record SaveProblem(string Why, string Path);
public sealed record SaveResult(int Saved, long Bytes, int Empty, int Damaged, int Failed, int Blocked, bool Stopped, string Folder, string Summary, List<SaveGroup> Groups, List<SaveProblem> Problems, int Unsure = 0);

/// <summary>Recupera arquivos de disco em RAW. O disco nunca é gravado: tudo vai pra uma pasta em outro disco.</summary>
public static partial class Recoverer
{
    private sealed record Part(long Start, long Length);

    /// <summary>Nomes que a controladora mostra quando perde o firmware. Nesse estado, os dados não chegam ao Windows.</summary>
    [GeneratedRegex(@"SATAFIRM|SANDFORCE|^SM2[23]\d\d|^YS90\d\d|^PS\d{4}$", RegexOptions.IgnoreCase)] private static partial Regex DeadController();

    public static Recovery Open(RawSource s, string model, bool sick, Action<double, string> progress, CancellationToken ct)
    {
        var r = new Recovery();
        void Say(Level level, string title, string text) => r.Diagnosis.Add(new(level, title, text));
        if (DeadController().IsMatch(model.Trim()))
            Say(Level.Ruim, "A controladora do SSD parece ter morrido", $"\"{model}\" é o nome que aparece quando ela perde o programa interno. Os arquivos não chegam ao Windows, e programa comum não resolve: só ferramenta do chip ou empresa de recuperação.");

        // Amostra: o disco está lendo? Tem alguma coisa gravada?
        int failed = 0, empty = 0; const int points = 100; var spot = new byte[64 << 10];
        for (var i = 0; i < points && !s.Careful; i++)
        {
            ct.ThrowIfCancellationRequested(); progress(i * .1, "Vendo se o disco está lendo");
            if (s.Read((long)((i + .5) / points * Math.Max(0, s.Size - spot.Length)) / Align * Align, spot) > 0) failed++;
            else if (!spot.AsSpan().ContainsAnyExcept((byte)0)) empty++;
        }
        if (failed > 0 || sick) Say(Level.Cuidado, failed > 0 ? $"{failed} de {points} pontos não leram" : "Esse disco está em vermelho", "Use Copiar pra outro disco primeiro, e recupere os arquivos da cópia. Insistir aqui pode acabar com ele.");

        progress(10, "Procurando as partições");
        var parts = Partitions(s); var opened = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var p = parts[i]; var name = $"Partição {i + 1}"; var share = 88.0 / parts.Count; var from = 10 + i * share;
            if (Mount(s, r, p.Start, p.Length, name, x => progress(from + x * share / 100, $"Lendo a lista de arquivos da partição {i + 1}"), ct)) { opened++; continue; }
            var (level, what) = Describe(s, p);
            if (what is not null) Say(level, $"{name}, {Size(p.Length)}: {what.Value.Title}", what.Value.Text);
        }
        if (opened == 0 && empty == points) Say(Level.Ruim, "O disco está vazio", "Todos os pontos que olhei só têm zeros. Ou ele foi zerado, ou o SSD descartou os dados depois de uma formatação (TRIM). Quase nunca dá pra recuperar.");
        else if (parts.Count == 0) Say(Level.Cuidado, "Não achei a tabela de partições", "Faça a Busca por tipo: ela lê o disco inteiro e também procura partições perdidas.");
        else if (opened > 0) Say(Level.Bom, "Achei a lista de arquivos", "Escolha o que quer e salve em outro disco. Se faltar alguma coisa, faça a Busca por tipo.");
        else if (r.Diagnosis.Count == 0) Say(Level.Cuidado, "Não consegui abrir nenhuma partição", "Faça a Busca por tipo.");
        return r;
    }

    private static string Size(long b) => b >= 1e12 ? $"{b / 1e12:0.#} TB" : b >= 1e9 ? $"{b / 1e9:0} GB" : $"{b / 1e6:0} MB";

    private static bool Mount(RawSource s, Recovery r, long start, long length, string name, Action<double> progress, CancellationToken ct, long mftAt = -1)
    {
        if (r.Opened.Contains(start)) return true;
        int root; (int Files, int Folders) n; string how; string kind;
        if ((mftAt >= 0 ? Ntfs.FromMft(s, mftAt) : Ntfs.Open(s, start, length)) is { } ntfs)
        {
            if (!r.Opened.Add(ntfs.Start)) return true;
            kind = "NTFS"; root = r.Tree.Add(0, $"{name} (NTFS)", true); n = ntfs.Load(s, r.Tree, root, progress, ct); how = ntfs.How;
            if (ntfs.Broken > 0) how += $", {ntfs.Broken} registros estragados";
        }
        else if (ExFat.Open(s, start) is { } fat)
        {
            r.Opened.Add(start); kind = "exFAT"; root = r.Tree.Add(0, $"{name} (exFAT)", true); n = fat.Load(s, r.Tree, root, progress, ct); how = fat.How;
        }
        else if (Fat32.Open(s, start) is { } old)
        {
            r.Opened.Add(start); kind = "FAT32"; root = r.Tree.Add(0, $"{name} (FAT32)", true); n = old.Load(s, r.Tree, root, progress, ct); how = old.How;
        }
        else return false;
        r.Diagnosis.Add(new(n.Files > 0 ? Level.Bom : Level.Cuidado, $"{name}, {kind}: {n.Files:N0} arquivos", $"Sistema de arquivos: {how}."));
        return true;
    }

    private static (Level, (string Title, string Text)?) Describe(RawSource s, Part p)
    {
        var d = new byte[4096]; if (s.Read(p.Start, d) > 0) return (Level.Ruim, ("o começo não lê", s.Careful ? "Faça a Busca por tipo." : "Use Copiar pra outro disco primeiro."));
        if (d.AsSpan(3, 8).SequenceEqual("-FVE-FS-"u8)) return (Level.Cuidado, ("protegida com BitLocker", "Desbloqueie no Windows com a senha ou a chave de recuperação. Sem ela, ninguém lê os arquivos."));
        if (d.AsSpan(82, 5).SequenceEqual("FAT32"u8)) return (Level.Cuidado, ("FAT32 muito estragado", "Não consegui abrir a lista de arquivos. Faça a Busca por tipo."));
        if (U16(d, 1080) == 0xEF53) return (Level.Cuidado, ("Linux (ext4)", "Ainda não leio a lista de arquivos desse formato. A Busca por tipo funciona."));
        if (d.AsSpan(32, 4).SequenceEqual("NXSB"u8) || d.AsSpan(1024, 2).SequenceEqual("H+"u8)) return (Level.Cuidado, ("Mac", "Ainda não leio a lista de arquivos desse formato. A Busca por tipo pode achar alguma coisa."));
        if (p.Length < 1L << 30) return (Level.Bom, null); // partições pequenas de inicialização
        return (Level.Cuidado, ("não reconheci o formato", "Pode estar muito estragada, ou ser de console: PS4 e PS5 criptografam o disco, e aí não dá. Faça a Busca por tipo."));
    }

    private static List<Part> Partitions(RawSource s)
    {
        var list = new List<Part>(); var b = new byte[512];
        void Add(long start, long length) { if (start >= 0 && length > 0 && start < s.Size && !list.Exists(x => x.Start == start)) list.Add(new(start, Math.Min(length, s.Size - start))); }
        bool Boot(long at) => s.Get(at, b) && (b.AsSpan(3, 8).SequenceEqual("NTFS    "u8) || b.AsSpan(3, 8).SequenceEqual("EXFAT   "u8) || b.AsSpan(3, 8).SequenceEqual("-FVE-FS-"u8) || Fat32.IsBoot(b));
        if (Boot(0)) { Add(0, s.Size); return list; } // pendrive sem tabela
        foreach (var sector in new[] { 512, 4096 })
            foreach (var at in new[] { sector, s.Size - sector }) // a tabela GPT e a cópia dela no final
            {
                if (list.Count > 0 || !s.Get(at, b) || !b.AsSpan(0, 8).SequenceEqual("EFI PART"u8)) continue;
                long table = I64(b, 72) * sector; int count = (int)Math.Min(U32(b, 80), 256), size = (int)U32(b, 84);
                if (size is < 128 or > 4096) continue;
                var e = new byte[128];
                for (var i = 0; i < count; i++)
                {
                    if (!s.Get(table + (long)i * size, e) || !e.AsSpan(0, 16).ContainsAnyExcept((byte)0)) continue;
                    if (U32(e, 0) is 0xE3C9E316 or 0xC12A7328 or 0xDE94BBA4) continue; // reservada, inicialização e recuperação do Windows
                    Add(I64(e, 32) * sector, (I64(e, 40) - I64(e, 32) + 1) * sector);
                }
            }
        if (list.Count == 0 && s.Get(0, b) && U16(b, 510) == 0xAA55) Mbr(0, 0, 0);
        void Mbr(long at, long extended, int depth)
        {
            var m = new byte[512]; if (depth > 64 || !s.Get(at, m) || U16(m, 510) != 0xAA55) return;
            for (var i = 446; i < 510; i += 16)
            {
                // Alguns adaptadores USB contam em setores de 4096.
                var unit = !Boot(U32(m, i + 8) * 512L) && U32(m, i + 8) > 0 && Boot(U32(m, i + 8) * 4096L) ? 4096L : 512;
                long first = U32(m, i + 8) * unit, length = U32(m, i + 12) * unit; if (m[i + 4] is 0 or 0xEE || length == 0) continue;
                if (m[i + 4] is 5 or 15) { var chain = extended == 0 ? first : extended; Mbr(extended == 0 ? first : extended + first, chain, depth + 1); }
                else Add((depth == 0 ? 0 : at) + first, length);
            }
        }
        if (list.Count == 0) foreach (var at in new[] { 1L << 20, 63 * 512, 16L << 20, 17L << 20, 128L << 20, 129L << 20 }) if (Boot(at)) Add(at, s.Size - at);
        return list;
    }

    /// <summary>Busca por tipo no disco inteiro. Também abre partições perdidas que aparecerem.</summary>
    public static CarveResult Scan(RawSource s, Recovery r, Action<Live> report, Action<int, string> cell, CancellationToken ct, HeatPause? rest = null, CarveResult? state = null, Action<CarveResult>? save = null)
    {
        var old = state is { Done: true } ? $" de {state.When:dd/MM/yyyy HH:mm}" : "";
        var found = Carver.Run(s, report, cell, ct, rest, state, save); r.Paused = found.Done ? null : found;
        if (!found.Stopped)
        {
            var n = 0;
            foreach (var at in found.NtfsMft) Try(-1, at);
            foreach (var at in found.ExFat) { Try(at, -1); Try(at - 12 * 512, -1); Try(at - 12 * 4096, -1); } // pode ser a cópia
            foreach (var at in found.Fat32) { Try(at, -1); Try(at - 6 * 512, -1); Try(at - 6 * 4096, -1); }
            void Try(long start, long mft)
            {
                if (mft < 0 && start < 0) return;
                var before = r.Opened.Count;
                try { Mount(s, r, start, 0, $"Partição perdida {n + 1}", _ => { }, ct, mft); } catch (OperationCanceledException) { }
                if (r.Opened.Count > before) n++;
            }
        }
        var root = r.Tree.Add(0, r.Scanned ? $"Busca por tipo, {DateTime.Now:HH:mm}" : "Busca por tipo", true); r.Scanned = true;
        // O que já apareceu com nome e pasta não precisa vir de novo sem nome.
        var named = r.Tree.All.Where(n => !n.Deleted && n.Blocked is null && n.Content is { Start: >= 0 }).Select(n => n.Content!.Start).ToHashSet();
        var files = found.Files.Where(f => !named.Contains(f.At)).ToList(); var repeated = found.Files.Count - files.Count;
        foreach (var group in files.GroupBy(f => f.Group).OrderBy(g => g.Key))
        {
            var folder = r.Tree.Add(root, group.Key, true);
            foreach (var type in group.GroupBy(f => f.Ext).OrderBy(g => g.Key))
            {
                var (sub, i) = (r.Tree.Add(folder, type.Key.ToUpperInvariant(), true), 0);
                foreach (var f in type) r.Tree.Add(sub, $"{type.Key}_{++i:000000}.{type.Key}", false, f.Size, null, false, f);
            }
        }
        var capped = !found.Stopped && found.Read < s.Size && found.Files.Count >= Carver.MaxFiles; // bateu no limite antes do fim do disco
        r.Diagnosis.Add(new(found.Files.Count > 0 && !capped ? Level.Bom : Level.Cuidado, $"Busca por tipo{old}{(found.Stopped || capped ? $" parada em {100.0 * found.Read / s.Size:0}%" : "")}: {files.Count:N0} arquivos{(repeated > 0 ? " a mais" : "")}",
            (capped ? $"Parei no limite de {Carver.MaxFiles:N0} arquivos: o resto do disco não foi lido. Salve o que precisa destes e me avise se faltar. " : "") + (repeated > 0 ? $"Outros {repeated:N0} já estavam na lista. " : "") + (files.Count > 0 ? "Vêm sem o nome e a pasta originais. " : "") + "Arquivo que estava dividido em pedaços fica de fora." + (found.BadBytes > 0 ? $" {found.BadBytes / 1024:N0} KB do disco não leram." : "")));
        return found;
    }

    /// <summary>A pasta precisa ficar em outro disco físico, senão os arquivos salvos passariam por cima dos perdidos.</summary>
    public static void CheckFolder(DiskInfo source, string folder)
    {
        var full = Path.GetFullPath(folder);
        if (full.Length < 3 || full[1] != ':') throw new AppException("Escolha uma pasta num disco ligado neste PC.");
        var disks = DiskDetector.DisksOfLetter(full[0]);
        if (disks.Length == 0) throw new AppException("Não consegui descobrir em qual disco essa pasta fica. Escolha outra.");
        if (disks.Contains(source.Number)) throw new AppException("Essa pasta fica no próprio disco que você está recuperando. Salvar nele apagaria o que ainda dá pra salvar. Escolha outro disco.");
        for (var d = new DirectoryInfo(full); d is { Parent: not null }; d = d.Parent)
            if (d.Exists && d.LinkTarget is not null) throw new AppException("Essa pasta é um atalho pra outro lugar. Escolha uma pasta normal.");
    }

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM\d|LPT\d)(\..*)?$", RegexOptions.IgnoreCase)] private static partial Regex Reserved();
    /// <summary>O nome vem de um disco estragado, então não confia nele: nunca pode escapar da pasta de destino.</summary>
    public static string SafeName(string name)
    {
        var clean = new string(name.Select(c => c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        if (clean.Length > 200) clean = clean[..150] + clean[^50..];
        return clean.Length == 0 ? "_" : Reserved().IsMatch(clean) ? "_" + clean : clean;
    }

    /// <summary>Lê um arquivo pequeno pra memória, pra mostrar a prévia. Nulo se não der.</summary>
    public static byte[]? Peek(RawSource s, Node f, int max, CancellationToken ct)
    {
        if (f.Folder || f.Blocked is not null || f.Content is null || f.Size <= 0 || f.Size > max) return null;
        var data = new MemoryStream((int)f.Size); f.Content.CopyTo(s, d => data.Write(d), ct);
        return data.ToArray();
    }

    internal const string Taken = "Salvo sem garantia: ele foi apagado, e outro arquivo já usou o lugar dele", Guess = "Salvo sem garantia: ele foi apagado, e o disco não guarda mais onde estava cada pedaço";
    /// <summary>O começo combina com o tipo do nome? Nulo quando o app não conhece o tipo.</summary>
    internal static bool? Looks(RawSource s, long at, string name)
    {
        var h = new byte[16]; if (at < 0 || !s.Get(at, h)) return false; bool Is(ReadOnlySpan<byte> x, int o = 0) => h.AsSpan(o).StartsWith(x);
        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => Is([0xFF, 0xD8, 0xFF]), ".png" => Is([0x89, 0x50, 0x4E, 0x47]), ".gif" => Is("GIF8"u8), ".pdf" => Is("%PDF"u8), ".bmp" => Is("BM"u8), ".webp" or ".avi" or ".wav" => Is("RIFF"u8),
            ".zip" or ".docx" or ".xlsx" or ".pptx" or ".apk" or ".odt" => Is([0x50, 0x4B]), ".doc" or ".xls" or ".ppt" => Is([0xD0, 0xCF, 0x11, 0xE0]), ".mp4" or ".mov" or ".m4a" or ".heic" => Is("ftyp"u8, 4),
            ".mkv" or ".webm" => Is([0x1A, 0x45, 0xDF, 0xA3]), ".7z" => Is("7z"u8), ".rar" => Is("Rar!"u8), ".mp3" => Is("ID3"u8) || h[0] == 0xFF && (h[1] & 0xE0) == 0xE0, ".exe" or ".dll" => Is("MZ"u8), _ => null
        };
    }

    public static SaveResult Save(RawSource s, RecoverTree tree, List<Node> files, string folder, Action<Live> report, CancellationToken ct, HeatPause? rest = null)
    {
        Directory.CreateDirectory(folder);
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
        var total = files.Where(f => f.Blocked is null).Sum(f => f.Size);
        if (total > free - (200L << 20)) throw new AppException($"Não cabe: preciso de {Size(total)} e só tem {Size(free)} livres. Escolha outro disco ou menos arquivos.");
        s.Patient = true;
        var meter = new Meter(report, "Salvando", Math.Max(1, total), 0, 100);
        var log = new StringBuilder(); int saved = 0, empty = 0, damaged = 0, failed = 0, blocked = 0, unsure = 0; long bytes = 0, passed = 0; var stopped = false;
        var groups = new Dictionary<string, (int Files, long Bytes)>(); var problems = new List<SaveProblem>();
        var folders = new Dictionary<int, string> { [0] = folder };
        string FolderOf(int id) => folders.TryGetValue(id, out var p) ? p : folders[id] = Path.Combine(FolderOf(tree[id].Parent), SafeName(tree[id].Name));
        void Note(Node f, string why)
        {
            var path = string.Join('\\', tree.PathOf(f.Id).Skip(1).Select(n => n.Name));
            if (log.Length < 5 << 20) log.AppendLine($"{why}: {path}"); if (problems.Count < 300) problems.Add(new(why, path));
        }

        AppException? fell = null; // o disco de origem sumiu: para, mas sem deixar arquivo pela metade nem ficar sem o resumo
        foreach (var f in files.OrderBy(f => f.Id))
        {
            if (f.Blocked is not null || f.Content is null) { blocked++; Note(f, f.Blocked ?? "Sem conteúdo"); continue; }
            if (rest is not null) meter.Skip(rest.Wait(ct));
            string? path = null;
            try
            {
                ct.ThrowIfCancellationRequested();
                var dir = FolderOf(f.Parent); Directory.CreateDirectory(dir);
                var name = SafeName(f.Name); path = Path.Combine(dir, name);
                for (var i = 2; File.Exists(path) || Directory.Exists(path); i++) path = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
                long bad; var zeros = true; var before = passed;
                using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                    bad = f.Content.CopyTo(s, d => { zeros = zeros && !d.ContainsAnyExcept((byte)0); file.Write(d); passed += d.Length; meter.Tick(Math.Min(total, passed)); }, ct);
                passed = before + f.Size;
                if (zeros && f.Size > 0) { File.Delete(path); empty++; Note(f, "Só tinha zeros, o conteúdo já se foi"); continue; }
                if (f.When is { } when) try { File.SetLastWriteTime(path, when); } catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { }
                if (bad > 0) { damaged++; Note(f, $"Salvo com {bad:N0} bytes que não leram"); }
                else if (f.Content.Doubt(s, f.Name) is { } why) { unsure++; Note(f, why); }
                saved++; bytes += f.Size; var kind = RecoverTree.KindOf(f.Name); var g = groups.GetValueOrDefault(kind); groups[kind] = (g.Files + 1, g.Bytes + f.Size);
            }
            catch (OperationCanceledException) { if (path is not null) TryDelete(path); stopped = true; break; }
            catch (AppException e) { if (path is not null) TryDelete(path); fell = e; break; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                if (path is not null) TryDelete(path);
                if ((e.HResult & 0xFFFF) is 112 or 39 && new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace < f.Size) throw new AppException($"O disco de destino encheu. Já tinham sido salvos {saved:N0} arquivos em {folder}.");
                failed++; Note(f, f.Size >= 1L << 32 && (e.HResult & 0xFFFF) is 112 or 223 ? "Não coube: o destino é FAT32, que só aceita até 4 GB por arquivo" : "Não consegui salvar: " + e.Message);
            }
        }
        var summary = Path.Combine(folder, "Resumo da recuperação.txt");
        File.WriteAllText(summary, $"PoolDisk Audit, recuperação de {DateTime.Now:dd/MM/yyyy HH:mm}\r\n\r\nSalvos: {saved:N0} ({Size(bytes)})\r\nSalvos com pedaço faltando: {damaged:N0}\r\nSalvos sem garantia: {unsure:N0}\r\nVazios, não salvos: {empty:N0}\r\nBloqueados: {blocked:N0}\r\nFalharam: {failed:N0}\r\n"
            + (stopped ? "Você parou antes do fim.\r\n" : "") + (fell is not null ? "O disco parou de responder antes do fim: o que falta não foi salvo.\r\n" : "") + "\r\nAbra alguns arquivos pra conferir: vir com o tamanho certo não garante que o conteúdo está inteiro.\r\n\r\n" + log, new UTF8Encoding(true));
        if (fell is not null) throw new AppException($"{fell.Message} Já tinham sido salvos {saved:N0} arquivos em {folder}.");
        return new(saved, bytes, empty, damaged, failed, blocked, stopped, folder, summary, groups.OrderByDescending(g => g.Value.Files).Select(g => new SaveGroup(g.Key, g.Value.Files, g.Value.Bytes)).ToList(), problems, unsure);
        static void TryDelete(string p) { try { File.Delete(p); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
}
