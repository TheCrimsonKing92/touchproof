using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: the classifier is pure and generated logs and stores belong to each test.
public sealed class ConductEventOperatorClassifierTests
{
    [Theory]
    [InlineData("MAIN_FULL_VERIFICATION_HOLD commit=sha test=Example.Tests.Fails landing=undetermined", "decision", true)]
    [InlineData("MAIN_FULL_VERIFICATION result=passed commit=sha", "outcome", false)]
    [InlineData("MAIN_FULL_VERIFICATION result=incomplete commit=sha", null, false)]
    public void MainFullVerificationUsesOperatorClassificationAndDurability(string detail, string? expected, bool required)
    {
        Assert.Equal(expected, ConductEventOperatorClassifier.Classify("main-full-verification", detail));
        Assert.Equal(required, ConductEventDurabilityPolicy.IsRequired("main-full-verification", detail));
    }

    [Theory]
    [InlineData("host-health", "HOST_HEALTH_FOREGROUND_LOCK_ARMED timeout_ms=2147483647 build=26200", "decision")]
    [InlineData("host-health", "HOST_HEALTH_FOREGROUND_LOCK_DISARMED timeout_ms=0 build=26200", "outcome")]
    [InlineData("host-health", "HOST_HEALTH_PAGED_POOL_HIGH paged_pool_mb=8192", "decision")]
    [InlineData("host-health", "HOST_HEALTH_PAGED_POOL_NORMAL paged_pool_mb=3500", "outcome")]
    [InlineData("host-health", "HOST_HEALTH_FOREGROUND_LOCK_ARMED_EXTRA", null)]
    [InlineData("host-health", "HOST_HEALTH_FOREGROUND_LOCK_DISARMED_EXTRA", null)]
    [InlineData("host-health", "HOST_HEALTH_PAGED_POOL_HIGH_EXTRA", null)]
    [InlineData("host-health", "HOST_HEALTH_PAGED_POOL_NORMAL_EXTRA", null)]
    [InlineData("other", "HOST_HEALTH_FOREGROUND_LOCK_ARMED", null)]
    [InlineData("other", "HOST_HEALTH_PAGED_POOL_HIGH", null)]
    public void Classify_HostHealthConditionTransitions_ReturnsOperatorClass(string kind, string detail, string? expected) =>
        Assert.Equal(expected, ConductEventOperatorClassifier.Classify(kind, detail));

    [Theory]
    [InlineData("sweep-blocker", "SWEEP_BLOCKER goal=g kind=completed-branch-unmerged evidence=\"e\" command=\"acceptance g\" owner=acceptance-queue")]
    [InlineData("canary-gate", "CANARY_GATE sha=s result=queued paths=p")]
    [InlineData("canary-gate", "CANARY_GATE sha=s result=started attempt=1")]
    [InlineData("loop-handoff", "LOOP_HANDOFF tick=1")]
    [InlineData("loop-relaunch", "LOOP_RELAUNCH_DRAIN tick=1 goal=g active=0 admitting=false")]
    [InlineData("acceptance", "result=running")]
    [InlineData("acceptance", "result=failedx")]
    [InlineData("acceptance", "result=blocked-x")]
    [InlineData("acceptance", "result=passedx")]
    [InlineData("acceptance", "previous-result=passed")]
    [InlineData("acceptance", "reason=result=failed")]
    [InlineData("acceptance", "Result=failed")]
    [InlineData("acceptance", "result=FAILED")]
    [InlineData("Acceptance", "result=failed")]
    [InlineData("author", "kind=ask-owner-extra")]
    [InlineData("author", "reason=kind=model-failure")]
    [InlineData("loop-handoff", "ACTIVATION_ADOPTED_EXTRA candidateCommit=a")]
    [InlineData("loop-handoff", "ACTIVATION_REVERTED_EXTRA candidateCommit=a")]
    [InlineData("loop-handoff", "ACTIVATION_FAILED_BOTH_EXTRA candidateCommit=a")]
    [InlineData("loop-handoff", "prefix ACTIVATION_REVERTED candidateCommit=a")]
    [InlineData("loop-handoff", " ACTIVATION_REVERTED candidateCommit=a")]
    [InlineData("loop-handoff", "activation_reverted candidateCommit=a")]
    [InlineData("loop-relaunch", "LOOP_RELAUNCH_SCHEDULED_EXTRA tick=1")]
    [InlineData("acceptance-cohort", "ACCEPTANCE_COHORT_INFLIGHT tick=1 outcome=failed")]
    [InlineData("acceptance-cohort", "ACCEPTANCE_COHORT tick=1 outcome=passedx")]
    [InlineData("acceptance-cohort", "ACCEPTANCE_COHORT tick=1 previous-outcome=failed")]
    [InlineData("acceptance-cohort", "ACCEPTANCE_COHORT_RECONCILED_DEAD_EXTRA attempt=a")]
    [InlineData("acceptance-cohort", "ACCEPTANCE_COHORT_CHILD_COMPLETED_EXTRA attempt=a")]
    [InlineData("acceptance-cohort", "prefix ACCEPTANCE_COHORT tick=1 outcome=passed")]
    [InlineData("unknown", "result=failed kind=ask-owner")]
    [InlineData("train-receipt-held", "TRAIN_RECEIPT_HELD_EXTRA")]
    [InlineData("train-receipt-released", "TRAIN_RECEIPT_RELEASED_EXTRA")]
    [InlineData("train-receipt-expired", "TRAIN_RECEIPT_EXPIRED_EXTRA")]
    [InlineData("train-receipt-member-refused", "TRAIN_RECEIPT_MEMBER_REFUSED_EXTRA")]
    [InlineData("train-receipt-expired", "prefix TRAIN_RECEIPT_EXPIRED train=t")]
    [InlineData("train-receipt-member-refused", " TRAIN_RECEIPT_MEMBER_REFUSED goal=12345678")]
    [InlineData("train-receipt-declined", "TRAIN_RECEIPT_DECLINED tick=1")]
    [InlineData("other", "TRAIN_RECEIPT_EXPIRED train=t")]
    [InlineData("other", "TRAIN_RECEIPT_MEMBER_REFUSED goal=12345678")]
    [InlineData("other", "TRAIN_RECEIPT_HELD tick=1")]
    [InlineData("other", "TRAIN_RECEIPT_RELEASED reason=hold-limit")]
    [InlineData("judge-panel", "PANEL_CASE_EXTRA result=completed")]
    [InlineData("judge-panel", "JUDGE_SUSPENDED_EXTRA judge=sol")]
    [InlineData("judge-panel", " JUDGE_SUSPENDED judge=sol")]
    [InlineData("judge-panel", "judge_suspended judge=sol")]
    [InlineData("other", "JUDGE_SUSPENDED judge=sol")]
    [InlineData("acceptance", "")]
    public void Classify_NearMiss_ReturnsNone(string eventKind, string detail)
    {
        Assert.Null(ConductEventOperatorClassifier.Classify(eventKind, detail));
    }

    [Theory]
    [InlineData("TRAIN_RECEIPT_DECLINED tick=1 reason=UnresolvedMain goal=abcdef12", "train-receipt-declined", null)]
    [InlineData("TRAIN_RECEIPT_EXPIRED train=t lastDecline=UnresolvedMain goal=abcdef12", "train-receipt-expired", null)]
    [InlineData("TRAIN_RECEIPT_MEMBER_REFUSED tick=1 goal=12345678 reason=UnresolvedMain goal=abcdef12", "train-receipt-member-refused", "12345678")]
    [InlineData("TRAIN_RECEIPT_EXPIRED_EXTRA", "", null)]
    [InlineData("prefix TRAIN_RECEIPT_MEMBER_REFUSED", "", null)]
    [InlineData(" TRAIN_RECEIPT_DECLINED", "", null)]
    public void ProgressClassifier_TrainReceiptHeads_MapKindAndGoal(string line, string expectedKind, string? expectedGoal)
    {
        Assert.Equal(expectedKind.Length > 0, ConductProgressEventClassifier.TryClassify(line, out var kind, out var goalId));
        Assert.Equal(expectedKind, kind);
        Assert.Equal(expectedGoal, goalId);
    }

    [Theory]
    [InlineData("acceptance", "result=failed", "decision")]
    [InlineData("judge-panel", "PANEL_CASE case=c result=completed", "outcome")]
    [InlineData("judge-panel", "PANEL_CASE case=c result=superseded", "outcome")]
    [InlineData("judge-panel", "JUDGE_SUSPENDED judge=sol suspensions=4", "decision")]
    [InlineData("judge-panel", "JUDGE_SUSPENDED", "decision")]
    [InlineData("judge-panel", "JUDGE_SUSPENDED\tjudge=sol", "decision")]
    [InlineData("canary-gate", "\tresult=passed\r\nsha=s", "outcome")]
    [InlineData("author", "item=i\tkind=model-failure\nreason=r", "decision")]
    [InlineData("loop-handoff", "ACTIVATION_REVERTED", "decision")]
    [InlineData("loop-relaunch", "LOOP_RELAUNCH_SCHEDULED", "outcome")]
    [InlineData("acceptance-cohort", "ACCEPTANCE_COHORT_RECONCILED_DEAD", "outcome")]
    [InlineData("acceptance-cohort", "ACCEPTANCE_COHORT_CHILD_COMPLETED", "outcome")]
    [InlineData("goal-escalation", "", "decision")]
    [InlineData("train-receipt-expired", "TRAIN_RECEIPT_EXPIRED train=t receipt=r", "decision")]
    [InlineData("train-receipt-member-refused", "TRAIN_RECEIPT_MEMBER_REFUSED goal=12345678 reason=MemberNotReady", "decision")]
    [InlineData("train-receipt-held", "TRAIN_RECEIPT_HELD tick=1 train=t receipt=r member=m reason=x heldTicks=1", "decision")]
    [InlineData("train-receipt-released", "TRAIN_RECEIPT_RELEASED train=t receipt=r reason=hold-limit", "decision")]
    [InlineData("goal-stalled", "", "decision")]
    [InlineData("sweep-blocker", "", "decision")]
    [InlineData("sweep-blocker", "SWEEP_BLOCKER goal=g kind=completed-branch-unmerged evidence=\"e\" command=\"acceptance g\"", "decision")]
    [InlineData("sweep-blocker", "SWEEP_BLOCKER goal=g kind=completed-branch-unmerged evidence=\"e\" command=\"acceptance g\" owner=acceptance-queuex", "decision")]
    [InlineData("sweep-blocker", "xowner=acceptance-queue", "decision")]
    [InlineData("sweep-blocker", "owner=acceptance-queue-x", "decision")]
    [InlineData("sweep-blocker", "Owner=acceptance-queue", "decision")]
    [InlineData("goal-stalled", "owner=acceptance-queue", "decision")]
    public void Classify_WholeToken_ReturnsOperatorClass(string eventKind, string detail, string expected)
    {
        Assert.Equal(expected, ConductEventOperatorClassifier.Classify(eventKind, detail));
    }

    [Theory]
    // Home .orchestrator/logs/conduct-events-20261207044407.log:436, 2026-12-07T03:48:57.4011531+00:00 (checkout path redacted)
    [InlineData("loop-handoff", "LOOP_HANDOFF_FAILED attempt=11 phase=build reason=ConductorSelfRelaunchPreparationException:root checkout <repo-root> must be on main with no tracked changes before building the successor; found refs/heads/main; first changed path: src/Mcg.AgentOrchestrator.Core/Application/ReverseDependencyTestImpactReader.cs", "decision")]
    // Home .orchestrator/logs/conduct-events-20261211232313.log:150, 2026-12-11T22:36:22.7312248+00:00
    [InlineData("goal", "GOAL goal=a8b7b6d4 result=held state=Failed reason=Finding_batch_closure_was_already_applied;_waiting_for_the_routed_owner. decision=failed-goal-recovery/8/structured-finding-routing", "decision")]
    // Home .orchestrator/logs/conduct-events-20261212135811.log:804-805, 2026-12-12T13:47:02.1862062+00:00 and 13:47:06.3960653+00:00
    [InlineData("loop-handoff", "FLEET_BUILD_ADOPTED commit=73fa032c634a6d2326f962272e874766800286d5 adopted= pending= failed= stopped=conduct-tail elapsedSeconds=75", "outcome")]
    [InlineData("loop-handoff", "ADOPTED_BUILD_PUSHED commit=73fa032c634a6d2326f962272e874766800286d5 remote=origin added_lines=647 stopped=conduct-tail pending=", "outcome")]
    // Home .orchestrator/logs/conduct-events-20261211042544.log:267, 2026-12-11T03:26:13.2824801+00:00
    [InlineData("loop-relaunch", "LOOP_RELAUNCH_NOT_REQUIRED tick=32 goal=0940c5186f8840bb9bc4bc197884262e changedFiles=1 classification=outside-conductor-sources", "outcome")]
    // Home .orchestrator/logs/conduct-events-20261212005645.log:253, 2026-12-12T00:22:26.017866+00:00
    [InlineData("steward", "trigger=8cf04f5cf0c74e0da287db57e485e450:82857ccc14ce468c9ea24ea48e11a033:2b5c977519ab5eaaccbd58bf0852e577b97c5226:PlannerOutputContractRejected kind=route case=B reason=route-submitted intent=b96727c8abd54fdc9c0a1e376c5fdf3d claimed_goal_version=10 harvest_goal_version=11", "outcome")]
    public void Classify_CapturedConductLogLine_ReturnsOperatorClass(string kind, string detail, string expected)
    {
        Assert.Equal(expected, ConductEventOperatorClassifier.Classify(kind, detail));
    }

    [Theory]
    [InlineData("goal", GoalLifecycleState.Created, null)]
    [InlineData("goal", GoalLifecycleState.WorkspaceReady, null)]
    [InlineData("goal", GoalLifecycleState.Dispatched, null)]
    [InlineData("goal-landing", GoalLifecycleState.Verified, 0)]
    public void Classify_RenderedPlannerOperatorEvidenceHold_IsDecision(
        string eventKind, GoalLifecycleState state, int? slotIndex)
    {
        var goal = new GoalId("a8b7b6d4");
        var source = new PlannerEvidenceIdentity(goal.Value, "planner-task", 1, 1, "report");
        var hold = new PlannerOperatorEvidenceConsistencyHold(goal, 1,
        [
            new(source, null, 1, "Verify the report.", PlannerOperatorEvidenceProblem.ConflictingOwnership,
                "The criterion declares owner=Reviewer.")
        ]);
        var line = ConductorBatchLoop.FormatGoalProgressLine(goal.Value, hold.ToOutcome(state), slotIndex);

        Assert.Equal("decision", ConductEventOperatorClassifier.Classify(eventKind, line));
    }

    [Theory]
    [InlineData("goal", "held", "owner=Operator reason=x owner=Reviewer", "decision")]
    [InlineData("goal-landing", "held", "slot=slot-0 owner=Operator reason=x", "decision")]
    [InlineData("goal", "held", "owner=BackgroundAttempt reason=x", null)]
    [InlineData("goal", "held", "owner=AcceptanceQueue reason=x", null)]
    [InlineData("goal", "held", "owner=DurableOutbox reason=x", null)]
    [InlineData("goal", "held", "owner=WorkerCapacity reason=x", null)]
    [InlineData("goal", "held", "owner=BuildCapacity reason=x", null)]
    [InlineData("goal-landing", "held", "slot=slot-0 owner=WorkerCapacity reason=x", null)]
    [InlineData("goal", "held", "owner=Environment reason=x", null)]
    [InlineData("goal", "held", "reason=x", null)]
    [InlineData("goal", "held", "owner=Operator owner=Operator reason=x", null)]
    [InlineData("goal", "held", "owner=Operator owner=Reviewer reason=x", null)]
    [InlineData("goal", "held", "owner= owner=Operator reason=x", null)]
    [InlineData("goal", "held", "owner= reason=x", null)]
    [InlineData("goal", "held", "owner=operator reason=x", null)]
    [InlineData("goal", "held", "owner=Operator/X reason=x", null)]
    [InlineData("goal", "held", "reason=x owner=Operator", null)]
    [InlineData("goal", "held", "reason=x_owner=Operator", null)]
    [InlineData("goal", "held", "decision=stage/1/x owner=Operator", null)]
    [InlineData("goal", "escalated", "owner=Operator reason=x", null)]
    [InlineData("goal", "executed", "owner=Operator", null)]
    [InlineData("goal", "done", "owner=Operator", null)]
    [InlineData("acceptance", "held", "owner=Operator reason=x", null)]
    public void Classify_NonFailedHeldGoal_TagsOnlySingleStructuredOperatorOwner(
        string eventKind, string result, string fields, string? expected)
    {
        var detail = $"GOAL goal=a8b7b6d4 result={result} state=WorkspaceReady {fields}";

        Assert.Equal(expected, ConductEventOperatorClassifier.Classify(eventKind, detail));
    }

    [Theory]
    [InlineData("goal", "held", "owner=BackgroundAttempt reason=x", null)]
    [InlineData("goal", "held", "owner=AcceptanceQueue reason=x", null)]
    [InlineData("goal", "held", "owner=DurableOutbox reason=x", null)]
    [InlineData("goal", "held", "owner=WorkerCapacity reason=x", null)]
    [InlineData("goal-landing", "held", "slot=slot-0 owner=WorkerCapacity reason=x", null)]
    [InlineData("goal", "held", "owner=BuildCapacity reason=x", null)]
    [InlineData("goal-landing", "held", "slot=slot-0 owner=BuildCapacity reason=x", null)]
    [InlineData("goal", "held", "owner=Operator reason=x", "decision")]
    [InlineData("goal", "held", "reason=x", "decision")]
    [InlineData("goal", "held", "owner=None reason=x", "decision")]
    [InlineData("goal", "held", "owner=Environment reason=x", "decision")]
    [InlineData("goal", "held", "owner=PullRequestReview reason=x", "decision")]
    [InlineData("goal", "held", "owner=backgroundattempt reason=x", "decision")]
    [InlineData("goal", "held", "owner=BackgroundAttempt/WorkerCapacity reason=x", "decision")]
    [InlineData("goal", "held", "owner= reason=x", "decision")]
    [InlineData("goal", "held", "owner=BackgroundAttempt owner=BackgroundAttempt reason=x", "decision")]
    [InlineData("goal", "held", "owner= owner=BackgroundAttempt reason=x", "decision")]
    [InlineData("goal", "held", "reason=x_owner=BackgroundAttempt", "decision")]
    [InlineData("goal", "held", "reason=x owner=BackgroundAttempt", "decision")]
    [InlineData("goal", "held", "reason=x decision=stage/8/owner=BackgroundAttempt", "decision")]
    [InlineData("goal", "escalated", "owner=BackgroundAttempt reason=x", "decision")]
    public void Classify_FailedGoal_UsesOnlyStructuredHoldOwner(
        string eventKind, string result, string fields, string? expected)
    {
        var detail = $"GOAL goal=a8b7b6d4 result={result} state=Failed {fields}";

        Assert.Equal(expected, ConductEventOperatorClassifier.Classify(eventKind, detail));
    }

    [Theory]
    [InlineData("BackgroundAttempt", "Background_finding-requested_focused_evidence_is_running_in_attempt_a1.")]
    [InlineData("WorkerCapacity", "Background_finding-requested_focused-evidence_is_waiting_for_build_capacity;_retry_on_next_conduct_tick.")]
    [InlineData("BuildCapacity", "Background_finding-requested_focused-evidence_is_waiting_for_build_capacity;_retry_on_next_conduct_tick.")]
    [InlineData("WorkerCapacity", "Background_finding-requested_focused-evidence_artifact_writer_is_busy;_retry_on_next_conduct_tick.")]
    [InlineData("BackgroundAttempt", "Failure-source_attribution_for_candidate_abc_is_pending_a_current_changed-file_read.")]
    [InlineData("BackgroundAttempt", "Focused_evidence_completed;_another_distinct_request_from_the_same_finding_round_remains_pending:_next_request=r2;_completed_receipt_id=r1.")]
    public void Classify_FailedGoalRecoveryWithDecisionSuffix_OmitsOperator(string owner, string reason)
    {
        var detail = $"GOAL goal=a8b7b6d4 result=held state=Failed owner={owner} reason={reason}" +
            " decision=failed-goal-recovery/8/structured-finding-routing";

        Assert.Null(ConductEventOperatorClassifier.Classify("goal", detail));
    }

    [Fact]
    public void Append_CapturedGateProgressHeartbeat_OmitsOperator()
    {
        // Home .orchestrator/logs/conduct-events.log:1, 2026-12-12T14:30:55.2950945+00:00.
        const string detail = """PHASE_PROGRESS goal=c9dfc79c phase=lane-slowdown elapsed_ms=816496 target="infrastructure tests: Balanced selected 9" child_pid=unknown output_bytes=0 heartbeat=none ratio=8.76 median_wall_ms=93227 grown=2 top=+2 new_above_floor=12 tree=cce2784582a539ddff5a3f602632157bd814906b evidence_kind=candidate execution=c9dfc79c-0-20261212140645892-2f58a9b4cf404696a7815a3ea73c041d""";
        Assert.Null(ConductEventOperatorClassifier.Classify("gate-progress", detail));
        using var log = new TestLog();
        log.Writer.Append("gate-progress", "c9dfc79c", detail);
        var row = Assert.Single(ReadRows(log.Writer.CurrentPath));
        Assert.Equal(detail, row.GetProperty("detail").GetString());
        Assert.False(row.TryGetProperty("operator", out _));
    }

    private const string HumanWait = "GOAL goal=abcdef12 result=escalated state=AwaitingHumanInput";

    [Theory]
    [InlineData(HumanWait + " author-eligible=true reason=x", null)]
    [InlineData(HumanWait + " slot=slot-0 author-eligible=true reason=x", null)]
    [InlineData(HumanWait + " reason=x", "decision")]
    [InlineData("GOAL goal=abcdef12 result=escalated state=Failed author-eligible=true", "decision")]
    [InlineData("author-owner-question item=i state=AwaitingHumanInput author-eligible=true", "decision")]
    [InlineData(HumanWait + " author-eligible=true author-eligible=true", "decision")]
    [InlineData(HumanWait + " author-eligible=true state=Failed", "decision")]
    [InlineData(HumanWait + " author-eligible=True", "decision")]
    [InlineData(HumanWait + " author-eligible=false", "decision")]
    [InlineData(HumanWait + " reason=x author-eligible=true", "decision")]
    [InlineData(HumanWait + " decision=x author-eligible=true", "decision")]
    public void EscalationRequiresExplicitAuthorEligibility(string detail, string? expected) =>
        Assert.Equal(expected, ConductEventOperatorClassifier.Classify("goal-escalation", detail));

    [Theory]
    [InlineData("kind=answer", "outcome")]
    [InlineData("kind=grounded-answer", "outcome")]
    [InlineData("kind=frozen-fact-ruling", "outcome")]
    [InlineData("kind=author-scope-grant", "outcome")]
    [InlineData("kind=recommendation-applied", "outcome")]
    [InlineData("kind=no-action", "outcome")]
    [InlineData("kind=ask-owner", "decision")]
    [InlineData("kind=model-failure", "decision")]
    [InlineData("kind=retry-scheduled", null)]
    [InlineData("kind=ready", null)]
    [InlineData("kind=released", null)]
    [InlineData("kind=answer kind=ask-owner", null)]
    [InlineData("kind=answer kind=answer", null)]
    [InlineData("reason=x kind=answer", null)]
    public void AuthorKindDeterminesOperatorClass(string fields, string? expected) =>
        Assert.Equal(expected, ConductEventOperatorClassifier.Classify("author", $"item=i {fields} reason=r"));

    [Theory]
    [InlineData(true, HumanWaitKind.SpecClarification, 0, true)]
    [InlineData(true, HumanWaitKind.SpecClarification, 899, true)]
    [InlineData(true, HumanWaitKind.SpecClarification, 900, false)]
    [InlineData(true, HumanWaitKind.SpecClarification, 901, false)]
    [InlineData(true, HumanWaitKind.SpecClarification, -1, false)]
    [InlineData(false, HumanWaitKind.SpecClarification, 1, false)]
    [InlineData(true, HumanWaitKind.ProspectiveAcceptanceEvidence, 1, false)]
    public void AuthorWaitProgress(bool enabled, HumanWaitKind kind, int ageSeconds, bool expected)
    {
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Plan scoped change", AgentRole.Planner);
        var goal = kernel.CreateGoal("Move the pinned behavior", [task]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        var request = kernel.RequestHumanInputDeduplicated(goal.Id, task.Id, "Which path?", kind).Request;
        var now = request.RequestedAt.AddSeconds(ageSeconds);
        var wait = new ConductorAdvanceOutcome.Escalated(GoalLifecycleState.AwaitingHumanInput, "x");
        var eligible = AuthorWaitEligibility.IsAuthorEligibleWait(wait, enabled, goal, kernel.HumanInputRequests, now);
        Assert.Equal(expected, eligible);
        Assert.Equal(expected ? HumanWait + " author-eligible=true reason=x" : HumanWait + " reason=x",
            ConductorBatchLoop.FormatGoalProgressLine("abcdef12", wait, authorEligible: eligible));
        var done = new ConductorAdvanceOutcome.Done(GoalLifecycleState.Verified);
        Assert.False(AuthorWaitEligibility.IsAuthorEligibleWait(done, enabled, goal, kernel.HumanInputRequests, now));
        Assert.DoesNotContain("author-eligible", ConductorBatchLoop.FormatGoalProgressLine("abcdef12", done, authorEligible: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EscalationLogWithholdsOnlyAuthorEligibleWaits(bool eligible)
    {
        var wait = new ConductorAdvanceOutcome.Escalated(GoalLifecycleState.AwaitingHumanInput, "x");
        var line = ConductorBatchLoop.FormatGoalProgressLine("abcdef12", wait, authorEligible: eligible);
        Assert.Equal(HumanWait + " reason=x", ConductorBatchLoop.FormatGoalProgressLine("abcdef12", wait));
        Assert.True(ConductProgressEventClassifier.TryClassify(line, out var kind, out var goalId));
        using var log = new TestLog();
        log.Writer.Append(kind, goalId, line);
        var row = Assert.Single(ReadRows(log.Writer.CurrentPath));
        Assert.Equal("goal-escalation", row.GetProperty("eventKind").GetString());
        if (eligible)
            Assert.False(row.TryGetProperty("operator", out _));
        else
            Assert.Equal("decision", row.GetProperty("operator").GetString());
    }

    private const string DependencyReason = "reason=dependency_escalated:_12345678";

    [Theory]
    [InlineData("GOAL goal=abcdef12 result=held author-eligible=true " + DependencyReason, null)]
    [InlineData("GOAL goal=abcdef12 result=held " + DependencyReason, "decision")]
    [InlineData("GOAL goal=abcdef12 result=held author-eligible=true author-eligible=true " + DependencyReason, "decision")]
    [InlineData("GOAL goal=abcdef12 result=held Author-eligible=true " + DependencyReason, "decision")]
    [InlineData("GOAL goal=abcdef12 result=held " + DependencyReason + " author-eligible=true", "decision")]
    [InlineData("GOAL goal=abcdef12 result=escalated author-eligible=true " + DependencyReason, "decision")]
    [InlineData("GOAL goal=abcdef12 result=held state=Failed author-eligible=true " + DependencyReason, "decision")]
    [InlineData("GOAL goal= result=held author-eligible=true " + DependencyReason, "decision")]
    [InlineData("GOAL goal=abcdef12 result=held author-eligible=true reason=dependency_escalated:", "decision")]
    [InlineData("GOAL goal=abcdef12 result=held author-eligible=true " + DependencyReason + " slot=slot-0", "decision")]
    public void DependencyHeldLineRequiresExactAuthorEligibility(string detail, string? expected) =>
        Assert.Equal(expected, ConductEventOperatorClassifier.Classify("goal-escalation", detail));

    private static (AgentOrchestratorKernel Kernel, Goal Goal, HumanInputRequest Wait) CreateDependencyWait()
    {
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Plan scoped change", AgentRole.Planner);
        var goal = kernel.CreateGoal("Resolve dependency", [task]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        var wait = kernel.RequestHumanInputDeduplicated(goal.Id, task.Id, "Which path?").Request;
        return (kernel, goal, wait);
    }

    [Fact]
    public void AuthorDependencyWaitEligibilityRequiresEveryOpenWaitAuthorOwned()
    {
        var (kernel, goal, wait) = CreateDependencyWait();
        var hold = $"dependency escalated: {goal.Id.Value[..8]}";
        bool Eligible(DateTimeOffset now, bool enabled = true) =>
            AuthorDependencyWaitEligibility.IsEligible(hold, kernel.Goals, kernel.HumanInputRequests, enabled, now);

        var now = wait.RequestedAt.AddSeconds(899);
        Assert.True(Eligible(now));
        Assert.False(Eligible(now, enabled: false));
        Assert.False(Eligible(wait.RequestedAt.AddSeconds(900)));
        Assert.False(Eligible(wait.RequestedAt.AddTicks(-1)));
        Assert.False(AuthorDependencyWaitEligibility.IsEligible(hold, [], kernel.HumanInputRequests, true, now));
        Assert.False(AuthorDependencyWaitEligibility.IsEligible(hold, [goal, goal], kernel.HumanInputRequests, true, now));
        Assert.False(AuthorDependencyWaitEligibility.IsEligible(hold + "x", kernel.Goals, kernel.HumanInputRequests, true, now));
        Assert.False(AuthorDependencyWaitEligibility.IsEligible(hold, kernel.Goals, [], true, now));

        kernel.SubmitHumanInput(wait.Id, "Use the existing path.");
        Assert.False(Eligible(now));
        var next = kernel.RequestHumanInputDeduplicated(goal.Id, wait.TaskId, "Which target?").Request;
        Assert.True(Eligible(next.RequestedAt));

        var other = kernel.RequestHumanInputDeduplicated(goal.Id, wait.TaskId, "Which evidence?",
            HumanWaitKind.ProspectiveAcceptanceEvidence).Request;
        Assert.False(Eligible(other.RequestedAt));
    }

    [Fact]
    public void DependencyHeldLogWithholdsOnlyAuthorEligibleDependencyWaits()
    {
        var (kernel, goal, wait) = CreateDependencyWait();
        var hold = $"dependency escalated: {goal.Id.Value[..8]}";
        using var log = new TestLog();
        foreach (var seconds in new[] { 899, 900 })
        {
            var line = AuthorDependencyWaitEligibility.FormatDependencyHeldLine("abcdef12", hold, kernel, true,
                wait.RequestedAt.AddSeconds(seconds));
            Assert.True(ConductProgressEventClassifier.TryClassify(line, out var kind, out var goalId));
            Assert.Equal("goal-escalation", kind);
            log.Writer.Append(kind, goalId, line);
        }
        var rows = ReadRows(log.Writer.CurrentPath).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.False(rows[0].TryGetProperty("operator", out _));
        Assert.Equal("decision", rows[1].GetProperty("operator").GetString());
    }

    [Fact]
    public void DependencyHeldLineRecordsOnceUntilAuthorWindowLapses()
    {
        var (kernel, goal, wait) = CreateDependencyWait();
        var hold = $"dependency escalated: {goal.Id.Value[..8]}";
        var previous = new Dictionary<string, string>();
        var lines = new List<string>();
        bool Record(int seconds)
        {
            var line = AuthorDependencyWaitEligibility.FormatDependencyHeldLine("abcdef12", hold, kernel, true,
                wait.RequestedAt.AddSeconds(seconds));
            return ConductorBatchLoop.RecordChangedDisposition("abcdef12", line, previous, lines);
        }

        Assert.True(Record(0));
        Assert.False(Record(899));
        var reason = $"reason=dependency_escalated:_{goal.Id.Value[..8]}";
        Assert.Equal($"GOAL goal=abcdef12 result=held author-eligible=true {reason}", Assert.Single(lines));
        Assert.True(Record(900));
        Assert.Equal(2, lines.Count);
        Assert.Equal($"GOAL goal=abcdef12 result=held {reason}", lines[1]);
        Assert.Equal("decision", ConductEventOperatorClassifier.Classify("goal-escalation", lines[1]));
    }

    private const string FailedCommit = "0123456789abcdef0123456789abcdef01234567";
    private const string HeldRevert = "ACTIVATION_MAIN_REVERT_HELD failedCommit=" + FailedCommit + " reason=";
    private const string HeldNonMerge = HeldRevert + "failed commit is not a two-parent merge";
    private const string Reverted = "ACTIVATION_MAIN_REVERTED failedCommit=" + FailedCommit
        + " revertCommit=abcdef0123456789abcdef0123456789abcdef01";

    [Theory]
    [InlineData("loop-handoff", HeldNonMerge, "decision")]
    [InlineData("loop-handoff", HeldRevert + "fixture hold", "decision")]
    [InlineData("loop-handoff", HeldRevert + "compensation failed (InvalidOperationException)", "decision")]
    [InlineData("loop-handoff", "ACTIVATION_MAIN_REVERT_HELD_EXTRA failedCommit=a", null)]
    [InlineData("loop-handoff", " " + HeldNonMerge, null)]
    [InlineData("other", HeldNonMerge, null)]
    [InlineData("loop-handoff", Reverted, null)]
    [InlineData("loop-handoff", Reverted + " goal=2f3771a0 reusableCommits=" + FailedCommit, null)]
    [InlineData("loop-handoff", "ACTIVATION_MAIN_REVERT_REFILED failedCommit=a revertedGoal=2f3771a0 newGoal=b", null)]
    public void Classify_ActivationMainRevertEvent_ReturnsOperatorClass(string eventKind, string detail, string? expected)
    {
        Assert.Equal(expected, ConductEventOperatorClassifier.Classify(eventKind, detail));
    }

    [Fact]
    public void Classify_HeldActivationMainRevertLog_IsDecision()
    {
        using var log = new TestLog();
        log.Writer.Append("loop-handoff", null, HeldNonMerge);
        AssertLoggedClass(log.Writer.CurrentPath, "loop-handoff", HeldNonMerge, "decision");
    }

    [Fact]
    public void Classify_PushHoldFromAdoptedBuildPushTrigger_IsDecision()
    {
        using var log = new TestLog();
        var trigger = new AdoptedBuildPushTrigger(
            () => ConductorAutonomyPolicy.Conservative with { AdoptedBuildPushEnabled = true },
            _ => Assert.Fail("A failed adoption must hold the push."),
            line => log.Writer.Append("loop-handoff", null, line), _ => { });
        trigger.OnFinalized(new string('c', 40), "", "failed-project");
        AssertLoggedClass(log.Writer.CurrentPath, "loop-handoff", "ADOPTED_BUILD_PUSH_HELD ", "decision");
    }

    [Theory]
    [InlineData(false, "loop-handoff", "SUPERVISOR_ESCALATED ")]
    [InlineData(true, "supervisor-handoff", "SUPERVISOR_HANDOFF_ABANDONED ")]
    public async Task Classify_ContinuitySupervisorDecisionLog_IsDecision(bool abandoned, string kind, string prefix)
    {
        using var log = new TestLog();
        await SupervisorRestartCapScenarioTests.WriteOperatorClassificationFixture(log.Writer, abandoned);
        AssertLoggedClass(log.Writer.CurrentPath, kind, prefix, "decision");
    }

    [Theory]
    [InlineData(false, "kind=ask-owner")]
    [InlineData(true, "kind=model-failure")]
    public async Task Classify_StewardHostDecisionLog_IsDecision(bool modelFailure, string token)
    {
        using var harness = new StewardHarness("A");
        harness.Seed("A");
        if (modelFailure)
            harness.Model.Fail(new InvalidOperationException("model fixture failure"));
        else
            harness.Model.Reply("""{"kind":"ask-owner","question":"Which repair?","evidenceReferences":["worker-output=receipt-1"]}""");
        try
        {
            harness.Host.ServiceTick(harness.Kernel);
            Assert.NotNull(harness.Host.CurrentRound);
            await harness.Model.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            // ServiceTick harvests a completed fault as a model-failure event.
            var round = harness.Host.CurrentRound!;
            await Task.WhenAny(round).WaitAsync(TimeSpan.FromSeconds(30));
            harness.Host.ServiceTick(harness.Kernel);
            AssertLoggedClass(harness.ConductPath, "steward", $" {token} ", "decision");
        }
        finally { harness.Host.Stop(); }
    }

    [Fact]
    public async Task Classify_StewardHostCloseLog_IsOutcome()
    {
        using var harness = new StewardCaseDHarness();
        harness.Seed(rejection: false);
        ConductorBatchLoopTestsStewardCaseDClose.ReplyClose(harness);
        await ConductorBatchLoopTestsStewardCaseDClose.Harvest(harness);
        AssertLoggedClass(harness.ConductPath, "steward", " kind=close ", "outcome");
    }

    [Fact]
    public void Classify_LandingApprovalTrackerLog_ClassifiesHeldAndReleased()
    {
        using var log = new TestLog();
        var goal = new string('a', 32);
        var candidate = new string('b', 40);
        var result = new LandingDenylistOwnerGate.Result([new("landing-policy", "config/landing-denylist.json")],
            "v1:fixture", false, "fixture hold");
        log.Writer.ApprovalHolds.Observe([new(goal, candidate, result)]);
        log.Writer.ApprovalHolds.Observe([new(goal, candidate, result with { Approved = true })]);
        AssertLoggedClass(log.Writer.CurrentPath, "landing-approval-held", "LANDING_APPROVAL_HELD ", "decision");
        AssertLoggedClass(log.Writer.CurrentPath, "landing-approval-released", "LANDING_APPROVAL_RELEASED ", "outcome");
    }

    private static void AssertLoggedClass(string path, string kind, string selection, string expected)
    {
        var row = Assert.Single(ReadRows(path), row =>
            row.GetProperty("eventKind").GetString() == kind &&
            row.GetProperty("detail").GetString()!.Contains(selection, StringComparison.Ordinal));
        Assert.Equal(expected, ConductEventOperatorClassifier.Classify(kind, row.GetProperty("detail").GetString()!));
        Assert.Equal(expected, row.GetProperty("operator").GetString());
    }

    private static IEnumerable<JsonElement> ReadRows(string path) => File.ReadLines(path).Select(line =>
    {
        using var document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    });

    private sealed class TestLog : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("conduct-classification-");
        internal ConductEventLogWriter Writer { get; }

        internal TestLog() => Writer = new(Path.Combine(_root.FullName, "conduct-events.log"));
        public void Dispose() => _root.Delete(recursive: true);
    }
}
