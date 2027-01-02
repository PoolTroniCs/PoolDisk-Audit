using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace PoolDiskAudit.Core;

public sealed record NewVersion(Version Version, string Notes, string Url, long Size, string Sha256);

/// <summary>
/// Procura, baixa e troca a versão do app. Só aceita o pacote do próprio projeto no GitHub e só troca os arquivos
/// se o SHA-256 informado pelo GitHub bater com o que foi baixado.
/// </summary>
public sealed class Updater(string api = Updater.Api, string downloads = Updater.Downloads)
{
    public const string Api = "https://api.github.com/repos/PoolTroniCs/PoolDisk-Audit/releases/latest";
    public const string Downloads = "https://github.com/PoolTroniCs/PoolDisk-Audit/releases/download/";
    public const string Exe = "PoolDiskAudit.exe", WorkFolder = "_atualizacao";
    private const long MaxSize = 200L << 20;

    // Só o nome do app vai na consulta: nada do PC nem dos discos.
    private static readonly HttpClient Web = new() { Timeout = Timeout.InfiniteTimeSpan, DefaultRequestHeaders = { { "User-Agent", "PoolDiskAudit" } } };

    /// <summary>Devolve null se já está na versão mais nova ou se ainda não tem nenhuma publicada.</summary>
    public async Task<NewVersion?> CheckAsync(Version current)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var answer = await Web.GetAsync(api, limit.Token);
        if (answer.StatusCode == HttpStatusCode.NotFound) return null;
        answer.EnsureSuccessStatusCode();
        return Parse(await answer.Content.ReadAsStringAsync(limit.Token), current, downloads);
    }

    public static NewVersion? Parse(string json, Version current, string downloads = Downloads)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!Version.TryParse(root.GetProperty("tag_name").GetString()?.TrimStart('v'), out var version) || version <= current) return null;
        foreach (var file in root.GetProperty("assets").EnumerateArray())
        {
            if (file.GetProperty("name").GetString() != $"PoolDiskAudit-{version}.zip") continue;
            var (url, size) = (file.GetProperty("browser_download_url").GetString() ?? "", file.GetProperty("size").GetInt64());
            var digest = file.TryGetProperty("digest", out var d) ? d.GetString() : null;
            if (!url.StartsWith(downloads, StringComparison.Ordinal) || size is <= 0 or > MaxSize || digest is not { Length: 71 } || !digest.StartsWith("sha256:")) return null;
            var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            return new(version, notes.Length > 3000 ? notes[..3000] + "…" : notes, url, size, digest[7..]);
        }
        return null;
    }

    /// <summary>Baixa, confere e abre o pacote numa pasta ao lado. Não mexe em nada do app atual.</summary>
    public static async Task<string> DownloadAsync(NewVersion next, string app, Action<double> progress)
    {
        var work = Path.Combine(app, WorkFolder);
        // Com a marca ali, a pasta guarda a única cópia da versão antiga: apagar agora deixaria o app sem volta.
        if (File.Exists(Path.Combine(work, Halfway))) throw new AppException("A última atualização não terminou de ser desfeita. Feche o app, abra de novo e tente outra vez.");
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        var zip = Path.Combine(work, "pacote.zip"); var fresh = Path.Combine(work, "novo");
        using (var idle = new CancellationTokenSource())
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            idle.CancelAfter(TimeSpan.FromSeconds(30));
            using var answer = await Web.GetAsync(next.Url, HttpCompletionOption.ResponseHeadersRead, idle.Token);
            answer.EnsureSuccessStatusCode();
            await using var from = await answer.Content.ReadAsStreamAsync(idle.Token);
            await using var to = new FileStream(zip, FileMode.Create, FileAccess.ReadWrite, FileShare.Read); // fica aberto até abrir o pacote: ninguém troca o arquivo depois de conferido
            {
                var buffer = new byte[1 << 16]; long done = 0; int n;
                while ((n = await from.ReadAsync(buffer, idle.Token)) > 0)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(30)); // só desiste se a internet parar
                    done += n;
                    if (done > next.Size) break;
                    hash.AppendData(buffer, 0, n);
                    await to.WriteAsync(buffer.AsMemory(0, n), idle.Token);
                    progress(100.0 * done / next.Size);
                }
                if (done != next.Size) throw new AppException("O download veio incompleto. Nada foi trocado, tente de novo.");
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(next.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new AppException("O arquivo baixado não confere com o do GitHub. Nada foi trocado.");
            await to.FlushAsync(); to.Position = 0; ZipFile.ExtractToDirectory(to, fresh); // recusa sozinho arquivo que tente sair da pasta
        }
        var exe = Path.Combine(fresh, Exe);
        if (!File.Exists(exe) || !Version.TryParse(FileVersionInfo.GetVersionInfo(exe).ProductVersion, out var inside) || inside != next.Version)
            throw new AppException("O pacote não tem a versão prometida. Nada foi trocado.");
        return fresh;
    }

    /// <summary>
    /// Troca os arquivos e devolve como desfazer. O Windows deixa renomear arquivo em uso, então o app pode estar aberto.
    /// Se um arquivo falhar, tudo volta como estava.
    /// </summary>
    public static Action Swap(string app, string fresh)
    {
        var old = Path.Combine(app, WorkFolder, "velho");
        var moves = new Stack<(string From, string To)>();
        void Move(string from, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            for (var tries = 0; ; tries++)
                try { File.Move(from, to); break; }
                catch (IOException) when (tries < 10) { Thread.Sleep(100); } // antivírus costuma segurar o arquivo por um instante
            moves.Push((from, to));
        }
        var mark = Path.Combine(app, WorkFolder, Halfway);
        void Flag() { Directory.CreateDirectory(Path.GetDirectoryName(mark)!); using var f = new FileStream(mark, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough); f.WriteByte(1); }
        // A marca volta antes de desfazer: se um arquivo ficar preso no meio, a próxima abertura termina de pôr a versão antiga no lugar.
        void Undo()
        {
            Flag();
            while (moves.TryPeek(out var m))
            {
                for (var tries = 0; ; tries++)
                    try { File.Move(m.To, m.From, true); break; }
                    catch (IOException) when (tries < 10) { Thread.Sleep(100); }
                moves.Pop();
            }
            File.Delete(mark);
        }
        try
        {
            Flag();
            // O programa em si por último: se a luz cair no meio, ainda abre o antigo, que desfaz a troca.
            foreach (var file in Directory.GetFiles(fresh, "*", SearchOption.AllDirectories).OrderBy(f => Path.GetFileNameWithoutExtension(f).Equals("PoolDiskAudit", StringComparison.OrdinalIgnoreCase)))
            {
                var name = Path.GetRelativePath(fresh, file); var target = Path.Combine(app, name);
                if (File.Exists(target)) Move(target, Path.Combine(old, name));
                Move(file, target);
            }
        }
        catch { Undo(); throw; }
        File.Delete(mark); return Undo;
    }

    /// <summary>Se o app veio pelo instalador, acerta a versão que aparece em Aplicativos Instalados.</summary>
    public static void TellWindows(string app, string version)
    {
        try
        {
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            const string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PoolDiskAudit";
            using (var now = hive.OpenSubKey(path))
                if (now?.GetValue("InstallLocation") is not string where || !Path.TrimEndingDirectorySeparator(app).Equals(where, StringComparison.OrdinalIgnoreCase)
                    || now.GetValue("DisplayVersion") as string == version) return;
            using var key = hive.OpenSubKey(path, true);
            key?.SetValue("DisplayVersion", version);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    private const string Halfway = "no-meio";
    /// <summary>A luz caiu no meio de uma troca: põe os arquivos antigos de volta. Verdadeiro se pôs, e aí o app precisa abrir de novo.</summary>
    public static bool Repair(string app)
    {
        var work = Path.Combine(app, WorkFolder); var mark = Path.Combine(work, Halfway); if (!File.Exists(mark)) return false; var old = Path.Combine(work, "velho");
        try
        {
            if (Directory.Exists(old)) foreach (var file in Directory.GetFiles(old, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(app, Path.GetRelativePath(old, file)); Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (File.Exists(target)) File.Move(target, Path.Combine(work, Guid.NewGuid().ToString("N"))); // em uso, o Windows deixa trocar de nome, mas não apagar
                File.Move(file, target);
            }
            File.Delete(mark); return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } // tenta de novo na próxima
    }

    /// <summary>Apaga as sobras. Se algo ainda estiver em uso, fica pra próxima abertura.</summary>
    public static void Clean(string app)
    {
        try { if (Directory.Exists(Path.Combine(app, WorkFolder)) && !File.Exists(Path.Combine(app, WorkFolder, Halfway))) Directory.Delete(Path.Combine(app, WorkFolder), true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
