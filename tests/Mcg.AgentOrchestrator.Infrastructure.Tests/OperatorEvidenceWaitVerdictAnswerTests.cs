using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case uses its own workspace, attempt files and intent store.
public sealed class OperatorEvidenceWaitVerdictAnswerTests : CliCommandTestBase
{
    private const string Candidate = "0123456789abcdef0123456789abcdef01234567";
    private const string OtherCandidate = "fedcba9876543210fedcba9876543210fedcba98";
    private const string Scope = "observe the candidate";
    private const string Answer = "The candidate meets the visual requirement.";
    private static readonly DateTimeOffset FirstGate = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PassedVerdictUsesLatestPassedGateForBoundCandidateInOneIntent(bool repl)
    {
        using var scenario = new Scenario();
        scenario.WriteGate("earlier-pass", FirstGate);
        scenario.WriteGate("selected-pass", FirstGate.AddMinutes(1));
        scenario.WriteGate("later-failure", FirstGate.AddMinutes(2), passed: false);
        scenario.WriteGate("other-candidate", FirstGate.AddMinutes(3), candidate: OtherCandidate);
        var otherObligation = scenario.Goal.CriterionEvidenceObligations.Single(item => item.CriterionIndex == 0);
        if (repl)
        {
            var parts = CliArgumentParser.SplitCommand(
                $"attention answer {scenario.Goal.Id.Value[..8]} {scenario.Request.Id.Value} {Answer} --VERDICT=PASSED --verdict passed");
            ExecuteCliAndCapture(parts, scenario.Kernel, scenario.Workspace);
        }
        else
        {
            Submit(scenario, "--VERDICT=PASSED", "--verdict", "passed");
        }
        var intent = await scenario.SingleIntent();
        var payload = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options);
        Assert.NotNull(payload);
        Assert.Equal(OperatorEvidenceVerdict.Passed, payload.Verdict);
        Assert.Equal(Answer, payload.Text);

        var applied = await scenario.Apply();

        Assert.Equal(CriterionEvidenceState.Satisfied, scenario.CurrentObligation.State);
        Assert.Equal(Candidate, scenario.CurrentObligation.CandidateSha);
        Assert.Equal("selected-pass", scenario.CurrentObligation.ReceiptId);
        Assert.Equal(Answer, scenario.CurrentObligation.Detail);
        Assert.Equal(Scope, scenario.CurrentObligation.RequiredScope);
        Assert.Equal(otherObligation, scenario.Goal.CriterionEvidenceObligations.Single(item => item.Id == otherObligation.Id));
        Assert.Contains($"obligation {scenario.ObligationId} state=Satisfied", applied.Outcome);
        Assert.Equal(intent.Id, applied.Id);
    }

    [Fact]
    public async Task FailedVerdictRecordsAnswerAndReportsFailedState()
    {
        using var scenario = new Scenario();
        scenario.WriteGate("passed-gate", FirstGate);
        var answerPath = Path.Combine(scenario.Workspace.ExecutionDirectory, "operator verdict.txt");
        File.WriteAllText(answerPath, Answer);
        var parts = CliArgumentParser.NormalizeArgs(
            ["attention", "answer", scenario.Request.Id.Value, "--verdict", "failed", "--text-file", answerPath]);
        ExecuteCliAndCapture(parts, scenario.Kernel, scenario.Workspace);

        var applied = await scenario.Apply();

        Assert.Equal(CriterionEvidenceState.Failed, scenario.CurrentObligation.State);
        Assert.Equal("passed-gate", scenario.CurrentObligation.ReceiptId);
        Assert.Equal(Answer, scenario.CurrentObligation.Detail);
        Assert.Contains($"obligation {scenario.ObligationId} state=Failed", applied.Outcome);
    }

    [Fact]
    public async Task PassedVerdictRecordsAgainstNextGateAndReleasesEvidenceHold()
    {
        using var scenario = new Scenario();
        Submit(scenario, "--verdict", "passed");
        var applied = await scenario.Apply();
        Assert.Equal(CriterionEvidenceState.Pending, scenario.CurrentObligation.State);
        Assert.Null(scenario.CurrentObligation.ReceiptId);

        scenario.WriteGate("next-pass", scenario.AfterAnswer, includeTestResults: false);
        Assert.Null(scenario.RunGate("next-pass"));

        Assert.Equal(CriterionEvidenceState.Satisfied, scenario.CurrentObligation.State);
        Assert.Equal("next-pass", scenario.CurrentObligation.ReceiptId);
        Assert.Equal(Answer, scenario.CurrentObligation.Detail);
        Assert.Empty(scenario.Goal.GetLandingPrerequisiteObligations(Candidate));
        Assert.Equal(applied.Id, (await scenario.SingleIntent()).Id);
    }

    [Fact]
    public async Task FailedVerdictRecordsAgainstNextGateAndKeepsEvidenceHold()
    {
        using var scenario = new Scenario();
        Submit(scenario, "--verdict", "failed");
        await scenario.Apply();
        Assert.Equal(CriterionEvidenceState.Pending, scenario.CurrentObligation.State);
        Assert.Null(scenario.CurrentObligation.ReceiptId);

        scenario.WriteGate("next-pass", scenario.AfterAnswer);
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(scenario.RunGate("next-pass"));

        Assert.Equal(CriterionEvidenceState.Failed, scenario.CurrentObligation.State);
        Assert.Equal("next-pass", scenario.CurrentObligation.ReceiptId);
        Assert.Equal(Answer, scenario.CurrentObligation.Detail);
        Assert.Contains($"{scenario.CurrentObligation.DisplayLabel}:Operator:Failed", hold.Reason);
    }

    [Fact]
    public async Task AppliedOutcomePromisesNextPassedGateWithoutManualRecordCommand()
    {
        using var scenario = new Scenario();
        var before = scenario.Goal.CriterionEvidenceObligations.ToArray();
        Submit(scenario, "--idempotency-key", "same-answer", "--verdict", "passed");
        var first = await scenario.Apply(complete: false);
        Assert.True(scenario.Request.IsCompleted);
        Assert.Equal(before, scenario.Goal.CriterionEvidenceObligations.ToArray());
        var firstOutcome = Assert.Single(scenario.Goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == first.Id)
            .OperatorIntentApplied!.Outcome;
        Assert.Contains("state=Pending", firstOutcome);
        Assert.Contains($"will be recorded against the next passed gate for candidate {Candidate}", firstOutcome);
        Assert.DoesNotContain("criterion-evidence-record", firstOutcome);

        scenario.WriteGate("later-pass", scenario.AfterAnswer);
        scenario.RestoreWithoutTimelineMarker(first.Id);

        var applied = await scenario.Apply();
        Submit(scenario, "--idempotency-key", "same-answer", "--verdict", "passed");
        Assert.Equal(first.Id, (await scenario.SingleIntent()).Id);
        Assert.EndsWith(firstOutcome!, applied.Outcome, StringComparison.Ordinal);
        Assert.Equal(CriterionEvidenceState.Pending, scenario.CurrentObligation.State);
        Assert.Null(scenario.CurrentObligation.ReceiptId);
    }

    [Fact]
    public async Task DeferredVerdictIgnoresFailedAndUnrelatedAttemptsAndRecordsOnce()
    {
        using var scenario = new Scenario();
        Submit(scenario, "--verdict", "passed");
        await scenario.Apply();
        var pending = scenario.CurrentObligation;

        scenario.WriteGate("failed-gate", scenario.AfterAnswer, passed: false);
        scenario.WriteGate("other-candidate", scenario.AfterAnswer, candidate: OtherCandidate);
        Assert.NotNull(scenario.RunGate("failed-gate", passed: false));
        Assert.NotNull(scenario.RunGate("failed-gate"));
        Assert.NotNull(scenario.RunGate("other-candidate"));
        Assert.Equal(pending, scenario.CurrentObligation);

        scenario.WriteGate("next-pass", scenario.AfterAnswer.AddMinutes(1));
        Assert.Null(scenario.RunGate("next-pass"));
        var recorded = scenario.CurrentObligation;
        Assert.Equal(CriterionEvidenceState.Satisfied, recorded.State);
        Assert.Equal("next-pass", recorded.ReceiptId);
        Assert.Null(scenario.RunGate("next-pass"));
        Assert.Equal(recorded, scenario.CurrentObligation);
        Assert.True(scenario.CurrentObligation.PriorReceipts is null or { Count: 0 });
    }

    [Fact]
    public async Task DeferredVerdictDoesNotFollowReboundObligation()
    {
        using var scenario = new Scenario();
        Submit(scenario, "--verdict", "passed");
        await scenario.Apply();
        var original = scenario.CurrentObligation;
        var rebound = scenario.Kernel.MapCriterionEvidenceOwner(scenario.Goal.Id, original.CriterionIndex,
            original.CriterionVersion, CriterionEvidenceOwner.Operator, "operator", Scope, expectedCandidateSha: OtherCandidate);
        Assert.Equal(original.Id, rebound.Id);
        Assert.Equal(OtherCandidate, rebound.ExpectedCandidateSha);

        scenario.WriteGate("replacement-pass", scenario.AfterAnswer, candidate: OtherCandidate);
        Assert.NotNull(scenario.RunGate("replacement-pass", candidate: OtherCandidate));
        Assert.Equal(rebound, scenario.CurrentObligation);
        Assert.Null(scenario.CurrentObligation.ReceiptId);
    }

    [Fact]
    public async Task RestartRecordsOneReceiptFromEarliestPassedGateAfterAnswer()
    {
        using var scenario = new Scenario();
        Submit(scenario, "--verdict", "passed");
        var applied = await scenario.Apply();
        Assert.Null(scenario.CurrentObligation.ReceiptId);
        scenario.Restart();
        Assert.Equal(Answer, scenario.Request.Answer);

        scenario.WriteGate("later-pass", scenario.AfterAnswer.AddMinutes(1));
        scenario.WriteGate("first-pass", scenario.AfterAnswer);
        scenario.WriteGate("backfilled-earlier-pass", scenario.AfterAnswer.AddMinutes(-2));
        Assert.Null(scenario.RunGate("later-pass"));
        var recorded = scenario.CurrentObligation;
        Assert.Equal(CriterionEvidenceState.Satisfied, recorded.State);
        Assert.Equal("first-pass", recorded.ReceiptId);
        Assert.Equal(Answer, recorded.Detail);

        Assert.Null(scenario.RunGate("first-pass"));
        Assert.Equal(recorded, scenario.CurrentObligation);
        Assert.True(recorded.PriorReceipts is null or { Count: 0 });
        Assert.Equal(applied.Id, (await scenario.SingleIntent()).Id);
    }

    [Theory]
    [InlineData("passed", CriterionEvidenceState.Satisfied)]
    [InlineData("failed", CriterionEvidenceState.Failed)]
    public async Task ReconciledPassAfterRestartAppliesVerdictBeforeRepeatGateHold(
        string verdict, CriterionEvidenceState expectedState)
    {
        using var scenario = new Scenario();
        Submit(scenario, "--verdict", verdict);
        var applied = await scenario.Apply();
        scenario.Restart();
        scenario.Goal.SetStatus(GoalStatus.Verified);
        var directory = scenario.Workspace.OrchestratorDirectory;
        File.WriteAllText(Path.Combine(directory, "acceptance-manifest.json"), """
            { "version": 1, "checks": [{ "name": "check", "type": "command", "command": "git", "arguments": ["diff", "--check"] }] }
            """);
        var trx = Path.Combine(directory, "reconciled-pass.trx");
        File.WriteAllText(trx, """
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results><UnitTestResult testId="1" testName="Passes" outcome="Passed" /></Results>
              <ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
            </TestRun>
            """);
        var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(Path.Combine(directory, "acceptance-gate-attempts"),
            scenario.Workspace.IntegrationBranch, executionDirectory: scenario.Workspace.ExecutionDirectory,
            utcNow: () => scenario.AfterAnswer, runInline: true, acquireStableSlotLease: (_, _) => null)
        { ProjectHomeDirectory = directory };
        var candidate = ConductorParallelAcceptanceCandidate.Create(scenario.Goal, 0, ["src/example.cs"], Candidate, OtherCandidate);
        var policy = ConductorAutonomyPolicy.Conservative;
        var decision = coordinator.Evaluate(candidate, policy, (current, _, _, _, _) =>
            ConductorParallelAcceptanceRunResult.Accepted(current, new AcceptanceVerificationSummary(true, [],
                TestResultPaths: [trx], BranchHeadSha: Candidate, MainHeadSha: OtherCandidate)));
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, decision.Kind);
        // Drain retains the passed receipt without invoking landing completion.
        coordinator.MarkReconciled(decision.Attempt);
        Assert.Equal(decision.Attempt.AttemptId, coordinator.ReadHistoricalFullPass(candidate)?.AttemptId);
        Assert.Equal(CriterionEvidenceState.Pending, scenario.CurrentObligation.State);

        var changedGoalIds = new HashSet<GoalId>();
        var hold = PassedAcceptanceReceiptReplay.TryHoldRepeatSoloAcceptance(scenario.Goal, policy, null,
            coordinator, _ => (Candidate, OtherCandidate), _ => candidate, (_, _) => new MemoryStream(),
            _ => throw new InvalidOperationException("The goal mutation lease should be available."),
            scenario.Workspace.ExecutionDirectory, isConductorTick: true, bindingOnly: false, scenario.Kernel, directory,
            changedGoalIds);

        Assert.Equal(expectedState, scenario.CurrentObligation.State);
        Assert.Equal(decision.Attempt.AttemptId, scenario.CurrentObligation.ReceiptId);
        Assert.Equal(Answer, scenario.CurrentObligation.Detail);
        Assert.Equal(scenario.Goal.Id, Assert.Single(changedGoalIds));
        if (expectedState == CriterionEvidenceState.Satisfied)
            Assert.Null(hold);
        else
            Assert.Contains($"{scenario.CurrentObligation.DisplayLabel}:Operator:Failed",
                Assert.IsType<ConductorAdvanceOutcome.Held>(hold?.Outcome).Reason);
        Assert.Equal(applied.Id, (await scenario.SingleIntent()).Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerdictlessAnswersPreserveEveryObligationAndExistingOutcome(bool operatorOwned)
    {
        using var scenario = new Scenario(operatorOwned);
        scenario.WriteGate("passed-gate", FirstGate);
        var before = scenario.Goal.CriterionEvidenceObligations.ToArray();
        Submit(scenario);
        var intent = await scenario.SingleIntent();
        Assert.NotNull(JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options));
        using var payload = JsonDocument.Parse(intent.PayloadJson);
        Assert.False(payload.RootElement.TryGetProperty("verdict", out _));

        var applied = await scenario.Apply();

        Assert.Equal(before, scenario.Goal.CriterionEvidenceObligations.ToArray());
        var timeline = operatorOwned
            ? $"applied; obligation {scenario.ObligationId} state=Pending; Operator record: " +
              $"`criterion-evidence-record --goal {scenario.Goal.Id.Value} {scenario.ObligationId} operator " +
              $"{Candidate} <receipt-id> \"{Scope}\" <passed|failed> <detail>`"
            : "applied";
        var marker = Assert.Single(scenario.Goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == intent.Id);
        Assert.Equal(timeline, marker.OperatorIntentApplied!.Outcome);
        Assert.Equal($"Applied answer to goal {scenario.Goal.Id.Value[..8]}." + (operatorOwned ? " " + timeline : ""),
            applied.Outcome);

        scenario.WriteGate("next-pass", scenario.AfterAnswer);
        var hold = scenario.RunGate("next-pass");
        if (operatorOwned)
        {
            Assert.NotNull(hold);
            Assert.Equal(before.Single(item => item.Id == scenario.ObligationId), scenario.CurrentObligation);
        }
        else
        {
            // The gate-owned obligation records the same evidence as it would without an operator answer.
            Assert.Null(hold);
            Assert.Equal(CriterionEvidenceState.Satisfied, scenario.CurrentObligation.State);
            Assert.Equal($"full-acceptance:{Candidate}", scenario.CurrentObligation.ReceiptId);
            Assert.NotEqual(Answer, scenario.CurrentObligation.Detail);
        }
    }

    [Fact]
    public async Task AnswerAfterGatePassOnNewerHeadPrintsRebindBeforeGatedRecordCommand()
    {
        using var scenario = new Scenario();
        var bound = scenario.CurrentObligation;
        scenario.WriteGate("new-head", FirstGate, candidate: OtherCandidate);
        Submit(scenario);
        var directory = scenario.Workspace.OrchestratorDirectory;
        var coordinator = new OperatorIntentCoordinator(scenario.Intents, goalHeadResolver: _ => OtherCandidate,
            decisions: CollaborationItemStore.ForDirectory(directory), goalStateVersionResolver: _ => null,
            orchestratorDirectory: directory);

        Assert.True(coordinator.ExecutePending(scenario.Kernel, scenario.Goal).MutatedGoalState);
        coordinator.CompletePersisted([scenario.Goal.Id]);
        var applied = await scenario.SingleIntent();

        Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
        Assert.Equal(bound, scenario.CurrentObligation);
        var goalId = scenario.Goal.Id.Value;
        var rebind = $"criterion-evidence-map --goal {goalId} --criterion 2 --version {bound.CriterionVersion} " +
            $"operator \"{Scope}\" {bound.Id} {OtherCandidate}";
        var record = $"criterion-evidence-record --goal {goalId} {bound.Id} operator {OtherCandidate} <receipt-id>";
        Assert.Contains($"`{rebind}`; then Operator record: `{record}", applied.Outcome);
        Assert.DoesNotContain($"operator {Candidate} <receipt-id>", applied.Outcome);
    }

    [Fact]
    public async Task AppliedClarificationAnswerDoesNotRecordOperatorEvidence()
    {
        using var scenario = new Scenario(requestKind: HumanWaitKind.SpecClarification);
        var before = scenario.CurrentObligation;
        Submit(scenario);
        await scenario.Apply();
        Assert.Equal(Answer, scenario.Request.Answer);

        scenario.WriteGate("next-pass", scenario.AfterAnswer);
        Assert.NotNull(scenario.RunGate("next-pass"));
        Assert.Equal(before, scenario.CurrentObligation);
    }

    [Fact]
    public async Task LatestAppliedVerdictlessAnswerSupersedesDeferredVerdict()
    {
        using var scenario = new Scenario();
        Submit(scenario, "--verdict", "passed");
        var first = await scenario.Apply();
        var before = scenario.CurrentObligation;
        const string evidenceKey = "updated-observation";
        var replacement = scenario.Kernel.RequestHumanInputDeduplicated(scenario.Goal.Id, null,
            "Provide the updated observation.", kind: HumanWaitKind.ProspectiveAcceptanceEvidence,
            evidenceOwner: "operator",
            plannerIdentity: scenario.Request.PlannerIdentity! with { EvidenceKey = evidenceKey },
            plannerEvidence: scenario.Request.PlannerEvidence! with { EvidenceKey = evidenceKey }).Request;
        Assert.NotEqual(scenario.Request.Id, replacement.Id);

        ExecuteCliAndCapture(CliArgumentParser.NormalizeArgs(
            ["attention", "answer", replacement.Id.Value, "The observation is still in progress."]),
            scenario.Kernel, scenario.Workspace);
        var coordinator = OperatorIntentCoordinator.CreateDefault(scenario.Workspace);
        Assert.True(coordinator.ExecutePending(scenario.Kernel, scenario.Goal).MutatedGoalState);
        coordinator.CompletePersisted([scenario.Goal.Id]);
        var latest = Assert.Single(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value), item => item.Id != first.Id);
        Assert.Equal(OperatorIntentStatus.Applied, latest.Status);
        Assert.Contains("criterion-evidence-record", latest.Outcome);

        scenario.WriteGate("next-pass", replacement.AnsweredAt!.Value.AddMinutes(1));
        Assert.NotNull(scenario.RunGate("next-pass"));
        Assert.Equal(before, scenario.CurrentObligation);
    }

    [Theory]
    [InlineData(true, "failed")]
    [InlineData(false, "failed")]
    [InlineData(true, "passed")]
    public async Task ReplayedVerdictKeepsOriginalReceiptAcrossPartialApplication(bool evidencePersisted, string verdict)
    {
        using var scenario = new Scenario();
        scenario.WriteGate("original-pass", FirstGate);
        Submit(scenario, "--idempotency-key", "same-answer", "--verdict", verdict);
        var original = scenario.Kernel.ExportSnapshot();
        var first = await scenario.Apply(complete: false);
        var recordedAt = scenario.CurrentObligation.RecordedAt;
        scenario.WriteGate("later-pass", FirstGate.AddMinutes(1));
        scenario.RestoreWithoutTimelineMarker(first.Id, evidencePersisted ? null : original);

        var applied = await scenario.Apply();
        Submit(scenario, "--idempotency-key", "same-answer", "--verdict", verdict);
        Assert.Equal(first.Id, (await scenario.SingleIntent()).Id);

        var obligation = scenario.CurrentObligation;
        Assert.Equal(verdict == "passed" ? CriterionEvidenceState.Satisfied : CriterionEvidenceState.Failed, obligation.State);
        Assert.Equal("original-pass", obligation.ReceiptId);
        Assert.Equal(Answer, obligation.Detail);
        Assert.True(obligation.PriorReceipts is null or { Count: 0 });
        if (evidencePersisted)
            Assert.Equal(recordedAt, obligation.RecordedAt);
        Assert.Contains("with gate receipt original-pass", applied.Outcome);
    }

    [Theory]
    [InlineData("manual-receipt", true, Answer, "already satisfied by receipt 'manual-receipt'")]
    [InlineData("passed-gate", true, "Different observation.", "gate receipt 'passed-gate' already identifies different evidence")]
    [InlineData("passed-gate", false, Answer, "gate receipt 'passed-gate' already identifies different evidence")]
    public async Task ConflictingVerdictLeavesEvidenceWaitOpen(
        string receiptId, bool passed, string detail, string expectedReason)
    {
        using var scenario = new Scenario();
        scenario.WriteGate("passed-gate", FirstGate);
        scenario.Kernel.RecordCriterionEvidence(scenario.Goal.Id, scenario.ObligationId, CriterionEvidenceOwner.Operator,
            Candidate, receiptId, Scope, passed, detail);
        var before = scenario.Goal.CriterionEvidenceObligations.ToArray();
        var cliError = Assert.Throws<ArgumentException>(() => Submit(scenario, "--verdict", "passed"));
        Assert.StartsWith("--verdict ", cliError.Message, StringComparison.Ordinal);
        Assert.Contains(expectedReason, cliError.Message);
        Assert.Empty(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));
        Assert.False(scenario.Request.IsCompleted);

        var payload = new AnswerOperatorIntentPayload(OperatorAnswerTargetKind.HumanInput,
            scenario.Request.Id.Value, scenario.Goal.Id.Value, Answer, OperatorActorKind.Human,
            Verdict: OperatorEvidenceVerdict.Passed);
        var id = Guid.NewGuid().ToString("N");
        await scenario.Intents.EnqueueAsync(new OperatorIntentRecord(id, id, OperatorIntentVerbs.Answer,
            scenario.Goal.Id.Value, null, JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [],
            "operator", "cli", "local-process", DateTimeOffset.UtcNow));

        Assert.False(OperatorIntentCoordinator.CreateDefault(scenario.Workspace)
            .ExecutePending(scenario.Kernel, scenario.Goal).MutatedGoalState);
        var rejected = await scenario.SingleIntent();
        Assert.Equal(OperatorIntentStatus.Rejected, rejected.Status);
        Assert.Contains("--verdict", rejected.Outcome);
        Assert.Contains(expectedReason, rejected.Outcome);
        Assert.False(scenario.Request.IsCompleted);
        Assert.Equal(before, scenario.Goal.CriterionEvidenceObligations.ToArray());
        Assert.DoesNotContain(scenario.Goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IneligibleTargetIsRejectedByCliAndCoordinator(bool acceptanceEvidenceWait)
    {
        using var scenario = new Scenario(operatorOwned: false);
        var targetKind = OperatorAnswerTargetKind.HumanInput;
        var targetId = scenario.Request.Id.Value;
        if (!acceptanceEvidenceWait)
        {
            var clarification = await CollaborationItemStore.ForDirectory(scenario.Workspace.OrchestratorDirectory)
                .RaiseAsync(CollaborationItemType.Clarification, scenario.Goal.Id.Value,
                    "Clarify", "What is the requirement?", SpecClarificationKey.Build(scenario.Goal.Id, "verdict-test-clarification"));
            targetKind = OperatorAnswerTargetKind.Clarification;
            targetId = clarification.Id;
        }
        var before = scenario.Goal.CriterionEvidenceObligations.ToArray();
        var error = Assert.Throws<ArgumentException>(() =>
            ExecuteCliAndCapture(["attention", "answer", scenario.Goal.Id.Value[..8], targetId, Answer, "--verdict", "passed"],
                scenario.Kernel, scenario.Workspace));
        Assert.Equal("--verdict applies only to an evidence wait for an operator-owned criterion.", error.Message);
        Assert.Empty(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));

        var payload = new AnswerOperatorIntentPayload(targetKind, targetId, scenario.Goal.Id.Value, Answer,
            OperatorActorKind.Human, Verdict: OperatorEvidenceVerdict.Passed);
        var id = Guid.NewGuid().ToString("N");
        await scenario.Intents.EnqueueAsync(new OperatorIntentRecord(id, id, OperatorIntentVerbs.Answer,
            scenario.Goal.Id.Value, null, JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [],
            "operator", "cli", "local-process", DateTimeOffset.UtcNow));

        Assert.False(OperatorIntentCoordinator.CreateDefault(scenario.Workspace)
            .ExecutePending(scenario.Kernel, scenario.Goal).MutatedGoalState);
        var rejected = await scenario.SingleIntent();
        Assert.Equal(OperatorIntentStatus.Rejected, rejected.Status);
        Assert.Contains("--verdict", rejected.Outcome);
        Assert.False(scenario.Request.IsCompleted);
        Assert.Equal(before, scenario.Goal.CriterionEvidenceObligations.ToArray());
    }

    [Fact]
    public async Task CompletedGoalDeferredWaitRejectsDirectVerdict()
    {
        using var scenario = new Scenario();
        var waitId = PostLandingOperatorCheckTests.Request(scenario.Kernel, scenario.Goal,
            PostLandingOperatorCheck.Availability).Id;
        var goalId = scenario.Goal.Id;
        scenario.Kernel.ReplaceGoalWithSnapshot(scenario.Kernel.ExportGoalSnapshot(goalId) with { Status = GoalStatus.Completed });
        var payload = new AnswerOperatorIntentPayload(OperatorAnswerTargetKind.HumanInput, waitId.Value, goalId.Value,
            Answer, OperatorActorKind.Human, Verdict: OperatorEvidenceVerdict.Passed);
        var id = Guid.NewGuid().ToString("N");
        var intent = await scenario.Intents.EnqueueAsync(new OperatorIntentRecord(id, id, OperatorIntentVerbs.Answer,
            goalId.Value, null, JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [],
            "operator", "cli", "local-process", DateTimeOffset.UtcNow));
        var attempts = new ConductorParallelAcceptanceAttemptCoordinator(scenario.Workspace.OrchestratorDirectory, "main");

        var result = CompletedGoalDeferredWaitAnswer.Service(scenario.Kernel, scenario.Goal,
            OperatorIntentCoordinator.CreateDefault(scenario.Workspace), attempts, [intent]);

        Assert.Contains(intent.Id, result.HandledIntentIds);
        Assert.False(result.Mutated);
        Assert.False(scenario.Kernel.HumanInputRequests.Single(request => request.Id == waitId).IsCompleted);
        var stored = await scenario.SingleIntent();
        Assert.Equal(OperatorIntentStatus.Rejected, stored.Status);
        Assert.Contains("--verdict", stored.Outcome);
    }

    [Fact]
    public async Task CompletedGoalConfirmsPersistedVerdictWithoutRecordingAgain()
    {
        using var scenario = new Scenario();
        scenario.WriteGate("passed-gate", FirstGate);
        Submit(scenario, "--verdict", "passed");
        var first = await scenario.Apply(complete: false);
        var recordedAt = scenario.CurrentObligation.RecordedAt;
        var snapshot = scenario.Kernel.ExportSnapshot();
        var storedGoal = Assert.Single(snapshot.Goals);
        var reloaded = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = [storedGoal with { Status = GoalStatus.Completed }]
        });
        var goal = reloaded.GetGoal(scenario.Goal.Id);
        var attempts = new ConductorParallelAcceptanceAttemptCoordinator(scenario.Workspace.OrchestratorDirectory, "main");

        var result = CompletedGoalDeferredWaitAnswer.Service(reloaded, goal,
            OperatorIntentCoordinator.CreateDefault(scenario.Workspace), attempts, [first]);

        Assert.Contains(first.Id, result.HandledIntentIds);
        Assert.False(result.Mutated);
        var applied = await scenario.SingleIntent();
        Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
        Assert.Contains("state=Satisfied", applied.Outcome);
        var obligation = goal.CriterionEvidenceObligations.Single(item => item.Id == scenario.ObligationId);
        Assert.Equal("passed-gate", obligation.ReceiptId);
        Assert.Equal(recordedAt, obligation.RecordedAt);
        Assert.Single(goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == first.Id);
    }

    [Theory]
    [InlineData("--verdict")]
    [InlineData("--verdict", "--json")]
    [InlineData("--verdict=maybe")]
    [InlineData("--verdict", "passed", "--verdict=failed")]
    public async Task InvalidVerdictFlagLeavesAnswerUnqueued(params string[] flags)
    {
        using var scenario = new Scenario();
        var error = Assert.Throws<ArgumentException>(() => Submit(scenario, flags));
        Assert.StartsWith("--verdict ", error.Message, StringComparison.Ordinal);
        Assert.Empty(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));
        Assert.False(scenario.Request.IsCompleted);
    }

    private void Submit(Scenario scenario, params string[] flags) =>
        ExecuteCliAndCapture(CliArgumentParser.NormalizeArgs(["attention", "answer", scenario.Request.Id.Value, Answer, .. flags]),
            scenario.Kernel, scenario.Workspace);

    private sealed class Scenario : IDisposable
    {
        private readonly string _root = InfrastructureTestSupport.CreateTempDirectory();
        private readonly GoalId _goalId;
        private readonly HumanInputRequestId _requestId;

        internal Scenario(bool operatorOwned = true, HumanWaitKind requestKind = HumanWaitKind.ProspectiveAcceptanceEvidence)
        {
            Workspace = InfrastructureTestSupport.CreateSetUpWorkspace(_root);
            Intents = SqliteOperatorIntentStore.ForDirectories(Workspace.OrchestratorDirectory, Workspace.LogDirectory);
            const string criterion = "Observe the candidate";
            const string evidenceKey = "candidate-observation";
            const int criterionNumber = 2;
            var planner = new TaskSpec(TaskId.New(), "Plan", AgentRole.Planner);
            _goalId = Kernel.CreateGoal("Verify the candidate", [planner]).Id;
            var spec = new RefinedSpec("Verify two criteria", ["Check the implementation", criterion],
                VerificationClass.TestVerifiable, [], [])
            {
                OperatorOwnedAcceptanceCriteria = operatorOwned ? [criterion] : []
            };
            var version = Kernel.RecordGoalRefinement(_goalId, spec);
            Kernel.MapCriterionEvidenceOwner(_goalId, 0, version.Version, CriterionEvidenceOwner.Acceptance,
                "operator", null, expectedCandidateSha: Candidate);
            var owner = operatorOwned ? CriterionEvidenceOwner.Operator : CriterionEvidenceOwner.Acceptance;
            ObligationId = Kernel.MapCriterionEvidenceOwner(_goalId, criterionNumber - 1, version.Version, owner,
                "operator", operatorOwned ? Scope : null, expectedCandidateSha: Candidate).Id;
            Kernel.ActivateGoal(_goalId, AgentCatalog.Default().Agents);
            var evidenceOwner = operatorOwned ? "operator" : "acceptance-gate";
            var evidence = new PlannerEvidencePayload(criterionNumber, evidenceKey, "post-implementation",
                evidenceOwner, criterion, "Collect evidence for the candidate", null, null, null);
            var identity = new PlannerEvidenceIdentity(_goalId.Value, planner.Id.Value, Goal.AuthoritativeBrief.Version,
                criterionNumber, evidenceKey);
            _requestId = requestKind == HumanWaitKind.ProspectiveAcceptanceEvidence
                ? Kernel.RequestHumanInputDeduplicated(_goalId, null, "Provide evidence for the second criterion.",
                    kind: requestKind, evidenceOwner: evidenceOwner, plannerIdentity: identity, plannerEvidence: evidence).Request.Id
                : Kernel.RequestHumanInputDeduplicated(_goalId, null, "Clarify the second criterion.", kind: requestKind).Request.Id;
        }

        internal AgentOrchestratorKernel Kernel { get; private set; } = new();
        internal Goal Goal => Kernel.GetGoal(_goalId);
        internal HumanInputRequest Request => Kernel.HumanInputRequests.Single(item => item.Id == _requestId);
        internal OrchestratorWorkspace Workspace { get; }
        internal SqliteOperatorIntentStore Intents { get; }
        internal string ObligationId { get; }
        internal CriterionEvidenceObligation CurrentObligation =>
            Goal.CriterionEvidenceObligations.Single(item => item.Id == ObligationId);
        internal DateTimeOffset AfterAnswer => Request.AnsweredAt!.Value.AddMinutes(1);

        internal void WriteGate(
            string attemptId, DateTimeOffset completedAt, bool passed = true, string candidate = Candidate, bool includeTestResults = true)
        {
            var directory = Path.Combine(Workspace.OrchestratorDirectory, "acceptance-gate-attempts", _goalId.Value);
            Directory.CreateDirectory(directory);
            if (includeTestResults)
                File.WriteAllText(Path.Combine(directory, $"{attemptId}.trx"), "<TestRun />");
            File.WriteAllText(Path.Combine(directory, $"{attemptId}.attempt.json"), JsonSerializer.Serialize(new
            {
                attemptId,
                goalId = _goalId.Value,
                kind = "gate",
                branchHeadSha = candidate,
                outcome = passed ? ConductorParallelAcceptanceAttemptOutcome.Passed : ConductorParallelAcceptanceAttemptOutcome.Failed,
                testResultPaths = includeTestResults ? new[] { $"{attemptId}.trx" } : [],
                completedAt
            }));
        }

        internal ConductorAdvanceOutcome.Held? RunGate(string attemptId, bool passed = true, string candidate = Candidate) =>
            AcceptanceCriterionEvidence.RecordAndCreateHold(Goal,
                new AcceptanceVerificationSummary(passed, [], BranchHeadSha: candidate, AttemptId: attemptId),
                Kernel, Workspace.IntegrationBranch, executionDirectory: null, resolveHeads: _ => (candidate, null),
                orchestratorDirectory: Workspace.OrchestratorDirectory);

        internal void Restart() => Kernel = AgentOrchestratorKernel.FromSnapshot(Kernel.ExportSnapshot());

        internal async Task<OperatorIntentRecord> SingleIntent() =>
            Assert.Single(await Intents.ListForGoalAsync(_goalId.Value));

        internal async Task<OperatorIntentRecord> Apply(bool complete = true)
        {
            var coordinator = OperatorIntentCoordinator.CreateDefault(Workspace);
            Assert.True(coordinator.ExecutePending(Kernel, Goal).MutatedGoalState);
            if (complete)
                coordinator.CompletePersisted([_goalId]);
            var intent = await SingleIntent();
            Assert.Equal(complete ? OperatorIntentStatus.Applied : OperatorIntentStatus.Claimed, intent.Status);
            Assert.Single(Goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == intent.Id);
            return intent;
        }

        internal void RestoreWithoutTimelineMarker(string intentId, OrchestratorSnapshot? snapshot = null)
        {
            snapshot ??= Kernel.ExportSnapshot();
            var stored = Assert.Single(snapshot.Goals);
            Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
            {
                Goals = [stored with { Timeline = stored.Timeline.Where(entry => entry.OperatorIntentApplied?.IntentId != intentId).ToArray() }]
            });
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
