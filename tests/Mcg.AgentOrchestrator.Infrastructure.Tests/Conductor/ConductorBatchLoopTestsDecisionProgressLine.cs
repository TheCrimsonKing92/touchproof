using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class ConductorBatchLoopTestsDecisionProgressLine
{
    private static readonly PolicyDecisionRecord Decision =
        new("unchanged-candidate", "Hold", 1, "unchanged-candidate", "Waiting on gate", []);

    [Xunit.Fact]
    public void HeldWithDecision_AppendsAttributedDecisionToExistingLine()
    {
        var outcome = new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, "Waiting on gate")
        {
            Decision = Decision
        };

        Assert.Equal("GOAL goal=abcdef12 result=held state=Verified reason=Waiting_on_gate decision=unchanged-candidate/1/unchanged-candidate",
            ConductorBatchLoop.FormatGoalProgressLine("abcdef12", outcome));
    }

    [Xunit.Fact]
    public void HeldWithoutDecision_PreservesHeadGoldenLine()
    {
        // Literal captured from 5f55ee9fa; do not compute it using the formatter.
        var outcome = new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, "Waiting on gate");

        Assert.Equal("GOAL goal=abcdef12 result=held state=Verified reason=Waiting_on_gate",
            ConductorBatchLoop.FormatGoalProgressLine("abcdef12", outcome));
    }

    [Xunit.Fact]
    public void DecisionSuffix_FollowsSlotAndSanitizedReason()
    {
        var outcome = new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, "Waiting\ton\r\ngate")
        {
            Decision = Decision
        };

        Assert.Equal("GOAL goal=abcdef12 result=held state=Verified slot=slot-2 reason=Waiting_on__gate decision=unchanged-candidate/1/unchanged-candidate",
            ConductorBatchLoop.FormatGoalProgressLine("abcdef12", outcome, slotIndex: 2));
    }

    [Xunit.Theory]
    [Xunit.InlineData(ConductorHoldOwner.BackgroundAttempt, null,
        "GOAL goal=abcdef12 result=held state=Failed owner=BackgroundAttempt reason=Waiting_on_gate decision=unchanged-candidate/1/unchanged-candidate")]
    [Xunit.InlineData(ConductorHoldOwner.BackgroundAttempt, 2,
        "GOAL goal=abcdef12 result=held state=Failed slot=slot-2 owner=BackgroundAttempt reason=Waiting_on_gate decision=unchanged-candidate/1/unchanged-candidate")]
    [Xunit.InlineData(ConductorHoldOwner.None, null,
        "GOAL goal=abcdef12 result=held state=Failed reason=Waiting_on_gate decision=unchanged-candidate/1/unchanged-candidate")]
    public void FailedHold_FormatsOwnerBetweenSlotAndReason(ConductorHoldOwner owner, int? slotIndex, string expected)
    {
        var outcome = new ConductorAdvanceOutcome.Held(GoalLifecycleState.Failed, "Waiting on gate")
        {
            Owner = owner,
            Decision = Decision
        };

        Assert.Equal(expected, ConductorBatchLoop.FormatGoalProgressLine("abcdef12", outcome, slotIndex));
    }

    [Xunit.Fact]
    public void RunningFindingAttempt_FormatsBackgroundAttemptOwner()
    {
        var observation = FindingBaselineAttemptObservation.Pending("finding-requested", "a1");

        AssertRecoveryHold(observation,
            "owner=BackgroundAttempt reason=Background_finding-requested_focused_evidence_is_running_in_attempt_a1.");
    }

    [Xunit.Theory]
    [Xunit.InlineData(false, ConductorHoldOwner.BuildCapacity, "is_waiting_for_build_capacity")]
    [Xunit.InlineData(true, ConductorHoldOwner.WorkerCapacity, "artifact_writer_is_busy")]
    public void FocusedEvidenceLaunchRefusal_FormatsOwnerForCause(
        bool writerBusy, ConductorHoldOwner expectedOwner, string reasonPrefix)
    {
        Exception refusal = writerBusy
            ? new AcceptanceArtifactWriterLeaseBusyException("artifacts")
            : new PreReviewEvidenceBuildSlotsBusyException(new GoalId("abcdef12"), new(0, 1, 1, true));
        var observation = FocusedEvidenceLaunchRefusal.Observe(refusal, "finding-requested focused-evidence");

        var expectedFields = $"owner={expectedOwner} reason=Background_finding-requested_focused-evidence_{reasonPrefix};_retry_on_next_conduct_tick.";
        AssertRecoveryHold(observation, expectedFields);

        var pending = ConductorDriver.FocusedEvidencePendingHeld(GoalLifecycleState.Failed, observation, kind: null);
        Assert.StartsWith($"GOAL goal=abcdef12 result=held state=Failed {expectedFields}",
            ConductorBatchLoop.FormatGoalProgressLine("abcdef12", pending), StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData(true, "owner=BuildCapacity reason=Background_finding-requested_focused_evidence_did_not_run_(BlockedBuildSlot);")]
    [Xunit.InlineData(false, "reason=Background_finding-requested_focused_evidence_did_not_run_(Cancelled);")]
    public void FocusedEvidenceDidNotRun_FormatsOwnerOnlyForBlockedBuildSlot(bool blockedBuildSlot, string fields)
    {
        var attempt = new ConductorParallelAcceptanceAttempt(
            "a1", "abcdef12", "abcdef12", 0, null, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 0,
            blockedBuildSlot ? ConductorParallelAcceptanceAttemptOutcome.BlockedBuildSlot : ConductorParallelAcceptanceAttemptOutcome.Cancelled,
            StdoutPath: "", StderrPath: "", ExitCodePath: "", HeartbeatPath: "", ResultPath: "", MetadataPath: "");
        var observation = FindingEvidencePendingObservation.AttemptDidNotRun("finding-requested", attempt);

        AssertRecoveryHold(observation, fields);
    }

    [Xunit.Fact]
    public void PendingAttributionRead_FormatsBackgroundAttemptOwner()
    {
        var observation = FindingEvidencePendingObservation.AttributionPendingChangedFileRead("abc");

        AssertRecoveryHold(observation,
            "owner=BackgroundAttempt reason=Failure-source_attribution_for_candidate_abc_is_pending_a_current_changed-file_read.");
    }

    [Xunit.Fact]
    public void PendingRequestAfterFocusedEvidence_FormatsBackgroundAttemptOwner()
    {
        var observation = FindingRoundRedCoverage.AnotherRequestPending("r2", "r1");

        AssertRecoveryHold(observation,
            "owner=BackgroundAttempt reason=Focused_evidence_completed;_another_distinct_request_from_the_same_finding_round_remains_pending:_next_request=r2;_completed_receipt_id=r1.");
    }

    [Xunit.Fact]
    public void PendingRequestAfterGreenRerun_FormatsBackgroundAttemptOwner()
    {
        var observation = FindingEvidencePendingObservation.CandidateRerunRequestPending();

        AssertRecoveryHold(observation,
            "owner=BackgroundAttempt reason=The_candidate_re-run_was_GREEN;_another_distinct_request_from_the_same_finding_round_remains_pending.");
    }

    [Xunit.Fact]
    public void EscalatedAndDoneWithDecision_AppendDecision()
    {
        var escalated = new ConductorAdvanceOutcome.Escalated(GoalLifecycleState.Verified, "Waiting on gate") { Decision = Decision };
        var done = new ConductorAdvanceOutcome.Done(GoalLifecycleState.Verified) { Decision = Decision };

        Assert.Equal("GOAL goal=abcdef12 result=escalated state=Verified reason=Waiting_on_gate decision=unchanged-candidate/1/unchanged-candidate",
            ConductorBatchLoop.FormatGoalProgressLine("abcdef12", escalated));
        Assert.Equal("GOAL goal=abcdef12 result=done state=Verified decision=unchanged-candidate/1/unchanged-candidate",
            ConductorBatchLoop.FormatGoalProgressLine("abcdef12", done));
    }

    [Xunit.Fact]
    public void ExecutedWithDecision_PreservesExistingLine()
    {
        var outcome = new ConductorAdvanceOutcome.Executed(GoalLifecycleState.Verified, "Waiting on gate") { Decision = Decision };

        Assert.Equal("GOAL goal=abcdef12 result=executed state=Verified slot=slot-2",
            ConductorBatchLoop.FormatGoalProgressLine("abcdef12", outcome, slotIndex: 2));
    }

    private static void AssertRecoveryHold(FailedGoalFindingObservation observation, string expectedFields)
    {
        var facts = new FailedGoalRecoveryFacts(new GoalId("abcdef12"), GoalLifecycleState.Failed,
            0, 1, 1, "context", [], "terminal");
        var decision = FailedGoalFindingRecoveryDecision.Decide(facts, observation, "structured-finding-routing");
        Assert.Equal(FailedGoalRecoveryAction.Hold, decision.Action);

        var outcome = new ConductorAdvanceOutcome.Held(GoalLifecycleState.Failed, decision.Reason)
        {
            Owner = decision.HoldOwner,
            Decision = FailedGoalRecoveryDecisionRecords.FromPolicy(decision)
        };

        var line = ConductorBatchLoop.FormatGoalProgressLine("abcdef12", outcome);
        Assert.StartsWith($"GOAL goal=abcdef12 result=held state=Failed {expectedFields}", line, StringComparison.Ordinal);
        Assert.EndsWith(" decision=failed-goal-recovery/8/structured-finding-routing", line, StringComparison.Ordinal);
    }
}
