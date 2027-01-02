using System.ComponentModel;
using System.Text.Json;

namespace PoolDiskAudit.Core;

public sealed record Region(long At, long Length);
public sealed record Sample(long At, int Count, ulong Hash);

/// <summary>Onde o resgate parou. Tudo antes de Next já está no destino, menos o que está nas listas.</summary>
public sealed class RescueState
{
    public long Size { get; set; }
    public DateTime When { get; set; } = DateTime.Now;
    /// <summary>Modelo, serial e tamanho do destino, sem o número do Windows, que muda.</summary>
    public string Target { get; set; } = "";
    public string TargetName { get; set; } = "";
    public long Next { get; set; }
    /// <summary>Pulado na primeira passada.</summary>
    public List<Region> Pending { get; set; } = [];
    /// <summary>Falhou de novo em pedaço de 1 MB.</summary>
    public List<Region> Hard { get; set; } = [];
    /// <summary>Nem em pedacinhos de 4 KB leu.</summary>
    public List<Region> Lost { get; set; } = [];
    /// <summary>Amostras do que foi copiado, pra conferir o destino.</summary>
    public List<Sample> Samples { get; set; } = [];

    public long Missing() => Pending.Sum(r => r.Length) + Hard.Sum(r => r.Length) + Lost.Sum(r => r.Length);
    public double SavedPct() => Size == 0 ? 0 : 100.0 * (Next - Missing()) / Size;
    public static string TargetOf(DiskInfo d) => d.Id[(d.Id.IndexOf('|') + 1)..];
}

public sealed class RescueStore(string folder)
{
    private string PathOf(string key) => Path.Combine(folder, HistoryStore.Clean(key) + ".json");
    public void Save(string key, RescueState state)
    {
        state.When = DateTime.Now;
        Directory.CreateDirectory(folder);
        File.WriteAllText(PathOf(key) + ".tmp", JsonSerializer.Serialize(state, AppJson.Options));
        File.Move(PathOf(key) + ".tmp", PathOf(key), true);
    }
    public RescueState? Load(string key)
    {
        try { return JsonSerializer.Deserialize<RescueState>(File.ReadAllText(PathOf(key)), AppJson.Options) is { Next: > 0 } s && s.Next <= s.Size ? s : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
    public void Delete(string key) { try { File.Delete(PathOf(key)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    /// <summary>O disco vai ser apagado: um resgate que ia pra ele não dá mais pra continuar.</summary>
    public void DeleteTo(string target)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.GetFiles(folder, "*.json")) if (Load(Path.GetFileNameWithoutExtension(file))?.Target == target) Delete(Path.GetFileNameWithoutExtension(file));
    }
}

/// <summary>Os dois discos do resgate. Separado pra dar pra simular defeito nos testes. Devolvem 0 ou o erro do Windows.</summary>
public interface IRescue
{
    long Size { get; }
    int Read(long at, int count, out double ms);
    /// <summary>Resumo do que a última leitura trouxe.</summary>
    ulong Hash(int count);
    /// <summary>Grava no destino o que a última leitura trouxe. O erro pode aparecer só na chamada seguinte ou no Flush.</summary>
    int Write(long at, int count);
    int Zero(long at, int count);
    int Flush();
    int ReadBack(long at, int count, out ulong hash);
}

/// <summary>
/// Copia um disco ruim pra outro, do mais fácil pro mais difícil: primeiro tudo que lê bem, pulando os trechos com defeito,
/// e só depois volta neles. Assim, se o disco morrer no meio, o máximo possível já está salvo. O disco ruim é aberto só pra leitura.
/// </summary>
public static class Rescuer
{
    public const int Cells = 400;
    private const int Block = RawIo.Size, Mid = 1 << 20, Piece = 64 << 10, Tiny = 4096, SaveEvery = 30, GiveUp = 100, Probe = 25;
    /// <summary>Por que esse destino não serve pro resgate, ou nulo. Análise velha não prova que ele continua bom; continuar uma cópia já começada não exige outra.</summary>
    public static string? Distrust(Report? goal, bool resume, DateTime now) => goal is null ? "Analise o disco de destino antes, pra eu saber se ele está bom."
        : goal.Verdict.Level == Level.Ruim ? "O destino está em vermelho. Não vou salvar seus arquivos num disco que pode falhar."
        : !resume && now - goal.When > TimeSpan.FromHours(25) ? $"A análise do destino é de {goal.When:dd/MM/yyyy}, e ele pode ter piorado. Analise ele de novo antes de copiar."
        : null;
    private const long MaxJump = 256L << 20;
    private const double SlowMs = 3000;

    public static RescueResult Run(IRescue io, RescueState state, Action<Live> report, Action<int, string> cell, CancellationToken ct, Action<RescueState>? save = null, HeatPause? rest = null)
    {
        var size = io.Size;
        state.Size = size;
        var result = new RescueResult { Size = size, TargetName = state.TargetName };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (saved, skipped) = (0d, 0d);
        void Target(int error)
        {
            if (error == 0) return;
            throw new AppException(Native.IsDisconnected(error) ? "O disco de destino desconectou. Ligue de novo e continue o resgate: ele volta do último ponto salvo."
                : "O disco de destino deu erro ao gravar. Não confie nele: faça o resgate em outro disco.");
        }
        void Save() { Target(io.Flush()); save?.Invoke(state); saved = clock.Elapsed.TotalSeconds; }
        void Source(int error)
        {
            if (!Native.IsDisconnected(error)) return;
            Save();
            throw new RescueLostException($"O disco ruim desconectou. Já salvei {state.SavedPct():0.##}%. Ligue de novo e clique em Copiar pra outro disco pra continuar daqui.");
        }
        bool Halt()
        {
            if (rest is not null) skipped += rest.Wait(ct, Save);
            if (clock.Elapsed.TotalSeconds - saved >= SaveEvery) Save();
            return ct.IsCancellationRequested;
        }
        RescueResult Finish(bool stopped)
        {
            Save();
            (result.Stopped, result.Copied, result.Lost) = (stopped, state.Next - state.Missing(), state.Lost.Sum(r => r.Length));
            result.LostAt = state.Lost.Take(20).Select(r => r.At).ToList();
            return result;
        }

        // Mapa: amarelo é o que ainda vai tentar de novo, vermelho é o que não teve jeito.
        var map = new string?[Cells];
        void Paint(long from, long to)
        {
            for (var i = (int)(from * (double)Cells / size); i < Cells && i * (double)size / Cells < to; i++)
            {
                var (a, b) = ((long)(i * (double)size / Cells), (long)((i + 1) * (double)size / Cells));
                bool In(List<Region> list) => list.Exists(r => r.At < b && r.At + r.Length > a);
                var now = In(state.Lost) ? "bad" : In(state.Pending) || In(state.Hard) ? "slow" : "ok";
                if (map[i] != now) cell(i, map[i] = now);
            }
        }
        var tell = (Live l) => report(l with { Missing = state.Missing() });
        Paint(0, state.Next);
        io.Read(0, Tiny, out _); // acorda o disco; não conta

        // Ao continuar, refaz o começo: o Windows pode trocar a identificação da cópia, por ser igual à do disco ruim,
        // e aí a tabela de partições do começo não combinaria com a do final.
        if (state.Samples.Count > 0 && state.Samples[0] is { At: 0 } head)
        {
            var error = io.Read(0, head.Count, out _);
            if (ct.IsCancellationRequested) return Finish(true);
            Source(error);
            if (error == 0) { state.Samples[0] = head with { Hash = io.Hash(head.Count) }; Target(io.Write(0, head.Count)); }
        }

        // 1ª passada: tudo que lê bem.
        var meter = new Meter(tell, "Copiando", size, 0, 90, 0, state.Next);
        var (jump, fails, sampled) = (0L, 0, state.Samples.Count == 0 ? -1 : (int)(state.Samples[^1].At * (double)Cells / size));
        while (state.Next < size)
        {
            var before = skipped;
            if (Halt()) return Finish(true);
            meter.Skip(skipped - before);
            var at = state.Next;
            var count = (int)Math.Min(Block, size - at);
            var error = io.Read(at, count, out var ms);
            if (ct.IsCancellationRequested) return Finish(true);
            Source(error);
            if (error == 0)
            {
                if ((int)(at * (double)Cells / size) is var c && c != sampled) { state.Samples.Add(new(at, count, io.Hash(count))); sampled = c; }
                Target(io.Write(at, count));
                fails = 0;
            }
            else { Add(state.Pending, at, count); Target(io.Zero(at, count)); fails++; }
            var next = at + count;
            // Defeito costuma vir em grupo: pula cada vez mais longe até voltar a ler bem.
            if (error != 0 || ms > SlowMs)
            {
                jump = jump == 0 ? Block : Math.Min(jump * 2, MaxJump);
                var end = Math.Min(size, next + jump);
                if (end > next) Add(state.Pending, next, end - next);
                // O destino pode ter dado antigo: o que não foi lido fica em zeros, e não com lixo.
                for (; next < end; next += Block) Target(io.Zero(next, (int)Math.Min(Block, end - next)));
                next = end;
            }
            else jump = 0;
            state.Next = next;
            Paint(at, next);
            meter.Tick(next);
            if (fails < GiveUp) continue;
            Save();
            throw new AppException($"O disco ruim parou de responder: {GiveUp} tentativas seguidas falharam. Já salvei {state.SavedPct():0.##}%. Desligue, espere esfriar e tente continuar.");
        }
        result.Mbps = meter.Average;

        // Nas passadas 2 e 3 é normal falhar muito seguido, porque só sobrou o que é ruim. Pra saber se o disco parou de vez,
        // lê um lugar que já leu bem: se nem ele responde, insistir só castiga o disco e marca como perdido o que ainda dava pra salvar.
        var dead = 0;
        bool Alive()
        {
            long good = 0;
            foreach (var x in state.Pending.Concat(state.Hard).Concat(state.Lost).OrderBy(x => x.At)) { if (good + Tiny <= x.At) break; good = Math.Max(good, x.At + x.Length); }
            if (good + Tiny > state.Next) return true; // não sobrou lugar bom pra comparar
            var error = io.Read(good, Tiny, out _); Source(error); return error == 0;
        }
        // Conta as falhas seguidas, grandes e pequenas. O pedaço da vez continua na lista: quando o disco voltar, ele é tentado de novo.
        void Pulse(int error)
        {
            dead = error == 0 ? 0 : dead + 1;
            if (dead < Probe || ct.IsCancellationRequested) return;
            if (!Alive()) { Save(); throw new AppException($"O disco ruim parou de responder: nem o que já tinha lido ele lê mais. Já salvei {state.SavedPct():0.##}%. Desligue, espere esfriar e tente continuar."); }
            dead = 0;
        }

        // 2ª passada: o que foi pulado, de 1 em 1 MB. 3ª: o que falhou de novo, em pedacinhos.
        foreach (var (list, step, stage, from, span) in new[] { (state.Pending, Mid, "Voltando nos pulados", 90d, 5d), (state.Hard, Piece, "Insistindo nos difíceis", 95d, 4d) })
        {
            var (total, done) = (list.Sum(r => r.Length), 0L);
            if (total == 0) continue;
            meter = new Meter(tell, stage, total, from, span);
            while (list.Count > 0)
            {
                var before = skipped;
                if (Halt()) return Finish(true);
                meter.Skip(skipped - before);
                var (at, length) = list[0];
                var count = (int)Math.Min(step, length);
                var error = io.Read(at, count, out _);
                if (ct.IsCancellationRequested) return Finish(true);
                Source(error);
                Pulse(error);
                if (error == 0) Target(io.Write(at, count));
                else if (step == Mid) Add(state.Hard, at, count);
                else
                {
                    var lost = new List<Region>();
                    for (var p = 0; p < count; p += Tiny)
                    {
                        var n = Math.Min(Tiny, count - p);
                        error = io.Read(at + p, n, out _);
                        if (ct.IsCancellationRequested) return Finish(true); // esse pedaço ainda está na lista e será refeito
                        Source(error);
                        Pulse(error);
                        if (error == 0) Target(io.Write(at + p, n)); else Add(lost, at + p, n);
                    }
                    foreach (var r in lost) Add(state.Lost, r.At, r.Length);
                }
                if (length == count) list.RemoveAt(0); else list[0] = new(at + count, length - count);
                Paint(at, at + count);
                meter.Tick(done += count);
            }
        }

        // Confere no destino uma amostra do que foi copiado.
        Save();
        meter = new Meter(tell, "Conferindo", Math.Max(1, state.Samples.Count), 99, 1);
        foreach (var s in state.Samples)
        {
            if (ct.IsCancellationRequested) return Finish(true);
            var error = io.ReadBack(s.At, s.Count, out var hash);
            if (Native.IsDisconnected(error)) Target(error);
            if (error != 0 || hash != s.Hash) { result.Wrong++; if (result.WrongAt.Count < 20) result.WrongAt.Add(s.At); }
            meter.Tick(++result.Checked);
        }
        return Finish(false);
    }

    private static void Add(List<Region> list, long at, long length)
    {
        if (list.Count > 0 && list[^1] is var last && last.At + last.Length == at) list[^1] = last with { Length = last.Length + length };
        else list.Add(new(at, length));
    }

    /// <summary>Tudo que precisa ser verdade antes de gravar no destino.</summary>
    public static void Check(DiskInfo source, DiskInfo target, bool confirmed, RescueState? state)
    {
        if (source.Number == target.Number) throw new AppException("O destino não pode ser o próprio disco.");
        if (source.IsSystem) throw new AppException("Esse é o disco do Windows, que está em uso. Pra resgatar, ligue ele como segundo disco em outro PC.");
        Eraser.Check(target, confirmed, state is null ? EraseMode.Completo : EraseMode.Continuar);
        if (target.Size < source.Size) throw new AppException("O destino é menor que o disco ruim. Use um do mesmo tamanho ou maior.");
        if (state is null) return;
        if (state.Size != source.Size) throw new AppException("O tamanho do disco ruim mudou desde a parada (pode ser o adaptador). Comece o resgate de novo.");
        if (state.Target != RescueState.TargetOf(target)) throw new AppException("Esse não é o destino onde o resgate parou.");
    }

    public static RescueResult RunOnDisks(DiskInfo source, DiskInfo target, bool confirmed, RescueState? state, Action<Live> report, Action<int, string> cell, CancellationToken ct,
        Action<RescueState>? save = null, HeatPause? rest = null)
    {
        Check(source, target, confirmed, state);
        using var alone = Eraser.Alone();
        try
        {
            using var io = new Disks(source, target, ct);
            var fresh = state is null;
            if (state is not null) io.CheckTarget(state); // antes de gravar qualquer coisa
            state ??= new() { Target = RescueState.TargetOf(target), TargetName = target.Model };
            io.Prepare(target, fresh);
            var result = Run(io, state, report, cell, ct, save, rest);
            io.Done = !result.Stopped;
            return result;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == Native.ErrorAccessDenied)
        {
            throw new AppException("O Windows não deixou abrir um dos discos. Abra o app como administrador e feche programas que usam eles.");
        }
        catch (Win32Exception e) { throw new AppException($"Não consegui preparar os discos ({e.Message})."); }
    }

    private sealed class Disks : IRescue, IDisposable
    {
        private readonly Microsoft.Win32.SafeHandles.SafeFileHandle _source;
        private readonly RawIo _read;
        private readonly Eraser.PhysicalDisk _target;
        private Task<int> _writing = Task.FromResult(0); // grava enquanto lê o próximo: com dois discos, quase dobra a velocidade
        public long Size { get; }
        /// <summary>Terminou: o destino já pode aparecer no Windows. Parado no meio, fica escondido pra nada gravar nele.</summary>
        public bool Done { get; set; }

        public Disks(DiskInfo source, DiskInfo target, CancellationToken ct)
        {
            Size = source.Size;
            _source = DiskTester.OpenDisk(source); // só leitura
            try
            {
                _target = new Eraser.PhysicalDisk(target) { StayOffline = true };
                if (Native.SectorSize(_source) != _target.SectorSize)
                {
                    _target.Dispose();
                    throw new AppException("Os dois discos usam tamanhos de setor diferentes (512 e 4096), e a cópia não abriria. Use outro destino.");
                }
            }
            catch { _source.Dispose(); throw; }
            _read = new RawIo(ct, 20);
        }

        public void CheckTarget(RescueState state)
        {
            var (good, all) = (0, 0); if (state.Samples.Count == 0) return; // parou antes da primeira amostra
            foreach (var s in Random.Shared.GetItems(state.Samples.ToArray(), Math.Min(20, state.Samples.Count)))
            {
                all++;
                if (_target.ReadHash(s.At, s.Count, out var hash) == 0 && hash == s.Hash) good++;
            }
            if (good * 2 < all) throw new AppException("O disco de destino foi usado ou apagado depois da parada. Comece o resgate de novo.");
        }

        public void Prepare(DiskInfo target, bool fresh)
        {
            _target.Prepare(target, fresh);
            _target.SetOffline(true);
            // Sobra no final do destino: tira a cópia da tabela de partições antiga, que confundiria o Windows.
            if (fresh && target.Size > Size)
            {
                var from = Math.Max(Size, target.Size - Mid);
                if (_target.WriteZeros(from, (int)(target.Size - from)) != 0) throw new AppException("O disco de destino deu erro ao gravar. Use outro.");
            }
        }

        public int Read(long at, int count, out double ms) => _read.Transfer(_source, at, count, out ms);
        public ulong Hash(int count) => StabilityTester.Hash(_read.Data[..count]);
        public int Write(long at, int count)
        {
            var error = _writing.Result;
            if (error != 0) return error;
            _read.Data[..count].CopyTo(_target.Data);
            _writing = Task.Run(() => _target.Write(at, count));
            return 0;
        }
        public int Zero(long at, int count) => _writing.Result is var error and not 0 ? error : _target.WriteZeros(at, count);
        public int Flush() => _writing.Result is var error and not 0 ? error : _target.FlushAll();
        public int ReadBack(long at, int count, out ulong hash) => _target.ReadHash(at, count, out hash);

        public void Dispose()
        {
            _writing.Wait();
            _target.StayOffline = !Done;
            _target.Dispose();
            _read.Dispose();
            _source.Dispose();
        }
    }
}

/// <summary>O disco ruim sumiu no meio: ele sai da lista, então o aviso precisa ir pro topo da tela.</summary>
public sealed class RescueLostException(string message) : Exception(message);
