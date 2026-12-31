using System.Diagnostics.Eventing.Reader;
using System.Text.Json;
using System.Xml.Linq;

namespace PoolDiskAudit.Core;

/// <summary>O que o Windows anotou: um disco chegou, saiu, ou o PC desligou.</summary>
public sealed record DiskEvent(DateTime When, DiskEventKind What, int Number = -1, string Model = "", string Serial = "", int Bus = 0);
public enum DiskEventKind { Chegou, Saiu, Arrancado, Desligou }

/// <summary>Uma vez que o disco sumiu com o PC ligado. Back nulo = não voltou até o PC desligar, ou ainda não voltou.</summary>
public sealed record Drop(string Serial, string Model, DateTime Gone, DateTime? Back) { public bool Mine { get; init; } }

/// <summary>
/// Lê nos registros do Windows cada vez que um disco interno sumiu e voltou, até quando o app estava fechado.
/// USB fica de fora: tirar e pôr é normal. O Windows não sabe se foi defeito ou se alguém puxou o cabo, então o app mostra e pergunta.
/// </summary>
public sealed class DropStore(string path)
{
    private sealed class Data { public List<Drop> Drops { get; set; } = []; public List<DateTime> Released { get; set; } = []; public DateTime Read { get; set; } }
    private readonly Lock _lock = new();
    private Data? _data;

    /// <summary>Junta os registros soltos em sumiços. Conta pura, sem Windows, pra dar pra testar.</summary>
    public static List<Drop> Join(IEnumerable<DiskEvent> events)
    {
        var all = events.OrderBy(e => e.When).ToList(); var here = new Dictionary<int, DiskEvent>(); var list = new List<Drop>();
        foreach (var e in all)
        {
            if (e.What == DiskEventKind.Desligou) { here.Clear(); continue; }
            if (e.What == DiskEventKind.Chegou)
            {
                here[e.Number] = e; var at = list.FindLastIndex(d => d.Serial == e.Serial);
                // Só é volta se o PC não desligou no meio.
                if (at >= 0 && list[at].Back is null && !all.Exists(x => x.What == DiskEventKind.Desligou && x.When > list[at].Gone && x.When < e.When)) list[at] = list[at] with { Back = e.When };
                continue;
            }
            // O aviso de "arrancado" só traz o número: o dono é o último disco que chegou nele.
            if ((e.What == DiskEventKind.Saiu ? e : here.GetValueOrDefault(e.Number)) is not { } who) continue;
            here.Remove(e.Number);
            if (who.Serial.Length == 0 || who.Bus is not (3 or 8 or 10 or 11 or 17)) continue;
            if (all.Exists(x => x.What == DiskEventKind.Desligou && x.When >= e.When && x.When - e.When < TimeSpan.FromMinutes(1))) continue; // o PC estava desligando
            if (list.Exists(d => d.Serial == who.Serial && (e.When - d.Gone).Duration() < TimeSpan.FromSeconds(5))) continue; // os dois avisos do mesmo sumiço
            list.Add(new(who.Serial, who.Model, e.When, null));
        }
        return list;
    }

    /// <summary>Precisa de administrador. Sem ele, ou com o registro desligado, vem vazio.</summary>
    public static List<DiskEvent> FromWindows(DateTime since)
    {
        var list = new List<DiskEvent>(); var ago = (long)Math.Max(1, (DateTime.Now - since).TotalMilliseconds);
        void Each(string log, string filter, Func<XElement, DateTime, DiskEvent?> read)
        {
            try
            {
                using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, $"*[System[({filter}) and TimeCreated[timediff(@SystemTime) <= {ago}]]]"));
                while (reader.ReadEvent() is { } record) using (record) if (record.TimeCreated is { } when && read(XElement.Parse(record.ToXml()), when) is { } e) list.Add(e);
            }
            catch (Exception e) when (e is EventLogException or UnauthorizedAccessException or System.Xml.XmlException) { }
        }
        static string Get(XElement x, string name) => x.Descendants().FirstOrDefault(d => d.Name.LocalName == "Data" && (string?)d.Attribute("Name") == name)?.Value.Trim() ?? "";
        Each("Microsoft-Windows-Partition/Diagnostic", "EventID=1006", (x, when) => int.TryParse(Get(x, "DiskNumber"), out var n) && int.TryParse(Get(x, "BusType"), out var bus)
            ? new(when, Get(x, "Capacity") is "0" or "" ? DiskEventKind.Saiu : DiskEventKind.Chegou, n, Get(x, "Model"), Get(x, "SerialNumber"), bus) : null);
        Each("System", "Provider[@Name='disk'] and EventID=157", (x, when) =>
        {
            var text = x.Descendants().Where(d => d.Name.LocalName == "Data").Select(d => d.Value).LastOrDefault(v => int.TryParse(v, out _));
            return text is null ? null : new(when, DiskEventKind.Arrancado, int.Parse(text));
        });
        Each("System", "Provider[@Name='Microsoft-Windows-Kernel-General'] and (EventID=12 or EventID=13)", (_, when) => new(when, DiskEventKind.Desligou));
        return list;
    }

    private Data Load()
    {
        if (_data is not null) return _data;
        try { return _data = File.Exists(path) ? JsonSerializer.Deserialize<Data>(File.ReadAllText(path)) ?? new() : new(); }
        catch (JsonException) { File.Move(path, $"{path}.{DateTime.Now:yyyyMMddHHmmss}.danificado"); return _data = new(); }
    }
    private void Save(Data data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(data)); File.Move(path + ".tmp", path, true);
    }

    /// <summary>Guarda o que achou de novo, porque o Windows apaga registro antigo.</summary>
    public void Merge(List<Drop> found)
    {
        lock (_lock)
        {
            var data = Load(); var changed = false;
            foreach (var d in found)
            {
                var at = data.Drops.FindIndex(x => x.Serial == d.Serial && (x.Gone - d.Gone).Duration() < TimeSpan.FromSeconds(5));
                if (at < 0) { data.Drops.Add(d with { Mine = data.Released.Exists(r => (d.Gone - r).Duration() < TimeSpan.FromSeconds(60)) }); changed = true; }
                else if (data.Drops[at].Back is null && d.Back is not null) { data.Drops[at] = data.Drops[at] with { Back = d.Back }; changed = true; }
            }
            if (changed) Save(data);
        }
    }

    public void Refresh() => Merge(Join(FromWindows(DateTime.Now.AddDays(-30))));

    /// <summary>O app vai soltar um disco agora: esse sumiço não é defeito.</summary>
    public void Releasing() { lock (_lock) { var data = Load(); data.Released.Add(DateTime.Now); data.Released.RemoveAll(x => DateTime.Now - x > TimeSpan.FromDays(60)); Save(data); } }

    /// <summary>A pessoa disse que foi ela quem tirou.</summary>
    public void Mine(string serial, DateTime gone)
    {
        lock (_lock)
        {
            var data = Load(); var at = data.Drops.FindIndex(d => d.Serial == serial && d.Gone == gone);
            if (at >= 0) { data.Drops[at] = data.Drops[at] with { Mine = true }; Save(data); }
        }
    }

    /// <summary>Os sumiços desse disco, do mais novo pro mais velho.</summary>
    public List<Drop> Of(DiskInfo disk) { lock (_lock) return disk.Bus is "USB" or "SD" || disk.Serial.Trim() is not { Length: > 0 } s ? [] : Load().Drops.Where(d => d.Serial == s).OrderByDescending(d => d.Gone).ToList(); }

    /// <summary>Uma vez pode ter sido alguém. Duas ou mais em 7 dias, sem ninguém assumir, já pesa.</summary>
    public static Reason? Tell(List<Drop> drops, DateTime now)
    {
        var open = drops.Where(d => !d.Mine && d.Gone <= now && now - d.Gone < TimeSpan.FromDays(30)).ToList(); if (open.Count == 0) return null;
        var week = open.Count(d => now - d.Gone < TimeSpan.FromDays(7)); var last = open.Max(d => d.Gone);
        return week >= 2 ? new(Level.Cuidado, $"Sumiu do Windows {week} vezes em 7 dias", $"A última foi em {last:dd/MM 'às' HH:mm}, com o PC ligado. Se ninguém tirou, pode ser o cabo, a energia, a porta ou o próprio disco. Se foi você, marque isso na aba Histórico e SMART.")
            : new(Level.Desconhecido, open.Count == 1 ? "Sumiu do Windows uma vez" : $"Sumiu do Windows {open.Count} vezes em 30 dias", $"A última foi em {last:dd/MM 'às' HH:mm}, com o PC ligado. Não tirei nota por isso: pode ter sido alguém trocando o cabo.");
    }
}
