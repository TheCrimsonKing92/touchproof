using Mcg.AgentOrchestrator.Infrastructure;
using Observation = Mcg.AgentOrchestrator.Infrastructure.GoalWorktreeCustodyObservation;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class WorktreeCustodyTransitions
{
    internal enum State { Missing, LeaseUnavailable, Recovering, OwnerRefused, Verified, Prepared, AmbiguousPreserved }

    private const string Preserved = "custody=ambiguous-preserved ";

    internal static (State State, string? Detail) Enter(IReadOnlyList<GoalOperationJournalEntry> entries, Func<bool> resolves)
    {
        // Check the receipt before resolving a checkout that may have become unsafe.
        var last = entries.LastOrDefault(entry => entry.Operation == ConductorMissingWorktreeRecovery.Operation);
        if (last is { Status: GoalOperationStatus.Failed, Detail: { } detail } &&
            detail.StartsWith(Preserved, StringComparison.Ordinal))
            return (State.AmbiguousPreserved, detail);
        return (!HasUnreceiptedRecovery(entries) && resolves() ? State.Prepared : State.Missing, null);
    }

    private static bool HasUnreceiptedRecovery(IReadOnlyList<GoalOperationJournalEntry> entries)
    {
        // A directory left by a failed receipt write must not bypass recovery on the next tick.
        // Journal history selects revalidation; only current state under the root lock grants it.
        var lastRecovery = -1;
        var lastBegin = -1;
        for (var index = 0; index < entries.Count; index++)
        {
            if (entries[index].Operation == ConductorMissingWorktreeRecovery.Operation) lastRecovery = index;
            if (entries[index].Status == GoalOperationStatus.Begin &&
                entries[index].Operation is "conductor:workspace-preparation" or "conductor:workspace-create")
                lastBegin = index;
        }
        if (lastRecovery >= 0 && entries[lastRecovery].Status != GoalOperationStatus.Completed) return true;
        if (lastBegin < 0 || lastRecovery > lastBegin) return false;
        return !entries.Skip(lastBegin + 1).Any(entry => entry.Operation == entries[lastBegin].Operation &&
            entry.OperationInstanceId == entries[lastBegin].OperationInstanceId && entry.Status == GoalOperationStatus.Completed);
    }

    internal static State AfterLease(bool acquired) => acquired ? State.Recovering : State.LeaseUnavailable;

    internal static GoalWorktreeCustodyDirective Decide(Observation observation) => observation switch
    {
        Observation.Missing => GoalWorktreeCustodyDirective.Recover,
        Observation.VerifiedExisting or Observation.Restored => GoalWorktreeCustodyDirective.Reuse,
        _ => GoalWorktreeCustodyDirective.Stop
    };

    internal static State AfterRecovery(Observation observation) => observation switch
    {
        Observation.OwnerRefused => State.OwnerRefused,
        Observation.TransientInspection => State.Missing,
        Observation.Missing => throw new InvalidOperationException("Missing checkout requires a recovery outcome."),
        _ => Decide(observation) == GoalWorktreeCustodyDirective.Reuse ? State.Verified : State.AmbiguousPreserved
    };

    internal static State Complete(State state) => state switch
    {
        State.Verified => State.Prepared,
        State.OwnerRefused or State.LeaseUnavailable => State.Missing,
        State.Missing or State.AmbiguousPreserved or State.Prepared => state,
        _ => throw new InvalidOperationException($"Incomplete custody transition from {state}.")
    };

    internal static string ReceiptDetail(GoalWorktreeRecoveryResult result, string detail) =>
        !result.Succeeded && result.Custody != Observation.None &&
        AfterRecovery(result.Custody) == State.AmbiguousPreserved
            ? $"{Preserved}reason={result.Custody} {detail}"
            : detail;
}
