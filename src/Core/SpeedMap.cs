using System.Text.Json.Serialization;

namespace PoolDiskAudit.Core;

/// <summary>Um trecho comprido do disco que trabalhou bem abaixo dos vizinhos.</summary>
public sealed class SlowArea
{
    public long From { get; set; }
    public long To { get; set; }
    public double Mbps { get; set; }
    /// <summary>Quanto os vizinhos fizeram.</summary>
    public double Normal { get; set; }
    /// <summary>Na volta: verdadeiro se continuou lento, falso se respondeu bem, nulo se não deu pra repetir.</summary>
    public bool? Again { get; set; }
}

/// <summary>
/// Quanto cada milésimo do disco demorou. Pega o que os engasgos soltos não mostram: uma área inteira devagar. Compara com os
/// vizinhos, e não com um número fixo, porque todo HD fica mais lento perto do final.
/// </summary>
public sealed class SpeedMap
{
    public const int Cells = 1000; private const int Around = 250, Bridge = 3;
    public double[] Ms { get; set; } = new double[Cells];
    public long[] Bytes { get; set; } = new long[Cells];
    /// <summary>Partes medidas com outro programa disputando: não servem pra culpar o disco.</summary>
    public bool[] Busy { get; set; } = new bool[Cells];
    public long Size { get; set; }
    /// <summary>É HD: o que passa de 300 MB/s é área vazia respondida sem ler o prato, e não serve de comparação.</summary>
    public bool Platter { get; set; }
    private int _last = -1; private List<SlowArea> _areas = [];

    [JsonIgnore] public bool Valid => Ms is { Length: Cells } && Bytes is { Length: Cells } && Busy is { Length: Cells } && Size > 0;

    public void Add(long at, int count, double ms, bool busy)
    {
        var i = (int)Math.Clamp((double)at / Size * Cells, 0, Cells - 1);
        Ms[i] += ms; Bytes[i] += count; Busy[i] |= busy;
        if (i / 10 != _last / 10 || _last < 0) _areas = Areas();
        _last = i;
    }
    /// <summary>Quantos trechos lentos até agora. Refaz a conta a cada 1% do disco.</summary>
    [JsonIgnore] public int Found => _areas.Count;

    public List<SlowArea> Areas()
    {
        // Mais de 300 MB/s num HD é área vazia respondida sem ler, mas em SSD é normal: por isso só o vizinho decide.
        var speed = Enumerable.Range(0, Cells).Select(i => Bytes[i] == 0 || Ms[i] <= 0 ? 0 : Bytes[i] / 1e3 / Ms[i]).ToArray();
        // Num HD meio vazio, a área vazia virava o "normal" e todo trecho com dado parecia lento ao lado dela.
        if (Platter) for (var i = 0; i < Cells; i++) if (speed[i] > FullAudit.HollowAny) speed[i] = 0;
        var found = new List<(int From, int To, double Normal)>();
        for (var i = 0; i < Cells; i++)
        {
            if (speed[i] <= 0 || Busy[i]) continue;
            var near = speed[Math.Max(0, i - Around)..Math.Min(Cells, i + Around + 1)].Where(v => v > 0).Order().ToArray();
            if (near.Length < 20) continue;
            var normal = near[near.Length * 3 / 4];
            if (speed[i] >= .5 * normal) continue;
            if (found.Count > 0 && i - found[^1].To <= Bridge) found[^1] = (found[^1].From, i, Math.Max(found[^1].Normal, normal));
            else found.Add((i, i, normal));
        }
        // Um milésimo sozinho só entra se caiu muito: pode ter sido um engasgo só, e esse já tem lugar próprio.
        return [.. found.Where(f => f.To > f.From || speed[f.From] < .25 * f.Normal).Select(f =>
        {
            var part = Enumerable.Range(f.From, f.To - f.From + 1).ToList();
            return new SlowArea { From = (long)((double)f.From / Cells * Size), To = (long)((double)(f.To + 1) / Cells * Size), Mbps = part.Sum(i => Bytes[i]) / 1e3 / part.Sum(i => Ms[i]), Normal = f.Normal };
        })];
    }
}
