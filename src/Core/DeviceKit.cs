namespace PoolDiskAudit.Core;

/// <param name="System">FAT32, exFAT, NTFS, ext4, VAZIO (sem partição) ou AUTO (FAT32 até 32 GB, exFAT acima).</param>
public sealed record Kit(string Id, string Group, string Name, string About, string System, string[] Folders, string[] Steps, int Min = 0, int Max = 0, string Limit = "");

/// <summary>Deixa o disco do jeito que cada aparelho espera.</summary>
public static class DeviceKit
{
    private const string Later = "Quando ligar, o próprio aparelho vai pedir pra formatar. Pode aceitar: ele usa um formato só dele, que o Windows não abre.";
    public static readonly Kit[] All =
    [
        new("ps5up", "PlayStation", "PS5: atualizar ou reinstalar", "Pendrive com as pastas que o PS5 procura.", "AUTO", [@"PS5\UPDATE"], ["Baixe o arquivo do PS5 no site oficial da PlayStation.", @"Ponha ele em PS5\UPDATE, com o nome PS5UPDATE.PUP.", "Ligue o PS5 no modo de segurança: com ele desligado, segure o botão até o segundo bipe.", "Escolha atualizar pelo USB. A opção de reinstalar apaga tudo do console."], 2),
        new("ps4up", "PlayStation", "PS4: atualizar ou reinstalar", "Pendrive com as pastas que o PS4 procura.", "AUTO", [@"PS4\UPDATE"], ["Baixe o arquivo do PS4 no site oficial da PlayStation. Pra disco novo, é o de reinstalação, que é maior.", @"Ponha ele em PS4\UPDATE, com o nome PS4UPDATE.PUP.", "Ligue o PS4 no modo de segurança: com ele desligado, segure o botão até o segundo bipe.", "Escolha atualizar pelo USB. A opção de reinstalar apaga tudo do console."], 2),
        new("ps3up", "PlayStation", "PS3: atualizar", "O PS3 só lê FAT32.", "FAT32", [@"PS3\UPDATE"], ["Baixe o arquivo do PS3 no site oficial da PlayStation.", @"Ponha ele em PS3\UPDATE, com o nome PS3UPDAT.PUP.", "No PS3, abra Configurações, Atualização do sistema e escolha a mídia de armazenamento."], 1),
        new("psplay", "PlayStation", "PS4 e PS5: guardar jogos por USB", "De 250 GB a 8 TB, ligado direto no console, sem hub.", "exFAT", [], ["Ligue numa porta USB rápida do console.", Later, "Jogo de PS4 roda direto dele. Jogo de PS5 só fica guardado: pra jogar, precisa voltar pro PS5."], 250, 8000, "O PlayStation só aceita de 250 GB a 8 TB."),
        new("ps4in", "PlayStation", "PS4: trocar o disco de dentro", "Deixa o disco sem nenhuma partição, como novo.", "VAZIO", [], ["Se ele já foi de um PS4, use Zerar disco antes: o console pode trazer de volta as partições antigas.", "Monte o disco no PS4.", "Use um pendrive feito aqui em \"PS4: atualizar ou reinstalar\", com o arquivo de reinstalação."], 160),
        new("xoneup", "Xbox", "Xbox One e Series: atualizar", "Aqui o Xbox exige NTFS.", "NTFS", [], ["Baixe a atualização offline (OSU1) no site oficial do Xbox.", "Abra o .zip e copie a pasta $SystemUpdate pra raiz do pendrive, fora de outra pasta.", "Ligue o Xbox na solução de problemas de inicialização e escolha a atualização offline."], 6, 0, "Precisa de pelo menos 6 GB."),
        new("xoneplay", "Xbox", "Xbox One e Series: guardar jogos", "A partir de 128 GB e USB 3.0.", "NTFS", [], ["Ligue numa porta USB do console.", Later, "Jogo de Xbox One roda direto dele. Os feitos pro Series só ficam guardados."], 120, 0, "O Xbox só aceita a partir de 128 GB."),
        new("x360up", "Xbox", "Xbox 360: atualizar", "O 360 só lê FAT32.", "FAT32", [], ["Baixe a atualização do Xbox 360 no site oficial do Xbox.", "Abra o .zip e copie a pasta $SystemUpdate pra raiz do pendrive.", "Com o 360 desligado, ponha o pendrive e ligue."], 1),
        new("x360play", "Xbox", "Xbox 360: guardar jogos", "Até 2 TB.", "FAT32", [], ["No 360, abra Configurações, Sistema, Armazenamento.", "Escolha o dispositivo USB e mande configurar. Ele cria as pastas dele e reserva o espaço dos jogos.", "Depois disso, ligue de volta no PC e use Abrir Linux ou Xbox 360 pra ver e copiar o que tem dentro."], 1, 2000, "O Xbox 360 aceita até 2 TB."),
        new("switch", "Nintendo", "Switch: cartão microSD", "FAT32 funciona em qualquer versão do console.", "FAT32", [], ["Ponha o cartão com o Switch desligado.", "O Switch 2 só guarda jogos em microSD Express."], 0, 2000, "O cartão pode ter até 2 TB."),
        new("wiiu", "Nintendo", "Wii U: guardar jogos", "Até 2 TB. Depois ele só serve naquele Wii U.", "FAT32", [], ["Ligue na porta USB do Wii U.", Later], 0, 2000, "O Wii U aceita até 2 TB."),
        new("linux", "Computador", "Linux: guardar arquivos", "Formato ext4, o do próprio Linux. O Windows não abre.", "ext4", [], ["Ligue no Linux: ele aparece como disco comum.", "No Windows ele fica sem letra. Se pedir pra formatar, clique em Cancelar."], 1),
        new("linuxin", "Computador", "Linux: instalar nesse disco", "Deixa sem nenhuma partição. O instalador cria as dele.", "VAZIO", [], ["Abra o instalador do Linux e escolha usar o disco inteiro.", "Confira o tamanho do disco lá, pra não apagar outro."], 16),
        new("mac", "Computador", "Windows, Mac e Linux juntos", "exFAT, que os três leem e gravam.", "exFAT", [], ["Sempre ejete antes de tirar: o exFAT sofre mais se for arrancado."]),
        new("tv", "Casa e carro", "TV e TV box", "exFAT, pra filme grande, acima de 4 GB.", "exFAT", [], ["Se a TV for antiga e não abrir, refaça em \"Som de carro e aparelho antigo\"."]),
        new("car", "Casa e carro", "Som de carro e aparelho antigo", "FAT32, que quase tudo lê. Arquivo de até 4 GB.", "FAT32", [], ["Som antigo pode não ler pendrive grande. Prefira até 32 GB."], 0, 2000, "Esse formato vai até 2 TB."),
        new("cam", "Casa e carro", "Câmera, drone e celular", "Do jeito que o cartão vem de fábrica.", "AUTO", [], ["Se o aparelho oferecer formatar, aceite: ele cria as pastas dele."]),
    ];

    public static Kit Find(string id) => Array.Find(All, k => k.Id == id) ?? throw new AppException("Não conheço esse aparelho.");
    public static string SystemFor(Kit k, long size) => k.System == "AUTO" ? size <= 33L << 30 ? "FAT32" : "exFAT" : k.System;
    public static string? WhyNot(Kit k, DiskInfo d)
    {
        var gb = d.Size / 1e9;
        return gb < k.Min * .93 || k.Max > 0 && gb > k.Max * 1.03 ? k.Limit.Length > 0 ? k.Limit : $"Precisa de pelo menos {k.Min} GB." : k.Id == "ps4in" && d.Flash ? "Isso é pra HD ou SSD, não pra pendrive." : null;
    }

    /// <returns>A letra, ou vazio quando o Windows não abre.</returns>
    public static async Task<string> RunAsync(DiskInfo disk, Kit k, string? name, bool confirmed, Action<string, double> stage)
    {
        Eraser.Check(disk, confirmed); if (WhyNot(k, disk) is { } why) throw new AppException(why); var system = SystemFor(k, disk.Size); var letter = "";
        if (system == "VAZIO") await Task.Run(() =>
        {
            stage("Limpando", 20); using var alone = Eraser.Alone(); using var raw = new Eraser.PhysicalDisk(disk); raw.Prepare(disk);
            foreach (var (from, to) in new[] { (0L, Math.Min(disk.Size, 16L << 20)), (disk.Size - (16L << 20), disk.Size) }) for (var at = from; at < to; at += RawIo.Size) if (raw.WriteZeros(at, (int)Math.Min(RawIo.Size, to - at)) != 0) throw new AppException("O disco não aceitou gravar.");
            if (raw.FlushAll() != 0) throw new AppException("O disco não aceitou gravar.");
        });
        else if (system == "ext4") await Task.Run(() =>
        {
            stage("Limpando", 10); DiskTools.Clear(disk, true); using var io = new RawBlocks(disk, true); var at = DiskLayout.Mb; var length = disk.Size / at * at - 2 * at;
            if (io.Sector != 512) throw new AppException("Esse disco usa setores de 4 KB, e o formato do Linux por aqui ainda não aceita.");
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
