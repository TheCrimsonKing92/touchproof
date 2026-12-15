using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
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
    public async Task WithoutPassedGateAnswerAppliesAndLaterGateCannotChangeItsOutcome()
    {
        using var scenario = new Scenario();
        scenario.WriteGate("failed-gate", FirstGate, passed: false);
        scenario.WriteGate("other-candidate", FirstGate, candidate: OtherCandidate);
        var before = scenario.Goal.CriterionEvidenceObligations.ToArray();
        Submit(scenario, "--idempotency-key", "same-answer", "--verdict", "passed");
        var first = await scenario.Apply(complete: false);
        Assert.True(scenario.Request.IsCompleted);
        Assert.Equal(before, scenario.Goal.CriterionEvidenceObligations.ToArray());
        scenario.WriteGate("later-pass", FirstGate.AddMinutes(1));
        scenario.RestoreWithoutTimelineMarker(first.Id);

        var applied = await scenario.Apply();
        Submit(scenario, "--idempotency-key", "same-answer", "--verdict", "passed");
        Assert.Equal(first.Id, (await scenario.SingleIntent()).Id);

        Assert.Equal(CriterionEvidenceState.Pending, scenario.CurrentObligation.State);
        Assert.Null(scenario.CurrentObligation.ReceiptId);
        Assert.Contains("operator verdict not recorded", applied.Outcome);
        Assert.Contains($"no passed gate attempt exists for candidate {Candidate}", applied.Outcome);
        Assert.Contains("obligation remains pending", applied.Outcome);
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

        internal Scenario(bool operatorOwned = true)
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
            _requestId = Kernel.RequestHumanInputDeduplicated(_goalId, null, "Provide evidence for the second criterion.",
                kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: evidenceOwner,
                plannerIdentity: identity, plannerEvidence: evidence).Request.Id;
        }

        internal AgentOrchestratorKernel Kernel { get; private set; } = new();
        internal Goal Goal => Kernel.GetGoal(_goalId);
        internal HumanInputRequest Request => Kernel.HumanInputRequests.Single(item => item.Id == _requestId);
        internal OrchestratorWorkspace Workspace { get; }
        internal SqliteOperatorIntentStore Intents { get; }
        internal string ObligationId { get; }
        internal CriterionEvidenceObligation CurrentObligation =>
            Goal.CriterionEvidenceObligations.Single(item => item.Id == ObligationId);

        internal void WriteGate(string attemptId, DateTimeOffset completedAt, bool passed = true, string candidate = Candidate)
        {
            var directory = Path.Combine(Workspace.OrchestratorDirectory, "acceptance-gate-attempts", _goalId.Value);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, $"{attemptId}.trx"), "<TestRun />");
            File.WriteAllText(Path.Combine(directory, $"{attemptId}.attempt.json"), JsonSerializer.Serialize(new
            {
                attemptId,
                goalId = _goalId.Value,
                kind = "gate",
                branchHeadSha = candidate,
                outcome = passed ? ConductorParallelAcceptanceAttemptOutcome.Passed : ConductorParallelAcceptanceAttemptOutcome.Failed,
                testResultPaths = new[] { $"{attemptId}.trx" },
                completedAt
            }));
        }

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
