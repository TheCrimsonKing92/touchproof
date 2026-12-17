using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Owns observation diagnostics only; coordinators retain ownership of all attempt transitions.
internal sealed class GateCandidateSupersessionStop(
    ConductorParallelAcceptanceAttemptCoordinator solo,
    ConductorGroupedGateAttemptCoordinator grouped,
    ConductEventLogWriter events,
    Func<DateTimeOffset>? utcNow = null)
{
    private readonly HashSet<string> _unreadableReported = new(StringComparer.Ordinal);

    internal sealed record Result(IReadOnlyList<string> Progress, IReadOnlySet<GoalId> ChangedGoalIds);

    internal Result Apply(AgentOrchestratorKernel kernel, GateCandidateHeadObservations heads)
    {
        List<string> progress = [];
        HashSet<GoalId> changed = [];
        // Published artifacts belong to completion reconciliation, even while the holder retains capacity.
        var attempts = solo.GetAllCapacityReservingAttempts().Where(a => a.Kind == "gate" &&
                a.Outcome == ConductorParallelAcceptanceAttemptOutcome.Running && a.ReconciledAt is null &&
                !File.Exists(a.ResultPath) && !File.Exists(a.ExitCodePath))
            .Select(a => (a.AttemptId, Solo: (ConductorParallelAcceptanceAttempt?)a, Grouped: (ConductorGroupedGateAttempt?)null))
            .Concat(grouped.ReadOpen().Where(a => a.Kind is "cohort" or "train" &&
                    a.Outcome == "Running" && a.ReconciledAt is null && grouped.ReservesCapacity(a))
                .Select(a => (a.AttemptId, Solo: (ConductorParallelAcceptanceAttempt?)null, Grouped: (ConductorGroupedGateAttempt?)a)))
            .OrderBy(a => a.AttemptId, StringComparer.Ordinal).ToArray();
        _unreadableReported.IntersectWith(attempts.Select(a => a.AttemptId));

        foreach (var attempt in attempts)
        {
            (string GoalId, string? Revision)[] members = attempt.Grouped is { } group
                ? group.Members.Select(m => (m.GoalId, Revision: (string?)m.BranchRevision)).ToArray()
                : [(attempt.Solo!.GoalId, Revision: attempt.Solo.BranchHeadSha)];
            var gatedMembers = members;
            if (attempt.Grouped is { Kind: "train" } train)
            {
                var ejectedGoalIds = ReadEjectedGoalIds(train);
                gatedMembers = members.Where(m => !ejectedGoalIds.Contains(m.GoalId)).ToArray();
            }
            if (gatedMembers.Length == 0 || gatedMembers.Any(m => !ConductorGitRevisionReader.IsValid(m.Revision))) continue;
            var kind = attempt.Grouped?.Kind ?? "solo";
            var observed = gatedMembers.Select(m => (m.GoalId, Gated: m.Revision!.Trim().ToLowerInvariant(),
                Head: heads.Observe(new GoalId(m.GoalId)))).ToArray();
            var unreadable = observed.FirstOrDefault(m => m.Head is null);
            if (unreadable.GoalId is not null)
            {
                if (_unreadableReported.Add(attempt.AttemptId))
                    progress.Add($"GATE_SUPERSESSION_HEAD_UNREADABLE attempt={attempt.AttemptId} kind={kind} member={unreadable.GoalId}");
                continue;
            }
            var moved = observed.FirstOrDefault(m => m.Gated != m.Head);
            if (moved.GoalId is null) continue;

            try
            {
                var stopped = attempt.Solo is { } single
                    ? solo.CancelForOperator(single, "candidate-superseded") == OperatorGateStopResult.Stopped
                    : grouped.CancelForSupersededCandidate(attempt.Grouped!, moved.GoalId, moved.Gated, moved.Head!);
                if (!stopped) continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                progress.Add($"CANDIDATE_SUPERSESSION_CHECK_FAILED attempt={attempt.AttemptId} error={ConductorDiagnosticText.BoundSingleLine(ex.Message)}");
                continue;
            }

            var detail = $"GATE_CANCELLED attempt={attempt.AttemptId} kind={kind} members={string.Join('+', members.Select(m => m.GoalId))} " +
                $"reason=candidate-superseded member={moved.GoalId} gated={moved.Gated} head={moved.Head}";
            try
            {
                if (!events.AppendRequired("gate-cancel", moved.GoalId, detail, utcNow?.Invoke() ?? DateTimeOffset.UtcNow))
                    progress.Add($"CANDIDATE_SUPERSEDED_EVENT_APPEND_FAILED attempt={attempt.AttemptId}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                progress.Add($"CANDIDATE_SUPERSEDED_EVENT_APPEND_FAILED attempt={attempt.AttemptId} error={ConductorDiagnosticText.BoundSingleLine(ex.Message)}");
            }
            progress.Add(detail);
            if (attempt.Solo is not null && kernel.Goals.FirstOrDefault(g => g.Id.Value == moved.GoalId) is { } goal &&
                OperatorGateCancellation.TryReturnSoloGoalToVerified(kernel, goal,
                    $"Candidate superseded acceptance attempt {attempt.AttemptId}; goal returned to Verified without a verdict."))
                changed.Add(goal.Id);
        }
        return new(progress, changed);
    }

    private static HashSet<string> ReadEjectedGoalIds(ConductorGroupedGateAttempt attempt)
    {
        if (string.IsNullOrWhiteSpace(attempt.StateDirectory)) return [];
        try
        {
            var path = Path.Combine(attempt.StateDirectory, "merge-train-acceptance.db");
            if (!File.Exists(path)) return [];
            var store = MergeTrainAcceptanceStore.OpenReadOnly(path);
            var receipt = store.TryReadReceipt(attempt.IdentityValue);
            if (receipt?.GateAttemptId is not { } attemptId) return [];
            var ejections = store.ReadAttemptEjections(attemptId);
            // The store skips unknown reasons. Count the append-only rows after decoding so a
            // partial result, including one overtaken by a concurrent append, cannot exempt a member.
            if (ejections.Count == 0 || ejections.Count != CountAttemptEjectionRows(path, attemptId)) return [];
            return ejections.Select(e => e.GoalId.Value).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // Check every member when ejection evidence is unavailable.
            return [];
        }
    }

    private static long CountAttemptEjectionRows(string path, string attemptId)
    {
        using var connection = SqliteStoreConnectionPolicy.Open(path, readOnly: true,
            SqliteStoreDurability.PreserveDefaults, foreignKeys: true,
            operationTag: nameof(CountAttemptEjectionRows), busyTimeoutMilliseconds: 5_000);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM merge_train_ejections WHERE train_attempt_id=$attempt;";
        command.Parameters.AddWithValue("$attempt", attemptId);
        return (long)command.ExecuteScalar()!;
    }
}
