namespace PoolDiskAudit.Core;

public delegate void Sink(ReadOnlySpan<byte> data);

/// <summary>De onde sai o conteúdo de um arquivo. Devolve quantos bytes não deu pra ler.</summary>
public interface IContent
{
    /// <summary>Onde o arquivo começa no disco, ou -1 se não tem um lugar próprio.</summary>
    long Start { get; }
    long CopyTo(RawSource source, Sink write, CancellationToken ct);
    /// <summary>Por que o conteúdo pode não ser o dele, mesmo lendo tudo. Nulo quando não tem motivo pra desconfiar.</summary>
    string? Doubt(RawSource source, string name) => null;
}

public sealed class Node
{
    public int Id { get; init; }
    public int Parent { get; init; }
    public string Name { get; init; } = "";
    public bool Folder { get; init; }
    public bool Deleted { get; init; }
    public long Size { get; init; }
    public DateTime? When { get; init; }
    /// <summary>Motivo de não dar pra salvar, ou nulo.</summary>
    public string? Blocked { get; init; }
    internal IContent? Content { get; init; }
    internal List<int>? Children { get; set; }
}

/// <summary>Tudo que foi achado, como uma árvore de pastas. O nó 0 é o disco.</summary>
public sealed class RecoverTree
{
    private readonly List<Node> _nodes = [new() { Name = "Disco", Folder = true, Children = [] }];
    public Node this[int id] => _nodes[id];
    public int Count => _nodes.Count;
    internal IEnumerable<Node> All => _nodes;

    /// <summary>Grupos do filtro rápido, pela extensão.</summary>
    public static readonly Dictionary<string, string[]> Kinds = new()
    {
        ["fotos"] = ["jpg", "jpeg", "png", "gif", "webp", "bmp", "heic", "heif", "avif", "tif", "tiff", "cr2", "cr3", "nef", "arw", "dng", "raf", "orf", "rw2", "psd"],
        ["videos"] = ["mp4", "mov", "avi", "mkv", "webm", "wmv", "m4v", "mpg", "mpeg", "3gp", "mts", "m2ts", "flv", "vob"],
        ["musicas"] = ["mp3", "wav", "m4a", "flac", "ogg", "opus", "aac", "wma", "aiff"],
        ["documentos"] = ["pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "odt", "ods", "odp", "txt", "rtf", "csv", "epub"]
    };
    public static string KindOf(string name) { var ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant(); return Kinds.FirstOrDefault(k => k.Value.Contains(ext)).Key switch { "fotos" => "Fotos", "videos" => "Vídeos", "musicas" => "Músicas", "documentos" => "Documentos", _ => "Outros" }; }
    private static bool Is(Node n, string? kind) => string.IsNullOrEmpty(kind) || !n.Folder && Kinds.TryGetValue(kind, out var list) && list.Contains(Path.GetExtension(n.Name).TrimStart('.').ToLowerInvariant());

    public int Add(int parent, string name, bool folder, long size = 0, DateTime? when = null, bool deleted = false, IContent? content = null, string? blocked = null)
    {
        var id = _nodes.Count;
        _nodes.Add(new() { Id = id, Parent = parent, Name = name, Folder = folder, Size = size, When = when, Deleted = deleted, Content = content, Blocked = blocked });
        (_nodes[parent].Children ??= []).Add(id);
        return id;
    }

    public List<Node> PathOf(int id)
    {
        var path = new List<Node>();
        for (; id != 0; id = _nodes[id].Parent) path.Insert(0, _nodes[id]);
        path.Insert(0, _nodes[0]);
        return path;
    }

    /// <summary>Conteúdo de uma pasta, ou a busca pelo nome em tudo que está dentro dela.</summary>
    public (List<Node> Items, int Total) List(int folder, string? search, bool deleted, int max = 500, string? kind = null)
    {
        var all = string.IsNullOrWhiteSpace(search) && string.IsNullOrEmpty(kind) ? (_nodes[folder].Children ?? []).Select(i => _nodes[i]).Where(n => deleted || !n.Deleted)
            : Under(folder, deleted).Where(n => Is(n, kind) && n.Name.Contains(search?.Trim() ?? "", StringComparison.CurrentCultureIgnoreCase));
        var list = all.OrderByDescending(n => n.Folder).ThenBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        return (list.Take(max).ToList(), list.Count);
    }

    /// <summary>Os arquivos marcados, incluindo os de dentro das pastas marcadas, sem repetir.</summary>
    public List<Node> Files(IEnumerable<int> chosen, bool deleted)
    {
        var seen = new HashSet<int>(); var files = new List<Node>();
        foreach (var id in chosen.Where(i => i >= 0 && i < _nodes.Count))
            foreach (var n in _nodes[id].Folder ? Under(id, deleted) : [_nodes[id]])
                if (!n.Folder && seen.Add(n.Id)) files.Add(n);
        return files;
    }

    private IEnumerable<Node> Under(int folder, bool deleted)
    {
        var next = new Stack<int>(_nodes[folder].Children ?? []);
        while (next.TryPop(out var id))
        {
            var n = _nodes[id];
            if (n.Deleted && !deleted) continue;
            yield return n;
            if (n.Children is not null) foreach (var c in n.Children) next.Push(c);
        }
    }
}
