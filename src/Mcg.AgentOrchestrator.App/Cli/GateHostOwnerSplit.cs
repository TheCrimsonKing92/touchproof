using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class GateHostOwnerSplit
{
    private static readonly (string Name, Func<HostAttributionMeters, decimal?> Read, string Source)[] Resources =
    [
        ("busyCores", value => value.BusyMillicores / 1000m, "measured: GetSystemTimes"),
        ("committedBytes", value => value.CommittedBytes, "measured: GetPerformanceInfo"),
        ("processesCreated", value => value.ProcessesCreated, "unavailable: no exact host-wide counter"),
        ("readBytes", value => value.ReadBytes, "measured: SystemPerformanceInformation"),
        ("writeBytes", value => value.WriteBytes, "measured: SystemPerformanceInformation")
    ];

    internal static IReadOnlyList<GateHostOwnerWindow> Build(IReadOnlyList<GateHostHeadroomReport.Gate> gates,
        IEnumerable<HostAttributionSample> samples)
    {
        var ordered = samples.OrderBy(sample => sample.ObservedAt).ToArray();
        var windows = new List<GateHostOwnerWindow>();
        var covered = new bool[ordered.Length];
        foreach (var gate in gates)
        {
            var rows = new List<HostAttributionSample>();
            if (gate is { ObservedAt: { } end, WallSeconds: { } wallSeconds })
            {
                var ticks = (long)Math.Round(wallSeconds * TimeSpan.TicksPerSecond);
                var start = end.ToUniversalTime().AddTicks(-Math.Min(end.UtcTicks, ticks));
                for (var i = LowerBound(ordered, start); i < ordered.Length && ordered[i].ObservedAt <= end; i++)
                {
                    covered[i] = true;
                    rows.Add(ordered[i]);
                }
                if (rows.Count == 0)
                    windows.Add(new(gate.AttemptId, "gate", start, end, Summarize(rows)));
                else
                    foreach (var group in rows.GroupBy(sample => sample.ConductorPid))
                        windows.Add(new(gate.AttemptId, "gate", start, end, Summarize(group.ToArray()), group.Key));
            }
            else
                windows.Add(new(gate.AttemptId, "gate", null, null, Summarize(rows)));
        }

        var pending = new Dictionary<int, List<HostAttributionSample>>();
        for (var i = 0; i < ordered.Length; i++)
        {
            var sample = ordered[i];
            var pid = sample.ConductorPid;
            if (covered[i] || sample.GateRunning)
            {
                if (pending.Remove(pid, out var completed))
                    AddNoGate(completed);
                continue;
            }

            if (!pending.TryGetValue(pid, out var window))
                pending.Add(pid, window = []);
            else if (sample.ObservedAt - window[^1].ObservedAt >= HostAttributionSampler.SamplePeriod * 2)
            {
                AddNoGate(window);
                pending[pid] = window = [];
            }
            window.Add(sample);
        }

        foreach (var window in pending.Values)
            AddNoGate(window);
        return windows;

        void AddNoGate(List<HostAttributionSample> rows)
        {
            var first = rows[0];
            windows.Add(new(FormattableString.Invariant($"no-gate-{first.ConductorPid}-{first.ObservedAt:O}"),
                "no-gate", first.ObservedAt, rows[^1].ObservedAt, Summarize(rows), first.ConductorPid));
        }
    }

    private static int LowerBound(HostAttributionSample[] samples, DateTimeOffset start)
    {
        var low = 0;
        var high = samples.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (samples[middle].ObservedAt < start)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    private static GateHostOwnerWindowSplit Summarize(IReadOnlyList<HostAttributionSample> samples)
    {
        if (samples.Count == 0)
            return new("unavailable");

        var owners = new Dictionary<string, Dictionary<string, GateHostOwnerCell>>(StringComparer.Ordinal);
        var largest = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var owner in HostAttributionSample.OwnerNames)
            owners.Add(owner, new(StringComparer.Ordinal));

        foreach (var (resource, read, source) in Resources)
        {
            decimal? largestPeak = null;
            string? largestOwner = null;
            foreach (var (owner, cells) in owners)
            {
                var values = samples.Select(sample => read(sample.Owners[owner]))
                    .Where(value => value.HasValue).Select(value => value.GetValueOrDefault()).Order().ToArray();
                var remainder = owner == HostAttributionSample.NonOrchestrator;
                if (values.Length == 0)
                {
                    cells.Add(resource, new("unavailable",
                        remainder && resource == "processesCreated" ? source : "unavailable: no sample values"));
                    continue;
                }

                var peak = values[^1];
                var p95 = values[(int)Math.Ceiling(0.95 * values.Length) - 1];
                cells.Add(resource, new(values.Length == samples.Count ? "available" : "partial",
                    remainder ? source : "measured: owner accounting", peak, p95));
                if (largestPeak is null || peak > largestPeak)
                {
                    largestPeak = peak;
                    largestOwner = owner;
                }
            }
            largest.Add(resource, largestOwner);
        }
        return new("available", samples.Count, owners, largest);
    }
}
