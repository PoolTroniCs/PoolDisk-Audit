using System.Text.Json;

namespace PoolDiskAudit.Core;

/// <summary>Apelidos dos discos, presos ao serial do SMART. Ficam só neste PC.</summary>
public sealed class NickStore(string path)
{
    public const int MaxLength = 40;
    private readonly Lock _lock = new();
    private Dictionary<string, string>? _nicks;

    public Dictionary<string, string> All() { lock (_lock) return new(Load()); }

    private Dictionary<string, string> Load()
    {
        if (_nicks is not null) return _nicks;
        try { return _nicks = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? [] : []; }
        catch (JsonException)
        {
            File.Move(path, $"{path}.{DateTime.Now:yyyyMMddHHmmss}.danificado"); // guarda o arquivo ruim em vez de apagar
            return _nicks = [];
        }
    }

    /// <summary>Texto vazio tira o apelido.</summary>
    public void Set(string key, string? name)
    {
        var clean = string.Join(' ', new string((name ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length > MaxLength) clean = clean[..MaxLength].TrimEnd();
        lock (_lock)
        {
            var next = new Dictionary<string, string>(Load());
            if (clean.Length == 0) next.Remove(key); else next[key] = clean;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(next));
            File.Move(path + ".tmp", path, true);
            _nicks = next; // só depois de salvar de verdade
        }
    }
}
