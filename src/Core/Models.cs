using System.Text.Json.Serialization;

namespace PoolDiskAudit.Core;

public enum DiskKind { Desconhecido, Hdd, Ssd, Nvme, Flash }
public enum Level { Desconhecido, Bom, Cuidado, Ruim }

public sealed record DiskInfo(
    string Id, int Number, string Model, string Serial, long Size, string Bus,
    DiskKind Kind, bool IsSystem, string[] Letters)
{
    /// <summary>A cópia em arquivo desse disco, se tiver. Só pra tela.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public CopyInfo? Copy { get; init; }
    /// <summary>Em que entrada do PC está ligado: controladora/canal/posição.</summary>
    public string? Port { get; init; }
    /// <summary>Pendrive ou cartão de memória.</summary>
    public bool Flash => Kind == DiskKind.Flash;
    /// <summary>O serial é do próprio pendrive, e não um número repetido de fábrica. Num disco comum por USB ele pode ser do adaptador.</summary>
    public bool OwnSerial => Flash && Serial.Trim('0', ' ') is { Length: >= 6 } s && s.Distinct().Count() >= 4 && !"0123456789ABCDEF0123456789".Contains(s.ToUpperInvariant());
}

public sealed record SmartAttribute(int Id, string Name, int Value, int Worst, int Threshold, string Raw, bool FailingNow, bool FailedBefore = false);

public sealed class SmartData
{
    public string? Model { get; set; }
    /// <summary>Protocolo do adaptador que funcionou, pra não testar todos de novo.</summary>
    [JsonIgnore] public string? Adapter { get; set; }
    public string? Serial { get; set; }
    public string? Firmware { get; set; }
    public DiskKind Kind { get; set; }
    public string? LinkSpeed { get; set; }
    /// <summary>Giros por minuto do HD.</summary>
    public int? Rpm { get; set; }
    public bool? Passed { get; set; }
    public long? Hours { get; set; }
    public long? PowerCycles { get; set; }
    public int? Temperature { get; set; }
    public int? TemperatureLimit { get; set; }
    /// <summary>Desgaste do SSD em %. Pode passar de 100.</summary>
    public int? WearPercent { get; set; }
    public double? WrittenTb { get; set; }
    public long? Reallocated { get; set; }
    public long? Pending { get; set; }
    public long? Uncorrectable { get; set; }
    public long? ReportedErrors { get; set; }
    public long? CrcErrors { get; set; }
    public long? LoadCycles { get; set; }
    public long? MediaErrors { get; set; }
    public int? Spare { get; set; }
    public int? SpareThreshold { get; set; }
    public int CriticalWarning { get; set; }
    public bool SelfTestFailed { get; set; }
    public List<SmartAttribute> Attributes { get; set; } = [];
}

public sealed class SurfaceResult
{
    public int Planned { get; set; }
    public int Tested { get; set; }
    public int Slow { get; set; }
    public int Bad { get; set; }
    public bool StoppedEarly { get; set; }
    /// <summary>Pontos que o HD respondeu rápido demais pra ter lido o prato.</summary>
    public int Instant { get; set; }
    /// <summary>Uma letra por ponto: o = bom, l = lento, x = falhou.</summary>
    public string Map { get; set; } = "";
}

/// <summary>Resultado da leitura do disco inteiro.</summary>
public sealed class ReadResult
{
    public DateTime When { get; set; } = DateTime.Now;
    public long Size { get; set; }
    public long Read { get; set; }
    /// <summary>Áreas vazias que o HD respondeu sem ler o prato.</summary>
    public long SkippedBytes { get; set; }
    /// <summary>Pedaços de 64 KB que não leram.</summary>
    public int Bad { get; set; }
    public List<long> BadAt { get; set; } = [];
    public int Slow { get; set; }
    public bool Stopped { get; set; }
    public bool StoppedEarly { get; set; }
    public PaceResult? Pace { get; set; }
    /// <summary>MB/s lendo em 20 fatias do disco. Zero onde não mediu.</summary>
    public double[]? Curve { get; set; }
    public double Mbps { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
    /// <summary>Uma letra por pedaço: o = bom, l = lento, x = falhou, v = vazio, - = não testado.</summary>
    public string Map { get; set; } = "";
    /// <summary>Leu o disco todo, de verdade e sem falha.</summary>
    [JsonIgnore] public bool Clean => Bad == 0 && Size > 0 && Read == Size && SkippedBytes * 10 <= Size;
}

/// <summary>Resultado do teste de cabo e conexão: leituras aleatórias por alguns minutos.</summary>
public sealed class StabilityResult
{
    public double Seconds { get; set; }
    public double Ran { get; set; }
    public long Reads { get; set; }
    /// <summary>Leituras que o HD respondeu sem ler o prato, porque a área está vazia.</summary>
    public long Instant { get; set; }
    public int Failed { get; set; }
    /// <summary>Vezes que o disco ficou travado antes de responder.</summary>
    public int Hangs { get; set; }
    public double WorstMs { get; set; }
    /// <summary>Leituras que voltaram com conteúdo trocado.</summary>
    public int Mismatches { get; set; }
    public bool Disconnected { get; set; }
    public bool Stopped { get; set; }
    /// <summary>Quanto subiram os erros de comunicação do SMART durante o teste.</summary>
    public long CrcAdded { get; set; }
    [JsonIgnore] public bool Clean => Reads > 0 && Failed == 0 && Hangs == 0 && Mismatches == 0 && CrcAdded == 0 && !Disconnected;
}

/// <summary>Resultado do autoteste feito pelo próprio disco. Passed nulo = foi interrompido ou o disco não disse.</summary>
public sealed class SelfTestResult
{
    public DateTime When { get; set; } = DateTime.Now;
    public bool Full { get; set; }
    public bool? Passed { get; set; }
    /// <summary>Setor onde falhou, quando o disco informa.</summary>
    public long? FailedAt { get; set; }
    public double Minutes { get; set; }
}

/// <summary>Resultado da cópia de um disco ruim pra outro.</summary>
public sealed class RescueResult
{
    public DateTime When { get; set; } = DateTime.Now;
    public string TargetName { get; set; } = "";
    public long Size { get; set; }
    public long Copied { get; set; }
    public long Lost { get; set; }
    public List<long> LostAt { get; set; } = [];
    public bool Stopped { get; set; }
    public double Mbps { get; set; }
    /// <summary>Amostras relidas no destino, e quantas não bateram.</summary>
    public int Checked { get; set; }
    public int Wrong { get; set; }
    public List<long> WrongAt { get; set; } = [];
}

/// <summary>Resultado do teste de capacidade real (disco falso).</summary>
public sealed class CapacityResult
{
    public bool Passed { get; set; }
    public long TestedBytes { get; set; }
    public long GoodBytes { get; set; }
    public long Wrong { get; set; }
    public int Errors { get; set; }
    public bool StoppedEarly { get; set; }
    public double WriteMbps { get; set; }
}

/// <summary>Resultado do apagamento total.</summary>
public sealed class EraseResult
{
    public DateTime When { get; set; } = DateTime.Now;
    public long Size { get; set; }
    public long Erased { get; set; }
    public bool Stopped { get; set; }
    public bool FullCheck { get; set; }
    public bool Passed { get; set; }
    public int WriteErrors { get; set; }
    public int ReadErrors { get; set; }
    public int NotZero { get; set; }
    public long Checked { get; set; }
    /// <summary>Onde não gravou, não leu, não ficou zerado ou ficou lento de verdade.</summary>
    public List<long> WeakAt { get; set; } = [];
    public PaceResult? Pace { get; set; }
    public double WriteMbps { get; set; }
    /// <summary>MB/s gravando em 20 fatias do disco. Zero onde não mediu.</summary>
    public double[]? Curve { get; set; }
    public double WriteMin { get; set; }
    public double WriteMax { get; set; }
    /// <summary>Modo rápido: limpa tabela de partições e pontos espalhados, mas não grava o disco todo.</summary>
    public bool Quick { get; set; }
    /// <summary>No modo rápido, quanto da amostra sorteada voltou zerado.</summary>
    public double? ZeroPercent { get; set; }
    /// <summary>Só na conferência completa, que lê o disco inteiro.</summary>
    public double? ReadMbps { get; set; }
}

/// <summary>Hollow: o HD respondeu sem ler o prato, então não é velocidade dele.</summary>
public sealed record SpeedPoint(int Position, double Mbps, bool Hollow = false)
{
    public bool Real(DiskKind kind) => kind != DiskKind.Hdd || !Hollow && Mbps <= FullAudit.HollowAny;
}
public sealed record Reason(Level Level, string Title, string Text);
public sealed record Verdict(Level Level, int? Score, string Headline, string Advice, int? LifePercent, string? LifeText, List<Reason> Reasons);

public sealed class Report
{
    public required DiskInfo Disk { get; set; }
    public DateTime When { get; set; } = DateTime.Now;
    public SmartData? Smart { get; set; }
    public CopyCheckResult? CopyCheck { get; set; }
    public SurfaceResult? Surface { get; set; }
    public List<SpeedPoint> Speed { get; set; } = [];
    public SpeedScore? SpeedScore { get; set; }
    /// <summary>Regiões (0 a 100) onde a medida de velocidade deu erro de leitura ou não respondeu.</summary>
    public List<int> SpeedLost { get; set; } = [];
    /// <summary>O disco sumiu do Windows no meio da análise.</summary>
    public bool Dropped { get; set; }
    /// <summary>Velocidade do último trabalho longo contra a esperada.</summary>
    public CruiseResult? Cruise { get; set; }
    /// <summary>Leitura contra gravação, só em HD.</summary>
    public TwoWayResult? TwoWay { get; set; }
    public ReviveResult? Revive { get; set; }
    /// <summary>A pessoa encostou o ouvido no disco: ouviu estalo repetido ou não. Nulo se ninguém respondeu.</summary>
    public bool? Heard { get; set; }
    public double? WriteMbps { get; set; }
    public ReadResult? FullRead { get; set; }
    public StabilityResult? Stability { get; set; }
    public QuickResult? Quick { get; set; }
    public AuditResult? Audit { get; set; }
    public CulpritResult? Culprit { get; set; }
    /// <summary>A pessoa contou que trocou cabo de dados, porta e energia entre os testes, e que outro disco passou no lugar antigo.</summary>
    public bool? Swapped { get; set; }
    public bool? GoodThere { get; set; }
    public SelfTestResult? SelfTest { get; set; }
    public RescueResult? Rescue { get; set; }
    public CapacityResult? Capacity { get; set; }
    public FlashResult? Flash { get; set; }
    /// <summary>Por que não aceita gravação, quando está travado.</summary>
    public string? Protected { get; set; }
    public EraseResult? Erase { get; set; }
    public LeftoverResult? Leftover { get; set; }
    public ThermalResult? Thermal { get; set; }
    public required Verdict Verdict { get; set; }
    public List<string> Notes { get; set; } = [];
}

/// <summary>Erro com texto pronto pra mostrar na tela.</summary>
public sealed class AppException(string message) : Exception(message);
