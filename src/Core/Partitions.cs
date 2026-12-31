using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace PoolDiskAudit.Core;

/// <param name="Guard">Por que não dá pra apagar, formatar ou trocar a letra. Nulo quando dá.</param>
/// <param name="Fresh">Ainda vai ser criada: só existe no plano.</param>
/// <param name="Was">Onde estava antes de mover, pro desenho saber que é a mesma.</param>
public sealed record PartInfo(long Start, long Length, string Kind, string System, string Label, string Letter, long? Used, string? Guard = null, bool Fresh = false, long Was = 0)
{
    public long End => Start + Length;
}

public sealed record Gap(long Start, long Length);

/// <param name="Style">GPT, MBR ou RAW (sem tabela).</param>
public sealed record DiskLayout(string Style, long Size, bool Extended, bool Windows, List<PartInfo> Parts)
{
    public const long Mb = 1L << 20;
    public long Last => Style == "MBR" ? Math.Min(Size, 2L << 40) / Mb * Mb : Size / Mb * Mb - Mb; // o GPT guarda uma cópia no final
    public List<Gap> Gaps
    {
        get
        {
            var list = new List<Gap>(); if (Style == "RAW") return list; var at = Mb;
            foreach (var p in Parts.OrderBy(p => p.Start)) { Add(at, p.Start); at = Math.Max(at, p.End); }
            Add(at, Last); return list;
            void Add(long from, long to) { from = (from + Mb - 1) / Mb * Mb; to = to / Mb * Mb; if (to - from >= 8 * Mb) list.Add(new(from, to - from)); }
        }
    }
    /// <summary>Muda sempre que a tabela muda: o plano só vale pra tabela em que ele foi feito.</summary>
    public string Stamp => Style + Size + string.Join("|", Parts.OrderBy(p => p.Start).Select(p => $"{p.Start}:{p.Length}:{p.System}:{p.Letter}"));
}

public sealed record PartStep(string Op, long Start = 0, long Length = 0, string? System = null, string? Name = null, string? Letter = null, long To = 0);

/// <summary>Lê a tabela de partições e faz a conta de cada mudança sem tocar no disco.</summary>
public static partial class Partitions
{
    private const long Mb = DiskLayout.Mb;
    public const long Smallest = 16 * Mb, Fat32Max = 32L << 30;

    /// <summary>Aplica uma mudança no desenho. Recusa o que não pode, com o motivo.</summary>
    public static DiskLayout Plan(DiskLayout d, PartStep s)
    {
        var parts = d.Parts.ToList();
        if (s.Op == "init")
        {
            if (d.Style != "RAW") throw new AppException("Esse disco já tem tabela de partições.");
            if (s.System is not ("GPT" or "MBR")) throw new AppException("Tabela desconhecida.");
            if (s.System == "MBR" && d.Size > 2L << 40) throw new AppException("MBR só enxerga até 2 TB. Use GPT nesse disco.");
            // Ao criar a tabela GPT, o próprio Windows reserva os primeiros 16 MB.
            return d with { Style = s.System, Parts = s.System == "GPT" ? [new(17408, 16 * Mb - 17408, "Reservada", "", "", "", null, "Essa partição é do sistema. Apagar ela pode impedir o PC de ligar.", true)] : [] };
        }
        if (d.Style == "RAW") throw new AppException("Esse disco ainda não tem tabela de partições. Crie a tabela primeiro.");
        if (s.Op == "clear")
        {
            if (d.Windows) throw new AppException("Não apago nem formato nada no disco do Windows.");
            if (parts.Find(p => p.Kind is "Dados" or "Dinâmica" && p.Guard is not null) is { } vital) throw new AppException(vital.Guard!);
            return d with { Parts = [], Extended = false };
        }
        if (s.Op == "table")
        {
            if (s.System is not ("GPT" or "MBR") || s.System == d.Style) throw new AppException("Esse disco já usa essa tabela.");
            if (d.Windows) throw new AppException("No disco do Windows eu não troco a tabela: o PC poderia não ligar mais.");
            var stay = parts.Where(p => p.Kind is not ("Reservada" or "Estendida")).ToList();
            if (stay.Exists(p => p.Fresh)) throw new AppException("Aplique as partições novas antes de converter.");
            if (stay.Find(p => p.Guard is not null) is { } held) throw new AppException(held.Guard!);
            if (stay.Exists(p => p.Start < 20480)) throw new AppException("Não tem espaço no começo do disco pra tabela nova.");
            var there = d with { Style = s.System, Parts = stay, Extended = false };
            if (s.System == "MBR" && (stay.Count > 4 || d.Size > 2L << 40)) throw new AppException("MBR só aceita 4 partições e disco de até 2 TB.");
            if (stay.Count > 0 && stay.Max(p => p.End) > there.Last) throw new AppException("A tabela GPT precisa de 1 MB livre no final. Diminua um pouco a última partição antes.");
            return there;
        }
        if (s.Op == "create")
        {
            if (d.Extended) throw new AppException("Esse disco usa partição estendida, um jeito antigo. Use Converter pra GPT, embaixo do desenho: os arquivos ficam, e tudo libera.");
            if (d.Style == "MBR" && parts.Count >= 4) throw new AppException("MBR só aceita 4 partições. Apague uma ou use um disco GPT.");
            if (s.Start % Mb != 0 || s.Length % Mb != 0 || s.Length < Smallest) throw new AppException("O tamanho mínimo é 16 MB.");
            if (!d.Gaps.Any(g => s.Start >= g.Start && s.Start + s.Length <= g.Start + g.Length)) throw new AppException("Essa partição não cabe no espaço livre.");
            Format(s.System, s.Length); Free(d, s.Letter, null);
            parts.Add(new(s.Start, s.Length, "Dados", s.System!, Preparer.Label(s.Name, s.System == "FAT32" ? "exFAT" : s.System!), s.Letter ?? "", 0, null, true));
            return d with { Parts = [.. parts.OrderBy(p => p.Start)] };
        }
        var i = parts.FindIndex(p => p.Start == s.Start); if (i < 0) throw new AppException("Não achei essa partição. Leia o disco de novo.");
        var part = parts[i];
        if (part.Fresh) throw new AppException("Essa partição ainda vai ser criada. Aplique primeiro ou desfaça.");
        switch (s.Op)
        {
            case "delete":
                Loose(d, part); if (part.Start < 512) throw new AppException("Esse disco não tem tabela de verdade: a partição é ele inteiro. Use Formatar pendrive com problema ou Apagar disco inteiro."); // o Windows inventa uma
                parts.RemoveAt(i); break;
            case "format":
                Loose(d, part); if (part.Kind != "Dados") throw new AppException("Apague ela e crie outra no lugar."); Format(s.System, part.Length);
                parts[i] = part with { System = s.System!, Label = Preparer.Label(s.Name, s.System == "FAT32" ? "exFAT" : s.System!), Used = 0 }; break;
            case "letter":
                if (part.Guard is { } why) throw new AppException(why);
                if (part.System.Length == 0) throw new AppException("Essa partição não tem formato que o Windows abra.");
                Free(d, s.Letter, part); parts[i] = part with { Letter = s.Letter ?? "" }; break;
            case "label":
                if (part.Letter.Length == 0) throw new AppException("Dê uma letra pra ela antes de trocar o nome.");
                if (part.System is not ("NTFS" or "exFAT" or "FAT32")) throw new AppException("Não sei trocar o nome nesse formato.");
                parts[i] = part with { Label = Preparer.Label(s.Name, part.System == "FAT32" ? "exFAT" : part.System) }; break;
            case "ntfs":
                if (part.Guard is { } used0) throw new AppException(used0);
                if (part.System != "FAT32" || part.Letter.Length == 0) throw new AppException("Só dá pra converter FAT32 com letra.");
                parts[i] = part with { System = "NTFS" }; break;
            case "resize":
                if (WhyFixed(d, part) is { } stuck) throw new AppException(stuck);
                if (s.Length % Mb != 0 || s.Length < Smallest) throw new AppException("O tamanho mínimo é 16 MB.");
                if (s.Length < part.Length && part.Used is { } used && s.Length < used + 64 * Mb) throw new AppException("Os arquivos não cabem nesse tamanho.");
                if (s.Length > Room(d, part)) throw new AppException("Não tem espaço livre logo depois dela pra crescer tanto.");
                if (s.Length == part.Length) throw new AppException("O tamanho é o mesmo.");
                parts[i] = part with { Length = s.Length }; break;
            case "move":
                if (WhyStill(d, part) is { } still) throw new AppException(still);
                var (lo, hi) = Span(d, part);
                if (s.To % Mb != 0 || s.To < lo || s.To + part.Length > hi) throw new AppException("Ela não cabe nesse lugar.");
                if (Math.Abs(s.To - part.Start) < 8 * Mb) throw new AppException("Mova pelo menos 8 MB.");
                parts[i] = part with { Start = s.To, Was = part.Was > 0 ? part.Was : part.Start }; return d with { Parts = [.. parts.OrderBy(p => p.Start)] };
            case "merge":
                var gone = parts.Find(p => p.Start == s.To) ?? throw new AppException("Não achei a partição vizinha.");
                if (WhyApart(d, part, gone) is { } no) throw new AppException(no);
                var first = Math.Min(part.Start, gone.Start); if (gone.Start < part.Start) first = (first + Mb - 1) / Mb * Mb;
                var free = (d with { Parts = [.. parts.Where(p => p != gone && p != part)] }).Gaps.Last(g => g.Start < Math.Max(part.Start, gone.Start));
                parts[i] = part with { Start = first, Length = free.Start + free.Length - first, Used = part.Used + gone.Used, Was = part.Was > 0 ? part.Was : part.Start };
                parts.Remove(gone); return d with { Parts = [.. parts.OrderBy(p => p.Start)] };
            default: throw new AppException("Mudança desconhecida.");
        }
        return d with { Parts = parts };
    }

    public static DiskLayout PlanAll(DiskLayout d, IEnumerable<PartStep> steps) => steps.Aggregate(d, Plan);

    /// <summary>Encosta todas no começo, pra juntar o espaço livre num pedaço só.</summary>
    public static List<PartStep> Pack(DiskLayout d)
    {
        var steps = new List<PartStep>();
        foreach (var start in d.Parts.Select(p => p.Start).Order().ToList())
        {
            var p = d.Parts.Find(x => x.Start == start)!; if (WhyStill(d, p) is not null) continue;
            var (to, _) = Span(d, p); if (p.Start - to < 8 * Mb) continue;
            var s = new PartStep("move", p.Start, To: to); d = Plan(d, s); steps.Add(s);
        }
        return steps.Count > 0 ? steps : throw new AppException(d.Windows ? "No disco do Windows eu não movo nada: o PC poderia não ligar mais." : "Já está tudo encostado, ou o que está no caminho não pode andar.");
    }

    /// <summary>Até onde ela pode crescer: só pro espaço livre colado depois dela.</summary>
    public static long Room(DiskLayout d, PartInfo p) => d.Gaps.FirstOrDefault(g => g.Start >= p.End && g.Start - p.End < Mb) is { } g ? g.Start + g.Length - p.Start : p.Length;

    public static string? WhyFixed(DiskLayout d, PartInfo p) => p.Fresh ? "Aplique antes de mudar o tamanho."
        : d.Extended ? "Esse disco usa partição estendida, um jeito antigo. Use Converter pra GPT, embaixo do desenho: os arquivos ficam, e tudo libera."
        : p.Kind != "Dados" ? "Essa partição é do sistema." : p.System != "NTFS" ? "Só NTFS muda de tamanho sem perder arquivos." : null;

    /// <summary>De onde até onde ela pode andar: o espaço livre dos dois lados.</summary>
    public static (long From, long To) Span(DiskLayout d, PartInfo p)
    {
        var before = d.Gaps.FirstOrDefault(g => g.Start + g.Length <= p.Start && p.Start - g.Start - g.Length < Mb);
        return (before?.Start ?? (p.Start + Mb - 1) / Mb * Mb, p.Start + Room(d, p));
    }

    public static string? WhyStill(DiskLayout d, PartInfo p) => p.Fresh ? "Aplique antes de mover." : p.Guard ?? (d.Windows ? "No disco do Windows eu não movo nada: o PC poderia não ligar mais."
        : d.Extended ? "Esse disco usa partição estendida, um jeito antigo. Use Converter pra GPT, embaixo do desenho: os arquivos ficam, e tudo libera." : p.Start < 512 ? "Esse disco não tem tabela de verdade: a partição é ele inteiro."
        : p.Kind != "Dados" ? "Essa partição é do sistema." : p.System is not ("NTFS" or "exFAT" or "FAT32") ? "Só movo NTFS, exFAT e FAT32." : null);

    /// <summary>Por que a vizinha não pode entrar nela. Os arquivos da que some vão pra uma pasta da que fica.</summary>
    public static string? WhyApart(DiskLayout d, PartInfo keep, PartInfo gone)
    {
        if (keep.Fresh || gone.Fresh) return "Aplique antes de juntar.";
        if (d.Windows) return "No disco do Windows eu não junto partições.";
        if (gone.Guard is { } why) return why;
        if (gone.Start < keep.Start && WhyStill(d, keep) is { } still) return still;
        if (WhyFixed(d, keep) is { } stuck) return keep.System == "NTFS" ? stuck : "A que fica precisa ser NTFS.";
        if (gone.Kind != "Dados") return "A vizinha é do sistema.";
        if (gone.System is not ("NTFS" or "exFAT" or "FAT32")) return "O Windows não abre a vizinha, então não dá pra salvar os arquivos dela.";
        if (keep.Letter.Length == 0 || gone.Letter.Length == 0) return "As duas precisam ter letra.";
        var (a, b) = (Math.Min(keep.Start, gone.Start), Math.Max(keep.Start, gone.Start));
        if (keep == gone || d.Parts.Any(p => p.Start > a && p.Start < b)) return "Elas não estão uma do lado da outra.";
        return keep.Length - (keep.Used ?? keep.Length) < (gone.Used ?? gone.Length) + 300 * Mb ? "Os arquivos da vizinha não cabem no espaço livre desta. Libere espaço antes." : null;
    }

    /// <summary>O volume que começa nesse ponto do disco, no formato que o CreateFile abre.</summary>
    internal static string? VolumeAt(int number, long start) => Native.VolumeNames().FirstOrDefault(v => Extent(v.TrimEnd('\\')) is { } e && e.Disk == number && e.Start == start)?.TrimEnd('\\');

    private static void Loose(DiskLayout d, PartInfo p)
    {
        if (p.Guard is { } why) throw new AppException(why);
        if (d.Windows) throw new AppException("Não apago nem formato nada no disco do Windows.");
    }
    private static void Format(string? system, long length)
    {
        if (system is not ("NTFS" or "exFAT" or "FAT32")) throw new AppException("Formato desconhecido.");
        if (system == "FAT32" && length > Fat32Max) throw new AppException("Em FAT32, o Windows só formata até 32 GB. Use exFAT.");
        if (system == "FAT32" && length < 64 * Mb) throw new AppException("FAT32 precisa de pelo menos 64 MB.");
    }
    private static void Free(DiskLayout d, string? letter, PartInfo? self)
    {
        if (string.IsNullOrEmpty(letter)) return;
        if (letter is not [>= 'D' and <= 'Z']) throw new AppException("Escolha uma letra de D a Z.");
        if (d.Parts.Any(p => p.Letter == letter && p != self)) throw new AppException($"A letra {letter}: já está em uso.");
    }

    /// <summary>Junta a tabela (do disco) com o que o Windows sabe de cada volume. Só lê, e não precisa de administrador.</summary>
    public static DiskLayout Read(DiskInfo disk)
    {
        byte[] t;
        try { using var h = Native.Open($@"\\.\PhysicalDrive{disk.Number}", 0); t = Native.Ioctl(h, 0x70050, [], 48 + 144 * 132) ?? throw new AppException("Não consegui ler a tabela de partições."); }
        catch (Win32Exception e) { throw new AppException("Não consegui ler a tabela de partições: " + e.Message); }
        var (style, rows) = Table(t); var extended = rows.Exists(r => r.Kind == "Estendida"); if (extended) rows = Flat(rows); var volumes = Volumes(disk.Number); var parts = new List<PartInfo>();
        foreach (var (start, length, kind) in rows)
        {
            var v = volumes.GetValueOrDefault(start); var letter = v?.Letter ?? "";
            var guard = kind == "Estendida" ? "É uma partição estendida vazia, um jeito antigo. Use Converter pra GPT, embaixo do desenho: os arquivos ficam, e tudo libera." : kind == "Dinâmica" ? "O Windows junta ela com outras. Use o Gerenciamento de Disco." : kind is not ("Dados" or "Linux") ? "Essa partição é do sistema. Apagar ela pode impedir o PC de ligar." : letter.Length > 0 ? Vital(letter[0]) : null;
            parts.Add(new(start, length, kind, v?.System ?? "", v?.Label ?? "", letter, v?.Used, guard));
        }
        return new(style, disk.Size, extended, disk.IsSystem, parts);
    }

    /// <summary>A estendida é só uma caixa pras outras: some do desenho, a não ser que esteja vazia.</summary>
    public static List<(long Start, long Length, string Kind)> Flat(List<(long Start, long Length, string Kind)> rows)
    {
        var real = rows.Where(r => r.Kind != "Estendida").ToList(); var box = rows.Where(r => r.Kind == "Estendida").MaxBy(r => r.Length);
        return real.Exists(r => r.Start >= box.Start && r.Start < box.Start + box.Length) ? real : [.. real.Append(box).OrderBy(r => r.Start)];
    }

    public static (string Style, List<(long Start, long Length, string Kind)> Rows) Table(byte[] t)
    {
        var style = BitConverter.ToInt32(t, 0) switch { 0 => "MBR", 1 => "GPT", _ => "RAW" }; var rows = new List<(long, long, string)>();
        if (style == "MBR" && BitConverter.ToInt32(t, 8) == 0 && !Enumerable.Range(0, Math.Min(BitConverter.ToInt32(t, 4), (t.Length - 48) / 144)).Any(i => t[48 + 144 * i + 32] != 0)) style = "RAW"; // disco em branco: o Windows responde "MBR" vazio e sem assinatura
        if (style != "RAW") for (int i = 0, n = BitConverter.ToInt32(t, 4); i < n && 48 + 144 * (i + 1) <= t.Length; i++)
        {
            var e = t.AsSpan(48 + 144 * i, 144); var length = BitConverter.ToInt64(e[16..]); if (length <= 0) continue;
            string kind;
            if (style == "MBR") { if (e[32] == 0) continue; kind = e[32] switch { 5 or 15 => "Estendida", 0x27 => "Recuperação", 0xEF => "Inicialização", 0x42 => "Dinâmica", 0x82 or 0x83 or 0x8E or 0xFD => "Linux", _ => "Dados" }; }
            else kind = new Guid(e.Slice(32, 16)).ToString() switch
            {
                "c12a7328-f81f-11d2-ba4b-00a0c93ec93b" => "Inicialização", "e3c9e316-0b5c-4db8-817d-f92df00215ae" => "Reservada",
                "de94bba4-06d1-4d40-a16a-bfd50179d6ac" => "Recuperação",
                "5808c8aa-7e8f-42e0-85d2-e1e90434cfb3" or "af9b60a0-1431-4f62-bc68-3311714a69ad" or "e75caf8f-f680-4cee-afa3-b001e56efc2d" => "Dinâmica",
                "0fc63daf-8483-4772-8e79-3d69d8477de4" or "0657fd6d-a4ab-43c4-84e5-0933c84b4f4f" or "e6d6d379-f507-44c2-a23c-238f2a3df928" => "Linux", _ => "Dados"
            };
            rows.Add((BitConverter.ToInt64(e[8..]), length, kind));
        }
        return (style, [.. rows.OrderBy(r => r.Item1)]);
    }

    /// <summary>Partições que o PC ou o próprio app estão usando agora.</summary>
    private static string? Vital(char letter)
    {
        bool On(string? path) => path is { Length: > 1 } && char.ToUpperInvariant(path[0]) == letter && path[1] == ':';
        if (On(Environment.SystemDirectory)) return "É a partição do Windows.";
        if (On(AppContext.BaseDirectory)) return "O PoolDisk Audit está aberto a partir dela.";
        if (On(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))) return "Seus Documentos estão nela, com o histórico do app.";
        return File.Exists($@"{letter}:\pagefile.sys") ? "O Windows usa ela como memória (pagefile)." : null;
    }

    private sealed record Volume(string System, string Label, string Letter, long? Used);
    private static unsafe Dictionary<long, Volume> Volumes(int number)
    {
        var letters = new Dictionary<long, string>(); var found = new Dictionary<long, Volume>();
        foreach (var drive in DriveInfo.GetDrives()) if (drive.DriveType is DriveType.Fixed or DriveType.Removable && Extent($@"\\.\{drive.Name[0]}:") is { } e && e.Disk == number) letters[e.Start] = drive.Name[..1];
        var label = stackalloc char[261]; var system = stackalloc char[261];
        foreach (var name in Native.VolumeNames())
        {
            if (Extent(name.TrimEnd('\\')) is not { } at || at.Disk != number) continue;
            var root = name.TrimEnd('\\') + '\\';
            var known = GetVolumeInformationW(root, label, 261, null, null, null, system, 261); long free = 0, total = 0;
            var sized = known && GetDiskFreeSpaceExW(root, null, &total, &free);
            found[at.Start] = new(known ? new string(system) : "", known ? new string(label) : "", letters.GetValueOrDefault(at.Start, ""), sized ? total - free : null);
        }
        return found;
    }
    private static (int Disk, long Start)? Extent(string volume)
    {
        try
        {
            using var h = Native.Open(volume, 0);
            return Native.Ioctl(h, 0x560000, [], 256) is { } x && BitConverter.ToInt32(x, 0) == 1 ? (BitConverter.ToInt32(x, 8), BitConverter.ToInt64(x, 16)) : null;
        }
        catch (Win32Exception) { return null; }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumeInformationW(string root, char* label, uint labelSize, uint* serial, uint* component, uint* flags, char* system, uint systemSize);
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetDiskFreeSpaceExW(string root, long* available, long* total, long* free);
}
