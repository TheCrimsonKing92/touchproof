using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class PassedReceiptMemberAdmissionGuard(IReadOnlyList<MergeTrainReceipt> waiting)
{
    internal ConductorAcceptanceCapacitySnapshot Capacity(ConductorDriver driver, out ConductorAcceptanceCapacitySnapshot registered)
    {
        registered = driver.GetActiveAcceptanceCohortCapacity();
        return LiveAcceptanceOccupantListing.WithoutPassedTrainRoots(registered, waiting);
    }

    internal static Goal[] LandingGoals(IReadOnlyList<Goal> ordered, IReadOnlySet<string> attempts, IReadOnlySet<string> cohorts) =>
        ordered.Where(goal => !attempts.Contains(goal.Id.Value) && !cohorts.Contains(goal.Id.Value)).ToArray();

    internal (Goal[] Goals, ConductorSpeculativeAcceptanceCandidate[] Candidates) Filter(
        Goal[] goals, ConductorSpeculativeAcceptanceCandidate[] candidates,
        IReadOnlyDictionary<string, ParallelLandingOutcome> results)
    {
        // Match receipt replay's release of peers when a member cannot carry its evidence forward.
        var protectedReceipts = waiting.Where(receipt => !receipt.Identity.Members.Any(member =>
            PassedAcceptanceReceiptReplay.HasRefusedCarryHold(member.GoalId, results))).ToArray();
        return Exclude(goals, candidates, ProtectedMembers(protectedReceipts));
    }

    internal static (Goal[] Goals, ConductorSpeculativeAcceptanceCandidate[] Candidates) Exclude(
        Goal[] goals, ConductorSpeculativeAcceptanceCandidate[] candidates, IReadOnlySet<string> excluded)
    {
        if (excluded.Count == 0) return (goals, candidates);
        return (goals.Where(goal => !excluded.Contains(goal.Id.Value)).ToArray(),
            candidates.Where(candidate => !excluded.Contains(candidate.GoalId.Value)).ToArray());
    }

    internal static PassedReceiptMemberAdmissionGuard ReadCurrent(
        MergeTrainAcceptanceStore? store, IReadOnlyList<ConductorSpeculativeAcceptanceCandidate> candidates,
        int tick, Action<string> report)
    {
        if (store is null || candidates.Count == 0) return new([]);
        try
        {
            // The store owns expiry, invalidation and consumption.
            return new(Qualifying(store.ReadWaitingPassedReceipts(), candidates));
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            report($"TRAIN_RECEIPT_READ_FAILED tick={tick} error={error.GetType().Name} detail={error.Message.ReplaceLineEndings(" ")}");
            return new([]);
        }
    }

    internal static IReadOnlyList<MergeTrainReceipt> Qualifying(
        IReadOnlyList<MergeTrainReceipt> waiting, IReadOnlyList<ConductorSpeculativeAcceptanceCandidate> candidates)
    {
        if (waiting.Count == 0) return [];
        var ready = candidates.Where(candidate => candidate.ProjectionResult is GateReadyCandidateProjectionResult.Ready)
            .ToDictionary(candidate => candidate.GoalId,
                candidate => ((GateReadyCandidateProjectionResult.Ready)candidate.ProjectionResult).Projection);
        var main = ready.Values.FirstOrDefault()?.MainRevision;
        if (string.IsNullOrWhiteSpace(main)) return [];

        // Missing readiness can block landing. Only positive revision drift releases the other members.
        return waiting.Where(receipt => receipt.Outcome == MergeTrainGateOutcome.Passed &&
            receipt.ValidForLanding && receipt.GateExitCode == 0 &&
            receipt.Identity.ObservedMainRevision == main &&
            receipt.Identity.Members.All(member => !ready.TryGetValue(member.GoalId, out var projection) ||
                (projection.MainRevision == main && projection.CandidateRevision == member.CandidateRevision))).ToArray();
    }

    internal static IReadOnlySet<string> ProtectedMembers(IReadOnlyList<MergeTrainReceipt> qualifying) =>
        qualifying.SelectMany(receipt => receipt.Identity.Members.Select(member => member.GoalId.Value))
            .ToHashSet(StringComparer.Ordinal);
}
