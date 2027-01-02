namespace PoolDiskAudit.Core;

/// <param name="System">FAT32, exFAT, NTFS, ext4, VAZIO (sem partição) AUTO (FAT32 até 32 GB, exFAT acima) ou FAT32+ (FAT32 até 2 TB, exFAT acima).</param>
public sealed record Kit(string Id, string Group, string Name, string About, string System, string[] Folders, string[] Steps, int Min = 0, int Max = 0, string Limit = "");

/// <summary>Deixa o disco do jeito que cada aparelho espera.</summary>
public static class DeviceKit
{
    private const string Later = "Quando ligar, o próprio aparelho vai pedir pra formatar. Pode aceitar: ele usa um formato só dele, que o Windows não abre.";
    public static readonly Kit[] All =
    [
        new("ps", "PlayStation", "PLAYSTATIONS", "PS3, PS4 e PS5: atualizar, reinstalar ou guardar jogos.", "FAT32+", [@"PS3\UPDATE", @"PS4\UPDATE", @"PS5\UPDATE"], ["Pra atualizar ou reinstalar: baixe o arquivo no site oficial da PlayStation e ponha na pasta do seu console, que eu já criei.", @"O nome tem que ser PS3UPDAT.PUP em PS3\UPDATE, PS4UPDATE.PUP em PS4\UPDATE ou PS5UPDATE.PUP em PS5\UPDATE.", "No PS4 e no PS5, com ele desligado, segure o botão até o segundo bipe e escolha atualizar pelo USB. No PS3, abra a Atualização do sistema. Reinstalar apaga tudo do console.", "Pra guardar jogos no PS4 ou PS5: use de 250 GB a 8 TB, ligado direto no console, e aceite quando ele pedir pra formatar.", "Pra trocar o disco de dentro do PS4: se esse disco já foi de um PS4, use Apagar disco inteiro antes."], 2),
        new("xoneup", "Xbox", "Xbox One e Series: atualizar", "Aqui o Xbox exige NTFS.", "NTFS", [], ["Baixe a atualização offline (OSU1) no site oficial do Xbox.", "Abra o .zip e copie a pasta $SystemUpdate pra raiz do pendrive, fora de outra pasta.", "Ligue o Xbox na solução de problemas de inicialização e escolha a atualização offline."], 6, 0, "Precisa de pelo menos 6 GB."),
        new("xoneplay", "Xbox", "Xbox One e Series: guardar jogos", "A partir de 128 GB e USB 3.0.", "NTFS", [], ["Ligue numa porta USB do console.", Later, "Jogo de Xbox One roda direto dele. Os feitos pro Series só ficam guardados."], 120, 0, "O Xbox só aceita a partir de 128 GB."),
        new("x360up", "Xbox", "Xbox 360: atualizar", "Pendrive comum em FAT32, com os arquivos à vista.", "FAT32", [], ["Baixe a atualização do Xbox 360 no site oficial do Xbox.", "Abra o .zip e copie a pasta $SystemUpdate pra raiz do pendrive.", "Com o 360 desligado, ponha o pendrive e ligue."], 1, 2000, "Esse formato vai até 2 TB."),
        new("x360play", "Xbox", "Xbox 360: saves e jogos", "Área escondida do Xbox. Eu preparo, o console termina e eu abro os arquivos.", "FAT32", [], ["No 360, abra Configurações, Sistema, Armazenamento, escolha o dispositivo USB e mande configurar. É rápido e só se faz uma vez.", "Essa parte tem que ser no console: ele assina a área escondida com uma chave que só ele tem.", "Ligue de volta no PC: eu reconheço sozinho e mostro o botão pra abrir os saves e jogos."], 1, 2000, "O Xbox 360 aceita até 2 TB."),
        new("linux", "Computador", "Linux: guardar arquivos", "Formato ext4, o do próprio Linux. O Windows não abre.", "ext4", [], ["Ligue no Linux: ele aparece como disco comum.", "No Windows ele fica sem letra. Se pedir pra formatar, clique em Cancelar."], 1),
        new("linuxin", "Computador", "Linux: instalar nesse disco", "Deixa sem nenhuma partição. O instalador cria as dele.", "VAZIO", [], ["Abra o instalador do Linux e escolha usar o disco inteiro.", "Confira o tamanho do disco lá, pra não apagar outro."], 16),
        new("mac", "Computador", "Windows, Mac e Linux juntos", "exFAT, que os três leem e gravam.", "exFAT", [], ["Sempre ejete antes de tirar: o exFAT sofre mais se for arrancado."]),
        new("tv", "Casa e carro", "TV e TV box", "exFAT, pra filme grande, acima de 4 GB.", "exFAT", [], ["Se a TV for antiga e não abrir, refaça em \"Som de carro e aparelho antigo\"."]),
        new("car", "Casa e carro", "Som de carro e aparelho antigo", "FAT32, que quase tudo lê. Arquivo de até 4 GB.", "FAT32", [], ["Som antigo pode não ler pendrive grande. Prefira até 32 GB."], 0, 2000, "Esse formato vai até 2 TB."),
        new("cam", "Casa e carro", "Câmera, drone e celular", "Do jeito que o cartão vem de fábrica.", "AUTO", [], ["Se o aparelho oferecer formatar, aceite: ele cria as pastas dele."]),
    ];

    public static Kit Find(string id) => Array.Find(All, k => k.Id == id) ?? throw new AppException("Não conheço esse aparelho.");
    public static string SystemFor(Kit k, long size) => k.System == "FAT32+" ? size <= 2L << 40 ? "FAT32" : "exFAT" : k.System == "AUTO" ? size <= 33L << 30 ? "FAT32" : "exFAT" : k.System;
    public static string? WhyNot(Kit k, DiskInfo d)
    {
        var gb = d.Size / 1e9;
        return gb < k.Min * .93 || k.Max > 0 && gb > k.Max * 1.03 ? k.Limit.Length > 0 ? k.Limit : $"Precisa de pelo menos {k.Min} GB." : null;
    }

    /// <returns>A letra, ou vazio quando o Windows não abre.</returns>
    public static async Task<string> RunAsync(DiskInfo disk, Kit k, string? name, bool confirmed, Action<string, double> stage)
    {
        Eraser.Check(disk, confirmed); if (WhyNot(k, disk) is { } why) throw new AppException(why); var system = SystemFor(k, disk.Size); var letter = "";
        if (system == "FAT32" && disk.Size > 2L << 40) throw new AppException("Esse formato vai até 2 TB. Não apaguei nada."); // antes de limpar: depois, o disco ficava vazio e o kit falhava
        if (system == "VAZIO") await Task.Run(() =>
        {
            stage("Limpando", 20); using var alone = Eraser.Alone(); using var raw = new Eraser.PhysicalDisk(disk); raw.Prepare(disk);
            foreach (var (from, to) in new[] { (0L, Math.Min(disk.Size, 16L << 20)), (disk.Size - (16L << 20), disk.Size) }) for (var at = from; at < to; at += RawIo.Size) if (raw.WriteZeros(at, (int)Math.Min(RawIo.Size, to - at)) != 0) throw new AppException("O disco não aceitou gravar.");
            if (raw.FlushAll() != 0) throw new AppException("O disco não aceitou gravar.");
        });
        else if (system == "ext4") await Task.Run(() =>
        {
            using (var look = new RawBlocks(disk, false)) if (look.Sector != 512) throw new AppException("Esse disco usa setores de 4 KB, e o formato do Linux por aqui ainda não aceita. Não apaguei nada.");
            stage("Limpando", 10); DiskTools.Clear(disk, true); using var io = new RawBlocks(disk, true); var at = DiskLayout.Mb; var length = disk.Size / at * at - 2 * at;
            stage("Criando o formato do Linux", 40); Ext4.Write(io, at, length, Preparer.Label(name, "exFAT"));
            var row = new byte[144]; BitConverter.TryWriteBytes(row.AsSpan(16), length); DiskTable.Write(io.Handle, DiskTable.With(DiskTable.Read(io.Handle), DiskTable.Twin(row, true, "ext4", at))); io.Flush();
        });
        else if (disk.Size > 2L << 40)
        {
            stage("Limpando", 10); await Task.Run(() => DiskTools.Clear(disk, true)); var d = Partitions.Read(disk); var g = d.Gaps.MaxBy(g => g.Length) ?? throw new AppException("O disco não ficou livre. Tente de novo.");
            stage("Formatando", 50); await PartitionRunner.ApplyAsync(disk, d.Stamp, [new("create", g.Start, g.Length, system, name)], true, (_, _) => { }, default);
            letter = Partitions.Read(disk).Parts.Find(p => p.Start == g.Start)?.Letter ?? "";
        }
        else letter = await FlashFormatter.RunAsync(disk, system, name, null, stage);
        if (system is "VAZIO" or "ext4") return "";
        if (letter.Length == 0) throw new AppException("Formatei, mas o Windows não deu letra pra ele. Tire, ligue de novo e veja se aparece.");
        foreach (var f in k.Folders) try { Directory.CreateDirectory(Path.Combine(letter + @":\", f)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new AppException($"Formatei, mas não consegui criar a pasta {f}. Crie ela você mesmo."); }
        return letter;
    }
}
