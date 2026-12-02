# Conductor heap owner and native memory report

Run these PowerShell commands from the repository root. Set `$conductorPid` to the PID of the .NET conductor. The capture commands use the `dotnet-gcdump` and `dotnet-dump` global tools. The live report requires a Windows x64 .NET 10 target that the caller can query at their existing privileges.

```powershell
$toolProject = 'tools/Mcg.ConductorHeapOwnerReport/src/Mcg.ConductorHeapOwnerReport.csproj'
dotnet-gcdump collect --process-id $conductorPid --output conductor.gcdump
dotnet run --project $toolProject -- heap conductor.gcdump --top 20
```

The report ranks dominator subtrees by retained bytes and shows their object counts. The reachable total counts each object once. Root-type and named category rows can overlap. Goal snapshot status and string contents are unavailable in a gcdump. A Windows heap dump enables terminal goal snapshot attribution and groups distinct retained strings with equal content. The top 20 duplicate groups include up to 80 characters of text and the owners retaining the instances. Capture a heap dump only when you can pause the target and handle its potentially sensitive contents.

```powershell
dotnet-dump collect --process-id $conductorPid --type Heap --output conductor.dmp
dotnet run --project $toolProject -- heap conductor.dmp
```

The live report enumerates committed address intervals, counting mapped images and non-image mappings by OS region type and identifying thread stacks by their stack reservations. It reports process private bytes and a single GC heap-size counter sample when available. The `--heap-dump` option pauses the target for the duration of a temporary heap dump. It uses the dump's GC object segment bounds to classify managed heap and ClrMD's heap ranges to split the remaining private commit into loader and JIT heaps, GC bookkeeping, and a remainder. GC bookkeeping includes GC-retained free regions and frozen segments. Without a dump, the private row includes unclassified private allocations and the managed heap row is unavailable. The region totals partition the sample, and the separate counters can differ in time.

```powershell
dotnet run --project $toolProject -- native --pid $conductorPid
dotnet run --project $toolProject -- native --pid $conductorPid --heap-dump
dotnet run --project $toolProject -- --help
```

The tool runs as a standalone diagnostic. Only its test project is registered in the solution and acceptance manifest. Running the tool changes no conductor behavior.

The MIT-licensed reader files in `src/Vendor` come from [dotnet/diagnostics at 12f34151](https://github.com/dotnet/diagnostics/tree/12f34151e3aca5ed2324795a123b7609c231bf7b/src/Tools/dotnet-gcdump/DotNetHeapDump) and use TraceEvent FastSerialization. The test fixture `Fixtures/minimal-console.gcdump` was captured with `dotnet-gcdump` 9.0.661903 using the capture command above against a .NET 10 console compiled from this source. Capture after it prints `ready` and send a newline to exit after capture.

```csharp
using System;

sealed class FixtureOwner
{
    static readonly object[] Items = { new string('x', 8), new byte[4096], new byte[1024] };

    static void Main()
    {
        var items = Items;
        Console.WriteLine("ready");
        Console.ReadLine();
        GC.KeepAlive(items);
    }
}
```
