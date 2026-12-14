using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal abstract record FailedTesterOutOfDiffRedDecision
{
    internal sealed record Advance(PreTesterEvidenceEntry Entry, PreTesterOutOfDiffRerunMarker Marker) : FailedTesterOutOfDiffRedDecision
    {
        private const string AdvanceEvidence = "pre-tester-out-of-diff-interference";
        private const string AdvanceReason = $"Tester advanced: out-of-diff pre-Tester red passed isolated rerun ({AdvanceEvidence}).";

        internal ConductorAdvanceOutcome.Held ToAdvanceOutcome(GoalLifecycleState state, GoalId goalId, TaskId testerTaskId) =>
            new(state, AdvanceReason)
            {
                Decision = new PolicyDecisionRecord(
                    "failed-tester-out-of-diff-red-recovery", nameof(FailedGoalRecoveryAction.Hold), 1, AdvanceEvidence, AdvanceReason,
                    [
                        new PolicyDecisionFact("goalId", goalId.Value),
                        new PolicyDecisionFact("targetTaskId", testerTaskId.Value),
                        new PolicyDecisionFact("candidateSha", Entry.CandidateSha),
                        new PolicyDecisionFact("sourceReceipt", Entry.ReceiptId),
                        new PolicyDecisionFact("rerunReceipt", Marker.RerunReceipt),
                        new PolicyDecisionFact("failingTests", string.Join(',', Entry.FailingTests))
                    ])
            };
    }

    internal sealed record Route(AttributedFailureRouteDecision Decision) : FailedTesterOutOfDiffRedDecision;
    internal sealed record Decline(string Reason) : FailedTesterOutOfDiffRedDecision;
}

internal static class FailedTesterOutOfDiffRedRecovery
{
    internal const string InterferencePrefix = "PRE_TESTER_OUT_OF_DIFF_INTERFERENCE ";

    internal static FailedTesterOutOfDiffRedDecision Decide(Goal goal, TaskSpec tester, string candidateSha,
        IReadOnlyList<string> changedPaths, string worktree, string? sourceRoot)
    {
        if (tester is not { RequiredRole: AgentRole.Tester, Status: WorkTaskStatus.Failed })
            return new FailedTesterOutOfDiffRedDecision.Decline("not-failed-tester");
        if (PreTesterEvidenceIndexLines.Latest(goal, tester.Id, candidateSha) is not { Outcome: "red", FailingTests.Count: > 0 } entry)
            return new FailedTesterOutOfDiffRedDecision.Decline("no-red-entry");
        if (PreTesterOutOfDiffRerunEligibility.Evaluate(entry, changedPaths, worktree, sourceRoot) is null)
            return new FailedTesterOutOfDiffRedDecision.Decline("not-eligible");
        if (PreTesterOutOfDiffRerunMarker.Latest(goal, tester.Id, entry.CandidateSha, entry.ReceiptId) is not { } marker)
            return new FailedTesterOutOfDiffRedDecision.Decline("no-rerun-marker");

        if (marker.Rerun == "green")
            return new FailedTesterOutOfDiffRedDecision.Advance(entry, marker);
        if (marker.Rerun != "red")
            return new FailedTesterOutOfDiffRedDecision.Decline("rerun-not-conclusive");

        var route = AttributedFailureDeveloperRoute.Decide(goal, new AttributedFailure(
            "pre-tester-out-of-diff-rerun", marker.RerunReceipt, entry.CandidateSha, entry.FailingTests,
            $"source_receipt={entry.ReceiptId} rerun=red"), candidateSha);
        return route.IsRoute
            ? new FailedTesterOutOfDiffRedDecision.Route(route)
            : new FailedTesterOutOfDiffRedDecision.Decline(route.DeclineReason!);
    }

    internal static bool TryAdvance(AgentOrchestratorKernel? kernel, Goal goal, TaskSpec tester,
        FailedTesterOutOfDiffRedDecision.Advance advance, string worktree, DateTimeOffset now)
    {
        if (kernel is null || kernel.GetTask(goal.Id, tester.Id).Status != WorkTaskStatus.Failed)
            return false;

        var entry = advance.Entry;
        var text = InterferencePrefix + $"candidate_sha={entry.CandidateSha} source_receipt={entry.ReceiptId} " +
            $"rerun_receipt={advance.Marker.RerunReceipt} rerun=green failing_tests={string.Join(',', entry.FailingTests)}";
        kernel.RecordTaskNote(goal.Id, tester.Id, text, correctionSource: CriteriaCorrectionSource.AgentIntent);
        kernel.ReportTaskProgress(goal.Id, tester.Id, WorkTaskStatus.Completed, text,
            observedCandidate: entry.CandidateSha, correctionSource: CriteriaCorrectionSource.AgentIntent);
        kernel.RecordTaskVerification(goal.Id, tester.Id,
            ManualVerificationRecorder.Create(true, text, worktree, now) with { ReviewedCommit = entry.CandidateSha });
        return kernel.GetTask(goal.Id, tester.Id).Status == WorkTaskStatus.Completed;
    }
}
