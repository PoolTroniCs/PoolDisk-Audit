using System.Diagnostics;

namespace PoolDiskAudit.Core;

/// <summary>Mudanças no disco inteiro: apagar todas as partições e trocar o tipo da tabela.</summary>
public static class DiskTools
{
    public static void Clear(DiskInfo disk, bool gpt)
    {
        Eraser.Check(disk, true); using var alone = Eraser.Alone();
        using (var old = new Eraser.PhysicalDisk(disk)) old.Prepare(disk);
        using var io = new RawBlocks(disk, true); DiskTable.New(io.Handle, gpt); io.Flush();
    }

    /// <summary>Troca só a tabela. As partições ficam no mesmo lugar, e os arquivos nem são tocados.</summary>
    public static void Convert(DiskInfo disk, bool gpt)
    {
        var now = Partitions.Read(disk); Partitions.Plan(now, new("table", System: gpt ? "GPT" : "MBR"));
        var held = new List<LockedVolume>();
        try
        {
            foreach (var p in now.Parts) if (Partitions.VolumeAt(disk.Number, p.Start) is not null) held.Add(LockedVolume.Take(disk, p.Start));
            using var io = new RawBlocks(disk, true); var before = DiskTable.Read(io.Handle); held.ForEach(v => v.Dismount());
            var rows = DiskTable.Rows(before).Where(r => now.Parts.Exists(p => p.Start == BitConverter.ToInt64(r, 8) && p.Kind is not ("Reservada" or "Estendida"))).ToList(); if (io.Read(0, 20480) != 0) throw new AppException("não consegui ler o começo do disco."); var head = io.Data[..20480].ToArray();
            try
            {
                if (!gpt) // sem isso, um resto do GPT confunde outros sistemas
                {
                    if (io.Read(0, 20480) != 0) throw new AppException("não consegui ler o começo do disco."); io.Data[io.Sector..Math.Min(20480, 34 * io.Sector)].Clear(); if (io.Write(0, 20480) != 0) throw new AppException("o disco não aceitou gravar.");
                    var tail = (disk.Size - 40960) / 4096 * 4096; if (now.Parts.All(p => p.End <= tail)) { var n = (int)Math.Min(disk.Size - tail, 40960); io.Data[..n].Clear(); io.Write(tail, n); }
                }
                DiskTable.New(io.Handle, gpt); var table = DiskTable.Read(io.Handle);
                foreach (var r in rows) table = DiskTable.With(table, DiskTable.Twin(r, gpt, now.Parts.Find(p => p.Start == BitConverter.ToInt64(r, 8))!.System, BitConverter.ToInt64(r, 8)));
                DiskTable.Write(io.Handle, table); io.Flush();
            }
            catch (AppException e)
            {
                try { if (gpt) { head.CopyTo(io.Data); if (io.Write(0, 20480) != 0) throw new AppException("o disco não aceitou gravar."); io.Flush(); Native.Ioctl(io.Handle, 0x70140, [], 0); } else { DiskTable.New(io.Handle, true); DiskTable.Write(io.Handle, before); io.Flush(); } } catch (AppException) { throw new AppException($"{e.Message} Também não consegui pôr a tabela antiga de volta. Os arquivos continuam no disco: use Procurar partição perdida."); }
                throw new AppException($"{e.Message} Voltei a tabela de antes.");
            }
        }
        finally { held.ForEach(v => v.Dispose()); }
    }

    /// <summary>O próprio Windows converte FAT32 em NTFS sem apagar. Só tem ida.</summary>
    public static async Task ToNtfsAsync(PartInfo p)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "convert.exe"), $"{p.Letter}: /FS:NTFS /X /NoSecurity") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var run = Process.Start(info) ?? throw new AppException("não consegui abrir o conversor do Windows.");
        var errors = run.StandardError.ReadToEndAsync(); var output = run.StandardOutput.ReadToEndAsync();
        // Ele pede o nome da partição pra confirmar. "N" recusa deixar pra próxima vez que o PC ligar.
        try { if (p.Label.Length > 0) await run.StandardInput.WriteLineAsync(p.Label); await run.StandardInput.WriteLineAsync("N"); await run.StandardInput.WriteLineAsync("N"); run.StandardInput.Close(); } catch (IOException) { }
        await output; await errors; await run.WaitForExitAsync();
        try { if (new DriveInfo(p.Letter).DriveFormat == "NTFS") return; } catch (IOException) { }
        throw new AppException("o Windows não conseguiu converter. Quase sempre é falta de espaço livre, erro nos arquivos ou programa usando ela. Os arquivos continuam lá. Use Procurar erros nela e tente de novo.");
    }
}

/// <summary>Partição que sumiu da tabela, mas ainda está no disco.</summary>
public sealed record Lost(long Start, long Length, string System);

public static class LostParts
{
    private const long Mb = DiskLayout.Mb;

    /// <summary>Procura o começo de partições no espaço livre. O jeito rápido olha onde elas costumam começar; o completo olha cada MB. Só lê.</summary>
    public static List<Lost> Scan(IBlocks io, DiskLayout d, bool whole, Action<Live> report, CancellationToken ct)
    {
        var found = new List<Lost>(); var free = d.Style == "RAW" ? [new Gap(Mb, d.Size / Mb * Mb - Mb)] : d.Gaps; var skip = 0L;
        Lost? Try(long at, long end) { if (Look(io, at, end - at) is not { } x || found.Exists(f => f.Start == x.Start)) return null; found.Add(x); return x; }
        var total = whole ? free.Sum(g => g.Length) : Math.Max(1, free.Sum(g => Math.Min(g.Length, 256 * Mb))); var meter = new Meter(l => report(l with { Mbps = 0, Average = 0, Low = null, High = null }), "Procurando partição perdida", total, 0, 100); var gone = 0L;
        foreach (var g in free)
        {
            var end = g.Start + g.Length; if (d.Style == "RAW") end = d.Size;
            if (g.Start == Mb) Try(63 * 512, end); // jeito antigo, do Windows XP
            Tail(end); if (d.Style == "RAW") Tail(end - Mb);
            for (var at = g.Start; at < g.Start + (whole ? g.Length : Math.Min(g.Length, 256 * Mb)); at += Mb)
            {
                if (ct.IsCancellationRequested) return Sort(found);
                gone += Mb; if ((gone & 0xFFFFFF) == 0) meter.Tick(gone);
                if (at < skip) continue; if (Try(at, end) is not { } x) continue;
                Chain(x.Start + x.Length, end); if (!whole) skip = x.Start + x.Length;
            }
            void Tail(long to) { if (to >= 4096 && io.Read(to / 4096 * 4096 - 4096, 4096) == 0 && io.Data.Slice(3584 + 3, 8).SequenceEqual("NTFS    "u8)) { var start = to - (BitConverter.ToInt64(io.Data[(3584 + 40)..]) + 1) * BitConverter.ToUInt16(io.Data[(3584 + 11)..]); if (start >= g.Start) Try(start, end); } } // o NTFS guarda uma cópia do começo no final
            void Chain(long at, long to) { for (var i = 0; i < 32 && at < to; i++) { at = (at + Mb - 1) / Mb * Mb; if (Try(at, to) is not { } n) return; at = n.Start + n.Length; } } // a seguinte costuma vir colada
        }
        return Sort(found);
    }
    private static List<Lost> Sort(List<Lost> x) => [.. x.OrderBy(p => p.Start)];

    /// <summary>Confere o começo e também a lista de arquivos: só o primeiro setor pode ser um resto antigo.</summary>
    public static Lost? Look(IBlocks io, long at, long room)
    {
        var page = at / 4096 * 4096; if (room < 8 * Mb || io.Read(page, 8192) != 0) return null; var b = io.Data.Slice((int)(at - page), 4096).ToArray();
        if (Shape.Of(b, room) is not { } s) return null;
        long sector = s.System == "exFAT" ? 1L << b[108] : BitConverter.ToUInt16(b, 11), length = sector * s.System switch { "NTFS" => BitConverter.ToInt64(b, 40) + 1, "exFAT" => BitConverter.ToInt64(b, 72), _ => BitConverter.ToUInt32(b, 32) };
        if (length < 8 * Mb || length > room) return null;
        var list = at + s.System switch { "NTFS" => BitConverter.ToInt64(b, 48) * s.Cluster, "exFAT" => BitConverter.ToUInt32(b, 80) * sector, _ => BitConverter.ToUInt16(b, 14) * sector };
        if (list <= at || list + 4096 > at + length) return null; page = list / 4096 * 4096; if (io.Read(page, 8192) != 0) return null; var head = io.Data.Slice((int)(list - page), 8);
        if (s.System == "NTFS" ? !head[..4].SequenceEqual("FILE"u8) : head[0] is not (0xF8 or 0xF0) || head[1] != 0xFF || head[2] != 0xFF) return null;
        var even = (length + Mb - 1) / Mb * Mb; return new(at, even <= room ? even : length, s.System);
    }

    /// <summary>Põe de volta na tabela. Não grava nada dentro da partição.</summary>
    public static void Restore(DiskInfo disk, IReadOnlyList<Lost> list)
    {
        if (disk.IsSystem) throw new AppException("No disco do Windows eu não mexo na tabela.");
        if (list.Count == 0) throw new AppException("Escolha pelo menos uma.");
        using var io = new RawBlocks(disk, true); var d = Partitions.Read(disk);
        if (d.Extended) throw new AppException("Esse disco usa partição estendida, um jeito antigo. Use Converter pra GPT, embaixo do desenho: os arquivos ficam, e tudo libera.");
        foreach (var x in list) if (Look(io, x.Start, x.Length) is null) throw new AppException("O disco mudou depois da busca. Procure de novo.");
        for (var i = 0; i < list.Count; i++) for (var k = i + 1; k < list.Count; k++) if (list[i].Start < list[k].Start + list[k].Length && list[k].Start < list[i].Start + list[i].Length) throw new AppException("Duas das que você marcou ocupam o mesmo lugar: uma é mais antiga que a outra. Marque só uma delas.");
        if (d.Style == "RAW")
        {
            var gpt = list.All(x => x.Start >= 20480 && x.Start + x.Length <= disk.Size - Mb); if (!gpt && disk.Size > 2L << 40) throw new AppException("Não sobrou espaço pra tabela nova. Use Recuperar arquivos.");
            DiskTable.New(io.Handle, gpt); d = d with { Style = gpt ? "GPT" : "MBR" };
        }
        else if (d.Style == "MBR" && d.Parts.Count + list.Count > 4) throw new AppException("MBR só aceita 4 partições. Marque menos.");
        var table = DiskTable.Read(io.Handle);
        foreach (var x in list)
        {
            if (DiskTable.Overlaps(table, x.Start, x.Start + x.Length)) throw new AppException("Já existe uma partição nesse lugar.");
            var row = new byte[144]; row[0] = d.Style == "GPT" ? (byte)0 : (byte)1; BitConverter.TryWriteBytes(row.AsSpan(16), x.Length);
            table = DiskTable.With(table, DiskTable.Twin(row, d.Style == "GPT", x.System, x.Start));
        }
        DiskTable.Write(io.Handle, table); io.Flush();
    }
}
