using System.Text.Json;

namespace PoolDiskAudit.Core;

/// <summary>Onde um Teste completo parou. Guarda só pedaços inteiros do mapa: ao continuar, o pedaço que ficou pela metade é lido de novo.</summary>
public sealed class HalfRead
{
    /// <summary>Depois disso, o começo do teste já está velho demais pra valer junto com o final.</summary>
    public const int MaxDays = VerdictEngine.ProofDays;
    public long Size { get; set; }
    public DateTime When { get; set; } = DateTime.Now;
    public DateTime Started { get; set; } = DateTime.Now;
    public long Done { get; set; }
    public string Map { get; set; } = "";
    public long SkippedBytes { get; set; }
    public int Bad { get; set; }
    public List<long> BadAt { get; set; } = [];
    public int Slow { get; set; }
    public double Seconds { get; set; }
    /// <summary>Do total, o que foi área vazia respondida sem ler o prato.</summary>
    public long HollowBytes { get; set; }
    public double HollowSeconds { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
    /// <summary>Ritmo dos últimos pedaços bons: sem isso, parar dentro de um trecho lento faria ele parecer normal.</summary>
    public List<double> Usual { get; set; } = [];
    public List<SlowSpot> Spots { get; set; } = [];
    public SpeedTrace? Trace { get; set; }
    public SpeedMap? Speeds { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public double Pct => Size == 0 ? 0 : 100.0 * Done / Size;

    public bool Fits(long size) => Size == size && Done > 0 && Done < size && Map.Length == ReadTester.Cells && BadAt.Count == Bad && Trace is { Valid: true } && Speeds is { Valid: true } m && m.Size == size
        && DateTime.Now - Started < TimeSpan.FromDays(MaxDays);
}

public sealed class ReadStore(string folder)
{
    private string PathOf(string key) => Path.Combine(folder, HistoryStore.Clean(key) + ".json");

    public void Save(string key, HalfRead state)
    {
        Directory.CreateDirectory(folder); var path = PathOf(key);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(state, AppJson.Options));
        File.Move(path + ".tmp", path, true); // troca de uma vez, pra não estragar se faltar luz
    }

    public HalfRead? Load(string key, long size)
    {
        try { return JsonSerializer.Deserialize<HalfRead>(File.ReadAllText(PathOf(key)), AppJson.Options) is { } s && s.Fits(size) ? s : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void Delete(string key)
    {
        try { File.Delete(PathOf(key)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
