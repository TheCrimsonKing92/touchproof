using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.Infrastructure;

/// <summary>
/// Reads cumulative read and write request time in 100 ns ticks across Windows disk devices.
/// Differencing it between samples and dividing by elapsed time gives the interval's average queue depth.
/// </summary>
internal sealed class GateHostDiskQueueReader
{
    private const uint DiskPerformanceControl = 0x00070020; // IOCTL_DISK_PERFORMANCE
    private const uint PresentInterfaces = 0;
    private const uint BufferSmall = 0x1A; // CR_BUFFER_SMALL
    private static readonly Guid DiskInterface = new("53f56307-b6bf-11d0-94f2-00a0c91efb8b"); // GUID_DEVINTERFACE_DISK
    private static readonly uint PerformanceSize = (uint)Marshal.SizeOf<DiskPerformance>();

    private readonly object _lock = new();
    private ushort[] _interfaces = new ushort[1024];
    private ushort[] _openInterfaces = [];
    private readonly List<(SafeFileHandle Handle, ulong Ticks)> _disks = [];
    private long _generation;

    internal (ulong? Ticks, long Generation) ReadCumulativeQueueTicks()
    {
        if (!OperatingSystem.IsWindows())
            return default;

        lock (_lock)
        {
            try
            {
                var interfaces = ReadInterfaces();
                if (interfaces.IsEmpty || !OpenDisks(interfaces))
                    return Unavailable();

                ulong total = 0;
                for (var i = 0; i < _disks.Count; i++)
                {
                    var (handle, previous) = _disks[i];
                    if (!DeviceIoControl(handle, DiskPerformanceControl, 0, 0,
                            out var performance, PerformanceSize, out var returned, 0) ||
                        returned < PerformanceSize || performance.ReadTime < 0 || performance.WriteTime < 0)
                        return Unavailable();

                    var ticks = (ulong)performance.ReadTime + (ulong)performance.WriteTime;
                    if (ticks < previous || ticks > ulong.MaxValue - total)
                        return Unavailable();

                    _disks[i] = (handle, ticks);
                    total += ticks;
                }
                return (total, _generation);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return Unavailable();
            }
        }
    }

    private ReadOnlySpan<ushort> ReadInterfaces()
    {
        var status = GetInterfaceList(in DiskInterface, 0, ref _interfaces[0],
            (uint)_interfaces.Length, PresentInterfaces);
        if (status == BufferSmall)
        {
            if (GetInterfaceListSize(out var required, in DiskInterface, 0, PresentInterfaces) != 0 ||
                required <= _interfaces.Length || required > Array.MaxLength)
                return default;

            _interfaces = new ushort[required];
            status = GetInterfaceList(in DiskInterface, 0, ref _interfaces[0],
                (uint)_interfaces.Length, PresentInterfaces);
        }
        if (status != 0)
            return default;

        // The list ends with an empty string after the NUL-terminated device paths.
        var length = 0;
        while (_interfaces[length] != 0)
            length += _interfaces.AsSpan(length).IndexOf((ushort)0) + 1;
        return _interfaces.AsSpan(0, length);
    }

    private bool OpenDisks(ReadOnlySpan<ushort> interfaces)
    {
        if (interfaces.SequenceEqual(_openInterfaces))
            return true;

        ResetDisks();
        var remaining = interfaces;
        while (!remaining.IsEmpty)
        {
            var length = remaining.IndexOf((ushort)0);
            var path = new string(MemoryMarshal.Cast<ushort, char>(remaining[..length]));
            var handle = CreateFileW(path, 0, 3, 0, 3, 0, 0); // FILE_SHARE_READ | FILE_SHARE_WRITE, OPEN_EXISTING
            if (handle.IsInvalid)
            {
                handle.Dispose();
                return false;
            }
            _disks.Add((handle, 0));
            remaining = remaining[(length + 1)..];
        }
        _openInterfaces = interfaces.ToArray();
        return true;
    }

    private (ulong? Ticks, long Generation) Unavailable()
    {
        ResetDisks();
        return (null, _generation);
    }

    private void ResetDisks()
    {
        foreach (var (handle, _) in _disks)
            handle.Dispose();
        _disks.Clear();
        _openInterfaces = [];
        // An observation may span reads made by another gate or the attribution sampler.
        _generation++;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DiskPerformance
    {
        public long BytesRead, BytesWritten, ReadTime, WriteTime, IdleTime;
        public uint ReadCount, WriteCount, QueueDepth, SplitCount;
        public long QueryTime;
        public uint StorageDeviceNumber;
        // WCHAR StorageManagerName[8]
        public uint StorageManagerName0, StorageManagerName1, StorageManagerName2, StorageManagerName3;
    }

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_List_SizeW", ExactSpelling = true)]
    private static extern uint GetInterfaceListSize(out uint length, in Guid interfaceClass, nint deviceId, uint flags);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_ListW", ExactSpelling = true)]
    private static extern uint GetInterfaceList(in Guid interfaceClass, nint deviceId, ref ushort buffer, uint length, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
        nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, nint input, uint inputSize,
        out DiskPerformance output, uint outputSize, out uint returned, nint overlapped);
}
