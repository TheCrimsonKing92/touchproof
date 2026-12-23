using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal enum OwnerConsoleAcceptanceOccupantKind { MainVerification, Train, Goal }

internal sealed record OwnerConsoleAcceptanceOccupant(
    OwnerConsoleAcceptanceOccupantKind Kind, string Identity, string Prefix, int MemberCount,
    int? ElapsedMinutes, OwnerConsoleGateProgress? Progress, OwnerConsoleGateProgress? LaneProgress = null)
{
    internal string MemberSummary => Kind == OwnerConsoleAcceptanceOccupantKind.Train && MemberCount > 1
        ? $"{Prefix}+{MemberCount - 1}" : Prefix;

    internal string Name => Kind switch
    {
        OwnerConsoleAcceptanceOccupantKind.MainVerification => "main verification",
        OwnerConsoleAcceptanceOccupantKind.Train => "train",
        _ => "goal"
    };

    internal string Header => $"{Name} {MemberSummary}" + (ElapsedMinutes is { } age ? $" {age}m" : "");

    internal string Blocker => Kind switch
    {
        OwnerConsoleAcceptanceOccupantKind.MainVerification => Name,
        OwnerConsoleAcceptanceOccupantKind.Train => $"{Name} {MemberSummary} ({MemberCount} members)",
        _ => Prefix
    };

    internal string Behind => "behind " + Blocker + (ElapsedMinutes is { } age ? $", {age}m in" : "");
}

internal static class OwnerConsoleAcceptanceOccupants
{
    private static readonly string MainVerificationPrefix = MainFullVerificationRunner.RunId("");
    private static readonly string TrainPrefix = ConductorDriver.TrainGateRunIdentity([]);

    internal static IReadOnlyList<OwnerConsoleAcceptanceOccupant> Capture(OwnerConsoleGateProgress gate, DateTimeOffset now,
        Func<GateLoadContextProbe.LiveGateOccupant, DateTimeOffset?>? startedAt = null,
        Func<GateLoadContextProbe.LiveGateOccupant, string, DateTimeOffset?, OwnerConsoleGateProgress?>? mainProgress = null)
    {
        startedAt ??= ReadStartedAt;
        var live = (gate.OtherLiveGates ?? []).Prepend(gate).Where(snapshot => snapshot.Live).ToArray();
        return GateLoadContextProbe.CaptureLiveGateOccupants()
            .Where(occupant => occupant.CountsForOwnProjectAcceptance)
            .DistinctBy(LiveAcceptanceOccupantKey.For, StringComparer.OrdinalIgnoreCase)
            .Select(occupant => Project(occupant, live, now, startedAt, mainProgress))
            .OrderBy(occupant => occupant.Kind)
            .ThenBy(occupant => occupant.Identity, StringComparer.Ordinal)
            .ToArray();
    }

    private static OwnerConsoleAcceptanceOccupant Project(GateLoadContextProbe.LiveGateOccupant occupant,
        IReadOnlyList<OwnerConsoleGateProgress> live, DateTimeOffset now,
        Func<GateLoadContextProbe.LiveGateOccupant, DateTimeOffset?> startedAt,
        Func<GateLoadContextProbe.LiveGateOccupant, string, DateTimeOffset?, OwnerConsoleGateProgress?>? mainProgress)
    {
        var identity = LiveAcceptanceOccupantKey.For(occupant);
        var runId = occupant.RunId?.Trim() ?? "";
        var start = startedAt(occupant);
        if (runId.StartsWith(MainVerificationPrefix, StringComparison.Ordinal))
        {
            var commit = runId[MainVerificationPrefix.Length..];
            var commitPrefix = OwnerConsoleGateProgress.Prefix(commit.Length > 0 ? commit : runId);
            var lanes = mainProgress?.Invoke(occupant, commitPrefix, start);
            return new(OwnerConsoleAcceptanceOccupantKind.MainVerification, identity,
                commitPrefix, 0, Minutes(now, start ?? lanes?.StartedAt), null, LaneProgress: lanes);
        }

        var train = runId.StartsWith(TrainPrefix, StringComparison.Ordinal);
        var members = train ? runId[TrainPrefix.Length..].Split('+', StringSplitOptions.RemoveEmptyEntries) : runId.Split(':');
        var grouped = train || members.Length > 1;
        var goalId = occupant.GoalId?.Trim();
        var progress = live.FirstOrDefault(snapshot => MatchesRun(snapshot, runId)) ??
            live.FirstOrDefault(snapshot => grouped
                ? snapshot.Members.Count == members.Length && members.All(id =>
                    snapshot.Members.Any(member => OwnerConsoleGateProgress.MemberMatches(member.Id, id)))
                : !string.IsNullOrEmpty(goalId) && snapshot.Members.Any(member =>
                    OwnerConsoleGateProgress.MemberMatches(member.Id, goalId)));
        var prefix = grouped ? members.FirstOrDefault() : goalId;
        if (string.IsNullOrEmpty(prefix)) prefix = runId.Length > 0 ? runId : identity;
        return new(grouped ? OwnerConsoleAcceptanceOccupantKind.Train : OwnerConsoleAcceptanceOccupantKind.Goal,
            identity, OwnerConsoleGateProgress.Prefix(prefix), grouped ? members.Length : 1,
            Minutes(now, start ?? progress?.StartedAt), progress);
    }

    private static bool MatchesRun(OwnerConsoleGateProgress snapshot, string runId) => runId.Length > 0 &&
        (string.Equals(snapshot.ExecutionId, runId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(snapshot.TrainIdentity, runId, StringComparison.OrdinalIgnoreCase));

    private static DateTimeOffset? ReadStartedAt(GateLoadContextProbe.LiveGateOccupant occupant)
    {
        var heartbeat = GateHeartbeatArtifacts.TryReadSnapshot(occupant.SourcePath);
        return heartbeat is not null && heartbeat.ProcessId == occupant.ProcessId &&
            heartbeat.GoalId == occupant.GoalId && heartbeat.RunId == occupant.RunId
            ? heartbeat.StartedAt : null;
    }

    private static int? Minutes(DateTimeOffset now, DateTimeOffset? start) =>
        start is { } value ? (int)OwnerConsoleGateProgress.Nonnegative(now - value).TotalMinutes : null;
}
