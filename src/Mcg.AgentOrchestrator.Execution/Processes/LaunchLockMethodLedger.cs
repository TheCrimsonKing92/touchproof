using System.Collections.Concurrent;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class LaunchLockMethodLedger
{
    private readonly ConcurrentDictionary<(string Class, string Method), Counters> rows = new();

    internal Counters For(string name, string method) => rows.GetOrAdd((name, method), static _ => new());

    internal sealed class Counters
    {
        private long launches, gitLaunches, cpuTicks, kernelMs, pending, incomplete;

        internal long Launches => Interlocked.Read(ref launches);

        internal void RecordLaunch(bool git)
        {
            Interlocked.Increment(ref launches);
            if (git) Interlocked.Increment(ref gitLaunches);
        }

        internal void BeginChild() => Interlocked.Increment(ref pending);

        internal void CompleteChild(TimeSpan? cpu, long? kernelMilliseconds)
        {
            if (cpu.HasValue) Interlocked.Add(ref cpuTicks, cpu.Value.Ticks);
            if (kernelMilliseconds.HasValue) Interlocked.Add(ref kernelMs, kernelMilliseconds.Value);
            if (cpu is null || kernelMilliseconds is null) Interlocked.Increment(ref incomplete);
            Interlocked.Decrement(ref pending);
        }

        internal string Format(int pid, string name, string method, long count) =>
            FormattableString.Invariant(
                $"LAUNCH_LOCK_BY_METHOD pid={pid} class={LaunchLockTelemetry.FormatKey(name)} method={LaunchLockTelemetry.FormatKey(method)} launches={count} git_launches={Interlocked.Read(ref gitLaunches)} child_cpu_ms={Interlocked.Read(ref cpuTicks) / (decimal)TimeSpan.TicksPerMillisecond:F3} child_kernel_ms={Interlocked.Read(ref kernelMs):F3} child_incomplete={Interlocked.Read(ref incomplete)} child_pending={Interlocked.Read(ref pending)}");
    }

    internal IEnumerable<string> Format(int processId, int maxRows)
    {
        var ranked = rows.Select(pair => (pair.Key, pair.Value, pair.Value.Launches))
            .OrderByDescending(row => row.Launches)
            .ThenBy(row => row.Key.Class, StringComparer.Ordinal)
            .ThenBy(row => row.Key.Method, StringComparer.Ordinal).ToArray();
        var reported = Math.Min(maxRows, ranked.Length);
        foreach (var row in ranked.Take(reported))
            yield return row.Value.Format(processId, row.Key.Class, row.Key.Method, row.Launches);
        yield return FormattableString.Invariant(
            $"LAUNCH_LOCK_METHOD_SUMMARY pid={processId} methods={ranked.Length} reported={reported} omitted={ranked.Length - reported}");
    }
}
