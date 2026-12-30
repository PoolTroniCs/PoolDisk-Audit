using System.Text.Json;
using System.Text.Json.Serialization;

namespace PoolDiskAudit.Core;

public enum EraseMode { Completo, Continuar, Rapido }

/// <summary>Onde um zeramento parou. Fica só neste PC e serve pra continuar depois.</summary>
public sealed class EraseState
{
    public long Size { get; set; }
    public DateTime When { get; set; } = DateTime.Now;
    public bool FullCheck { get; set; }
    /// <summary>Já gravou tudo e parou na conferência completa.</summary>
    public bool Checking { get; set; }
    /// <summary>Bytes prontos da parte atual (gravação ou conferência).</summary>
    public long Done { get; set; }
    public List<long> WeakAt { get; set; } = [];
    public List<SlowSpot> Slow { get; set; } = [];
    public int WriteErrors { get; set; }
    public int ReadErrors { get; set; }
    public int NotZero { get; set; }
    public double WriteSeconds { get; set; }
    public double WriteMin { get; set; }
    public double WriteMax { get; set; }
    public double ReadSeconds { get; set; }
    /// <summary>Gráfico de velocidade até aqui, pra ele não recomeçar vazio ao continuar.</summary>
    public SpeedTrace? WriteTrace { get; set; }
    public SpeedTrace? ReadTrace { get; set; }
    /// <summary>Onde estão os trechos lentos, gravando e conferindo.</summary>
    public SpeedMap? WriteMap { get; set; }
    public SpeedMap? ReadMap { get; set; }

    [JsonIgnore] public double Pct => Size == 0 ? 0 : (Checking ? 50 : 0) + (FullCheck ? 50.0 : 95.0) * Done / Size;
}

public sealed class EraseStore(string folder)
{
    private string PathOf(string key) => Path.Combine(folder, HistoryStore.Clean(key) + ".json");

    public void Save(string key, EraseState state)
    {
        state.When = DateTime.Now;
        Directory.CreateDirectory(folder);
        var path = PathOf(key);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(state, AppJson.Options));
        File.Move(path + ".tmp", path, true); // troca de uma vez, pra não estragar se faltar luz
    }

    public EraseState? Load(string key)
    {
        try { return JsonSerializer.Deserialize<EraseState>(File.ReadAllText(PathOf(key)), AppJson.Options) is { Done: >= 0, Size: > 0 } s && s.Done <= s.Size && (s.Done > 0 || s.Checking) ? s : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void Delete(string key)
    {
        try { File.Delete(PathOf(key)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
