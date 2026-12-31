using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PoolDiskAudit.Core;

internal static unsafe partial class Native
{
    public const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    public const uint OpenExisting = 3, CreateNew = 1;
    public const uint NoBuffering = 0x20000000, WriteThrough = 0x80000000, DeleteOnClose = 0x04000000;
    public const int ErrorAccessDenied = 5, ErrorOperationAborted = 995;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle h, uint code, void* input, int inputSize, void* output, int outputSize, out int returned, nint overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadFile(SafeFileHandle h, void* buffer, int count, out int done, NativeOverlapped* overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteFile(SafeFileHandle h, void* buffer, int count, out int done, NativeOverlapped* overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CancelIoEx(SafeFileHandle h, nint overlapped);

    public static SafeFileHandle Open(string path, uint access, uint disposition = OpenExisting, uint flags = 0)
    {
        var h = CreateFile(path, access, 3 /* compartilha leitura e gravação */, 0, disposition, flags, 0);
        if (!h.IsInvalid) return h;
        var error = Marshal.GetLastPInvokeError();
        h.Dispose();
        throw new Win32Exception(error);
    }

    public static byte[]? Ioctl(SafeFileHandle h, uint code, byte[] input, int outputSize)
    {
        var output = new byte[outputSize];
        fixed (byte* i = input) fixed (byte* o = output)
            return DeviceIoControl(h, code, i, input.Length, o, outputSize, out _, 0) ? output : null;
    }

    public static int SectorSize(SafeFileHandle disk) => Ioctl(disk, 0x700A0, [], 256) is { } g ? BitConverter.ToInt32(g, 20) : 0;

    /// <summary>Lê ou grava num ponto exato. Devolve 0 se deu certo, ou o código de erro do Windows.</summary>
    public static int Transfer(SafeFileHandle h, void* buffer, int count, long offset, bool write)
    {
        var ov = new NativeOverlapped { OffsetLow = (int)offset, OffsetHigh = (int)(offset >> 32) };
        int done;
        var ok = write ? WriteFile(h, buffer, count, out done, &ov) : ReadFile(h, buffer, count, out done, &ov);
        if (!ok) return Marshal.GetLastPInvokeError();
        return done == count ? 0 : 38; // ERROR_HANDLE_EOF
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FlushFileBuffers(SafeFileHandle h);

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string from, string to, uint flags);
    /// <summary>Troca o nome e só volta quando isso já está no disco. Um diário não vale nada se o nome dele sumir na queda de luz.</summary>
    public static void MoveNow(string from, string to) { if (!MoveFileEx(from, to, 1 | 8)) throw new IOException("Não consegui guardar o diário: " + new Win32Exception(Marshal.GetLastPInvokeError()).Message); }

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstVolumeW", SetLastError = true)]
    private static partial nint FindFirstVolume(char* name, int length);
    [LibraryImport("kernel32.dll", EntryPoint = "FindNextVolumeW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindNextVolume(nint find, char* name, int length);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindVolumeClose(nint find);

    /// <summary>Todos os volumes, inclusive os que não têm letra.</summary>
    public static List<string> VolumeNames()
    {
        var list = new List<string>();
        var name = stackalloc char[260];
        var find = FindFirstVolume(name, 260);
        if (find == -1) return list;
        do list.Add(new string(name).TrimEnd('\\')); while (FindNextVolume(find, name, 260));
        FindVolumeClose(find);
        return list;
    }

    /// <summary>Erros que querem dizer "o disco sumiu", e não "setor ruim".</summary>
    public static bool IsDisconnected(int error) => error is 2 or 6 or 21 or 55 or 433 or 1167;
}
