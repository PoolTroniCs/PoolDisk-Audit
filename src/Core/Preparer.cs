using System.Diagnostics;
using System.Text;

namespace PoolDiskAudit.Core;

/// <summary>
/// Cria uma partição e formata. Só aceita disco sem partição e com as duas pontas zeradas: assim, um disco de PS4 ou PS5,
/// que o Windows mostra como vazio, nunca é formatado sem passar antes pelo Apagar disco inteiro.
/// </summary>
public static class Preparer
{
    private const long Edge = 16L << 20, MbrMax = 2L << 40;

    public static void Check(DiskInfo disk, string system, bool mbr)
    {
        if (disk.IsSystem) throw new AppException("Esse é o disco do Windows. Não mexo nele.");
        if (disk.Letters.Length > 0) throw new AppException("Esse disco já tem partição. Pra começar do zero, use Apagar disco inteiro antes.");
        if (system is not ("NTFS" or "exFAT")) throw new AppException("Formato desconhecido.");
        if (mbr && disk.Size > MbrMax) throw new AppException("MBR só enxerga até 2 TB. Use GPT nesse disco.");
        if (disk.Size < 64L << 20) throw new AppException("O disco é pequeno demais.");
    }

    /// <summary>O nome que aparece no Explorador. O exFAT só aceita 11 letras.</summary>
    public static string Label(string? name, string system)
    {
        var clean = new string((name ?? "").Where(c => !char.IsControl(c) && !"*?/\\|,;:+=<>[]\".".Contains(c)).ToArray()).Trim();
        var max = system == "exFAT" ? 11 : 32;
        return clean.Length > max ? clean[..max].TrimEnd() : clean;
    }

    public static void RequireEmpty(long size, Func<long, int, bool> isZero)
    {
        var edge = Math.Min(Edge, size);
        foreach (var start in new[] { 0, size - edge })
            for (long at = 0; at < edge; at += RawIo.Size)
                if (!isZero(start + at, (int)Math.Min(RawIo.Size, edge - at)))
                    throw new AppException("Esse disco não está limpo: tem partição sem letra ou dados que o Windows não reconhece, como os de PS4 e PS5. Use Apagar disco inteiro antes. O rápido leva segundos.");
    }

    public static void RequireEmpty(DiskInfo disk)
    {
        using var handle = DiskTester.OpenDisk(disk);
        using var io = new RawIo(CancellationToken.None, 60);
        RequireEmpty(disk.Size, (at, count) =>
        {
            if (io.Transfer(handle, at, count, out _) != 0) throw new AppException("Não consegui ler o disco pra conferir se está limpo.");
            return !io.Data[..count].ContainsAnyExcept((byte)0);
        });
    }

    /// <summary>Devolve a letra que o Windows deu. Com mais de uma parte, devolve todas, tipo "EF".</summary>
    /// <param name="parts">Só na sobrevida: usa pedaços do disco em vez dele todo.</param>
    public static async Task<string> RunAsync(DiskInfo disk, string system, bool mbr, string? name, IReadOnlyList<(long Start, long Length)>? parts = null)
    {
        Check(disk, system, mbr);
        await Task.Run(() => RequireEmpty(disk));

        // O texto do usuário vai por variável de ambiente, nunca dentro do comando.
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(Script)))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        DiskDetector.Same(disk);
        info.Environment.Remove("PSModulePath"); // herdado do PowerShell 7, esconde os módulos do Windows
        info.Environment["PD_N"] = disk.Number.ToString();
        info.Environment["PD_SIZE"] = disk.Size.ToString();
        info.Environment["PD_STYLE"] = mbr ? "MBR" : "GPT";
        info.Environment["PD_FS"] = system;
        info.Environment["PD_PARTS"] = string.Join(";", (parts ?? []).Select(x => $"{x.Start}:{x.Length}"));
        info.Environment["PD_LABEL"] = Label(name, system);
        using var p = Process.Start(info) ?? throw new AppException("Não consegui abrir o PowerShell do Windows.");
        var errors = p.StandardError.ReadToEndAsync();
        var output = await p.StandardOutput.ReadToEndAsync();
        await errors;
        await p.WaitForExitAsync();
        var lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var letters = string.Concat(lines.Where(l => l.StartsWith("LETRA=") && l.Length == 7).Select(l => l[6]));
        if (letters.Length == Math.Max(1, parts?.Count ?? 1)) return letters;
        var why = lines.LastOrDefault(l => l.StartsWith("ERRO="))?[5..] ?? "sem resposta do Windows";
        throw new AppException(lines.Contains("COMECOU")
            ? $"O Windows não terminou de preparar o disco ({why}). Use Apagar disco inteiro no modo rápido e tente de novo."
            : $"Não mexi no disco: {why}");
    }

    // Confere tudo de novo pelo lado do Windows, porque o número do disco pode mudar entre um passo e outro.
    // A letra só vem depois de formatar, senão o Explorador abre a janela pedindo pra formatar.
    private const string Script = """
        $ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        try {
          $n = [uint32]$env:PD_N
          Update-Disk -Number $n
          $d = Get-Disk -Number $n
          if ($d.IsSystem -or $d.IsBoot) { throw 'esse é o disco do Windows.' }
          if ([math]::Abs([decimal]$d.Size - [decimal]$env:PD_SIZE) -gt 16MB) { throw 'o disco mudou de lugar. Clique em Atualizar lista e tente de novo.' }
          if ($d.PartitionStyle -ne 'RAW' -or $d.NumberOfPartitions -gt 0) { throw 'o Windows ainda vê uma tabela de partições nele. Use Apagar disco inteiro antes.' }
          'COMECOU'
          if ($d.IsOffline) { Set-Disk -Number $n -IsOffline $false }
          if ($d.IsReadOnly) { Set-Disk -Number $n -IsReadOnly $false }
          if ((Get-Disk -Number $n).PartitionStyle -eq 'RAW') { Initialize-Disk -Number $n -PartitionStyle $env:PD_STYLE }
          $i = 0
          foreach ($part in @("$env:PD_PARTS" -split ';')) {
            $i++
            $p = if ($part) { $at, $len = $part -split ':'; New-Partition -DiskNumber $n -Offset ([uint64]$at) -Size ([uint64]$len) } else { New-Partition -DiskNumber $n -UseMaximumSize }
            $f = @{ Partition = $p; FileSystem = $env:PD_FS; Confirm = $false }
            if ($env:PD_LABEL) { $f.NewFileSystemLabel = $env:PD_LABEL + $(if ($i -gt 1) { " $i" }) }
            $null = Format-Volume @f
            Add-PartitionAccessPath -DiskNumber $n -PartitionNumber $p.PartitionNumber -AssignDriveLetter
            $l = (Get-Partition -DiskNumber $n -PartitionNumber $p.PartitionNumber).DriveLetter
            if (-not "$l".Trim([char]0, ' ')) { throw 'formatou, mas o Windows não deu uma letra.' }
            "LETRA=$l"
          }
        } catch { 'ERRO=' + ("$_" -replace '\s+', ' ') }
        """;
}
