using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal static class OwnerConsoleStageDescriber
{
    internal const string OwnerQuestion = "question for you";

    internal static string Describe(Goal goal, OwnerConsoleBoardSortKey key, int? queuePosition, DateTimeOffset now,
        OwnerConsoleGateProgress? gate = null,
        Func<Goal, (string? Candidate, IReadOnlyList<GoalOperationJournalEntry> Attempts)?>? candidateGate = null) =>
        Describe(goal, key, queuePosition, now, gate, candidateGate, out _);

    internal static string Describe(Goal goal, OwnerConsoleBoardSortKey key, int? queuePosition, DateTimeOffset now,
        OwnerConsoleGateProgress? gate,
        Func<Goal, (string? Candidate, IReadOnlyList<GoalOperationJournalEntry> Attempts)?>? candidateGate,
        out string[]? dependencyIds)
    {
        dependencyIds = null;
        if (OwnerConsoleRoutingHold.Describe(goal, now) is { } routingHold) return routingHold;
        if (key.Rank is OwnerConsoleAttention.GateRunning or OwnerConsoleAttention.WaitingForGate &&
            OwnerConsoleGateEstimate.Resolve(gate, goal.Id.Value) is { } live)
        {
            if (live.ConcurrentRuns is { Count: > 1 } runs)
                return string.Join('\n', runs.Select(run => "in gate: " + OwnerConsoleGateFormatter.RunLine(run, shortIdentity: true)));
            if (!live.Live && live.Participation is not null) return "gate: " + live.Participation;
            var estimate = new OwnerConsoleGateEstimate(live);
            var reason = OwnerConsoleGateFormatter.ReasonSuffix(live);
            if (live.Failing) return OwnerConsoleGateBoardStatus.Failing(estimate.Tally) +
                (live.Selection is { } selection ? ", " + selection.Label : "") +
                $", {estimate.Count}, {estimate.Estimate}" + reason;
            var estimateSeparator = live.Selection is { Full: true } ? " " : ", ";
            return $"in gate: {OwnerConsoleGateFormatter.SelectionCountText(live, estimate)}{estimateSeparator}{estimate.Estimate}" + reason;
        }
        if (OwnerConsoleDeliveredForReviewText.For(goal) is { } delivered) return delivered;
        if (gate?.ForMember(goal.Id.Value) is null && !(goal.Status == GoalStatus.Verifying && gate is null))
        {
            var held = OwnerConsoleLandingBlockerText.Board(goal, now, queuePosition, out dependencyIds);
            if (dependencyIds is not null) return held!;
            if (goal.Status == GoalStatus.Verified && goal.LandingBlocker is not null)
            {
                try
                {
                    if (candidateGate?.Invoke(goal) is { } evidence &&
                        OwnerConsolePassedGateHold.Board(goal, now, evidence.Candidate, evidence.Attempts) is { } passed)
                        return passed;
                }
                catch { /* Unavailable acceptance evidence keeps the existing blocker phrase. */ }
            }
            if (held is not null)
            {
                if (goal.Status == GoalStatus.Verified &&
                    goal.LandingBlocker?.Kind == "untyped/" + nameof(ConductorHoldOwner.AcceptanceQueue) &&
                    GateOccupants(gate) is { } occupants)
                    return held + " " + occupants;

                return held;
            }
        }
        switch (key.Rank)
        {
            case OwnerConsoleAttention.NeedsYou: return OwnerQuestion;
            case OwnerConsoleAttention.Held:
                var blocker = goal.CurrentHold?.Blocker;
                var dependency = Regex.Match(blocker ?? "",
                    @"^(?:waiting on dependency\s+|dependency escalated:\s*|dependency-terminal-without-landing:\s*)([a-fA-F0-9]{8})");
                return dependency.Success ? "held: depends on " + dependency.Groups[1].Value :
                    "held: " + OwnerActivityText.WaitingOn(blocker);
            case OwnerConsoleAttention.GateRunning:
                if (gate is not null) return OwnerConsoleVerifyingGate.Stage(goal, gate, now);
                var started = OwnerConsoleBoardSortKey.LatestPolicy(goal)?.OccurredAt;
                return "gate running" + (started is null ? "" : $" {Math.Max(0, (int)(now - started.Value).TotalMinutes)}m");
            case OwnerConsoleAttention.WaitingForGate:
                if (gate is { Live: true, Members.Count: > 0 })
                    return $"queued for gate #{queuePosition}, behind {gate.Members[0].Id[..Math.Min(8, gate.Members[0].Id.Length)]}";
                return "waiting for gate" + (queuePosition is null ? "" : $" ({OwnerConsoleHoldPhrase.Ordinal(queuePosition.Value)} in queue)");
            case OwnerConsoleAttention.WorkerRunning:
                return Labelled(goal, OwnerConsoleBoardSortKey.RunningTask(goal)!.RequiredRole.ToString());
            case OwnerConsoleAttention.RecentTerminal:
                var reason = goal.Status == GoalStatus.Failed
                    ? goal.Timeline.Where(item => item.Kind == ProgressKind.TaskFailed).MaxBy(item => item.OccurredAt)?.Message
                    : null;
                reason ??= OwnerConsoleBoardSortKey.LatestPolicy(goal)?.Message;
                return OwnerConsoleStatusLabel.For(goal.Status) + ": " +
                    (OwnerHoldReason.FirstLine(reason) ?? "The reason was not recorded.");
            case OwnerConsoleAttention.Other: return Labelled(goal, OwnerConsoleGoalDetail.Stage(goal));
            default: throw new ArgumentOutOfRangeException(nameof(key), key.Rank, "Unknown board attention rank.");
        }
    }

    private static string? GateOccupants(OwnerConsoleGateProgress? gate)
    {
        if (gate is null) return null;

        var live = (gate.OtherLiveGates ?? []).Prepend(gate)
            .Where(snapshot => snapshot.Live)
            .Distinct<OwnerConsoleGateProgress>(ReferenceEqualityComparer.Instance);
        var occupants = string.Join("; ", live.Select(DescribeGateOccupant));
        return occupants.Length == 0 ? null : occupants;
    }

    private static string DescribeGateOccupant(OwnerConsoleGateProgress gate)
    {
        var count = gate.Members.Count;
        var occupant = count switch
        {
            0 => "gate",
            1 => OwnerConsoleGateProgress.Prefix(gate.Members[0].Id),
            _ => $"train {OwnerConsoleGateProgress.Prefix(gate.Members[0].Id)}+{count - 1} ({count} members)"
        };
        var elapsedMinutes = Math.Max(0, (int)gate.Elapsed.TotalMinutes);
        return $"behind {occupant}, {elapsedMinutes}m in, {OwnerConsoleGateFormatter.TimeText(gate)}";
    }

    internal static void ResolveDependencyStages(ImmutableArray<OwnerConsoleBoardRow>.Builder board,
        IReadOnlyCollection<Goal> loaded, Dictionary<string, string[]> dependencyWaits, DateTimeOffset now,
        OwnerConsoleGateProgress? gate,
        Func<Goal, (string? Candidate, IReadOnlyList<GoalOperationJournalEntry> Attempts)?>? candidateGate)
    {
        if (dependencyWaits.Count == 0) return;

        var goals = loaded.ToDictionary(goal => goal.Id.Value, StringComparer.Ordinal);
        var stages = board.GroupBy(row => row.GoalId, StringComparer.Ordinal)
            .ToDictionary(rows => rows.Key, rows => string.Join("; ", rows.Select(row => row.Stage)), StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < board.Count; index++)
        {
            var row = board[index];
            if (!dependencyWaits.ContainsKey(row.GoalId)) continue;
            var stage = Resolve(row.GoalId)!;
            board[index] = row with { Stage = stage, StageWithoutQuestion = stage };
        }

        string? Resolve(string id)
        {
            if (!goals.TryGetValue(id, out var goal)) return null;
            if (!stages.TryGetValue(id, out var stage))
            {
                stage = Describe(goal, OwnerConsoleBoardSortKey.For(goal), null, now, gate, candidateGate, out var ids)
                    .Replace("\n", "; ", StringComparison.Ordinal);
                stages.Add(id, stage);
                if (ids is not null) dependencyWaits.Add(id, ids);
            }
            if (!dependencyWaits.TryGetValue(id, out var dependencies)) return stage;
            if (!visiting.Add(id))
                return OwnerConsoleLandingBlockerText.UsableHoldReason(goal.LandingBlocker?.Detail) ??
                    OwnerConsoleLandingBlockerText.UsableHoldReason(goal.CurrentHold?.Blocker) ?? "held";

            var resolved = OwnerConsoleLandingBlockerText.DependencyWait(dependencies, Resolve);
            visiting.Remove(id);
            return resolved;
        }
    }

    private static string Labelled(Goal goal, string role) => OwnerConsoleStatusLabel.For(goal.Status) +
        (role == "-" ? "" : ": " + role);
}
