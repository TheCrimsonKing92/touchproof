using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Planning = Mcg.AgentOrchestrator.Core.Conductor.ConductorHoldWakeCondition.PreTesterPlanningAttemptChanged;
using Attempt = Mcg.AgentOrchestrator.App.Orchestration.PreTesterTestImpactPlanAttemptCoordinator;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PreTesterPlanningHoldWakeProbe
{
    internal static Planning Capture(GoalId goalId, string candidateSha, TickTestImpactPlanMemo.PlanningHoldContext? context,
        Attempt attempts, string worktreePath, string branch, DateTimeOffset now)
    {
        var key = context?.Key;
        var directory = key is null ? null : attempts.AttemptDirectory(key);
        var pending = context?.Observation.Status == Attempt.State.Pending;
        string? fingerprint = null;
        try
        {
            if (context is not null && directory is not null && Attempt.ReadSnapshot(directory) is { } snapshot &&
                snapshot.Key == key && snapshot.LaunchId != Guid.Empty &&
                (pending ? snapshot is { Outcome: "running", Owner: not null } :
                    context.Observation.Status == Attempt.State.Failed &&
                    snapshot.Outcome is "failed" or "launch-failed" or "owner-dead" or "result-unusable" &&
                    context.Observation.Detail == $"{snapshot.Outcome}: {snapshot.Detail}"))
                fingerprint = snapshot.Fingerprint;
        }
        catch (Exception)
        {
            // The writer may have replaced the record since Observe. Leave this hold non-reusable.
        }

        // Persisted failures have no scheduled retry. Unverified observations require the next walk.
        return new(goalId, candidateSha, key?.Hash, now.AddSeconds(60), worktreePath, branch,
            key?.Candidate.MainRevision, key?.Candidate.MergeBase, string.Join('\0', context?.Inputs ?? []),
            directory, fingerprint, pending, RetryEligibleAt: null);
    }

    internal static bool IsStillWaiting(Planning hold, DateTimeOffset now)
    {
        if (now >= hold.Deadline || (!hold.Pending && hold.RetryEligibleAt is { } retry && now >= retry) ||
            hold.AttemptDirectory is null || hold.RecordFingerprint is null ||
            Attempt.ReadSnapshot(hold.AttemptDirectory) is not { } snapshot ||
            snapshot.Fingerprint != hold.RecordFingerprint || snapshot.Key.Hash != hold.AttemptKeyHash ||
            (snapshot.Outcome == "running") != hold.Pending || snapshot.Outcome == "completed")
            return false;

        var candidate = TickTestImpactPlanMemo.Candidate.Read(hold.WorktreePath, hold.IntegrationBranch, hold.MergeBase);
        return candidate is not null && candidate == snapshot.Key.Candidate &&
            candidate.Head == hold.CandidateSha && candidate.MainRevision == hold.MainRevision &&
            TickTestImpactPlanMemo.CanReuse(candidate, hold.PlanningInputPaths.Split('\0'));
    }
}
