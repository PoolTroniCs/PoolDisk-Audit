namespace PoolDiskAudit.Core;

/// <summary>Formata em ext4, o formato do Linux, que o Windows não sabe criar. Grava só o esqueleto; o Linux completa o resto quando abre.</summary>
public static class Ext4
{
    private const int Block = 4096, PerGroup = 32768, Inodes = 8192, Table = Inodes * 256 / Block, Journal = 16384;
    public const long Smallest = 1L << 30;

    public static void Write(IBlocks io, long at, long length, string name)
    {
        if (length < Smallest) throw new AppException("O formato do Linux precisa de pelo menos 1 GB.");
        if (length / Block > uint.MaxValue) throw new AppException("O formato do Linux por aqui vai até 16 TB.");
        long blocks = length / Block; int groups, gdt;
        while (true)
        {
            groups = (int)((blocks + PerGroup - 1) / PerGroup); gdt = (groups * 32 + Block - 1) / Block;
            if (blocks % PerGroup is 0 or > 2000) break; blocks -= blocks % PerGroup; // o último pedaço não daria nem pra guardar as listas
        }
        static bool Power(int g, int n) { while (g % n == 0) g /= n; return g == 1; }
        bool Copy(int g) => g <= 1 || Power(g, 3) || Power(g, 5) || Power(g, 7);
        int Head(int g) => Copy(g) ? 1 + gdt : 0; int Own(int g) => Head(g) + 2 + Table; long First(int g) => (long)g * PerGroup;
        int Long(int g) => (int)Math.Min(PerGroup, blocks - First(g)); int Extra(int g) => g == 0 ? 2 : g == 2 ? Journal : 0; // raiz e lost+found; diário
        var id = Guid.NewGuid().ToByteArray(); var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        static void P16(byte[] b, int o, long v) => BitConverter.TryWriteBytes(b.AsSpan(o), (ushort)v); static void P32(byte[] b, int o, long v) => BitConverter.TryWriteBytes(b.AsSpan(o), (uint)v);

        var desc = new byte[gdt * Block]; var free = 0L;
        for (var g = 0; g < groups; g++)
        {
            var o = g * 32; var left = Long(g) - Own(g) - Extra(g); free += left; var made = g is 0 or 2 || g == groups - 1;
            P32(desc, o, First(g) + Head(g)); P32(desc, o + 4, First(g) + Head(g) + 1); P32(desc, o + 8, First(g) + Head(g) + 2);
            P16(desc, o + 12, left); P16(desc, o + 14, g == 0 ? Inodes - 11 : Inodes); P16(desc, o + 16, g == 0 ? 2 : 0);
            P16(desc, o + 18, g == 0 ? 4 : made ? 1 : 3); P16(desc, o + 28, g == 0 ? Inodes - 11 : Inodes); // 1 = lista de arquivos vazia, 2 = lista de blocos vazia, 4 = tabela zerada
            P16(desc, o + 30, Crc(Crc(Crc(0xFFFF, id), BitConverter.GetBytes(g)), desc.AsSpan(o, 30)));
        }

        byte[] Super(int g)
        {
            var s = new byte[1024]; P32(s, 0, (long)groups * Inodes); P32(s, 4, blocks); P32(s, 8, blocks / 100); P32(s, 12, free); P32(s, 16, (long)groups * Inodes - 11);
            P32(s, 24, 2); P32(s, 28, 2); P32(s, 32, PerGroup); P32(s, 36, PerGroup); P32(s, 40, Inodes); P32(s, 48, now); P16(s, 54, 0xFFFF); P16(s, 56, 0xEF53); P16(s, 58, 1); P16(s, 60, 1);
            P32(s, 64, now); P32(s, 76, 1); P32(s, 84, 11); P16(s, 88, 256); P16(s, 90, g); P32(s, 92, 0x2C); P32(s, 96, 0x42); P32(s, 100, 0x73); id.CopyTo(s, 104);
            var text = System.Text.Encoding.UTF8.GetBytes(name); text.AsSpan(0, Math.Min(16, text.Length)).CopyTo(s.AsSpan(120));
            P32(s, 224, 8); id.CopyTo(s, 236); s[252] = 1; P32(s, 256, 0xC); P32(s, 264, now); P16(s, 348, 32); P16(s, 350, 32); P32(s, 352, 1); return s;
        }
        byte[] Bits(int used, int total) { var b = new byte[Block]; for (var i = 0; i < used; i++) b[i >> 3] |= (byte)(1 << (i & 7)); for (var i = total; i < Block * 8; i++) b[i >> 3] |= (byte)(1 << (i & 7)); return b; }
        void Put(long block, ReadOnlySpan<byte> data)
        {
            for (var done = 0; done < data.Length;)
            {
                var n = Math.Min(RawIo.Size, data.Length - done); data.Slice(done, n).CopyTo(io.Data);
                if (io.Write(at + block * Block + done, n) != 0) throw new AppException("O disco deu erro ao gravar o formato do Linux."); done += n;
            }
        }

        // Do fim pro começo: o primeiro bloco vai por último, e sem ele nada vale.
        for (var g = groups - 1; g >= 1; g--)
        {
            if (g == 2 || g == groups - 1) Put(First(g) + Head(g), Bits(Own(g) + Extra(g), Long(g)));
            if (g == 2 || g == groups - 1) Put(First(g) + Head(g) + 1, Bits(0, Inodes));
            if (Copy(g)) { var b = new byte[Block + desc.Length]; Super(g).CopyTo(b, 0); desc.CopyTo(b, Block); Put(First(g), b); }
        }
        var root = First(0) + Own(0); var log = First(2) + Own(2); var table = new byte[Table * Block];
        void Inode(int n, int mode, int links, long size, long start, int count)
        {
            var i = new byte[256]; P16(i, 0, mode); P32(i, 4, size); foreach (var o in new[] { 8, 12, 16, 144 }) P32(i, o, now); P16(i, 26, links); P32(i, 28, count * 8L); P32(i, 32, 0x80000);
            P16(i, 40, 0xF30A); P16(i, 42, 1); P16(i, 44, 4); P16(i, 56, count); P32(i, 60, start); P16(i, 128, 32); i.CopyTo(table, (n - 1) * 256);
        }
        Inode(2, 0x41FF, 3, Block, root, 1); Inode(8, 0x8180, 1, (long)Journal * Block, log, Journal); Inode(11, 0x41C0, 2, Block, root + 1, 1);
        byte[] Folder(params (int Inode, string Name)[] list)
        {
            var b = new byte[Block]; var o = 0;
            for (var k = 0; k < list.Length; k++) { var n = list[k].Name.Length; var size = k == list.Length - 1 ? Block - o : 8 + (n + 3) / 4 * 4; P32(b, o, list[k].Inode); P16(b, o + 4, size); b[o + 6] = (byte)n; b[o + 7] = 2; System.Text.Encoding.ASCII.GetBytes(list[k].Name).CopyTo(b, o + 8); o += size; }
            return b;
        }
        var j = new byte[Block]; void Big(int o, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(j.AsSpan(o), v);
        Big(0, 0xC03B3998); Big(4, 4); Big(12, Block); Big(16, Journal); Big(20, 1); Big(24, 1); id.CopyTo(j, 48); Big(64, 1);
        Put(log, j); Put(root, Folder((2, "."), (2, ".."), (11, "lost+found"))); Put(root + 1, Folder((11, "."), (2, "..")));
        Put(Head(0), Bits(Own(0) + 2, Long(0))); Put(Head(0) + 1, Bits(11, Inodes)); Put(Head(0) + 2, table); Put(1, desc);
        var top = new byte[Block]; Super(0).CopyTo(top, 1024);
        if (io.Flush() != 0) throw new AppException("O disco deu erro ao gravar o formato do Linux."); Put(0, top);
        if (io.Flush() != 0 || io.Read(at, Block) != 0 || !io.Data[..Block].SequenceEqual(top)) throw new AppException("O disco disse que gravou, mas não guardou certo. Não confie nele.");
    }

    internal static ushort Crc(ushort crc, ReadOnlySpan<byte> data) { foreach (var b in data) { crc ^= b; for (var i = 0; i < 8; i++) crc = (ushort)((crc & 1) != 0 ? crc >> 1 ^ 0xA001 : crc >> 1); } return crc; }
}
