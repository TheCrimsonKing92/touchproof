using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum LaunchLockEntryPoint
{
    AcquireConsoleForChildSpawn,
    AcquireSuppressedChildSpawn,
    AcquireErrorModeForChildSpawn,
    Start,
    GitCli
}

internal readonly record struct LaunchLockSample(long WaitTicks, long HoldTicks, long CreateTicks);

internal sealed record LaunchLockSnapshot(
    long Launches,
    long WaitTicksTotal,
    long WaitP50Ticks,
    long WaitP95Ticks,
    long WaitMaxTicks,
    long HoldTicksTotal,
    long HoldP50Ticks,
    long HoldP95Ticks,
    long HoldMaxTicks,
    long CreateTicksTotal,
    long[] ByEntry);

internal sealed class LaunchLockCounters
{
    // Bucket zero is zero duration; subsequent buckets cover powers of two microseconds.
    private const int BucketCount = 48;
    private readonly long[] waitBuckets = new long[BucketCount];
    private readonly long[] holdBuckets = new long[BucketCount];
    private readonly long[] byEntry = new long[Enum.GetValues<LaunchLockEntryPoint>().Length];
    private long launches;
    private long waitTicksTotal;
    private long waitMaxTicks;
    private long holdTicksTotal;
    private long holdMaxTicks;
    private long createTicksTotal;

    internal void Record(LaunchLockEntryPoint entry, long waitTicks, long holdTicks, long createTicks)
    {
        waitTicks = Math.Max(0, waitTicks);
        holdTicks = Math.Max(0, holdTicks);
        createTicks = Math.Max(0, createTicks);
        Interlocked.Increment(ref waitBuckets[BucketFor(waitTicks)]);
        Interlocked.Increment(ref holdBuckets[BucketFor(holdTicks)]);
        Interlocked.Add(ref waitTicksTotal, waitTicks);
        Interlocked.Add(ref holdTicksTotal, holdTicks);
        Interlocked.Add(ref createTicksTotal, createTicks);
        UpdateMax(ref waitMaxTicks, waitTicks);
        UpdateMax(ref holdMaxTicks, holdTicks);
        Interlocked.Increment(ref byEntry[(int)entry]);
        Interlocked.Increment(ref launches);
    }

    internal LaunchLockSnapshot Snapshot()
    {
        var count = Interlocked.Read(ref launches);
        var entryCounts = new long[byEntry.Length];
        for (var i = 0; i < entryCounts.Length; i++)
        {
            entryCounts[i] = Interlocked.Read(ref byEntry[i]);
        }
        var waitMax = Interlocked.Read(ref waitMaxTicks);
        var holdMax = Interlocked.Read(ref holdMaxTicks);
        return new LaunchLockSnapshot(
            count,
            Interlocked.Read(ref waitTicksTotal),
            Math.Min(Percentile(waitBuckets, count, 50), waitMax),
            Math.Min(Percentile(waitBuckets, count, 95), waitMax),
            waitMax,
            Interlocked.Read(ref holdTicksTotal),
            Math.Min(Percentile(holdBuckets, count, 50), holdMax),
            Math.Min(Percentile(holdBuckets, count, 95), holdMax),
            holdMax,
            Interlocked.Read(ref createTicksTotal),
            entryCounts);
    }

    private static int BucketFor(long ticks)
    {
        if (ticks == 0) return 0;
        var microseconds = (long)Math.Ceiling(ticks * 1_000_000.0 / Stopwatch.Frequency);
        var bucket = 1;
        while (microseconds > 1 && bucket < BucketCount - 1)
        {
            microseconds = (microseconds + 1) / 2;
            bucket++;
        }
        return bucket;
    }

    private static long Percentile(long[] buckets, long count, int percentile)
    {
        if (count == 0) return 0;
        var rank = (long)Math.Ceiling(count * percentile / 100.0);
        long cumulative = 0;
        for (var bucket = 0; bucket < buckets.Length; bucket++)
        {
            cumulative += Interlocked.Read(ref buckets[bucket]);
            if (cumulative >= rank)
            {
                if (bucket == 0) return 0;
                var upperMicroseconds = 1L << Math.Min(bucket - 1, 46);
                return (long)Math.Ceiling(upperMicroseconds * Stopwatch.Frequency / 1_000_000.0);
            }
        }
        return 0;
    }

    internal static void UpdateMax(ref long target, long value)
    {
        var current = Interlocked.Read(ref target);
        while (value > current)
        {
            var previous = Interlocked.CompareExchange(ref target, value, current);
            if (previous == current) return;
            current = previous;
        }
    }
}

internal sealed record LaunchLockClassSnapshot(
    string Key, long Launches, long CreateTicksTotal, long[] ByEntry, long WaitTicksTotal = 0, long WaitMaxTicks = 0);

// Optional process-lifetime attribution. Tests use private instances rather than changing the live provider.
internal sealed class LaunchLockAttribution
{
    private Func<string?>? provider;
    private Func<string?>? methodProvider;
    internal LaunchLockMethodLedger Methods { get; } = new();
    internal bool HasMethodProvider => Volatile.Read(ref methodProvider) is not null;

    internal void SetMethodProvider(Func<string?>? value) => Volatile.Write(ref methodProvider, value);

    internal string CaptureMethod()
    {
        try
        {
            var method = Volatile.Read(ref methodProvider)?.Invoke();
            if (!string.IsNullOrWhiteSpace(method)) return method;
        }
        catch { /* Attribution is best effort. */ }
        return "unattributed";
    }
    private readonly ConcurrentDictionary<string, ClassCounters> counters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Site, string Reason), long> scannerDeclines = new();
    private readonly Func<LaunchLockEntryPoint, LaunchLockSite> captureSite;

    internal LaunchLockAttribution(Func<LaunchLockEntryPoint, LaunchLockSite>? captureSite = null) =>
        this.captureSite = captureSite ?? LaunchLockSiteCapture.Capture;

    internal bool IsActive => Volatile.Read(ref provider) is not null;

    internal void SetProvider(Func<string?>? value) => Volatile.Write(ref provider, value);

    internal void RecordScannerDecline(string site, string reason)
    {
        if (IsActive)
            scannerDeclines.AddOrUpdate((site, reason), 1, static (_, count) => count + 1);
    }

    internal IEnumerable<string> FormatScannerDeclines(int processId)
    {
        foreach (var row in scannerDeclines.OrderByDescending(pair => pair.Value)
                     .ThenBy(pair => pair.Key.Site, StringComparer.Ordinal)
                     .ThenBy(pair => pair.Key.Reason, StringComparer.Ordinal))
            yield return FormattableString.Invariant(
                $"{LaunchLockTelemetry.ScannerDeclineMarker} pid={processId} site={LaunchLockTelemetry.FormatKey(row.Key.Site)} reason={LaunchLockTelemetry.FormatKey(row.Key.Reason)} declines={row.Value}");
    }

    internal string? CaptureCpuClass()
    {
        try { return Volatile.Read(ref provider)?.Invoke(); }
        catch { return null; }
    }

    internal void Record(LaunchLockEntryPoint entry, long createTicks)
        => RecordCore(entry, createTicks, 0, capture: false);

    internal void RecordWithSite(LaunchLockEntryPoint entry, long createTicks, long waitTicks)
        => RecordCore(entry, createTicks, waitTicks, capture: true);

    internal void Record(LaunchLockEntryPoint entry, long createTicks, LaunchLockSite site)
        => RecordCore(entry, createTicks, 0, capture: false, site);

    private long noProvider;
    internal long NoProviderLaunches => Interlocked.Read(ref noProvider);

    private void RecordCore(LaunchLockEntryPoint entry, long createTicks, long waitTicks, bool capture, LaunchLockSite? site = null)
    {
        var currentProvider = Volatile.Read(ref provider);
        if (currentProvider is null)
        {
            Interlocked.Increment(ref noProvider);
            return;
        }
        string? key;
        try { key = currentProvider(); }
        catch { return; } // Diagnostics must never prevent a process launch.
        if (key is null) return;
        var current = counters.GetOrAdd(key, static _ => new ClassCounters());
        current.Record(entry, createTicks, waitTicks);
        current.Images.RecordCurrent();
        if (capture)
        {
            try { site = captureSite(entry); }
            catch { site = new("Unknown.Unknown", "-"); }
        }
        if (site is { } captured) current.RecordSite(captured);
        try { Methods.For(key, CaptureMethod()).RecordLaunch(site is { Git: not "-" }); }
        catch { /* Diagnostics must never prevent a launch. */ }
    }

    internal IReadOnlyList<LaunchLockClassSnapshot> Snapshot() =>
        counters.Select(pair => pair.Value.Snapshot(pair.Key)).ToArray();

    internal IReadOnlyList<LaunchLockSiteSnapshot> SiteSnapshot() =>
        counters.SelectMany(pair => pair.Value.SiteSnapshot(pair.Key)).ToArray();

    internal IReadOnlyList<LaunchLockSiteSnapshot> ShapeSnapshot() =>
        counters.SelectMany(pair => pair.Value.ShapeSnapshot(pair.Key)).ToArray();

    internal IReadOnlyDictionary<string, long[]> ImageSnapshot() =>
        counters.ToDictionary(pair => pair.Key, pair => pair.Value.Images.Snapshot(), StringComparer.Ordinal);

    private sealed class ClassCounters
    {
        internal LaunchLockImageCounters Images { get; } = new();
        private readonly long[] byEntry = new long[Enum.GetValues<LaunchLockEntryPoint>().Length];
        private long launches;
        private long createTicksTotal;
        private long waitTicksTotal;
        private long waitMaxTicks;
        private readonly ConcurrentDictionary<LaunchLockSite, long> sites = new();

        internal void RecordSite(LaunchLockSite site) => sites.AddOrUpdate(site, 1, static (_, count) => count + 1);

        internal IEnumerable<LaunchLockSiteSnapshot> SiteSnapshot(string key) =>
            sites.GroupBy(pair => new LaunchLockSite(pair.Key.Site, pair.Key.Git))
                .Select(group => new LaunchLockSiteSnapshot(key, group.Key, group.Sum(pair => pair.Value)));

        internal IEnumerable<LaunchLockSiteSnapshot> ShapeSnapshot(string key) =>
            sites.Select(pair => new LaunchLockSiteSnapshot(key, pair.Key, pair.Value));

        internal void Record(LaunchLockEntryPoint entry, long createTicks, long waitTicks)
        {
            waitTicks = Math.Max(0, waitTicks);
            Interlocked.Increment(ref byEntry[(int)entry]);
            Interlocked.Add(ref createTicksTotal, Math.Max(0, createTicks));
            Interlocked.Add(ref waitTicksTotal, waitTicks);
            LaunchLockCounters.UpdateMax(ref waitMaxTicks, waitTicks);
            Interlocked.Increment(ref launches);
        }

        internal LaunchLockClassSnapshot Snapshot(string key)
        {
            var entries = new long[byEntry.Length];
            for (var i = 0; i < entries.Length; i++) entries[i] = Interlocked.Read(ref byEntry[i]);
            return new(key, Interlocked.Read(ref launches), Interlocked.Read(ref createTicksTotal), entries,
                Interlocked.Read(ref waitTicksTotal), Interlocked.Read(ref waitMaxTicks));
        }
    }
}

internal static class LaunchLockTelemetry
{
    internal const int MaxMethodRows = 100;
    internal const string UnattributedMarker = "LAUNCH_LOCK_UNATTRIBUTED";
    internal const string ScannerDeclineMarker = "LAUNCH_LOCK_SCANNER_DECLINE";
    private static readonly AsyncLocal<Capture?> ActiveCapture = new();
    internal static LaunchLockCounters Process { get; } = new();
    internal static LaunchLockAttribution Attribution { get; } = new();

    internal static Capture BeginCapture()
    {
        var capture = new Capture(ActiveCapture.Value);
        ActiveCapture.Value = capture;
        return capture;
    }

    internal static void Record(LaunchLockEntryPoint entry, long waitTicks, long holdTicks, long createTicks = 0)
        => RecordInto(Process, Attribution, entry, waitTicks, holdTicks, createTicks);

    internal static void RecordInto(LaunchLockCounters process, LaunchLockAttribution attribution,
        LaunchLockEntryPoint entry, long waitTicks, long holdTicks, long createTicks = 0)
    {
        process.Record(entry, waitTicks, holdTicks, createTicks);
        attribution.RecordWithSite(entry, createTicks, waitTicks);
        var capture = ActiveCapture.Value;
        if (capture is not null)
        {
            capture.Counters.Record(entry, waitTicks, holdTicks, createTicks);
            capture.Samples.Enqueue(new LaunchLockSample(waitTicks, holdTicks, createTicks));
        }
    }

    internal static string FormatSummary(LaunchLockSnapshot snapshot, int processId)
    {
        var entries = Enum.GetValues<LaunchLockEntryPoint>();
        var byEntry = new StringBuilder();
        for (var i = 0; i < entries.Length; i++)
        {
            if (i > 0) byEntry.Append(',');
            byEntry.Append(entries[i]).Append(':').Append(snapshot.ByEntry[i].ToString(CultureInfo.InvariantCulture));
        }

        return $"LAUNCH_LOCK_SUMMARY pid={processId} launches={snapshot.Launches} " +
               $"wait_ms_total={Ms(snapshot.WaitTicksTotal)} wait_p50_ms={Ms(snapshot.WaitP50Ticks)} " +
               $"wait_p95_ms={Ms(snapshot.WaitP95Ticks)} wait_max_ms={Ms(snapshot.WaitMaxTicks)} " +
               $"hold_ms_total={Ms(snapshot.HoldTicksTotal)} hold_p50_ms={Ms(snapshot.HoldP50Ticks)} " +
               $"hold_p95_ms={Ms(snapshot.HoldP95Ticks)} hold_max_ms={Ms(snapshot.HoldMaxTicks)} " +
               $"create_ms_total={Ms(snapshot.CreateTicksTotal)} by_entry={byEntry}";
    }

    private static string Ms(long ticks) => (ticks * 1000.0 / Stopwatch.Frequency).ToString("F3", CultureInfo.InvariantCulture);

    internal static IEnumerable<string> FormatTeardownLines(
        LaunchLockSnapshot snapshot, LaunchLockAttribution? attribution, int processId)
    {
        yield return FormatSummary(snapshot, processId);
        if (attribution is not null)
        {
            var classes = attribution.Snapshot();
            var images = attribution.ImageSnapshot();
            foreach (var row in ReportedClasses(classes))
            {
                foreach (var line in FormatByClass([row], processId)) yield return line;
                yield return LaunchLockImageCounters.Format(row.Key, images[row.Key], processId);
            }
            var sites = attribution.SiteSnapshot();
            foreach (var line in LaunchLockSiteFormatter.FormatBySite(classes, sites, processId))
                yield return line;
            foreach (var line in LaunchLockSiteFormatter.FormatByShape(classes, attribution.ShapeSnapshot(), processId))
                yield return line;
            if (ReferenceEquals(attribution, Attribution) && attribution.IsActive)
            {
                LaunchLockChildCpuTracker.Live.FlushExited();
                foreach (var line in LaunchLockClassCpuLedger.Live.FormatCpuByClass(processId)) yield return line;
                foreach (var line in LaunchLockClassMemoryLedger.Live.FormatMemoryByClass(processId)) yield return line;
                yield return GitAncestryMemo.FormatSummary(processId);
                yield return FormatUnattributed(attribution, classes, sites, processId);
            }
            foreach (var line in attribution.FormatScannerDeclines(processId))
                yield return line;
            if (attribution.IsActive && attribution.HasMethodProvider)
                foreach (var line in attribution.Methods.Format(processId, MaxMethodRows))
                    yield return line;
        }
    }

    internal static string FormatUnattributed(LaunchLockAttribution attribution,
        IReadOnlyList<LaunchLockClassSnapshot> classes, IReadOnlyList<LaunchLockSiteSnapshot> sites, int processId)
    {
        var reported = ReportedClasses(classes).ToArray();
        var beyondClasses = classes.Sum(row => row.Launches) - reported.Sum(row => row.Launches);
        var byClass = sites.ToLookup(row => row.Key, StringComparer.Ordinal);
        // Ties at the site formatter's cutoff have equal counts regardless of site order.
        var beyondSites = reported.Sum(row => byClass[row.Key].OrderByDescending(site => site.Launches)
            .Skip(10).Sum(site => site.Launches));
        return FormattableString.Invariant(
            $"{UnattributedMarker} pid={processId} no_provider={attribution.NoProviderLaunches} beyond_top_classes={beyondClasses} beyond_top_sites={beyondSites}");
    }

    internal static IEnumerable<LaunchLockClassSnapshot> ReportedClasses(IReadOnlyList<LaunchLockClassSnapshot> snapshots) =>
        snapshots.OrderByDescending(row => row.Launches).ThenBy(row => row.Key, StringComparer.Ordinal).Take(50);

    internal static string FormatKey(string key) => key.Length == 0 ? "(none)" :
        new string(key.Select(character => char.IsWhiteSpace(character) ? '_' : character).ToArray());

    internal static IEnumerable<string> FormatByClass(IReadOnlyList<LaunchLockClassSnapshot> snapshots, int processId)
    {
        foreach (var snapshot in ReportedClasses(snapshots))
        {
            var key = FormatKey(snapshot.Key);
            var byEntry = string.Join(',', Enum.GetValues<LaunchLockEntryPoint>().Select((entry, index) =>
                $"{entry}:{snapshot.ByEntry[index].ToString(CultureInfo.InvariantCulture)}"));
            yield return FormattableString.Invariant(
                $"LAUNCH_LOCK_BY_CLASS pid={processId} class={key} launches={snapshot.Launches} create_ms_total={Ms(snapshot.CreateTicksTotal)} by_entry={byEntry} wait_ms_total={Ms(snapshot.WaitTicksTotal)} wait_max_ms={Ms(snapshot.WaitMaxTicks)}");
        }
    }

    internal sealed class Capture(Capture? previous) : IDisposable
    {
        internal LaunchLockCounters Counters { get; } = new();
        internal ConcurrentQueue<LaunchLockSample> Samples { get; } = new();
        internal LaunchLockSnapshot Snapshot() => Counters.Snapshot();

        public void Dispose() => ActiveCapture.Value = previous;
    }
}
