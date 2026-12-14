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
                    "failed-tester-out-of-diff-red-recovery", nameof(FailedGoalRecoveryAction.Hold), 1,
                    Inherited ? InheritedEvidence : AdvanceEvidence, reason, facts)
            };
        }
    }

    internal sealed record Route(AttributedFailureRouteDecision Decision) : FailedTesterOutOfDiffRedDecision;
    internal sealed record Decline(string Reason) : FailedTesterOutOfDiffRedDecision;
}

internal static class FailedTesterOutOfDiffRedRecovery
{
    internal const string InterferencePrefix = "PRE_TESTER_OUT_OF_DIFF_INTERFERENCE ";
    internal const string InheritedPrefix = "PRE_TESTER_OUT_OF_DIFF_INHERITED ";
    private const string BaselineNotRecorded = "baseline-not-recorded";
    private const string BaselineNotConclusive = "baseline-not-conclusive";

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

    internal static bool TryAdvance(AgentOrchestratorKernel? kernel, Goal goal, TaskSpec tester,
        FailedTesterOutOfDiffRedDecision.Advance advance, string worktree, DateTimeOffset now)
    {
        if (kernel is null || kernel.GetTask(goal.Id, tester.Id).Status != WorkTaskStatus.Failed)
            return false;

        var entry = advance.Entry;
        var marker = advance.Marker;
        var prefix = advance.Inherited ? InheritedPrefix : InterferencePrefix;
        var baseline = advance.Inherited ? $" baseline=red baseline_receipt={marker.BaselineReceipt}" : "";
        var text = prefix + $"candidate_sha={entry.CandidateSha} source_receipt={entry.ReceiptId} " +
            $"rerun_receipt={marker.RerunReceipt} rerun={marker.Rerun}{baseline} failing_tests={string.Join(',', entry.FailingTests)}";
        kernel.RecordTaskNote(goal.Id, tester.Id, text, correctionSource: CriteriaCorrectionSource.AgentIntent);
        kernel.ReportTaskProgress(goal.Id, tester.Id, WorkTaskStatus.Completed, text,
            observedCandidate: entry.CandidateSha, correctionSource: CriteriaCorrectionSource.AgentIntent);
        kernel.RecordTaskVerification(goal.Id, tester.Id,
            ManualVerificationRecorder.Create(true, text, worktree, now) with { ReviewedCommit = entry.CandidateSha });
        return kernel.GetTask(goal.Id, tester.Id).Status == WorkTaskStatus.Completed;
    }
}
