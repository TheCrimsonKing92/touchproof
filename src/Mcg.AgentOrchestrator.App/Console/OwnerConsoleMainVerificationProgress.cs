using System.Globalization;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.OwnerConsole.OwnerConsoleGateProgress;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed class OwnerConsoleMainVerificationProgress(string manifestPath, string? operatorAttemptDirectory,
    Func<string, IEnumerable<string>> enumerateHeartbeats)
{
    private static readonly Regex AttemptId = new(
        @"\Aoperator-gate-[0-9]{17}-[0-9a-f]{32}(?=\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly Lazy<string> _directory = new(() => operatorAttemptDirectory ?? Path.Combine(
        AcceptanceOwnerResultsRoot.ResolveOwnerResultsRootForCandidate(
            Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(manifestPath)))!),
        ".orchestrator", GoalAcceptanceVerifier.OwnerResultsAttemptRoot("gate"), "operator"));
    private readonly object _gate = new();
    private Dictionary<string, OwnerConsoleStampedFileCache<GateHeartbeatSnapshot?>> _heartbeats = new(StringComparer.Ordinal);

    internal OwnerConsoleGateProgress? Build(GateLoadContextProbe.LiveGateOccupant occupant, string commitPrefix,
        DateTimeOffset? start, DateTimeOffset now, IReadOnlyList<OwnerConsoleGateManifestLane> manifest,
        IReadOnlyList<OwnerConsoleGateDuration> history, Func<string, string, AcceptanceGateLanePlan?> readPlan,
        OwnerConsoleGateCapacity capacity, int executorSlots)
    {
        try
        {
            var (attempt, beats) = ReadAttempt(occupant);
            if (beats.Length == 0) return null;
            var planPath = OwnerConsoleGateLanePlanReader.ArtifactPath(beats[0].Path, attempt);
            // The artifact name uses the results prefix. The producer stamps the plan with the execution run ID.
            var plan = planPath is null ? null : readPlan(planPath, beats[0].Snapshot.RunId!);
            var rows = LaneRows(beats, manifest, history, plan, now);
            var gate = new Gate([], start ?? beats.Min(beat => beat.Snapshot.StartedAt)) { ExecutionId = attempt };
            var (counted, done, remaining, elapsed, fraction, etaAvailable, overrunSeconds) =
                OwnerConsoleGateProgressCalculation.Estimate(rows, Math.Max(1, capacity.LocalBudget), executorSlots, plan, now, gate);
            return new(true, "main verification " + commitPrefix, [], gate.Start, elapsed, rows, fraction,
                (int)remaining, done.Length, counted.Length, Capacity: capacity, LanePlanAvailable: plan is not null,
                EtaAvailable: etaAvailable, OverrunSeconds: overrunSeconds);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private (string Attempt, Beat[] Beats) ReadAttempt(GateLoadContextProbe.LiveGateOccupant occupant)
    {
        lock (_gate)
        {
            var cached = _heartbeats;
            _heartbeats = new(StringComparer.Ordinal);
            var attempts = enumerateHeartbeats(_directory.Value)
                .Select(path => (Path: path, Attempt: AttemptId.Match(Path.GetFileName(path)).Value))
                .Where(file => file.Attempt.Length > 0)
                .GroupBy(file => file.Attempt, StringComparer.Ordinal)
                .OrderByDescending(group => group.Key, StringComparer.Ordinal);
            // The mirror name binds the live occupant to its primary heartbeat, even on a retry of the same commit.
            var mirrorName = Path.GetFileName(occupant.SourcePath);
            var storage = DotnetBuildEnvironmentManager.CaptureStorageRoot();
            var candidates = string.IsNullOrEmpty(mirrorName) ? attempts.Take(3) :
                attempts.Where(group => group.Any(file =>
                    string.Equals(file.Path, occupant.SourcePath, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(GateHeartbeatArtifacts.GetRunScopedStableSlotPath(
                        occupant.SlotIndex, file.Path, storage)), mirrorName, StringComparison.OrdinalIgnoreCase))).Take(1);
            foreach (var attempt in candidates)
            {
                var beats = attempt.Select(file => ReadBeat(file.Path, cached))
                    .OfType<Beat>().Where(beat => beat.Snapshot.RunId == occupant.RunId).ToArray();
                if (beats.Length > 0) return (attempt.Key, beats);
            }
            return ("", []);
        }
    }

    private Beat? ReadBeat(string path, Dictionary<string, OwnerConsoleStampedFileCache<GateHeartbeatSnapshot?>> cached)
    {
        try
        {
            var entry = cached.GetValueOrDefault(path) ?? new(path, GateHeartbeatArtifacts.TryReadSnapshot);
            if (entry.Get() is not { } snapshot || string.IsNullOrWhiteSpace(snapshot.CurrentTarget) ||
                snapshot.StartedAt == default || snapshot.LastObservedAt < snapshot.StartedAt ||
                snapshot.State is not ("running" or "completed" or "timed-out" or "failed")) return null;
            _heartbeats[path] = entry;
            return new(path, snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static OwnerConsoleGateLane[] LaneRows(Beat[] beats, IReadOnlyList<OwnerConsoleGateManifestLane> manifest,
        IReadOnlyList<OwnerConsoleGateDuration> history, AcceptanceGateLanePlan? plan, DateTimeOffset now)
    {
        var skipped = plan?.Skipped.ToDictionary(row => row.Name, row => row.Reason, StringComparer.Ordinal);
        var scheduled = plan?.Scheduled ?? [];
        var inventory = scheduled.Concat(plan?.Skipped.Select(row => row.Name) ?? []);
        var resolver = new OwnerConsoleGateLaneResolver(plan is null ? manifest :
            inventory.Select(name => new OwnerConsoleGateManifestLane(name, 0)).ToArray());
        var samples = history.Where(item => double.IsFinite(item.DurationSeconds) && item.DurationSeconds > 0)
            .GroupBy(item => resolver.Resolve(item.LaneName), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(item => item.RecordedAt)
                .Take(10).Select(item => item.DurationSeconds).Order().ToArray(), StringComparer.Ordinal);
        var observed = beats.OrderBy(beat => beat.Snapshot.LastObservedAt).ThenBy(beat => beat.Path, StringComparer.Ordinal)
            .ToLookup(beat => resolver.Resolve(beat.Snapshot.CurrentTarget), StringComparer.Ordinal);
        var observations = observed.SelectMany(group => group.Select((beat, index) => (group.Key, Item: Observe(beat, index))))
            .ToLookup(item => item.Key, item => item.Item, StringComparer.Ordinal);
        var remote = Array.Empty<Observation>().ToLookup(item => item.Event.EventKind, StringComparer.Ordinal);
        var quiet = observed.ToDictionary(group => group.Key,
            group => Nonnegative(now - group.Last().Snapshot.LastProgressAt).TotalSeconds, StringComparer.Ordinal);
        return inventory.Concat(observed.Select(group => group.Key)).Distinct(StringComparer.Ordinal).Select(name =>
        {
            var row = OwnerConsoleGateLaneRowBuilder.Row(name, manifest, samples, skipped, observations, remote, plan, now, quiet);
            return row is { State: OwnerConsoleGateLaneState.Planned, IsScheduled: true }
                ? row with { State = OwnerConsoleGateLaneState.Queued } : row;
        }).ToArray();
    }

    private static Observation Observe(Beat beat, int order)
    {
        var snapshot = beat.Snapshot;
        var running = snapshot.State == "running";
        return new(new OwnerConductEvent(snapshot.LastObservedAt, "gate-progress", snapshot.GoalId, ""), new()
        {
            ["phase"] = running ? "verification-check" : "check-complete",
            ["outcome"] = snapshot.State switch
            {
                "completed" when snapshot.ExitCode == 0 => "passed",
                "failed" or "timed-out" => "failed",
                "completed" when snapshot.ExitCode is not null => "failed",
                _ => "unknown"
            },
            ["target"] = snapshot.CurrentTarget,
            ["heartbeat"] = beat.Path,
            ["elapsed_ms"] = (snapshot.LastObservedAt - snapshot.StartedAt).TotalMilliseconds.ToString(CultureInfo.InvariantCulture)
        }, order);
    }

    private sealed record Beat(string Path, GateHeartbeatSnapshot Snapshot);
}
