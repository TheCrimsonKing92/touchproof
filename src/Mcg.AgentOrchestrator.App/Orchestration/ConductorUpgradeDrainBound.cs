using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorUpgradeDrainBound
{
    internal enum Source { Measured, Default, Override }
    internal readonly record struct Selection(TimeSpan Bound, Source Source);

    // Require twenty usable samples from each history before taking its nearest-rank p95.
    internal const int MinimumSamples = 20;
    internal static readonly TimeSpan Ceiling = TimeSpan.FromMinutes(30);
    private static readonly JsonSerializerOptions LedgerJsonOptions = new(JsonSerializerDefaults.Web);

    internal static Selection Select(TimeSpan? capOverride, IEnumerable<TimeSpan> rounds, IEnumerable<TimeSpan> gates)
    {
        if (capOverride is { } explicitBound)
            return new(explicitBound, Source.Override);

        var roundP95 = Percentile95(rounds);
        var gateP95 = Percentile95(gates);
        var floor = ConductorBatchLoop.DefaultRelaunchDrainCap;
        if (roundP95 is not { } round || gateP95 is not { } gate)
            return new(floor, Source.Default);

        return new(TimeSpan.FromTicks(Math.Clamp(Math.Max(round.Ticks, gate.Ticks), floor.Ticks, Ceiling.Ticks)), Source.Measured);
    }

    internal static Selection Resolve(TimeSpan? capOverride, AgentOrchestratorKernel kernel, Func<IReadOnlyList<TimeSpan>> readGates)
    {
        if (capOverride.HasValue)
            return Select(capOverride, [], []);

        try
        {
            return Select(null, ReadFinishedRoundDurations(kernel), readGates());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            return new(ConductorBatchLoop.DefaultRelaunchDrainCap, Source.Default);
        }
    }

    private static TimeSpan? Percentile95(IEnumerable<TimeSpan> durations)
    {
        var sorted = durations.Where(duration => duration >= TimeSpan.Zero).Order().ToArray();
        return sorted.Length >= MinimumSamples ? sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1] : null;
    }

    private static IEnumerable<TimeSpan> ReadFinishedRoundDurations(AgentOrchestratorKernel kernel)
    {
        // The kernel retains one process record per task, from its most recent dispatched round.
        foreach (var task in kernel.Goals.SelectMany(goal => goal.Tasks))
        {
            if (task.LastProcess is { CompletedAt: { } finished } process && process.StartedAt != default)
                yield return finished - process.StartedAt;
        }
    }

    internal static IReadOnlyList<TimeSpan> ReadGateDurations(string? executionDirectory) => executionDirectory is null
        ? []
        : ReadGateDurationSamples(SharedJsonlFile.ReadLines(GateLaneTimeLedger.ResolveStorePath(executionDirectory)));

    internal static IReadOnlyList<TimeSpan> ReadGateDurationSamples(IEnumerable<string> lines)
    {
        var attempts = new Dictionary<string, GateAttemptSample>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var row = ParseGateAttempt(line);
            if (row?.Outcome is not ("completed" or "failed" or "cancelled" or "faulted") ||
                string.IsNullOrWhiteSpace(row.GateAttemptId))
                continue;

            if (!attempts.TryGetValue(row.GateAttemptId, out var previous) || row.ObservedAt >= previous.ObservedAt)
                attempts[row.GateAttemptId] = row;
        }

        var durations = new List<TimeSpan>(attempts.Count);
        foreach (var attempt in attempts.Values)
        {
            // The nullable projection distinguishes a missing total from an actual zero.
            if (attempt.TotalMs is { } milliseconds)
            {
                var ticks = milliseconds * TimeSpan.TicksPerMillisecond;
                if (ticks >= 0 && ticks < (double)long.MaxValue)
                    durations.Add(TimeSpan.FromTicks((long)ticks));
            }
        }
        return durations;
    }

    private static GateAttemptSample? ParseGateAttempt(string line)
    {
        try { return JsonSerializer.Deserialize<GateAttemptSample>(line, LedgerJsonOptions); }
        catch (JsonException) { return null; }
    }

    private sealed record GateAttemptSample(DateTimeOffset ObservedAt, string? GateAttemptId, string? Outcome, double? TotalMs);
}

internal sealed class ConductorUpgradeDrainEpisode(ConductorUpgradeDrainMachine machine, ConductorUpgradeDrainBound.Source boundSource)
{
    internal ConductorUpgradeDrainMachine Machine { get; } = machine;
    internal ConductorUpgradeDrainMachine.State Current => Machine.Current;

    internal string DescribeTransition(ConductorUpgradeDrainMachine.Transition transition, int namedGates)
    {
        var admitting = transition.To == ConductorUpgradeDrainMachine.State.UpgradePending ? "true" : "false";
        var line = FormattableString.Invariant(
            $"{ConductProgressEventClassifier.UpgradeDrainEvent} state={transition.To} from={transition.From?.ToString() ?? "none"} goal={Machine.GoalId} tick={transition.Tick} elapsedSeconds={transition.Elapsed.TotalSeconds:0.###} boundSeconds={Machine.Bound.TotalSeconds:0.###} boundSource={boundSource.ToString().ToLowerInvariant()} admitting={admitting}");
        if (transition.From is not null)
            line += $" active={transition.ActiveDispatches} liveGates={transition.LiveGates}";
        if (transition.To == ConductorUpgradeDrainMachine.State.Escalated)
        {
            var work = transition.Outstanding.Select(item =>
                FormattableString.Invariant($"{item.Kind}:{item.GoalId}:{item.TaskNumber?.ToString(CultureInfo.InvariantCulture) ?? "none"}") +
                (item.GateAttemptId is { } attempt ? $":{attempt}" : ""));
            var unnamedDispatches = Math.Max(0, transition.ActiveDispatches - transition.Outstanding.Count(item => item.Kind == "dispatch"));
            var unnamedGates = Math.Max(0, transition.LiveGates - namedGates);
            line += $" running={string.Join(',', work)} unnamedDispatches={unnamedDispatches} unnamedGates={unnamedGates}";
        }
        return line;
    }
}
