using System.ComponentModel;
using System.Globalization;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal readonly record struct PanelProducerFileEntry(
    string Path, long Length, long WriteTicks, long CreationTicks, string? Identity, bool UsesExtendedId);

internal static class PanelProducerDirectoryListing
{
    private const uint FileListDirectory = 1;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const int FileIdBothDirectoryInfo = 10;
    private const int FileIdExtdDirectoryInfo = 19;
    private const int NoMoreFiles = 18;

    internal static bool IgnoreNameCase => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    internal static IEnumerable<PanelProducerFileEntry> List(string directory, Func<string, bool> matchesName)
    {
        if (directory.Length == 0) return [];
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!OperatingSystem.IsWindows())
        {
            if (!Directory.Exists(directory)) return [];
            return new FileSystemEnumerable<PanelProducerFileEntry>(directory, (ref FileSystemEntry entry) =>
            {
                var created = entry.CreationTimeUtc.UtcTicks;
                return new(entry.ToFullPath(), entry.Length, entry.LastWriteTimeUtc.UtcTicks, created,
                    created.ToString(CultureInfo.InvariantCulture), UsesExtendedId: false);
            }, new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false })
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory &&
                    matchesName(entry.FileName.ToString())
            };
        }

        using var handle = OpenWindowsDirectory(directory);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error is 2 or 3 or 267) return []; // File not found, path not found, or invalid directory.
            throw ListingError(directory, error);
        }

        var buffer = new byte[64 * 1024];
        return ReadWindowsEntries(handle, directory, matchesName, buffer, usesExtendedId: true) ??
            ReadWindowsEntries(handle, directory, matchesName, buffer, usesExtendedId: false)!;
    }

    internal static SafeFileHandle OpenWindowsDirectory(string directory)
    {
        // Native calls do not get the long-path normalization used by System.IO.
        if (directory.Length >= 248 && !directory.StartsWith(@"\\?\", StringComparison.Ordinal) &&
            !directory.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            directory = directory.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + directory[2..] : @"\\?\" + directory;
        }
        return CreateFileW(directory, FileListDirectory, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            OpenExisting, BackupSemantics, IntPtr.Zero);
    }

    internal static IReadOnlyList<PanelProducerFileEntry>? ReadWindowsEntries(SafeFileHandle handle,
        string directory, Func<string, bool> matchesName, byte[] buffer, bool usesExtendedId)
    {
        var directoryIdentity = usesExtendedId
            ? PanelProducerWindowsIdentity.ReadExtended(handle)
            : PanelProducerWindowsIdentity.ReadLegacy(handle);
        if (directoryIdentity is not { } identity) return null;

        var infoClass = usesExtendedId ? FileIdExtdDirectoryInfo : FileIdBothDirectoryInfo;
        if (!GetFileInformationByHandleEx(handle, infoClass, buffer, buffer.Length))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == NoMoreFiles) return [];
            if (usesExtendedId && PanelProducerWindowsIdentity.IsUnsupported(error)) return null;
            throw ListingError(directory, error);
        }

        var entries = new List<PanelProducerFileEntry>();
        do
        {
            AddWindowsBatch(entries, buffer, directory, matchesName, identity.Volume, usesExtendedId);
        }
        while (GetFileInformationByHandleEx(handle, infoClass, buffer, buffer.Length));

        var finalError = Marshal.GetLastWin32Error();
        if (finalError != NoMoreFiles) throw ListingError(directory, finalError);
        return entries;
    }

    private static void AddWindowsBatch(List<PanelProducerFileEntry> entries, ReadOnlySpan<byte> batch,
        string directory, Func<string, bool> matchesName, ulong volume, bool usesExtendedId)
    {
        // FILE_ID_EXTD_DIR_INFO and FILE_ID_BOTH_DIR_INFO share the prefix through FileNameLength.
        var fileIdOffset = usesExtendedId ? 72 : 96;
        var fileNameOffset = usesExtendedId ? 88 : 104;
        while (true)
        {
            var attributes = (FileAttributes)BitConverter.ToInt32(batch[56..]);
            if ((attributes & FileAttributes.Directory) == 0)
            {
                var nameLength = BitConverter.ToInt32(batch[60..]);
                var name = new string(MemoryMarshal.Cast<byte, char>(batch.Slice(fileNameOffset, nameLength)));
                if (matchesName(name))
                {
                    var low = BitConverter.ToUInt64(batch[fileIdOffset..]);
                    var high = usesExtendedId ? BitConverter.ToUInt64(batch[(fileIdOffset + 8)..]) : 0;
                    // A reparse point lists its own ID, while FileStream can follow it to another file.
                    var identity = (attributes & FileAttributes.ReparsePoint) != 0 || (low == 0 && high == 0)
                        ? null : new PanelProducerWindowsIdentity(volume, low, high).Format(usesExtendedId);
                    entries.Add(new(Path.Join(directory, name), BitConverter.ToInt64(batch[40..]),
                        DateTime.FromFileTimeUtc(BitConverter.ToInt64(batch[24..])).Ticks,
                        DateTime.FromFileTimeUtc(BitConverter.ToInt64(batch[8..])).Ticks, identity, usesExtendedId));
                }
            }
            var next = BitConverter.ToInt32(batch);
            if (next == 0) return;
            batch = batch[next..];
        }
    }

    private static IOException ListingError(string directory, int error) =>
        new($"Could not list panel producer directory '{directory}'.", new Win32Exception(error));

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr securityAttributes, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        [Out] byte[] buffer, int size);
}
