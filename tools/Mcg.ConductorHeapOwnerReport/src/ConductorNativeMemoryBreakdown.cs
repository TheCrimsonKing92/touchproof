using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Runtime;

namespace Mcg.ConductorHeapOwnerReport;

public sealed class ConductorNativeMemoryBreakdown
{
    public string Report(int pid, bool heapDump)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        using var memory = new WindowsProcessMemoryRegions(pid);
        using var process = Process.GetProcessById(pid);
        // Keep the original query handle open and check for exit around PID-based calls.
        memory.EnsureRunning(pid);

        var managed = new List<AddressRange>();
        var loader = new List<AddressRange>();
        var bookkeeping = new List<AddressRange>();
        ulong? gcBytes = heapDump
            ? ReadHeapDump(pid, managed, loader, bookkeeping)
            : GcHeapSizeCounter.ReadAsync(pid).GetAwaiter().GetResult();

        var stacks = Union(memory.ThreadStacks(process));
        var gcSegments = Union(managed);
        var runtimeHeaps = Union(loader);
        var gcBookkeeping = Union(bookkeeping);
        ulong total = 0, gc = 0, images = 0, mapped = 0, stack = 0, other = 0;
        ulong loaderBytes = 0, bookkeepingBytes = 0;

        foreach (var (region, kind) in memory.CommittedRegions(pid))
        {
            total += region.Length;
            switch (kind)
            {
                case WindowsProcessMemoryRegions.Image:
                    images += region.Length;
                    break;
                case WindowsProcessMemoryRegions.Mapped:
                    mapped += region.Length;
                    break;
                case WindowsProcessMemoryRegions.Private:
                    var remaining = new List<AddressRange> { region };
                    gc += Subtract(remaining, gcSegments);
                    stack += Subtract(remaining, stacks);
                    other += remaining.Aggregate(0UL, (sum, range) => sum + range.Length);
                    if (heapDump)
                    {
                        bookkeepingBytes += Subtract(remaining, gcBookkeeping);
                        loaderBytes += Subtract(remaining, runtimeHeaps);
                    }
                    break;
                default:
                    throw new InvalidDataException($"Unknown committed region type 0x{kind:X} in process {pid}.");
            }
        }

        process.Refresh();
        long privateBytes = process.PrivateMemorySize64;
        memory.EnsureRunning(pid);
        if (total == 0 || total != gc + images + mapped + stack + other)
            throw new InvalidDataException($"Committed memory could not be partitioned for process {pid}.");

        var report = new StringBuilder();
        void Line(FormattableString line) => report.Append(line.ToString(CultureInfo.InvariantCulture)).Append('\n');
        Line($"Conductor native memory report for process {pid}");
        Line($"Point-in-time readings. Region enumeration, private bytes, and GC counters may differ in time.");
        Line($"managed heap: {(heapDump ? gc.ToString(CultureInfo.InvariantCulture) : "unavailable")}");
        Line($"mapped images: {images}");
        Line($"mapped (non-image): {mapped}");
        Line($"thread stacks: {stack}");
        if (heapDump)
        {
            Line($"other private: {other}");
            Line($"  runtime loader and JIT heaps: {loaderBytes}");
            Line($"  GC bookkeeping: {bookkeepingBytes}");
            Line($"  remainder: {other - loaderBytes - bookkeepingBytes}");
        }
        else
        {
            Line($"other private (unclassified private): {other}");
            Line($"A heap dump is required to identify GC segments and split private allocations.");
        }

        Line($"committed total: {total}");
        Line($"process private bytes: {privateBytes}");
        Line($"GC heap size: {gcBytes?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}");
        return report.ToString();
    }

    private static ulong ReadHeapDump(int pid, List<AddressRange> managed, List<AddressRange> loader, List<AddressRange> bookkeeping)
    {
        DirectoryInfo temporary = Directory.CreateTempSubdirectory("mcg-heap-report-");
        string path = Path.Combine(temporary.FullName, "heap.dmp");
        try
        {
            new DiagnosticsClient(pid).WriteDump(DumpType.WithHeap, path, false);
            using var dump = new ClrMdDump(path);
            ClrRuntime runtime = dump.Runtime;
            return ClassifyHeapRanges(
                runtime.Heap.Segments.Select(segment => (segment.Kind, segment.CommittedMemory, segment.ObjectRange.Length)),
                runtime.EnumerateClrNativeHeaps(), managed, loader, bookkeeping);
        }
        finally
        {
            File.Delete(path);
            temporary.Delete();
        }
    }

    internal static ulong ClassifyHeapRanges(
        IEnumerable<(GCSegmentKind Kind, MemoryRange CommittedMemory, ulong ObjectBytes)> segments,
        IEnumerable<ClrNativeHeapInfo> nativeHeaps,
        List<AddressRange> managed,
        List<AddressRange> loader,
        List<AddressRange> bookkeeping)
    {
        ulong bytes = 0;
        foreach (var (kind, committedMemory, objectBytes) in segments)
        {
            var range = new AddressRange(committedMemory.Start, committedMemory.End);
            if (kind == GCSegmentKind.Frozen)
            {
                bookkeeping.Add(range);
                continue;
            }

            bytes += objectBytes;
            managed.Add(range);
        }

        if (managed.Count == 0)
            throw new InvalidDataException("The heap dump has no GC segments.");

        foreach (ClrNativeHeapInfo heap in nativeHeaps)
        {
            var range = new AddressRange(heap.MemoryRange.Start, heap.MemoryRange.End);
            switch (heap.Kind)
            {
                case NativeHeapKind.GCBookkeeping:
                case NativeHeapKind.HandleTable:
                case NativeHeapKind.GCFreeRegion:
                case NativeHeapKind.GCFreeGlobalHugeRegion:
                case NativeHeapKind.GCFreeGlobalRegion:
                case NativeHeapKind.GCFreeSohSegment:
                case NativeHeapKind.GCFreeUohSegment:
                    bookkeeping.Add(range);
                    break;
                case NativeHeapKind.IndirectionCellHeap:
                case NativeHeapKind.LookupHeap:
                case NativeHeapKind.ResolveHeap:
                case NativeHeapKind.DispatchHeap:
                case NativeHeapKind.CacheEntryHeap:
                case NativeHeapKind.VtableHeap:
                case NativeHeapKind.LoaderCodeHeap:
                case NativeHeapKind.HostCodeHeap:
                case NativeHeapKind.StubHeap:
                case NativeHeapKind.HighFrequencyHeap:
                case NativeHeapKind.LowFrequencyHeap:
                case NativeHeapKind.ExecutableHeap:
                case NativeHeapKind.FixupPrecodeHeap:
                case NativeHeapKind.NewStubPrecodeHeap:
                case NativeHeapKind.ThunkHeap:
                    loader.Add(range);
                    break;
            }
        }

        return bytes;
    }

    private static List<AddressRange> Union(IEnumerable<AddressRange> ranges)
    {
        var merged = new List<AddressRange>();
        foreach (var range in ranges.Where(r => r.Start < r.End).OrderBy(r => r.Start))
        {
            if (merged.Count == 0 || range.Start > merged[^1].End)
                merged.Add(range);
            else
                merged[^1] = new AddressRange(merged[^1].Start, Math.Max(range.End, merged[^1].End));
        }

        return merged;
    }

    // Remove classified bytes before considering the next kind. Range endpoints
    // may fall inside a VirtualQueryEx region, and ClrMD ranges can overlap.
    private static ulong Subtract(List<AddressRange> remaining, List<AddressRange> classified)
    {
        ulong bytes = 0;
        for (int i = remaining.Count - 1; i >= 0; i--)
        {
            var region = remaining[i];
            int low = 0, high = classified.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (classified[middle].End <= region.Start)
                    low = middle + 1;
                else
                    high = middle;
            }

            remaining.RemoveAt(i);
            ulong cursor = region.Start;
            for (int j = low; j < classified.Count && classified[j].Start < region.End; j++)
            {
                var match = classified[j];
                ulong start = Math.Max(cursor, match.Start);
                ulong end = Math.Min(region.End, match.End);
                if (cursor < start)
                    remaining.Add(new AddressRange(cursor, start));
                bytes += end - start;
                cursor = end;
            }

            if (cursor < region.End)
                remaining.Add(new AddressRange(cursor, region.End));
        }

        return bytes;
    }
}
