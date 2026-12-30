using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class GateStatusLiveAttemptDetail
{
    internal sealed record Row(string Kind, string Members, string AttemptId, string? Target,
        TimeSpan? Age, GateLiveness Verdict);

    internal sealed record Snapshot(IReadOnlyList<Row> Rows, IReadOnlyList<string> Notices)
    {
        internal static readonly Snapshot Empty = new([], []);
    }

    internal static Snapshot Read(string orchestratorDirectory, DateTimeOffset now,
        Func<int, bool>? isProcessAbsent = null)
    {
        var root = Path.Combine(orchestratorDirectory, "acceptance-gate-attempts");
        var groupedRoot = Path.Combine(orchestratorDirectory, "grouped-gate-attempts");
        var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
        var notices = new List<string>();
        isProcessAbsent ??= AcceptanceHolderIdentity.IsProcessAbsent;

        if (Directory.Exists(root))
        {
            var index = new LiveAcceptanceAttemptIndex(root);
            var snapshot = index.Read();
            if (snapshot is null || snapshot.Recovery is not null)
                notices.Add("source=index census=unavailable");
            else
            {
                if (!snapshot.Initialized)
                    notices.Add("source=index census=partial");
                foreach (var entry in snapshot.Entries)
                {
                    var path = index.GetMetadataPath(entry);
                    var attempt = ConductorParallelAcceptanceAttemptCoordinator.TryReadAttemptFile(path);
                    if (attempt is null)
                    {
                        // Publication can precede metadata. Only flag a file that still exists.
                        if (LiveAcceptanceAttemptIndex.ReadMetadataStamp(path) is not null)
                            notices.Add($"source=index census=partial reason=unreadable goal={entry.GoalId} attempt={entry.AttemptId}");
                        continue;
                    }
                    if (attempt.GoalId != entry.GoalId || attempt.AttemptId != entry.AttemptId)
                    {
                        notices.Add($"source=index census=partial reason=identity-mismatch goal={entry.GoalId} attempt={entry.AttemptId}");
                        continue;
                    }
                    if (attempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Running || attempt.ReconciledAt != null)
                        continue;

                    var lanes = ReadLanes(Path.GetDirectoryName(path)!, entry.AttemptId + ".*.gate-heartbeat.json",
                        attempt.StartedAt).Where(lane => lane.GoalId is null || lane.GoalId == entry.GoalId);
                    rows[attempt.MetadataPath] = Describe("goal", entry.GoalId, entry.AttemptId,
                        attempt.OwnerProcessId, lanes, attempt.HeartbeatPath);
                }
            }
        }

        try
        {
            foreach (var attempt in new ConductorGroupedGateAttemptCoordinator(groupedRoot).ReadAll())
            {
                if (attempt.Outcome != "Running" || attempt.ReconciledAt != null ||
                    attempt.Kind is not ("train" or "cohort") || attempt.Members is not { Count: > 0 })
                    continue;

                var members = attempt.Members.Select(member => member.GoalId).ToArray();
                var runId = attempt.Kind == "train"
                    ? ConductorDriver.TrainGateRunIdentity(members)
                    : ConductorDriver.CohortGateRunIdentity(members);
                // Grouped lanes use a generated file prefix. The run identity is shared across retries.
                var lanes = members.Where(id => !string.IsNullOrWhiteSpace(id) && id is not ("." or "..") &&
                        id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
                    .SelectMany(id => ReadLanes(Path.Combine(root, id), "*.gate-heartbeat.json", attempt.StartedAt))
                    .Where(lane => lane.RunId == runId);
                rows[attempt.MetadataPath] = Describe(attempt.Kind, string.Join(",", members),
                    attempt.AttemptId, attempt.OwnerProcessId, lanes, null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            notices.Add($"source=grouped census=unavailable reason={ex.GetType().Name}");
        }

        return new(rows.Values.OrderBy(row => row.Kind, StringComparer.Ordinal)
            .ThenBy(row => row.Members, StringComparer.Ordinal)
            .ThenBy(row => row.AttemptId, StringComparer.Ordinal).ToArray(), notices);

        Row Describe(string kind, string members, string id, int owner, IEnumerable<GateHeartbeatSnapshot> lanes,
            string? heartbeatPath)
        {
            var lane = lanes.Where(item => Valid(item, now))
                .OrderByDescending(item => item.LastProgressAt)
                .ThenBy(item => item.CurrentTarget, StringComparer.Ordinal).FirstOrDefault();
            if (lane is not null)
            {
                var age = now - lane.LastProgressAt;
                var verdict = GateLivenessVerdict.Classify(new GateHeartbeatStatus(
                    0, "", true, null, lane, now - lane.LastObservedAt, age), now);
                return new(kind, members, id, lane.CurrentTarget, age, verdict.Liveness);
            }

            if (heartbeatPath is not null && AttemptProgress(heartbeatPath, now) is { } progress)
            {
                var age = now - progress;
                return new(kind, members, id, null, age,
                    age > GateLivenessVerdict.SilenceBound ? GateLiveness.Stalled : GateLiveness.Running);
            }

            var absent = owner > 0 && isProcessAbsent(owner);
            return new(kind, members, id, null, null, absent ? GateLiveness.Stalled : GateLiveness.Running);
        }
    }

    // The coordinator writes state, whereas lane snapshots carry phase and target.
    private sealed record CoordinatorHeartbeat(string? State, DateTimeOffset LastProgressAt);

    private static DateTimeOffset? AttemptProgress(string path, DateTimeOffset now)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var beat = JsonSerializer.Deserialize<CoordinatorHeartbeat>(stream, JsonSerializerOptions.Web);
            if (beat is not null && string.Equals(beat.State, "running", StringComparison.OrdinalIgnoreCase) &&
                beat.LastProgressAt != default && beat.LastProgressAt <= now)
                return beat.LastProgressAt;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Fall through to the owner probe when a writer is replacing the file.
        }
        return null;
    }

    private static bool Valid(GateHeartbeatSnapshot heartbeat, DateTimeOffset now) =>
        string.Equals(heartbeat.State, "running", StringComparison.OrdinalIgnoreCase) &&
        heartbeat.LastProgressAt != default && heartbeat.LastProgressAt <= now;

    private static IReadOnlyList<GateHeartbeatSnapshot> ReadLanes(string folder, string pattern, DateTimeOffset startedAt)
    {
        var lanes = new List<GateHeartbeatSnapshot>();
        try
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles(pattern))
            {
                if (file.LastWriteTimeUtc >= startedAt.UtcDateTime &&
                    GateHeartbeatArtifacts.TryReadSnapshot(file.FullName) is { } lane)
                    lanes.Add(lane);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A member folder can disappear while the attempt is being reconciled.
        }
        return lanes;
    }
}
