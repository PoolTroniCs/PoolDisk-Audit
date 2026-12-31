using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PoolDiskAudit.Core;

/// <summary>
/// Faz no disco o que foi desenhado, uma mudança por vez, pelas ferramentas do próprio Windows. Antes de cada uma, confere
/// de novo o disco, o lugar e o tamanho da partição, porque o número do disco pode mudar entre um passo e outro.
/// </summary>
public static class PartitionRunner
{
    /// <summary>Devolve quantas mudanças ficaram prontas. Se uma falhar, para ali e diz o que já foi feito.</summary>
    public static async Task<int> ApplyAsync(DiskInfo disk, string stamp, IReadOnlyList<PartStep> steps, bool confirmed, Action<int, string> report, CancellationToken ct, MoveStore? moves = null, Action<int, Live>? live = null)
    {
        if (!confirmed) throw new AppException("Faltou confirmar.");
        if (steps.Count == 0) throw new AppException("Não tem nada pra aplicar.");
        if (moves?.Has(RescueState.TargetOf(disk)) == true) throw new AppException("Tem uma partição desse disco no meio da mudança. Termine ela primeiro.");
        var now = Partitions.Read(disk);
        if (now.Stamp != stamp) throw new AppException("As partições mudaram depois que você montou o plano. Não mexi em nada: confira o desenho de novo.");
        Partitions.PlanAll(now, steps); // tudo tem que caber antes de começar a primeira
        if (Taken(now, steps, DriveInfo.GetDrives().Select(d => d.Name[0])) is { } used) throw new AppException($"Não mexi em nada: a letra {used}: já está em uso em outro disco. Escolha outra letra.");
        if (steps[0].Op == "init") await Task.Run(() => Preparer.RequireEmpty(disk), ct);
        // O Windows só sabe o mínimo olhando o disco. Pergunta antes, pra não apagar a primeira e travar na segunda.
        foreach (var s in steps) if (s.Op == "resize" && now.Parts.Find(p => p.Start == s.Start) is { System: "NTFS" } p && s.Length < p.Length && await SmallestAsync(disk, p) is var min && s.Length < min)
            throw new AppException($"Não mexi em nada: o Windows só consegue diminuir {Name(p)} até {Size(min)}, por causa de arquivos que ele não move.");

        for (var i = 0; i < steps.Count; i++)
        {
            if (ct.IsCancellationRequested) throw new AppException(i == 0 ? "Você parou antes da primeira mudança. Não mexi em nada." : $"Você parou. {Done(i)}, e o resto não foi feito.");
            var s = steps[i]; report(i, Say(s, now));
            try
            {
                Partitions.Plan(now, s); var part = now.Parts.Find(p => p.Start == s.Start);
                if (s.Op is "delete" or "format" && part is { Letter.Length: > 0 }) await Quiet(part.Letter[0]);
                if (s.Op == "move") await MoveAsync(disk, part!, s.To, [.. steps.Skip(i + 1)], moves, l => live?.Invoke(i, l), ct);
                else if (s.Op == "merge") await MergeAsync(disk, now, s, [.. steps.Skip(i + 1)], moves, l => live?.Invoke(i, l), ct);
                else if (s.Op == "clear") await Long(() => { DiskTools.Clear(disk, now.Style == "GPT"); return true; });
                else if (s.Op == "table")
                {
                    await Long(() => { DiskTools.Convert(disk, s.System == "GPT"); return true; });
                    foreach (var p in now.Parts.Where(p => p.Letter.Length > 0)) await SettleAsync(disk, p.Start, p.Letter); // a letra é da identidade antiga
                }
                else if (s.Op == "ntfs") { await Quiet(part!.Letter[0]); await DiskTools.ToNtfsAsync(part); }
                else await Shell(disk, s, part);
            }
            catch (AppException e) { throw new AppException((i == 0 ? "" : $"{Done(i)}. ") + $"Parei em \"{Say(s, now)}\": {e.Message}"); }
            now = Partitions.Read(disk);
        }
        return steps.Count;
        static string Done(int n) => n == 1 ? "A primeira mudança ficou pronta" : $"As {n} primeiras mudanças ficaram prontas";
    }

    /// <summary>A primeira letra pedida que já é de outro disco. As deste disco não contam, porque o próprio plano pode liberar.</summary>
    public static char? Taken(DiskLayout now, IReadOnlyList<PartStep> steps, IEnumerable<char> inUse)
    {
        var others = inUse.Select(char.ToUpperInvariant).Except(now.Parts.Where(p => p.Letter.Length > 0).Select(p => char.ToUpperInvariant(p.Letter[0]))).ToHashSet();
        foreach (var s in steps) if (s.Letter is { Length: > 0 } l && others.Contains(char.ToUpperInvariant(l[0]))) return char.ToUpperInvariant(l[0]);
        return null;
    }

    private static async Task MoveAsync(DiskInfo disk, PartInfo part, long to, List<PartStep> then, MoveStore? moves, Action<Live> live, CancellationToken ct)
    {
        if (moves is null) throw new AppException("não tenho onde guardar o diário da mudança.");
        if (!await Long(() => Mover.Move(disk, part, to, then, moves, live, ct))) throw new AppException("você parou no meio. Nada se perdeu: use Continuar ou Voltar como estava.");
        await SettleAsync(disk, to, part.Letter);
    }

    /// <summary>Leva os arquivos, confere, e só então apaga a vizinha e estica a que fica.</summary>
    private static async Task MergeAsync(DiskInfo disk, DiskLayout now, PartStep s, List<PartStep> then, MoveStore? moves, Action<Live> live, CancellationToken ct)
    {
        var (keep, gone, end) = (now.Parts.Find(p => p.Start == s.Start)!, now.Parts.Find(p => p.Start == s.To)!, Partitions.Plan(now, s)); var goal = end.Parts.Find(p => p.Letter == keep.Letter)!;
        await Long(() => { Merger.Carry(gone, keep, live, ct); return true; });
        await Quiet(gone.Letter[0]); await Shell(disk, new("delete", gone.Start), gone);
        try
        {
            var grow = new PartStep("resize", goal.Start, goal.Length);
            if (goal.Start != keep.Start) await MoveAsync(disk, keep, goal.Start, [grow, .. then], moves, live, ct);
            await Shell(disk, grow, Partitions.Read(disk).Parts.Find(p => p.Start == goal.Start));
        }
        catch (AppException e) { throw new AppException($"os arquivos já estão em {keep.Letter}:, mas {e.Message}"); }
    }

    /// <summary>Termina, ou desfaz, a mudança que parou no meio, e faz o que ainda faltava do plano.</summary>
    public static async Task<string> ResumeAsync(DiskInfo disk, MoveStore moves, bool back, Action<int, string> report, Action<int, Live> live, CancellationToken ct)
    {
        var x = moves.Load(RescueState.TargetOf(disk)) ?? throw new AppException("Não achei o diário dessa mudança."); var s = x.State;
        if (x.Done >= Mover.Units(s.Length)) back = x.Back; // já chegou: só falta anotar na tabela
        report(0, back ? $"Voltar {s.Name} como estava" : $"Terminar de mover {s.Name}");
        if (!await Long(() => Mover.Resume(disk, moves, back, l => live(0, l), ct))) throw new AppException("Você parou de novo. Nada se perdeu: dá pra continuar depois.");
        await SettleAsync(disk, back ? s.From : s.To, s.Letter); if (back) return $"{s.Name} voltou pro lugar de antes, com os arquivos.";
        if (s.Then.Count > 0) await ApplyAsync(disk, Partitions.Read(disk).Stamp, s.Then, true, report, ct, moves, live);
        return $"{s.Name} está no lugar novo, com os arquivos.";
    }

    private static Task<bool> Long(Func<bool> work) => Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>Espera o Windows enxergar a partição no lugar novo e devolve a letra.</summary>
    public static async Task SettleAsync(DiskInfo disk, long start, string letter)
    {
        PartInfo? p = null;
        for (var i = 0; i < 40; i++) { p = Partitions.Read(disk).Parts.Find(x => x.Start == start); if (p is { System.Length: > 0 }) break; await Task.Delay(250); }
        if (p is not { System.Length: > 0 }) throw new AppException("levei tudo e conferi, mas o Windows ainda não abriu a partição. Reinicie o PC.");
        if (p.Letter == letter && letter.Length > 0) return;
        if (letter.Length > 0 && !DriveInfo.GetDrives().Any(d => d.Name[0] == letter[0])) await Shell(disk, new("letter", start, Letter: letter), p);
        else if (p.Letter.Length == 0) await Shell(disk, new("lettering", start), p);
    }

    /// <summary>A cópia fica com a letra da original, e a original com a da cópia. Assim os atalhos passam a abrir a cópia.</summary>
    public static async Task SwapAsync(DiskInfo a, long atA, DiskInfo b, long atB)
    {
        PartInfo At(DiskInfo d, long at) => Partitions.Read(d).Parts.Find(p => p.Start == at) ?? throw new AppException("não achei a partição pra trocar a letra.");
        var (x, y) = (At(a, atA), At(b, atB)); if (x.Letter.Length == 0 || y.Letter.Length == 0) return;
        await Shell(a, new("letter", atA), x);
        try { await Shell(b, new("letter", atB, Letter: x.Letter), y); }
        catch (AppException) { await Shell(a, new("letter", atA, Letter: x.Letter), x); throw; }
        await Shell(a, new("letter", atA, Letter: y.Letter), x);
    }

    public static string Name(PartInfo? p) => p is null ? "partição" : p.Letter.Length > 0 ? p.Letter + ":" + (p.Label.Length > 0 ? " " + p.Label : "") : p.Label.Length > 0 ? p.Label : "partição sem letra";
    public static string Size(long b) => b >= 1000L << 30 ? $"{b / (double)(1L << 40):0.##} TB" : b >= 1L << 30 ? $"{b / (double)(1L << 30):0.##} GB" : $"{b / (double)(1L << 20):0} MB";
    public static string Say(PartStep s, DiskLayout d)
    {
        var p = d.Parts.Find(x => x.Start == s.Start); var name = Name(p);
        return s.Op switch
        {
            "init" => $"Criar a tabela {s.System}", "clear" => "Apagar todas as partições", "table" => $"Converter a tabela pra {s.System}", "ntfs" => $"Converter {name} em NTFS", "create" => $"Criar partição de {Size(s.Length)} em {s.System}", "delete" => $"Apagar {name}, de {Size(p?.Length ?? 0)}",
            "format" => $"Formatar {name} em {s.System}", "label" => $"Trocar o nome de {name}", "letter" => string.IsNullOrEmpty(s.Letter) ? $"Tirar a letra de {name}" : $"Usar a letra {s.Letter}: em {name}",
            "move" => $"Mover {name} pro {(s.To < s.Start ? "começo" : "final")}", "merge" => $"Juntar {Name(d.Parts.Find(x => x.Start == s.To))} em {name}",
            "resize" => $"{(s.Length < (p?.Length ?? 0) ? "Diminuir" : "Aumentar")} {name} pra {Size(s.Length)}", _ => s.Op
        };
    }

    /// <summary>Se algum programa usa a partição, não apaga embaixo dele.</summary>
    private static async Task Quiet(char letter)
    {
        try
        {
            using var v = Native.Open($@"\\.\{letter}:", Native.GenericRead | Native.GenericWrite); Native.FlushFileBuffers(v);
            for (var tries = 0; Native.Ioctl(v, 0x90018, [], 0) is null; tries++)
            {
                if (tries == 15) throw new AppException($"tem programa usando a {letter}:. Feche as janelas e os arquivos dela e tente de novo.");
                await Task.Delay(200);
            }
        }
        catch (Win32Exception e) { throw new AppException($"não consegui abrir a {letter}: ({e.Message})."); }
    }

    /// <summary>O menor tamanho que o Windows aceita sem perder arquivos.</summary>
    public static async Task<long> SmallestAsync(DiskInfo disk, PartInfo part)
    {
        var lines = await Shell(disk, new("limits", part.Start), part);
        var min = long.TryParse(lines.LastOrDefault(l => l.StartsWith("MIN="))?[4..], out var m) ? m : throw new AppException("O Windows não disse até onde dá pra diminuir.");
        return (min + DiskLayout.Mb - 1) / DiskLayout.Mb * DiskLayout.Mb;
    }

    /// <summary>Procura erro no sistema de arquivos. Só olha, a não ser que peça pra consertar.</summary>
    public static async Task<bool> CheckAsync(DiskInfo disk, PartInfo part, bool fix)
    {
        var lines = await Shell(disk, new(fix ? "fix" : "check", part.Start), part);
        return lines.LastOrDefault(l => l.StartsWith("SAUDE="))?[6..] is { } s ? s is "NoErrorsFound" or "ErrorsFixed" : throw new AppException("O Windows não terminou a verificação.");
    }

    /// <summary>
    /// Abrir o PowerShell custa uns 3 segundos. Por isso ele fica aberto, esperando o próximo pedido, e só é fechado com o app.
    /// Cada pedido usa um inteiro: um disco travado não segura os outros.
    /// </summary>
    private sealed class Session : IDisposable
    {
        private readonly Process _p;
        public Session()
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(Script)))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
            info.Environment.Remove("PSModulePath");
            _p = Process.Start(info) ?? throw new AppException("não consegui abrir o PowerShell do Windows.");
            _p.ErrorDataReceived += (_, _) => { }; _p.BeginErrorReadLine();
        }
        public bool Alive => !_p.HasExited;
        public async Task<List<string>> Ask(object question)
        {
            // Vai em base64: o que a pessoa digitou nunca vira comando.
            await _p.StandardInput.WriteLineAsync(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(question))); await _p.StandardInput.FlushAsync();
            var lines = new List<string>();
            while (await _p.StandardOutput.ReadLineAsync() is { } line) { if ((line = line.Trim()).Length == 0) continue; lines.Add(line); if (line == "PRONTO" || line.StartsWith("ERRO=")) return lines; }
            throw new AppException("o Windows não respondeu.");
        }
        public void Dispose() { try { _p.Kill(); } catch (Exception e) when (e is InvalidOperationException or Win32Exception) { } _p.Dispose(); }
    }
    private static readonly ConcurrentBag<Session> Idle = [];

    /// <summary>Deixa uma pronta enquanto a pessoa ainda está olhando o desenho.</summary>
    public static async Task WarmAsync()
    {
        if (!Idle.IsEmpty) return;
        var s = new Session(); try { await s.Ask(new { OP = "warm" }); Idle.Add(s); } catch (Exception e) when (e is AppException or IOException) { s.Dispose(); }
    }

    private static async Task<List<string>> Shell(DiskInfo disk, PartStep s, PartInfo? part)
    {
        try { DiskDetector.Same(disk, false); } catch (Win32Exception) { throw new AppException("o disco não está mais conectado."); }
        Session? one = null; while (one is null && Idle.TryTake(out var x)) if (x.Alive) one = x; else x.Dispose();
        one ??= new(); var done = false;
        try
        {
            var work = one.Ask(new { OP = s.Op, N = disk.Number, SIZE = disk.Size, AT = s.Start, LEN = s.Length, WAS = part?.Length ?? 0, FS = s.System ?? "", LETTER = s.Letter ?? "",
                LABEL = s.Op is "create" or "format" or "label" ? Preparer.Label(s.Name, (s.System ?? part?.System) == "NTFS" ? "NTFS" : "exFAT") : "" });
            // Só pergunta: se o disco não responde, desiste. Mudança nunca é cortada no meio.
            if (s.Op == "limits" && await Task.WhenAny(work, Task.Delay(60_000)) != work) throw new AppException("o disco demorou demais pra responder.");
            var lines = await work; done = true;
            return lines[^1] == "PRONTO" ? lines : throw new AppException(lines[^1][5..]);
        }
        catch (IOException) { throw new AppException("o Windows não respondeu."); }
        finally { if (done) Idle.Add(one); else one.Dispose(); }
    }

    private const string Script = """
        $ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'; $WarningPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        function Run($q) {
          if ($q.OP -eq 'warm') { $null = Get-Command Get-Partition, Get-Volume; $null = Get-Disk; return }
          $n = [uint32]$q.N; $op = $q.OP; $at = [uint64]$q.AT; $len = [uint64]$q.LEN; $fs = $q.FS
          Update-Disk -Number $n
          $d = Get-Disk -Number $n
          if ([math]::Abs([decimal]$d.Size - [decimal]$q.SIZE) -gt 16MB) { throw 'o disco mudou de lugar. Não mexi.' }
          function Find { @(Get-Partition -DiskNumber $n | Where-Object Offset -eq $at)[0] }
          if ($op -notin 'init', 'create') {
            $p = Find
            if (-not $p -or [uint64]$p.Size -ne [uint64]$q.WAS) { throw 'a partição mudou. Não mexi nela.' }
          }
          if ($op -in 'delete', 'format' -and ($d.IsBoot -or $d.IsSystem -or $p.IsBoot -or $p.IsSystem -or $p.Type -in 'System', 'Reserved', 'Recovery')) { throw 'essa partição é do Windows. Não apago.' }
          if ($op -notin 'limits', 'check') {
            if ($d.IsOffline) { Set-Disk -Number $n -IsOffline $false }
            if ($d.IsReadOnly) { throw 'o Windows marcou esse disco como somente leitura.' }
          }
          function Letter {
            # A letra só vem depois de formatar, senão o Explorador abre a janela pedindo pra formatar.
            if ($q.LETTER) { Set-Partition -DiskNumber $n -PartitionNumber (Find).PartitionNumber -NewDriveLetter $q.LETTER }
            else { Add-PartitionAccessPath -DiskNumber $n -PartitionNumber (Find).PartitionNumber -AssignDriveLetter }
          }
          switch ($op) {
            'init' {
              if ($d.PartitionStyle -ne 'RAW' -or $d.NumberOfPartitions -gt 0) { throw 'o disco já tem tabela de partições.' }
              Initialize-Disk -Number $n -PartitionStyle $fs
            }
            'create' {
              $p = New-Partition -DiskNumber $n -Offset $at -Size $len
              if ([uint64]$p.Offset -ne $at) { $got = $p.Offset; Remove-Partition -DiskNumber $n -PartitionNumber $p.PartitionNumber -Confirm:$false; throw "o Windows criou em outro lugar ($got), então desfiz." }
              $f = @{ Partition = $p; FileSystem = $fs; Confirm = $false }; if ($q.LABEL) { $f.NewFileSystemLabel = $q.LABEL }
              $null = Format-Volume @f; Letter
            }
            'delete' { Remove-Partition -DiskNumber $n -PartitionNumber $p.PartitionNumber -Confirm:$false }
            'format' {
              $f = @{ Partition = $p; FileSystem = $fs; Confirm = $false; Force = $true }; if ($q.LABEL) { $f.NewFileSystemLabel = $q.LABEL }
              $null = Format-Volume @f
              if (-not "$((Find).DriveLetter)".Trim([char]0, ' ')) { Letter }
            }
            'letter' {
              $old = "$($p.DriveLetter)".Trim([char]0, ' ')
              if ($q.LETTER) { Set-Partition -DiskNumber $n -PartitionNumber (Find).PartitionNumber -NewDriveLetter $q.LETTER }
              elseif ($old) { Remove-PartitionAccessPath -DiskNumber $n -PartitionNumber $p.PartitionNumber -AccessPath "${old}:\" }
            }
            'lettering' { Letter }
            'label' { Set-Volume -InputObject (Get-Volume -Partition $p) -NewFileSystemLabel "$($q.LABEL)" }
            'resize' {
              if ((Get-Volume -Partition $p).FileSystemType -ne 'NTFS') { throw 'só NTFS muda de tamanho sem perder arquivos.' }
              $r = Get-PartitionSupportedSize -DiskNumber $n -PartitionNumber $p.PartitionNumber
              if ($len -lt $r.SizeMin) { throw "o Windows só consegue diminuir até $([math]::Ceiling($r.SizeMin / 1MB)) MB, por causa de arquivos no final." }
              Resize-Partition -DiskNumber $n -PartitionNumber $p.PartitionNumber -Size $len
            }
            'limits' { "MIN=$((Get-PartitionSupportedSize -DiskNumber $n -PartitionNumber $p.PartitionNumber).SizeMin)" }
            'check' {
              $v = Get-Volume -Partition $p
              if ($v.FileSystemType -eq 'NTFS') { "SAUDE=$(Repair-Volume -InputObject $v -Scan)" }
              else { $null = & "$env:SystemRoot\System32\chkdsk.exe" $v.Path.TrimEnd('\'); 'SAUDE=' + $(if ($LASTEXITCODE -eq 0) { 'NoErrorsFound' } elseif ($LASTEXITCODE -eq 3) { throw 'o Windows não conseguiu verificar essa partição.' } else { 'Errors' }) }
            }
            'fix' { "SAUDE=$(Repair-Volume -InputObject (Get-Volume -Partition $p) -OfflineScanAndFix)" }
          }
        }
        while ($null -ne ($line = [Console]::In.ReadLine())) {
          try {
            $q = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($line)) | ConvertFrom-Json
            Run $q | ForEach-Object { [Console]::Out.WriteLine("$_") }
            [Console]::Out.WriteLine('PRONTO')
          } catch { [Console]::Out.WriteLine('ERRO=' + ("$_" -replace '\s+', ' ')) }
        }
        """;
}
