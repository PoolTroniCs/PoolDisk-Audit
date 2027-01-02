using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace PoolDiskAudit.Core;

/// <summary>Disco frágil: lê, e se cair, espera voltar. Separado pra dar pra simular nos testes.</summary>
public interface IFragile : IDisposable
{
    /// <summary>Devolve 0 ou o erro do Windows.</summary>
    int Read(long at, Span<byte> data);
    /// <summary>Espera o mesmo disco voltar. Falso se ele sumiu de vez.</summary>
    bool Return();
}

/// <summary>Resumo de uma cópia, guardado ao lado dela.</summary>
public sealed class CopyInfo
{
    public string Path { get; set; } = "";
    public string Model { get; set; } = "";
    public string Serial { get; set; } = "";
    /// <summary>Modelo, serial e tamanho do disco original: só ele pode continuar essa cópia.</summary>
    public string Key { get; set; } = "";
    public long Size { get; set; }
    public DiskKind Kind { get; set; }
    public DateTime When { get; set; }
    public long Good { get; set; }
    public bool Done { get; set; }
    /// <summary>Tempo somado de todas as tentativas, e quantas vezes o disco travou nelas.</summary>
    public double Seconds { get; set; }
    public int Hangs { get; set; }
    /// <summary>
    /// Até que pedaço a primeira volta (a que salta pra longe das travadas) já foi, e até onde a insistência já tentou.
    /// Sem isso, cada Continuar recomeçava do início, batia nas mesmas travadas e parava no mesmo lugar, sem nunca copiar o resto.
    /// </summary>
    public int Swept { get; set; }
    public int Insisted { get; set; }
    /// <summary>Trava tanto e rende tão pouco que insistir só acaba com ele.</summary>
    public bool Hopeless => !Done && Hangs >= 40 && Good < Size / 2 && Good / Hangs < 20L << 20;
    public string? Outlook
    {
        get
        {
            if (Done || Hangs < 10 || Good <= 0) return null;
            var days = Seconds > 60 ? (Size - Good) / (Good / Seconds) / 86400 : 0;
            return $"O disco já travou {Hangs} vezes e rendeu {Good / 1e6:N0} MB." + (days >= 1 ? $" Nesse ritmo, o disco inteiro levaria uns {days:N0} dias." : "")
                + (Hopeless ? " Eu não insistiria mais: salve o que já veio. Se tem algo insubstituível, só uma empresa de recuperação." : "");
        }
    }
    public double Pct => Size == 0 ? 0 : 100.0 * Good / Size;
}

public sealed record ImageResult(long Good, long Missing, int Files, int FilesHurt, int Falls, bool Stopped, bool Listed);

/// <summary>
/// Salvar disco morrendo. Funciona como uma memória do disco: cada pedaço lido vai pra cópia e nunca mais é pedido ao disco,
/// nem depois de parar, cair ou desligar. Sem disco, abre só a cópia, e o que falta nela conta como não lido.
/// </summary>
public sealed class ImageRescue : RawSource, IDisposable
{
    private const int Chunk = 64 << 10, Many = 16, Page = 1024; private const long Leap = 16L << 20;
    private const uint Tried = 0x80000000, Fell = 0x40000000, All = 0xFFFF;
    public const int Cells = 400, MaxFalls = 40;
    private readonly IFragile? _disk; private readonly CancellationToken _ct; private readonly SafeFileHandle _image, _mapFile;
    private readonly uint[] _map; private readonly bool[] _dirty; private readonly CopyInfo _info;
    private readonly byte[] _buffer = new byte[Chunk * Many];
    private long _saved = Environment.TickCount64; private bool _warming; private int _hangMs = 2500;
    private readonly int[] _cell = new int[Cells];
    private bool _shy; private int _leap; private readonly HashSet<int> _later = []; private long _tick = Stopwatch.GetTimestamp();

    public override long Size => _info.Size;
    public CopyInfo Info => _info;
    public int Falls { get; private set; }
    public Action<int, string>? Cell { get; set; }
    /// <summary>Descanso depois de cada travada, pra controladora se recuperar.</summary>
    public int RestMs { get; set; } = 2000;

    private ImageRescue(CopyInfo info, IFragile? disk, CancellationToken ct)
    {
        (_info, _disk, _ct) = (info, disk, ct); Patient = Careful = true;
        var write = disk is not null;
        _map = new uint[(info.Size + Chunk - 1) / Chunk]; _dirty = new bool[_map.Length / Page + 1];
        try
        {
            _image = File.OpenHandle(info.Path, write ? FileMode.OpenOrCreate : FileMode.Open, write ? FileAccess.ReadWrite : FileAccess.Read, write ? FileShare.Read : FileShare.ReadWrite);
            _mapFile = File.OpenHandle(info.Path + ".mapa", write ? FileMode.OpenOrCreate : FileMode.Open, write ? FileAccess.ReadWrite : FileAccess.Read, write ? FileShare.Read : FileShare.ReadWrite);
            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(_map.AsSpan());
            for (var at = 0; at < bytes.Length && RandomAccess.Read(_mapFile, bytes[at..], at) is > 0 and var n;) at += n;
            var real = RandomAccess.GetLength(_image);
            if (write && real > info.Size) throw new AppException("O arquivo da cópia está maior que o disco. Ele pode ter sido trocado. Escolha outra pasta pra começar uma cópia nova.");
            if (write && real < info.Size && Array.Exists(_map, m => m != 0))
            {
                // A cópia foi cortada por fora. O mapa ainda diz que o final está salvo: esquece isso, e grava antes de crescer o arquivo.
                for (var c = (int)(real / Chunk); c < _map.Length; c++) _map[c] = 0;
                info.Swept = Math.Min(info.Swept, (int)(real / Chunk)); info.Insisted = 0;
                RandomAccess.Write(_mapFile, bytes, 0); RandomAccess.FlushToDisk(_mapFile); info.Done = false;
            }
            if (write && real != info.Size) { Native.Ioctl(_image, 0x900C4, [], 0); RandomAccess.SetLength(_image, info.Size); } // esparso: zeros não ocupam espaço
            else if (!write && RandomAccess.GetLength(_image) != info.Size) throw new AppException("O arquivo da cópia está com o tamanho errado. Ele pode ter sido cortado ou trocado.");
        }
        catch { _image?.Dispose(); _mapFile?.Dispose(); throw; }
        if (!Array.Exists(_map, m => m != 0)) info.Swept = info.Insisted = 0; // mapa novo ou perdido: começa do início
        info.Good = Enumerable.Range(0, _map.Length).Sum(GoodIn);
        if (info.Hangs == 0) info.Hangs = _map.Count(m => (m & Fell) != 0); // cópia feita antes de existir essa conta
    }

    /// <summary>Começa ou continua a cópia de um disco.</summary>
    public static ImageRescue Start(CopyInfo info, IFragile disk, CancellationToken ct) => new(info, disk, ct);
    /// <summary>Abre uma cópia sem o disco.</summary>
    public static ImageRescue Open(CopyInfo info, CancellationToken ct) => new(info, null, ct);

    public long Missing => _info.Size - _info.Good;
    private int Length(int c) => (int)Math.Min(Chunk, _info.Size - (long)c * Chunk);
    private long GoodIn(int c)
    {
        if ((_map[c] & Tried) == 0) return 0;
        long good = 0; for (int i = 0, n = Length(c); i * Align < n; i++) if ((_map[c] >> i & 1) == 0) good += Math.Min(Align, n - i * Align);
        return good;
    }

    protected override int ReadAligned(long at, Span<byte> data)
    {
        _ct.ThrowIfCancellationRequested();
        var hole = false; int first = (int)(at / Chunk), last = (int)((at + data.Length - 1) / Chunk);
        for (var c = first; c <= last; c++)
        {
            if (_map[c] == 0 && _disk is not null) { if (_shy && _later.Contains(c)) { hole = true; continue; } Fetch(c); }
            if ((_map[c] & Tried) == 0) { hole = true; continue; }
            if ((_map[c] & All) == 0) continue;
            long from = Math.Max(at, (long)c * Chunk) - (long)c * Chunk, to = Math.Min(at + data.Length, (long)(c + 1) * Chunk) - (long)c * Chunk;
            for (var i = from / Align; i * Align < to; i++) hole |= (_map[c] >> (int)i & 1) != 0;
        }
        if (hole) return 23;
        if (_warming && data.Length >= 1 << 20) { data.Clear(); return 0; } // só queria garantir que está na cópia
        for (var done = 0; done < data.Length;) { var n = RandomAccess.Read(_image, data[done..], at + done); if (n == 0) return 38; done += n; }
        return 0;
    }

    private enum Outcome { Ok, Bad, Hung, Gone }

    private Outcome Try(long at, Span<byte> data)
    {
        _ct.ThrowIfCancellationRequested();
        var clock = Stopwatch.StartNew(); var error = _disk!.Read(at, data);
        if (error == 0) { Store(at, data); return Outcome.Ok; }
        _ct.ThrowIfCancellationRequested(); // parar no meio cancela a leitura: isso não é defeito
        return Native.IsDisconnected(error) ? Outcome.Gone : clock.ElapsedMilliseconds > _hangMs || error == Native.ErrorOperationAborted ? Outcome.Hung : Outcome.Bad;
    }

    private void Store(long at, ReadOnlySpan<byte> data)
    {
        if (!data.ContainsAnyExcept((byte)0)) return;
        try { RandomAccess.Write(_image, data, at); }
        catch (IOException e) { throw new AppException("Não consegui gravar a cópia: " + ((e.HResult & 0xFFFF) is 112 or 39 ? "o disco de destino encheu. Libere espaço e continue." : e.Message)); }
    }

    /// <summary>Marca antes de esperar o disco: se ele não voltar, o ponto que derrubou já fica pulado da próxima vez.</summary>
    private void Mark(int c, uint value)
    {
        _info.Good -= GoodIn(c); _map[c] = Tried | value; _info.Good += GoodIn(c); _dirty[c / Page] = true;
        var i = (int)((double)c / _map.Length * Cells); var state = (value & All) != 0 ? 2 : 1;
        if (_cell[i] < state) { _cell[i] = state; Cell?.Invoke(i, state == 2 ? "bad" : "ok"); }
        if (Environment.TickCount64 - _saved > 10_000) Save();
    }

    private void Recover(Outcome o)
    {
        if (o is not (Outcome.Hung or Outcome.Gone)) return;
        _info.Hangs++; Save();
        if (++Falls >= MaxFalls) throw new AppException($"O disco travou {Falls} vezes. Parei pra não forçar. O que já copiei está salvo: desligue o PC, espere uns 10 minutos e continue. {_info.Outlook}".TrimEnd());
        if (o == Outcome.Gone && !_disk!.Return())
            throw new AppException("O disco parou de responder e não voltou. O que já copiei está salvo. Desligue o PC, espere uns 10 minutos, ligue de novo e clique em Continuar cópia: não vou reler o que já veio. " + _info.Outlook);
        _ct.WaitHandle.WaitOne(RestMs); _ct.ThrowIfCancellationRequested();
    }

    private void Fetch(int c)
    {
        var at = (long)c * Chunk; var n = Length(c);
        var o = Try(at, _buffer.AsSpan(0, n));
        if (o == Outcome.Ok) { _leap = 0; Mark(c, 0); return; }
        if (o != Outcome.Bad) { Mark(c, Fell | All); Postpone(c); Recover(o); return; }
        Small(c, All, false);
    }

    /// <summary>Travou: deixa os vizinhos pra depois e vai buscar mais longe, saltando cada vez mais (1 a 16 MB) enquanto continuar travando.</summary>
    private void Postpone(int c)
    {
        if (!_shy) return;
        _leap = Math.Clamp(_leap * 2, 16, 256);
        for (var i = c + 1; i <= c + _leap && i < _map.Length; i++) if (_map[i] == 0) _later.Add(i);
    }

    /// <summary>Tenta cada pedacinho pedido de 4 KB. Se travar, desiste do resto do trecho.</summary>
    private void Small(int c, uint wanted, bool again)
    {
        var at = (long)c * Chunk; var n = Length(c); var bad = again ? _map[c] & All : 0;
        for (var i = 0; i * Align < n; i++)
        {
            if ((wanted >> i & 1) == 0) continue;
            var o = Try(at + i * Align, _buffer.AsSpan(0, Math.Min(Align, n - i * Align)));
            if (o == Outcome.Ok) { bad &= ~(1u << i); continue; }
            bad |= 1u << i;
            if (o == Outcome.Bad) continue;
            Mark(c, Fell | bad | (All << i & All & wanted)); Recover(o); return;
        }
        Mark(c, bad);
    }

    public void Save()
    {
        _saved = Environment.TickCount64; if (_disk is null) return;
        _info.Seconds += Stopwatch.GetElapsedTime(_tick).TotalSeconds; _tick = Stopwatch.GetTimestamp();
        RandomAccess.FlushToDisk(_image); // primeiro os dados, depois o mapa que diz que eles estão lá
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(_map.AsSpan());
        for (var p = 0; p < _dirty.Length; p++)
        {
            if (!_dirty[p]) continue; _dirty[p] = false;
            var from = p * Page * 4; if (from < bytes.Length) RandomAccess.Write(_mapFile, bytes[from..Math.Min(bytes.Length, from + Page * 4)], from);
        }
        RandomAccess.FlushToDisk(_mapFile);
        _info.When = DateTime.Now; CopyStore.Write(_info);
    }

    /// <summary>Primeiro a lista de arquivos, depois os arquivos pessoais e só então o resto do disco.</summary>
    public ImageResult Run(Action<double, string> prepare, Action<Live> report)
    {
        int files = 0, hurt = 0; var listed = false; var again = _info.Done;
        for (var c = 0; c < _map.Length; c++) if (_map[c] != 0) { var i = (int)((double)c / _map.Length * Cells); _cell[i] = Math.Max(_cell[i], (_map[c] & All) != 0 ? 2 : 1); }
        for (var i = 0; i < Cells; i++) if (_cell[i] > 0) Cell?.Invoke(i, _cell[i] == 2 ? "bad" : "ok");
        try
        {
            // Primeiro pega o que vem fácil, da lista e dos arquivos. Os pedaços perto de travada ficam pro final.
            _shy = true;
            var found = Recoverer.Open(this, _info.Model, false, (p, t) => prepare(p, "Copiando a lista de arquivos"), _ct);
            var wanted = Wanted(found.Tree); listed = found.Tree.Count > 1; Save();

            var meter = new Meter(l => report(l with { Missing = Missing }), "Copiando os arquivos", Math.Max(1, wanted.Sum(f => f.Size)), 0, 100); long passed = 0;
            void Take(List<Node> list)
            {
            _warming = true;
            foreach (var f in list)
            {
                _ct.ThrowIfCancellationRequested(); var before = passed;
                var bad = f.Content!.CopyTo(this, d => { passed += d.Length; meter.Tick(passed); }, _ct);
                passed = before + f.Size; files++; if (bad > 0) hurt++;
            }
            _warming = false; Save();
            }
            Take(wanted);
            if (_later.Count > 0)
            {
                // Agora sem saltar: completa a lista e os arquivos que ficaram pela metade.
                _shy = false; _later.Clear(); Forget();
                found = Recoverer.Open(this, _info.Model, false, (p, t) => prepare(p, "Completando a lista de arquivos"), _ct);
                wanted = Wanted(found.Tree); listed |= found.Tree.Count > 1; Save();
                meter = new Meter(l => report(l with { Missing = Missing }), "Copiando os arquivos", Math.Max(1, wanted.Sum(f => f.Size)), 0, 100); (passed, files, hurt) = (0, 0, 0);
                Take(wanted);
            }
            _shy = false;
            Rest(report); Insist(report, again);
            _info.Done = true;
            return new(_info.Good, Missing, files, hurt, Falls, false, listed);
        }
        catch (OperationCanceledException) { return new(_info.Good, Missing, files, hurt, Falls, true, listed); }
        finally { _warming = _shy = false; Save(); }
    }

    private void Rest(Action<Live> report)
    {
        var meter = new Meter(l => report(l with { Missing = Missing }), "Copiando o resto", _info.Size, 0, 100);
        // Na primeira volta, salta pra longe de onde travou. Na segunda, pega o que ficou pra trás.
        for (var pass = 0; pass < 2; pass++)
        {
            // A primeira volta continua de onde parou, mesmo depois de fechar: o que ela saltou fica pra segunda, que marca cada travada.
            for (var c = pass == 0 ? Math.Clamp(_info.Swept, 0, _map.Length) : 0; c < _map.Length;)
            {
                if (pass == 0) _info.Swept = c;
                _ct.ThrowIfCancellationRequested();
                if (_map[c] != 0) { c++; continue; }
                var n = 1; while (n < Many && c + n < _map.Length && _map[c + n] == 0) n++;
                if (pass == 0) meter.Tick((long)c * Chunk);
                if (n == 1 || pass == 1) { Fetch(c++); if (pass == 1) meter.Tick(_info.Size); continue; }
                var o = Try((long)c * Chunk, _buffer.AsSpan(0, (int)Math.Min((long)n * Chunk, _info.Size - (long)c * Chunk)));
                if (o == Outcome.Ok) { for (var i = 0; i < n; i++) Mark(c + i, 0); c += n; }
                else if (o == Outcome.Bad) { for (var i = 0; i < n; i++) if (_map[c + i] == 0) Fetch(c + i); c += n; }
                else { c += (int)(Leap / Chunk); _info.Swept = Math.Min(c, _map.Length); Recover(o); } // guarda o salto antes: Recover pode parar tudo
            }
            if (pass == 0) _info.Swept = _map.Length;
        }
    }

    /// <summary>Mais uma chance pros pedacinhos que falharam. Os que travaram o disco só entram se a pessoa mandar continuar de novo.</summary>
    private void Insist(Action<Live> report, bool everything)
    {
        var list = Enumerable.Range(0, _map.Length).Where(c => (_map[c] & All) != 0 && (everything || (_map[c] & Fell) == 0)).ToList();
        var meter = new Meter(l => report(l with { Missing = Missing }), "Insistindo nos difíceis", Math.Max(1, list.Count) * (long)Chunk, 0, 100); long done = 0;
        // Continua depois do último que já tentou: senão as mesmas travadas do começo da lista encerravam toda tentativa.
        foreach (var c in list.SkipWhile(c => c < _info.Insisted)) { _ct.ThrowIfCancellationRequested(); _info.Insisted = c + 1; Small(c, _map[c] & All, true); meter.Tick(done += Chunk); }
        _info.Insisted = 0;
    }

    private static readonly string[] Homes = ["Users", "Usuários", "Documents and Settings"], Kinds = ["Fotos", "Documentos", "Vídeos", "Músicas"],
        Programs = ["Windows", "Program Files", "Program Files (x86)", "Arquivos de Programas", "ProgramData", "$Recycle.Bin", "System Volume Information", "Recovery", "Windows.old", "MSOCache", "PerfLogs"],
        Swap = ["pagefile.sys", "hiberfil.sys", "swapfile.sys"];

    /// <summary>Os arquivos da pessoa, na ordem de importância. Windows e programas ficam pro resto do disco.</summary>
    public static List<Node> Wanted(RecoverTree tree)
    {
        var ranks = new Dictionary<int, int>();
        int Rank(int folder)
        {
            if (ranks.TryGetValue(folder, out var known)) return known;
            var path = tree.PathOf(folder).Skip(2).Select(n => n.Name).ToList(); // pula o disco e a partição
            bool In(string[] list, string name) => list.Contains(name, StringComparer.OrdinalIgnoreCase);
            return ranks[folder] = path.Count == 0 ? 1 : In(Programs, path[0]) ? 9 : !In(Homes, path[0]) ? 1 : path.Exists(p => In(["AppData", "Local Settings", "Dados de Aplicativos"], p)) ? 2 : 0;
        }
        int Kind(string name) => Array.IndexOf(Kinds, RecoverTree.KindOf(name)) is >= 0 and var i ? i : Kinds.Length;
        return tree.Files([0], false).Where(f => f.Blocked is null && f.Content is not null && f.Size > 0 && Rank(f.Parent) < 9 && !Swap.Contains(f.Name, StringComparer.OrdinalIgnoreCase))
            .OrderBy(f => Rank(f.Parent)).ThenBy(f => Kind(f.Name)).ThenBy(f => f.Id).ToList();
    }

    public void Dispose() { _image.Dispose(); _mapFile.Dispose(); _disk?.Dispose(); }
}

/// <summary>Onde estão as cópias já feitas. O resumo fica ao lado de cada uma; aqui só os caminhos.</summary>
public sealed class CopyStore(string file)
{
    public const string Prefix = "copia|";
    private readonly Lock _lock = new();

    private List<string> Paths()
    {
        try { return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(file)) ?? []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }
    private void Keep(IEnumerable<string> paths) { Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, JsonSerializer.Serialize(paths)); }

    /// <summary>As que ainda existem no lugar.</summary>
    public List<CopyInfo> All() { lock (_lock) return Paths().Select(Read).OfType<CopyInfo>().ToList(); }
    public CopyInfo? Find(string path) { lock (_lock) return Paths().Contains(path, StringComparer.OrdinalIgnoreCase) ? Read(path) : null; }
    public CopyInfo? For(DiskInfo disk) => All().FirstOrDefault(c => c.Key == KeyOf(disk));
    public void Add(string path) { lock (_lock) Keep(Paths().Append(path).Distinct(StringComparer.OrdinalIgnoreCase)); }
    /// <summary>Só tira da lista. Os arquivos continuam no disco.</summary>
    public void Forget(string path) { lock (_lock) Keep(Paths().Where(p => !p.Equals(path, StringComparison.OrdinalIgnoreCase))); }

    /// <summary>Vazio se o adaptador esconde o serial: aí não dá pra ter certeza de que é o mesmo disco.</summary>
    public static string KeyOf(DiskInfo d) => d.Serial.Length == 0 ? "" : RescueState.TargetOf(d);

    private static CopyInfo? Read(string path)
    {
        try
        {
            if (!File.Exists(path) || !File.Exists(path + ".mapa")) return null;
            var i = JsonSerializer.Deserialize<CopyInfo>(File.ReadAllText(path + ".json"), AppJson.Options); if (i is null || i.Size <= 0) return null;
            i.Path = path; return i;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
    public static void Write(CopyInfo info)
    {
        var to = info.Path + ".json"; File.WriteAllText(to + ".tmp", JsonSerializer.Serialize(info, AppJson.Options)); File.Move(to + ".tmp", to, true);
    }

    /// <summary>Confere o destino e monta a ficha de uma cópia nova.</summary>
    public static CopyInfo New(DiskInfo disk, string folder)
    {
        CheckPlace(disk, folder, disk.Size);
        var name = Recoverer.SafeName($"Cópia {disk.Model} {(disk.Serial.Length > 4 ? disk.Serial[^4..] : disk.Serial)}".Trim()); var path = Path.Combine(folder, name + ".img");
        for (var i = 2; File.Exists(path) || File.Exists(path + ".mapa"); i++) path = Path.Combine(folder, $"{name} ({i}).img");
        return new() { Path = path, Model = disk.Model, Serial = disk.Serial, Key = KeyOf(disk), Size = disk.Size, Kind = disk.Kind, When = DateTime.Now };
    }

    public static void CheckPlace(DiskInfo disk, string folder, long need)
    {
        Recoverer.CheckFolder(disk, folder);
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!);
        if (drive.DriveFormat is not ("NTFS" or "ReFS")) throw new AppException($"Esse disco está em {drive.DriveFormat}. A cópia é um arquivo só, muito grande, e precisa de um disco em NTFS.");
        if (drive.AvailableFreeSpace < need + (5L << 30)) throw new AppException($"Não cabe: preciso de {need / 1e9 + 5:0} GB livres e só tem {drive.AvailableFreeSpace / 1e9:0} GB. Escolha outro disco.");
    }
}
