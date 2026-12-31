namespace PoolDiskAudit.Core;

/// <summary>Copia uma partição, ou um disco inteiro, só onde tem arquivo, e lê tudo de volta. O original é só lido: se parar, ele continua igual.</summary>
public static class Cloner
{
    private const int Batch = 64;

    /// <returns>Falso se pediram pra parar.</returns>
    public static bool Copy(IBlocks from, long start, IBlocks to, long target, long length, byte[] map, Action<int> tick, CancellationToken ct)
    {
        var n = Mover.Units(length); bool Bit(long u) => (map[u >> 3] & (1 << (int)(u & 7))) != 0; var most = Math.Min(from.Data.Length, to.Data.Length) / Mover.Unit;
        for (long lo = 0; lo < n; lo += Batch)
        {
            var hi = Math.Min(n, lo + Batch); var wrote = new List<(long U, int Bytes, ulong Hash)>();
            for (var u = lo; u < hi;)
            {
                if (ct.IsCancellationRequested) return false;
                if (!Bit(u)) { u++; continue; }
                var run = 1; while (run < most && u + run < hi && Bit(u + run)) run++;
                var bytes = (int)(Math.Min(length, (u + run) * Mover.Unit) - u * Mover.Unit);
                if (from.Read(start + u * Mover.Unit, bytes) != 0 && from.Read(start + u * Mover.Unit, bytes) != 0) throw new AppException("Um pedaço do original não lê. Ele continua como estava. Pra disco com defeito, use Copiar pra outro disco.");
                wrote.Add((u, bytes, StabilityTester.Hash(from.Data[..bytes]))); from.Data[..bytes].CopyTo(to.Data);
                if (to.Write(target + u * Mover.Unit, bytes) != 0) throw new AppException("O destino deu erro ao gravar. O original continua como estava.");
                tick(bytes); u += run;
            }
            if (wrote.Count == 0) continue;
            if (to.Flush() != 0) throw new AppException("O destino deu erro ao gravar. O original continua como estava.");
            foreach (var (u, bytes, hash) in wrote) if (to.Read(target + u * Mover.Unit, bytes) != 0 || StabilityTester.Hash(to.Data[..bytes]) != hash) throw new AppException("O destino não guardou certo o que eu gravei. Não confie nele. O original continua como estava.");
        }
        return true;
    }
    public static long Bytes(byte[] map) => map.Sum(b => (long)System.Numerics.BitOperations.PopCount(b)) * Mover.Unit;

    /// <summary>Uma partição pro espaço livre deste ou de outro disco.</summary>
    public static bool Partition(DiskInfo source, PartInfo part, DiskInfo target, long at, Action<Live> report, CancellationToken ct)
    {
        var plan = Partitions.Read(target);
        if (WhyNot(part) is { } why) throw new AppException(why);
        if (plan.Style == "RAW") throw new AppException("O destino não tem tabela de partições. Crie uma nele antes.");
        if (plan.Extended) throw new AppException("O destino usa partição estendida, um jeito antigo. Ainda não crio nada nele.");
        if (plan.Style == "MBR" && plan.Parts.Count >= 4) throw new AppException("O destino é MBR e já tem 4 partições.");
        if (at % Mover.Unit != 0 || !plan.Gaps.Exists(g => at >= g.Start && at + part.Length <= g.Start + g.Length)) throw new AppException("Ela não cabe nesse espaço livre.");
        using var read = new RawBlocks(source, false); using var write = new RawBlocks(target, true);
        if (read.Sector != write.Sector) throw new AppException("Os dois discos usam tamanhos de setor diferentes, e a cópia não abriria.");
        var shape = Shape.Of(read, part.Start, part.Length) ?? throw new AppException("Não reconheci o formato dela (pode ser BitLocker).");
        using var volume = LockedVolume.Take(source, part.Start); var map = shape.Used(volume.Handle, part.Length);
        var total = Bytes(map); var done = 0L; var meter = new Meter(report, "Clonando e conferindo", total, 0, 100);
        if (!Copy(read, part.Start, write, at, part.Length, map, n => meter.Tick(Math.Min(total, done += n)), ct)) return false;
        shape.Address(write, at, part.Length); write.Flush();
        var row = DiskTable.Entry(DiskTable.Read(read.Handle), part.Start) ?? throw new AppException("A tabela do original mudou no meio. Tente de novo.");
        var table = DiskTable.Read(write.Handle); if (DiskTable.Overlaps(table, at, at + part.Length)) throw new AppException("Alguém criou outra partição nesse espaço. Tente de novo.");
        DiskTable.Write(write.Handle, DiskTable.With(table, DiskTable.Twin(row, plan.Style == "GPT", part.System, at))); return true;
    }
    public static string? WhyNot(PartInfo p) => p.Fresh ? "Aplique antes de clonar." : p.Kind != "Dados" ? "Essa partição é do sistema." : p.System is not ("NTFS" or "exFAT" or "FAT32") ? "Só clono NTFS, exFAT e FAT32."
        : p.Start < 512 ? "Esse disco não tem tabela de verdade." : p.Guard is { } why ? why + " Está em uso, então não dá pra clonar agora." : null;

    /// <summary>Por que esse disco não pode ir pra aquele. Nulo quando pode.</summary>
    public static string? WhyNot(DiskInfo source, DiskLayout from, DiskInfo target)
    {
        if (source.Number == target.Number) return "O destino não pode ser o próprio disco.";
        if (source.IsSystem || from.Parts.Exists(p => p.Kind == "Inicialização")) return "Esse disco liga o Windows, e isso ainda não clono. Ele precisa de um cuidado a mais pra ligar no disco novo.";
        if (from.Style == "RAW" || from.Parts.Count == 0) return "Esse disco não tem partição pra clonar.";
        if (from.Extended || from.Parts.Exists(p => p.Kind == "Dinâmica")) return "Esse disco usa um jeito antigo de partição que ainda não clono. Use Copiar pra outro disco, que copia tudo igual.";
        if (from.Parts.Find(p => p.Guard is not null && p.Kind == "Dados") is { } busy) return busy.Guard + " Está em uso, então não dá pra clonar agora.";
        if (target.IsSystem) return "O destino é o disco do Windows.";
        var there = new DiskLayout(from.Style, target.Size, false, false, []);
        if (from.Parts.Max(p => p.End) > there.Last) return "As partições não cabem no destino. Diminua a última antes, ou use um disco maior.";
        return null;
    }

    /// <summary>O disco inteiro. Apaga tudo que tem no destino.</summary>
    public static bool Disk(DiskInfo source, DiskInfo target, bool confirmed, Action<Live> report, CancellationToken ct)
    {
        Eraser.Check(target, confirmed); var from = Partitions.Read(source); if (WhyNot(source, from, target) is { } why) throw new AppException(why);
        using var alone = Eraser.Alone(); using var read = new RawBlocks(source, false); var held = new List<LockedVolume>();
        try
        {
            var maps = new Dictionary<long, (Shape? Shape, byte[] Map)>();
            foreach (var p in from.Parts.Where(p => p.Kind != "Reservada"))
            {
                var shape = Shape.Of(read, p.Start, p.Length); LockedVolume? v = null;
                if (Partitions.VolumeAt(source.Number, p.Start) is not null) held.Add(v = LockedVolume.Take(source, p.Start));
                maps[p.Start] = (shape, shape is null || v is null ? Shape.All(p.Length) : shape.Used(v.Handle, p.Length));
            }
            using (var old = new Eraser.PhysicalDisk(target)) { if (old.SectorSize != read.Sector) throw new AppException("Os dois discos usam tamanhos de setor diferentes, e a cópia não abriria."); old.Prepare(target); }
            using var write = new RawBlocks(target, true);
            foreach (var edge in new[] { 0, (target.Size - Mover.Unit) / 4096 * 4096 }) { write.Data[..Mover.Unit].Clear(); if (write.Write(edge, Mover.Unit) != 0) throw new AppException("O destino deu erro ao gravar. O original continua como estava."); }
            // Primeiro os arquivos, e só no fim a tabela: pela metade, o destino aparece vazio, e não estragado.
            var total = maps.Values.Sum(m => Bytes(m.Map)); var done = 0L; var meter = new Meter(report, "Clonando e conferindo", Math.Max(1, total), 0, 100);
            foreach (var p in from.Parts) if (maps.TryGetValue(p.Start, out var m) && !Copy(read, p.Start, write, p.Start, p.Length, m.Map, n => meter.Tick(Math.Min(total, done += n)), ct)) return false;
            write.Flush(); var gpt = from.Style == "GPT"; DiskTable.New(write.Handle, gpt); var table = DiskTable.Read(write.Handle);
            foreach (var row in DiskTable.Rows(DiskTable.Read(read.Handle))) table = DiskTable.With(table, DiskTable.Twin(row, gpt, "", BitConverter.ToInt64(row, 8)));
            DiskTable.Write(write.Handle, table); return true;
        }
        finally { held.ForEach(v => v.Dispose()); }
    }
}
