using System.Runtime.InteropServices;

namespace PoolDiskAudit.Core;

/// <summary>
/// Foto temporária de um volume em uso, pelo serviço de backup do Windows (VSS). O próprio Windows descarta ela quando
/// este objeto é solto, ou se o app fechar no meio. Aqui nunca se apaga foto nenhuma: as da Restauração do Sistema não são tocadas.
/// </summary>
public sealed unsafe partial class VolumeShot : IDisposable
{
    [LibraryImport("vssapi.dll")] private static partial int CreateVssBackupComponentsInternal(out nint made);
    [LibraryImport("vssapi.dll")] private static partial void VssFreeSnapshotPropertiesInternal(byte* props);

    private nint _it; public string Device { get; }
    // Lugar de cada função em IVssBackupComponents e IVssAsync, conforme o vsbackup.h do Windows
    private const int Initialize = 5, State = 6, Context = 35, Start = 36, Add = 37, Do = 38, Properties = 42, Wait = 4, Query = 5;
    private const int NoWriters = 0x10, Finished = 0x0004230A;
    private static nint Slot(nint it, int n) => (*(nint**)it)[n];

    public VolumeShot(string root)
    {
        Ok(CreateVssBackupComponentsInternal(out _it), 0);
        try
        {
            Guid set, id; var props = stackalloc byte[128]; new Span<byte>(props, 128).Clear(); nint wait;
            Ok(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(_it, Initialize))(_it, 0), 1);
            Ok(((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(_it, Context))(_it, NoWriters), 2);
            Ok(((delegate* unmanaged[Stdcall]<nint, byte, byte, int, byte, int>)Slot(_it, State))(_it, 0, 0, 5, 0), 3);
            Ok(((delegate* unmanaged[Stdcall]<nint, Guid*, int>)Slot(_it, Start))(_it, &set), 4);
            fixed (char* name = root) Ok(((delegate* unmanaged[Stdcall]<nint, char*, Guid, Guid*, int>)Slot(_it, Add))(_it, name, Guid.Empty, &id), 5);
            Ok(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(_it, Do))(_it, &wait), 6);
            try { int done; Ok(((delegate* unmanaged[Stdcall]<nint, uint, int>)Slot(wait, Wait))(wait, 180_000), 7); Ok(((delegate* unmanaged[Stdcall]<nint, int*, int*, int>)Slot(wait, Query))(wait, &done, null), 8); if (done != Finished) Ok(done < 0 ? done : unchecked((int)0x80004005), 9); }
            finally { Marshal.Release(wait); }
            Ok(((delegate* unmanaged[Stdcall]<nint, Guid, byte*, int>)Slot(_it, Properties))(_it, id, props), 10);
            Device = Marshal.PtrToStringUni(*(nint*)(props + 40)) ?? ""; VssFreeSnapshotPropertiesInternal(props); if (Device.Length < 10) Ok(unchecked((int)0x80004005), 11);
        }
        catch { Dispose(); throw; }
    }
    private static void Ok(int hr, int step) { if (hr < 0) throw new AppException($"O Windows não conseguiu tirar a foto dele mesmo (VSS, passo {step}, 0x{hr:X8}). Libere espaço no disco dele, reinicie e tente de novo. Não mexi em nada."); }
    public void Dispose() { if (_it != 0) { Marshal.Release(_it); _it = 0; } }
}
