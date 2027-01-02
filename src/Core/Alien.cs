using System.Security.Cryptography;

namespace PoolDiskAudit.Core;

/// <summary>Um arquivo ou pasta de um formato que o Windows não abre.</summary>
public sealed record AlienItem(string Name, bool Folder, long Size, DateTime? When, string? Blocked = null);

/// <summary>Um formato que o Windows não abre: lista, copia e, quando é seguro, grava. Cada gravação é uma mudança inteira, ou não acontece.</summary>
public abstract class AlienVolume(Ledger ledger)
{
    protected readonly Ledger L = ledger;
    public abstract string System { get; }
    public virtual string Label => "";
    public virtual long? Free => null;
    /// <summary>Por que só dá pra ler. Nulo quando grava.</summary>
    public string? ReadOnly { get; protected set; }
    /// <summary>Uma gravação ficou no meio e o disco mudou em outro aparelho: gravar por cima pioraria.</summary>
    public const string Doubt = "Uma gravação ficou no meio, e depois esse disco foi usado em outro aparelho. Passe o verificador de erros do próprio aparelho antes de gravar aqui.";
    public void Forbid(string why) => ReadOnly ??= why;

    public abstract List<AlienItem> List(string path);
    public abstract void CopyOut(string path, Stream to, Action<int> tick, CancellationToken ct);
    public abstract void CopyIn(string folder, string name, Stream from, long length, DateTime when, Action<int> tick, CancellationToken ct);
    public abstract void MakeFolder(string folder, string name);
    /// <summary>Arquivo ou pasta já vazia.</summary>
    public abstract void Remove(string path);
    public abstract void Rename(string path, string name);
    public abstract string? WhyName(string name);

    public static string[] Split(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);
    public static string Join(string folder, string name) => folder.TrimEnd('/') + "/" + name;
    protected static (string Folder, string Name) Cut(string path) { var i = path.LastIndexOf('/'); return i < 0 || path.Length < 2 ? throw new AppException("Escolha um arquivo ou uma pasta.") : (path[..i], path[(i + 1)..]); }

    /// <summary>Faz a mudança na memória e só então grava tudo de uma vez.</summary>
    protected void Change(Action work)
    {
        if (ReadOnly is { } why) throw new AppException(why);
        try { work(); L.Commit(Guard); } catch { L.Drop(); Reload(); throw; }
    }
    protected virtual void Reload() { }
    /// <summary>
    /// Marca no começo do disco (os primeiros 4 KB, como estão hoje) que tem uma gravação no meio, do jeito que o aparelho dono do
    /// formato entende. Vai pro disco antes de qualquer outra mudança e só sai na última gravação: se a luz cair e o disco for
    /// levado pra outro lugar, ele não passa por inteiro. Nulo quando o formato não tem como avisar.
    /// </summary>
    protected virtual Action<byte[]>? Guard => null;

    /// <summary>Grava o conteúdo no espaço livre e lê de volta. Se parar aqui, o disco continua como estava.</summary>
    protected void Pour(Stream from, long length, IEnumerable<(long At, long Bytes)> room, int unit, Action<int> tick, CancellationToken ct)
    {
        var wrote = new List<(long At, int Bytes, ulong Hash)>(); var left = length;
        void Check()
        {
            L.Flush();
            foreach (var (at, n, hash) in wrote) if (StabilityTester.Hash(L.Direct(at, n)) != hash) throw new AppException("O disco não guardou certo o que eu gravei. Não confie nele.");
            wrote.Clear();
        }
        foreach (var (start, bytes) in room)
            for (long done = 0; done < bytes && left > 0;)
            {
                ct.ThrowIfCancellationRequested(); var n = (int)Math.Min(Math.Min(RawIo.Size, bytes - done), (left + unit - 1) / unit * unit); var real = (int)Math.Min(n, left); var data = L.Buffer[..n];
                try { from.ReadExactly(data[..real]); } catch (EndOfStreamException) { throw new AppException("O arquivo mudou de tamanho enquanto eu copiava. Feche o programa que usa ele e tente de novo."); }
                data[real..].Clear(); var hash = StabilityTester.Hash(data); L.Pour(start + done, n); wrote.Add((start + done, n, hash)); done += n; left -= real; tick(real);
                if (wrote.Count == 32) Check();
            }
        if (left > 0) throw new AppException("Não tem espaço livre suficiente."); Check();
    }
}

/// <summary>
/// Junta na memória tudo que uma mudança altera na estrutura, guarda no PC e só então grava no disco. Se a luz cair no meio,
/// ao abrir de novo ele termina a gravação a partir do que ficou guardado.
/// </summary>
public sealed class Ledger(IBlocks io, long start, long length, string? file)
{
    private const int Page = 4096;
    private readonly Dictionary<long, byte[]> _new = [], _seen = [];
    public long Length => length;
    public Span<byte> Buffer => io.Data;

    private byte[] Load(long page)
    {
        if (_new.TryGetValue(page, out var b) || _seen.TryGetValue(page, out b)) return b;
        var n = Size(page); if (n <= 0) throw new AppException("A estrutura desse disco aponta pra fora dele. Parece estragada.");
        if (io.Read(start + page * Page, n) != 0) throw new AppException("Um pedaço da lista de arquivos não lê. O disco pode estar com defeito.");
        b = new byte[Page]; io.Data[..n].CopyTo(b); if (_seen.Count > 8192) _seen.Clear(); return _seen[page] = b;
    }
    private int Size(long page) => page < 0 ? 0 : (int)Math.Min(Page, (length - page * Page) / 512 * 512);

    public void Read(long at, Span<byte> to)
    {
        for (var done = 0; done < to.Length;) { var o = (int)((at + done) % Page); var n = Math.Min(Page - o, to.Length - done); Load((at + done) / Page).AsSpan(o, n).CopyTo(to[done..]); done += n; }
    }
    public byte[] Read(long at, int count) { var b = new byte[count]; Read(at, b); return b; }
    public void Write(long at, ReadOnlySpan<byte> data)
    {
        for (var done = 0; done < data.Length;)
        {
            var page = (at + done) / Page; var o = (int)((at + done) % Page); var n = Math.Min(Page - o, data.Length - done);
            if (!_new.TryGetValue(page, out var b)) _new[page] = b = (byte[])Load(page).Clone(); data.Slice(done, n).CopyTo(b.AsSpan(o)); done += n;
        }
    }

    /// <summary>Conteúdo de arquivo, sem passar pela memória da mudança.</summary>
    public ReadOnlySpan<byte> Direct(long at, int count)
    {
        if (at < 0 || at + count > length) throw new AppException("A estrutura desse disco aponta pra fora dele. Parece estragada.");
        if (io.Read(start + at, count) != 0) throw new AppException("Um pedaço desse arquivo não lê. O disco pode estar com defeito."); return io.Data[..count];
    }
    public void Pour(long at, int count)
    {
        if (at < 4096 || at + count > length) throw new AppException("A estrutura desse disco aponta pra fora dele. Não gravei.");
        for (var p = at / Page; p <= (at + count - 1) / Page; p++)
        {
            _seen.Remove(p); if (!_new.TryGetValue(p, out var b)) continue; // bloco pequeno: a mesma página tem lista e conteúdo
            var (lo, hi) = (Math.Max(at, p * Page), Math.Min(at + count, (p + 1) * Page)); io.Data[(int)(lo - at)..(int)(hi - at)].CopyTo(b.AsSpan((int)(lo - p * Page)));
        }
        if (io.Write(start + at, count) != 0) throw new AppException("O disco deu erro ao gravar.");
    }
    public void Flush() { if (io.Flush() != 0) throw new AppException("O disco deu erro ao gravar."); }
    public void Drop() { _new.Clear(); _seen.Clear(); }

    public void Commit(Action<byte[]>? guard = null)
    {
        if (_new.Count == 0) return;
        var pages = _new.OrderBy(p => p.Key).Select(p => (p.Key, Old: Raw(p.Key), New: p.Value)).ToList();
        // O aviso só vale se o começo do disco já faz parte da mudança: aí a última gravação tira ele de novo.
        byte[]? flag = null; if (guard is not null && pages[0].Key == 0) { flag = (byte[])pages[0].Old.Clone(); guard(flag); }
        if (file is not null) Save(file, start, length, pages, flag);
        Apply(io, start, length, pages, flag); if (file is not null) File.Delete(file);
        foreach (var p in pages) _seen[p.Key] = p.New; _new.Clear();
    }
    private byte[] Raw(long page) { var n = Size(page); if (io.Read(start + page * Page, n) != 0) throw new AppException("O disco parou de ler. Não gravei."); var b = new byte[Page]; io.Data[..n].CopyTo(b); return b; }

    /// <param name="flag">O começo do disco com o aviso de gravação no meio: vai primeiro, e o começo de verdade vai por último.</param>
    private static void Apply(IBlocks io, long start, long length, List<(long Page, byte[] Old, byte[] New)> pages, byte[]? flag = null)
    {
        int Size(long p) => (int)Math.Min(Page, (length - p * Page) / 512 * 512); const string sorry = "O disco deu erro no meio da gravação. Ligue ele de novo e abra o Explorador: eu termino de onde parei.";
        void Put(long page, byte[] data) { data.CopyTo(io.Data); if (io.Write(start + page * Page, Size(page)) != 0) throw new AppException(sorry); }
        if (flag is not null) { Put(0, flag); if (io.Flush() != 0) throw new AppException(sorry); }
        foreach (var p in pages) if (flag is null || p.Page != 0) Put(p.Page, p.New);
        if (io.Flush() != 0) throw new AppException(sorry);
        if (flag is not null) Put(0, pages[0].New);
        if (io.Flush() != 0) throw new AppException(sorry);
        foreach (var p in pages) if (io.Read(start + p.Page * Page, Size(p.Page)) != 0 || !io.Data[..Size(p.Page)].SequenceEqual(p.New.AsSpan(0, Size(p.Page)))) throw new AppException(sorry);
    }

    private static void Save(string file, long start, long length, List<(long Page, byte[] Old, byte[] New)> pages, byte[]? flag = null)
    {
        // PDA2 leva no fim o começo do disco com o aviso, pra quem for terminar saber que esse estado também é esperado.
        using var m = new MemoryStream(); using var w = new BinaryWriter(m); w.Write(flag is null ? "PDA1"u8 : "PDA2"u8); w.Write(start); w.Write(length); w.Write(pages.Count); foreach (var p in pages) { w.Write(p.Page); w.Write(p.Old); w.Write(p.New); }
        if (flag is not null) w.Write(flag);
        w.Flush(); var body = m.ToArray(); Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using (var f = new FileStream(file + ".novo", FileMode.Create, FileAccess.Write)) { f.Write(body); f.Write(SHA256.HashData(body)); f.Flush(true); }
        Native.MoveNow(file + ".novo", file);
    }

    /// <summary>Termina uma gravação que ficou no meio. Só mexe se cada pedaço ainda for o de antes ou o de depois.</summary>
    /// <returns>Verdadeiro se terminou uma.</returns>
    public static bool Finish(IBlocks io, long start, long length, string file)
    {
        if (!File.Exists(file)) return false; var all = File.ReadAllBytes(file);
        if (all.Length < 56 || !SHA256.HashData(all.AsSpan(0, all.Length - 32)).AsSpan().SequenceEqual(all.AsSpan(all.Length - 32))) { File.Delete(file); return false; } // não chegou a começar
        using var r = new BinaryReader(new MemoryStream(all)); var flagged = r.ReadInt32() == 0x32414450; if (r.ReadInt64() != start || r.ReadInt64() != length) return false; // "PDA2"
        var pages = new List<(long, byte[], byte[])>(); for (var n = r.ReadInt32(); n > 0; n--) pages.Add((r.ReadInt64(), r.ReadBytes(Page), r.ReadBytes(Page)));
        var flag = flagged ? r.ReadBytes(Page) : null;
        foreach (var (page, old, now) in pages)
        {
            var n = (int)Math.Min(Page, (length - page * Page) / 512 * 512); if (io.Read(start + page * Page, n) != 0) throw new AppException("O disco não está lendo. Não terminei a gravação que ficou no meio.");
            for (var o = 0; o < n; o += 512) if (io.Data.Slice(o, 512) is var x && !x.SequenceEqual(old.AsSpan(o, 512)) && !x.SequenceEqual(now.AsSpan(o, 512)) && !(page == 0 && flag is not null && x.SequenceEqual(flag.AsSpan(o, 512))))
            {
                Native.MoveNow(file, file + ".velho"); return false; // daqui pra frente só lê, até a pessoa dizer que verificou
            }
        }
        Apply(io, start, length, pages, flag); File.Delete(file); return true;
    }
}
