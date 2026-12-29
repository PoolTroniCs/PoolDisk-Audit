namespace PoolDiskAudit.Core;

public delegate void Sink(ReadOnlySpan<byte> data);

/// <summary>De onde sai o conteúdo de um arquivo. Devolve quantos bytes não deu pra ler.</summary>
public interface IContent { long CopyTo(RawSource source, Sink write, CancellationToken ct); }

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
    public (List<Node> Items, int Total) List(int folder, string? search, bool deleted, int max = 500)
    {
        var all = string.IsNullOrWhiteSpace(search) ? (_nodes[folder].Children ?? []).Select(i => _nodes[i]).Where(n => deleted || !n.Deleted)
            : Under(folder, deleted).Where(n => n.Name.Contains(search.Trim(), StringComparison.CurrentCultureIgnoreCase));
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
