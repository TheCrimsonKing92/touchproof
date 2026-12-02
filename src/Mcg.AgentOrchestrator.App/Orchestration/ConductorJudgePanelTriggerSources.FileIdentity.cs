using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorJudgePanelTriggerSources
{
    private static string FileIdentity(FileStream stream, FileInfo info, bool usesExtendedId)
    {
        if (!OperatingSystem.IsWindows()) return info.CreationTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
        // NTFS can preserve creation timestamps on replacement (file tunneling).
        // Bind the cursor to the open handle's volume and file index instead.
        return PanelProducerWindowsIdentity.ReadFile(stream.SafeFileHandle, usesExtendedId);
    }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PanelProducerWindowsIdentity(ulong Volume, ulong Low, ulong High)
{
    private const int FileIdInfo = 18;

    internal static PanelProducerWindowsIdentity? ReadExtended(SafeFileHandle handle)
    {
        if (GetFileInformationByHandleEx(handle, FileIdInfo, out var identity, Marshal.SizeOf<PanelProducerWindowsIdentity>()))
            return identity.Low != 0 || identity.High != 0 ? identity : null;

        var error = Marshal.GetLastWin32Error();
        if (IsUnsupported(error)) return null;
        throw IdentityError(error);
    }

    internal static PanelProducerWindowsIdentity ReadLegacy(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var legacy)) throw IdentityError(Marshal.GetLastWin32Error());
        return new(legacy.VolumeSerialNumber, ((ulong)legacy.FileIndexHigh << 32) | legacy.FileIndexLow, 0);
    }

    internal static string ReadFile(SafeFileHandle handle, bool usesExtendedId)
    {
        if (usesExtendedId && ReadExtended(handle) is { } extended) return extended.Format(usesExtendedId: true);
        return ReadLegacy(handle).Format(usesExtendedId: false);
    }

    internal string Format(bool usesExtendedId) => usesExtendedId ? $"{Volume:X16}:{Low:X16}{High:X16}" : $"{Volume:X8}:{Low:X16}";

    // ERROR_INVALID_FUNCTION, ERROR_NOT_SUPPORTED, ERROR_INVALID_PARAMETER, ERROR_INVALID_LEVEL.
    internal static bool IsUnsupported(int error) => error is 1 or 50 or 87 or 124;

    private static IOException IdentityError(int error) =>
        new("Could not read panel producer file identity.", new Win32Exception(error));

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        out PanelProducerWindowsIdentity information, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ProducerFileInformation information);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProducerFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh;
        public uint LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh, FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh, FileIndexLow;
    }
}
