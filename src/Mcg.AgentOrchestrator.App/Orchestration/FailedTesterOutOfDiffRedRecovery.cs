using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal abstract record FailedTesterOutOfDiffRedDecision
{
    internal const string RecoveryStage = "failed-tester-out-of-diff-red-recovery";

    internal sealed record Advance(PreTesterEvidenceEntry Entry, PreTesterOutOfDiffRerunMarker Marker) : FailedTesterOutOfDiffRedDecision
    {
        private const string AdvanceEvidence = "pre-tester-out-of-diff-interference";
        private const string AdvanceReason = $"Tester advanced: out-of-diff pre-Tester red passed isolated rerun ({AdvanceEvidence}).";
        private const string InheritedEvidence = "pre-tester-out-of-diff-inherited";
        private const string InheritedReason = $"Tester advanced: out-of-diff pre-Tester red reproduced at the merge base ({InheritedEvidence}).";

        internal bool Inherited => Marker.Rerun == "red";

        internal ConductorAdvanceOutcome.Held ToAdvanceOutcome(GoalLifecycleState state, GoalId goalId, TaskId testerTaskId)
        {
            var reason = Inherited ? InheritedReason : AdvanceReason;
            List<PolicyDecisionFact> facts =
            [
                new PolicyDecisionFact("goalId", goalId.Value),
                new PolicyDecisionFact("targetTaskId", testerTaskId.Value),
                new PolicyDecisionFact("candidateSha", Entry.CandidateSha),
                new PolicyDecisionFact("sourceReceipt", Entry.ReceiptId),
                new PolicyDecisionFact("rerunReceipt", Marker.RerunReceipt),
                new PolicyDecisionFact("failingTests", string.Join(',', Entry.FailingTests))
            ];
            if (Inherited)
                facts.Add(new PolicyDecisionFact("baselineReceipt", Marker.BaselineReceipt!));

            return new(state, reason)
            {
                Decision = new PolicyDecisionRecord(
                    RecoveryStage, nameof(FailedGoalRecoveryAction.Hold), 1,
                    Inherited ? InheritedEvidence : AdvanceEvidence, reason, facts)
            };
        }
    }

    internal sealed record Route(AttributedFailureRouteDecision Decision) : FailedTesterOutOfDiffRedDecision;
    internal sealed record Pending(PreTesterEvidenceEntry Entry, FailedGoalFindingObservation Observation,
        ConductorParallelAcceptanceAttemptDecisionKind? Kind) : FailedTesterOutOfDiffRedDecision;
    internal sealed record Decline(string Reason, PreTesterEvidenceEntry? Entry = null) : FailedTesterOutOfDiffRedDecision;
}

internal static class FailedTesterOutOfDiffRedRecovery
{
    internal const string InterferencePrefix = "PRE_TESTER_OUT_OF_DIFF_INTERFERENCE ";
    internal const string InheritedPrefix = "PRE_TESTER_OUT_OF_DIFF_INHERITED ";
    private const string NoRerunMarker = "no-rerun-marker";
    private const string BaselineNotRecorded = "baseline-not-recorded";
    private const string BaselineNotConclusive = "baseline-not-conclusive";

    internal static FailedTesterOutOfDiffRedDecision Decide(Goal goal, TaskSpec tester, string candidateSha,
        IReadOnlyList<string> changedPaths, string worktree, string? sourceRoot, string? expectedReceiptId = null)
    {
        if (tester is not { RequiredRole: AgentRole.Tester, Status: WorkTaskStatus.Failed })
            return new FailedTesterOutOfDiffRedDecision.Decline("not-failed-tester");
        if (PreTesterEvidenceIndexLines.Latest(goal, tester.Id, candidateSha) is not { Outcome: "red", FailingTests.Count: > 0 } entry ||
            (expectedReceiptId is not null && entry.ReceiptId != expectedReceiptId))
            return new FailedTesterOutOfDiffRedDecision.Decline("no-red-entry");
        if (PreTesterOutOfDiffRerunEligibility.Evaluate(entry, changedPaths, worktree, sourceRoot) is null)
            return new FailedTesterOutOfDiffRedDecision.Decline("not-eligible");
        if (PreTesterOutOfDiffRerunMarker.Latest(goal, tester.Id, entry.CandidateSha, entry.ReceiptId) is not { } marker)
            return new FailedTesterOutOfDiffRedDecision.Decline(NoRerunMarker, entry);

        if (marker.Rerun == "green")
            return new FailedTesterOutOfDiffRedDecision.Advance(entry, marker);
        if (marker.Rerun != "red")
            return new FailedTesterOutOfDiffRedDecision.Decline("rerun-not-conclusive");
        if (marker.Baseline is null)
            return new FailedTesterOutOfDiffRedDecision.Decline(BaselineNotRecorded);
        if (string.IsNullOrWhiteSpace(marker.BaselineReceipt) || marker.Baseline is not ("green" or "red"))
            return new FailedTesterOutOfDiffRedDecision.Decline(BaselineNotConclusive);
        if (marker.Baseline == "red")
            return new FailedTesterOutOfDiffRedDecision.Advance(entry, marker);

        var route = AttributedFailureDeveloperRoute.Decide(goal, new AttributedFailure(
            "pre-tester-out-of-diff-rerun", marker.RerunReceipt, entry.CandidateSha, entry.FailingTests,
            $"source_receipt={entry.ReceiptId} rerun=red baseline=green baseline_receipt={marker.BaselineReceipt}"), candidateSha);
        return route.IsRoute
            ? new FailedTesterOutOfDiffRedDecision.Route(route)
            : new FailedTesterOutOfDiffRedDecision.Decline(route.DeclineReason!);
    }

    internal static (Goal Goal, FailedTesterOutOfDiffRedDecision Decision) DecideWithRerun(
        Goal goal, TaskSpec tester, string candidateSha, string worktree, string sourceRoot,
        Func<Goal, IReadOnlyList<string>> changedPaths, Func<string, PreTesterOutOfDiffRerun> rerun,
        ConductorAutonomyPolicy policy, Func<Goal, Goal> refreshGoal)
    {
        var decision = Decide(goal, tester, candidateSha, changedPaths(goal), worktree, sourceRoot);
        if (decision is not FailedTesterOutOfDiffRedDecision.Decline { Reason: NoRerunMarker, Entry: { } entry })
            return (goal, decision);

        if (rerun(worktree).TryRun(goal, tester, entry, policy, out var observation, out var kind))
            return (goal, new FailedTesterOutOfDiffRedDecision.Pending(entry, observation, kind));

        goal = refreshGoal(goal);
        tester = goal.FindTask(tester.Id);
        return (goal, Decide(goal, tester, candidateSha, changedPaths(goal), worktree, sourceRoot, expectedReceiptId: entry.ReceiptId));
    }

    internal static ConductorAdvanceOutcome.Held? TryApplyRecoveryHold(FailedTesterOutOfDiffRedDecision decision,
        AgentOrchestratorKernel? kernel, Goal goal, TaskId testerId, string worktree, GoalLifecycleState state,
        Func<DateTimeOffset> utcNow, Func<Goal, GoalLifecycleFacts> getFacts)
    {
        if (decision is FailedTesterOutOfDiffRedDecision.Pending pending)
            return ConductorDriver.FocusedEvidencePendingHeld(state, pending.Observation, pending.Kind) with
            {
                Decision = new PolicyDecisionRecord(FailedTesterOutOfDiffRedDecision.RecoveryStage, nameof(FailedGoalRecoveryAction.Hold), 1,
                    "pre-tester-out-of-diff-rerun-pending", pending.Observation.Evidence,
                    [
                        new PolicyDecisionFact("goalId", goal.Id.Value),
                        new PolicyDecisionFact("targetTaskId", testerId.Value),
                        new PolicyDecisionFact("candidateSha", pending.Entry.CandidateSha),
                        new PolicyDecisionFact("sourceReceipt", pending.Entry.ReceiptId)
                    ])
            };

        if (decision is FailedTesterOutOfDiffRedDecision.Advance advance &&
            TryAdvance(kernel, goal, testerId, advance, worktree, utcNow()))
            return advance.ToAdvanceOutcome(GoalLifecycle.ResolveState(goal, getFacts(goal)), goal.Id, testerId);

        return null;
    }

    private static bool TryAdvance(AgentOrchestratorKernel? kernel, Goal goal, TaskId testerId,
        FailedTesterOutOfDiffRedDecision.Advance advance, string worktree, DateTimeOffset now)
    {
        if (kernel is null || kernel.GetTask(goal.Id, testerId).Status != WorkTaskStatus.Failed)
            return false;

        var entry = advance.Entry;
        var marker = advance.Marker;
        var prefix = advance.Inherited ? InheritedPrefix : InterferencePrefix;
        var baseline = advance.Inherited ? $" baseline=red baseline_receipt={marker.BaselineReceipt}" : "";
        var text = prefix + $"candidate_sha={entry.CandidateSha} source_receipt={entry.ReceiptId} " +
            $"rerun_receipt={marker.RerunReceipt} rerun={marker.Rerun}{baseline} failing_tests={string.Join(',', entry.FailingTests)}";
        kernel.RecordTaskNote(goal.Id, testerId, text, correctionSource: CriteriaCorrectionSource.AgentIntent);
        kernel.ReportTaskProgress(goal.Id, testerId, WorkTaskStatus.Completed, text,
            observedCandidate: entry.CandidateSha, correctionSource: CriteriaCorrectionSource.AgentIntent);
        kernel.RecordTaskVerification(goal.Id, testerId,
            ManualVerificationRecorder.Create(true, text, worktree, now) with { ReviewedCommit = entry.CandidateSha });
        return kernel.GetTask(goal.Id, testerId).Status == WorkTaskStatus.Completed;
    }
}
