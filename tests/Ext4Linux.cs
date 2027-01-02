using System.Diagnostics;
using System.Security.Cryptography;
using PoolDiskAudit.Core;

/// <summary>
/// Confere a gravação em ext4 com as ferramentas do próprio Linux (e2fsck e debugfs), pelo WSL. O leitor do app não serve de juiz
/// do que o app mesmo gravou. Sem WSL com essas ferramentas, avisa e não roda.
/// </summary>
static class Ext4Linux
{
    /// <summary>Um arquivo fazendo papel de disco. Cut: depois de tantas gravações, o cabo "sai" e nada mais grava.</summary>
    sealed class Img(string path, long length) : IBlocks, IDisposable
    {
        private readonly FileStream _f = Open(path, length); private readonly byte[] _io = new byte[RawIo.Size];
        public int Writes, Cut = -1; public string Path => path;
        private static FileStream Open(string path, long length) { var f = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite); if (f.Length < length) f.SetLength(length); return f; }
        public Span<byte> Data => _io;
        public int Read(long at, int n) { if (at < 0 || at + n > _f.Length) return 38; _f.Position = at; _f.ReadExactly(_io, 0, n); return 0; }
        public int Write(long at, int n) { if (at < 0 || at + n > _f.Length) return 38; if (Cut >= 0 && Writes >= Cut) return 1; Writes++; _f.Position = at; _f.Write(_io, 0, n); return 0; }
        public int Flush() { if (Cut >= 0 && Writes >= Cut) return 1; _f.Flush(); return 0; }
        public void Dispose() => _f.Dispose();
    }

    private static string[] _wsl = [];
    private static (int Exit, string Out) Sh(string script)
    {
        var info = new ProcessStartInfo("wsl.exe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
        foreach (var a in _wsl) info.ArgumentList.Add(a); info.ArgumentList.Add("-e"); info.ArgumentList.Add("sh"); info.ArgumentList.Add("-c"); info.ArgumentList.Add(script);
        using var p = Process.Start(info)!; var err = p.StandardError.ReadToEndAsync(); var text = p.StandardOutput.ReadToEnd(); p.WaitForExit(); return (p.ExitCode, text + err.Result);
    }
    private static string Lx(string windows) => "/mnt/" + char.ToLowerInvariant(windows[0]) + windows[2..].Replace('\\', '/');
    private static bool Ready()
    {
        foreach (var pick in new[] { Array.Empty<string>(), ["-d", "Ubuntu"] })
            try { _wsl = pick; if (Sh("test -d /mnt/c/Windows && command -v e2fsck debugfs mkfs.ext4 sha256sum >/dev/null && echo pronto").Out.Contains("pronto")) return true; }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
        return false;
    }

    /// <summary>O verificador do Linux, forçado e sem consertar nada. Vazio quando não achou nenhum problema.</summary>
    private static string Fsck(string image) { var (exit, text) = Sh($"e2fsck -fn '{Lx(image)}' 2>&1"); return exit == 0 ? "" : $"saída {exit}: " + string.Join(" | ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => !l.StartsWith("Pass ") && !l.StartsWith("e2fsck ")).Take(6)); }
    /// <summary>SHA-256 de um arquivo de dentro da imagem, lido pelo debugfs do Linux. Vazio se ele não achou.</summary>
    private static string Sum(string image, string path) => Sh($"debugfs -R 'cat \"{path}\"' '{Lx(image)}' 2>/dev/null | sha256sum").Out.Split(' ')[0].Trim();
    private static int Names(string image, string folder) => Sh($"debugfs -R 'ls -p \"{folder}\"' '{Lx(image)}' 2>/dev/null").Out.Split('\n').Count(l => l.StartsWith('/') && l.Split('/') is { Length: > 5 } f && f[1] != "0" && f[5] is not ("." or ".." or "")); // inode 0 é vaga de nome apagado
    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    private static byte[] Noise(Random r, int n) { var b = new byte[n]; r.NextBytes(b); return b; }
    private static ExtVolume Vol(Img io, long length, string? log = null) => ExtVolume.Open(new Ledger(io, 0, length, log)) ?? throw new AppException("não abriu como ext4");
    private static void Put(ExtVolume v, string folder, string name, byte[] data) => v.CopyIn(folder, name, new MemoryStream(data), data.Length, new DateTime(2026, 5, 1, 12, 0, 0), _ => { }, default);
    private static byte[] Get(ExtVolume v, string path) { var m = new MemoryStream(); v.CopyOut(path, m, _ => { }, default); return m.ToArray(); }

    public static void Run(Action<string, bool> check)
    {
        if (!Ready()) { Console.WriteLine("AVISO: sem WSL com e2fsck, debugfs e mkfs.ext4, os testes de gravação em ext4 não rodaram."); return; }
        var home = Directory.CreateTempSubdirectory("pda-ext4-").FullName; var rnd = new Random(11);
        try { Formatted(check, home, rnd); FromLinux(check, home, rnd); PowerCut(check, home, rnd); }
        finally { try { Directory.Delete(home, true); } catch (IOException) { } Sh("rm -rf /tmp/pda-ext4"); }
    }

    // 1. O que o app formata e grava, conferido pelo Linux.
    private static void Formatted(Action<string, bool> check, string home, Random rnd)
    {
        const long size = 1L << 30; var path = Path.Combine(home, "app.img"); string found;
        using (var io = new Img(path, size)) { Ext4.Write(io, 0, size, "TESTE"); io.Flush(); }
        check("ext4 do app: recém-formatado passa no verificador do Linux" + ((found = Fsck(path)).Length > 0 ? ": " + found : ""), found.Length == 0);
        var files = new Dictionary<string, byte[]> { ["/docs/a.bin"] = Noise(rnd, 5 << 20), ["/grande.bin"] = Noise(rnd, 70 << 20), ["/docs/vazio.txt"] = [], ["/docs/um.txt"] = [65], ["/docs/sub/fundo/quatro-k.bin"] = Noise(rnd, 4096), ["/docs/acentuação ção.txt"] = Noise(rnd, 70_000) };
        var many = Enumerable.Range(0, 400).ToDictionary(i => $"arquivo com nome comprido número {i:0000}.dat", i => Noise(rnd, rnd.Next(0, 9000)));
        using (var io = new Img(path, size))
        {
            var v = Vol(io, size); v.MakeFolder("/", "docs"); v.MakeFolder("/docs", "sub"); v.MakeFolder("/docs/sub", "fundo"); v.MakeFolder("/docs", "muitos");
            foreach (var (p, data) in files) { var cut = p.LastIndexOf('/'); Put(v, cut == 0 ? "/" : p[..cut], p[(cut + 1)..], data); }
            foreach (var (name, data) in many) Put(v, "/docs/muitos", name, data);
        }
        check("ext4 do app: depois de criar pastas e gravar 406 arquivos, passa no verificador do Linux" + ((found = Fsck(path)).Length > 0 ? ": " + found : ""), found.Length == 0);
        var wrong = files.Where(f => Sum(path, f.Key) != Sha(f.Value)).Select(f => f.Key).ToList(); var picked = many.Where((_, i) => i % 57 == 0).ToList();
        wrong.AddRange(picked.Where(f => Sum(path, "/docs/muitos/" + f.Key) != Sha(f.Value)).Select(f => f.Key));
        check($"ext4 do app: o Linux lê de volta o mesmo conteúdo ({files.Count + picked.Count} arquivos conferidos) {string.Join(", ", wrong)}", wrong.Count == 0);
        var seen = Names(path, "/docs/muitos"); check($"ext4 do app: o Linux enxerga os 400 arquivos da pasta cheia ({seen})", seen == 400);
        // O Linux de verdade monta, lê, grava e desmonta; depois o app lê o que o Linux gravou.
        var mounted = Sh($"mkdir -p /tmp/pda-ext4/m && cp --sparse=always '{Lx(path)}' /tmp/pda-ext4/a.img && mount -o loop /tmp/pda-ext4/a.img /tmp/pda-ext4/m && sha256sum < /tmp/pda-ext4/m/docs/a.bin && echo do-linux > /tmp/pda-ext4/m/docs/escrito-no-linux.txt && mkdir /tmp/pda-ext4/m/pasta-do-linux && umount /tmp/pda-ext4/m && e2fsck -fn /tmp/pda-ext4/a.img >/dev/null 2>&1 && cp /tmp/pda-ext4/a.img '{Lx(path)}' && echo montou; umount /tmp/pda-ext4/m 2>/dev/null; rm -f /tmp/pda-ext4/a.img");
        if (!mounted.Out.Contains("montou") && mounted.Out.Contains("mount:")) Console.WriteLine("AVISO: esse WSL não monta imagem, então o teste de montar o ext4 do app no Linux não rodou. " + mounted.Out.Trim());
        else
        {
            var back = ""; if (mounted.Out.Contains("montou")) using (var io = new Img(path, size)) { var v = Vol(io, size); back = v.ReadOnly ?? System.Text.Encoding.ASCII.GetString(Get(v, "/docs/escrito-no-linux.txt")) + (v.List("/").Any(x => x is { Name: "pasta-do-linux", Folder: true }) ? "pasta" : ""); }
            check($"ext4 do app: o Linux monta, lê o arquivo do app, grava, desmonta e continua inteiro; o app lê o que o Linux gravou {(back == "do-linux\npasta" ? "" : mounted.Out.Trim() + " " + back)}", mounted.Out.Contains(Sha(files["/docs/a.bin"])) && back == "do-linux\npasta");
        }
        long before, after;
        using (var io = new Img(path, size))
        {
            var v = Vol(io, size); before = v.Free ?? 0; v.Rename("/grande.bin", "renomeado.bin"); v.Rename("/docs/sub", "outra");
            foreach (var name in many.Keys.Where((_, i) => i % 2 == 0)) v.Remove("/docs/muitos/" + name);
            v.Remove("/renomeado.bin"); v.Remove("/docs/outra/fundo/quatro-k.bin"); v.Remove("/docs/outra/fundo"); v.Remove("/docs/outra"); after = v.Free ?? 0;
        }
        check("ext4 do app: depois de renomear e apagar arquivos e pastas, passa no verificador do Linux" + ((found = Fsck(path)).Length > 0 ? ": " + found : ""), found.Length == 0);
        seen = Names(path, "/docs/muitos"); var kept = many.Where((_, i) => i % 2 == 1).Where((_, i) => i % 40 == 0).ToList();
        check($"ext4 do app: apagar devolve o espaço e não toca nos vizinhos ({seen} sobraram, {(after - before) >> 20} MB de volta)", seen == 200 && after - before >= 70 << 20 && kept.All(f => Sum(path, "/docs/muitos/" + f.Key) == Sha(f.Value)) && Sum(path, "/docs/a.bin") == Sha(files["/docs/a.bin"]));
    }

    // 2. Disco formatado e usado pelo Linux de verdade, em vários jeitos, e depois mexido pelo app.
    private static void FromLinux(Action<string, bool> check, string home, Random rnd)
    {
        Sh("rm -rf /tmp/pda-ext4 && mkdir -p /tmp/pda-ext4/src/cheia /tmp/pda-ext4/src/pasta && cd /tmp/pda-ext4/src && i=0; while [ $i -lt 1500 ]; do echo \"conteudo $i\" > \"cheia/arquivo-do-linux-numero-$i.txt\"; i=$((i+1)); done; head -c 3000000 /dev/urandom > pasta/do-linux.bin; echo oi > pasta/pequeno.txt");
        var linuxSum = Sh("sha256sum /tmp/pda-ext4/src/pasta/do-linux.bin").Out.Split(' ')[0].Trim();
        foreach (var (label, options) in new[] { ("padrão", ""), ("sem soma de verificação", "-O ^metadata_csum"), ("bloco de 1 KB", "-b 1024"), ("sem 64 bits e sem flex_bg", "-O ^64bit,^flex_bg"), ("sem diário", "-O ^has_journal"), ("inode de 128 bytes", "-I 128") })
        {
            const long size = 96L << 20; var path = Path.Combine(home, $"linux-{Math.Abs(options.GetHashCode())}.img");
            var made = Sh($"cd /tmp/pda-ext4 && rm -f l.img && mkfs.ext4 -q -F {options} -d src l.img 96M 2>&1 && cp l.img '{Lx(path)}' && echo feito");
            if (!made.Out.Contains("feito")) { check($"ext4 do Linux ({label}): o Linux não conseguiu criar a imagem: {made.Out.Trim()}", false); continue; }
            var mine = new Dictionary<string, byte[]> { ["/cheia/novo do app.bin"] = Noise(rnd, 300_000), ["/novo na raiz.bin"] = Noise(rnd, 2_500_000), ["/pasta/nova/dentro.txt"] = Noise(rnd, 5000) }; string? readOnly; var same = false; string found;
            using (var io = new Img(path, size))
            {
                var v = Vol(io, size); readOnly = v.ReadOnly;
                if (readOnly is null)
                {
                    v.MakeFolder("/pasta", "nova"); foreach (var (p, data) in mine) { var cut = p.LastIndexOf('/'); Put(v, cut == 0 ? "/" : p[..cut], p[(cut + 1)..], data); }
                    for (var i = 0; i < 60; i++) Put(v, "/cheia", $"mais um do app {i}.dat", Noise(rnd, 100 + i));
                    v.Remove("/pasta/pequeno.txt"); for (var i = 0; i < 1500; i += 3) v.Remove($"/cheia/arquivo-do-linux-numero-{i}.txt"); v.Rename("/pasta/do-linux.bin", "mudou de nome.bin");
                    same = Sha(Get(v, "/pasta/mudou de nome.bin")) == linuxSum;
                }
            }
            if (readOnly is not null) { check($"ext4 do Linux ({label}): o app abre só pra ler e diz por quê ({readOnly})", Fsck(path).Length == 0); continue; }
            check($"ext4 do Linux ({label}): depois de o app gravar, apagar e renomear, passa no verificador do Linux" + ((found = Fsck(path)).Length > 0 ? ": " + found : ""), found.Length == 0);
            var wrong = mine.Where(f => Sum(path, f.Key) != Sha(f.Value)).Select(f => f.Key).ToList(); var seen = Names(path, "/cheia");
            check($"ext4 do Linux ({label}): conteúdo do app e do Linux intactos, e a pasta cheia com {seen} nomes {string.Join(", ", wrong)}", wrong.Count == 0 && same && Sum(path, "/pasta/mudou de nome.bin") == linuxSum && seen == 1500 - 500 + 61);
        }
    }

    // 3. O cabo sai no meio da gravação, em vários pontos. Depois de o app terminar pelo diário, tem que ficar inteiro: ou tudo, ou nada.
    private static void PowerCut(Action<string, bool> check, string home, Random rnd)
    {
        const long size = 96L << 20; var basis = Path.Combine(home, "queda-base.img"); var log = Path.Combine(home, "queda.mudanca"); var data = Noise(rnd, 400_000);
        if (!Sh($"cd /tmp/pda-ext4 && rm -f q.img && mkfs.ext4 -q -F -d src q.img 96M 2>&1 && cp q.img '{Lx(basis)}' && echo feito").Out.Contains("feito")) { check("ext4, queda de luz: o Linux não conseguiu criar a imagem", false); return; }
        foreach (var (what, work, done) in new (string, Action<ExtVolume>, Func<string, bool?>)[]
        {
            ("gravando um arquivo", v => Put(v, "/cheia", "gravado na queda.bin", data), p => Sum(p, "/cheia/gravado na queda.bin") is var s && s == Sha(data) ? true : s == Sha([]) ? false : null),
            ("apagando um arquivo", v => v.Remove("/pasta/do-linux.bin"), p => Sum(p, "/pasta/do-linux.bin") == Sha([]) ? true : Sum(p, "/pasta/do-linux.bin").Length == 64 ? false : null),
        })
        {
            int total; var whole = Path.Combine(home, "queda-inteira.img"); File.Copy(basis, whole, true);
            using (var io = new Img(whole, size)) { work(Vol(io, size, log)); total = io.Writes; }
            var (torn, broken, half, unflagged, tried) = (0, new List<string>(), 0, 0, 0);
            foreach (var cut in Enumerable.Range(0, 9).Select(i => total * i / 9).Append(total - 1).Distinct())
            {
                tried++; var path = Path.Combine(home, "queda.img"); File.Copy(basis, path, true); File.Delete(log);
                using (var io = new Img(path, size) { Cut = cut }) try { work(Vol(io, size, log)); } catch (AppException) { }
                // Como o disco fica se for levado assim pro Linux, sem voltar pra este PC.
                if (Fsck(path).Length > 0) { torn++; if (Sh($"dumpe2fs -h '{Lx(path)}' 2>/dev/null | grep -i 'Filesystem state'").Out.Contains("clean") && !Sh($"dumpe2fs -h '{Lx(path)}' 2>/dev/null | grep -i 'Filesystem state'").Out.Contains("not clean")) unflagged++; }
                // De volta neste PC: o app termina a gravação pelo diário.
                using (var io = new Img(path, size)) { Ledger.Finish(io, 0, size, log); var v = Vol(io, size, log); if (v.ReadOnly is not null) broken.Add($"corte {cut}: ficou só leitura ({v.ReadOnly})"); }
                var found = Fsck(path); if (found.Length > 0) broken.Add($"corte {cut}: {found}");
                if (done(path) is null) half++;
            }
            check($"ext4, queda de luz {what}: depois de o app terminar pelo diário, o Linux aprova nos {tried} pontos de corte {string.Join("; ", broken.Take(3))}", broken.Count == 0);
            check($"ext4, queda de luz {what}: nunca fica pela metade, ou fez tudo ou não fez nada", half == 0);
            check($"ext4, queda de luz {what}: disco levado pro Linux no meio da gravação não fica estragado e marcado como limpo ({torn} de {tried} cortes estragados, {unflagged} sem aviso)", unflagged == 0);
        }
    }
}
