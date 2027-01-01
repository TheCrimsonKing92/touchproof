using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using static LandingExecutorGitFixture;

[Collection("IsolatedProcessSpawningShardF")]
public sealed class OperatorEvidenceWaitAnswerOutcomeTests
{
    private const string Candidate = "0123456789abcdef0123456789abcdef01234567";
    private const string Scope = "observe the candidate";
    private const string Answer = "I have read the evidence request.";

    [Fact]
    public async Task PendingOperatorObligationAnswerReportsObligationStateAndRecordCommand()
    {
        using var harness = new Harness(CriterionEvidenceOwner.Operator);
        var (timelineOutcome, appliedOutcome) = await harness.ApplyAnswer();
        var command = $"`criterion-evidence-record --goal {harness.Goal.Id.Value} {harness.Obligation.Id} operator " +
            $"{Candidate} <receipt-id> \"{Scope}\" <passed|failed> <detail>`";

        Assert.Contains(harness.Obligation.Id, timelineOutcome, StringComparison.Ordinal);
        Assert.Contains("state=Pending", timelineOutcome, StringComparison.Ordinal);
        Assert.Contains(command, timelineOutcome, StringComparison.Ordinal);
        Assert.StartsWith($"Applied answer to goal {harness.Goal.Id.Value[..8]}.", appliedOutcome, StringComparison.Ordinal);
        Assert.EndsWith(timelineOutcome, appliedOutcome, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PendingOperatorObligationAnswerCompletesWaitWithoutChangingObligation()
    {
        using var harness = new Harness(CriterionEvidenceOwner.Operator);
        var before = harness.Goal.CriterionEvidenceObligations.ToArray();
        Assert.False(harness.Request.IsCompleted);

        var (timelineOutcome, _) = await harness.ApplyAnswer();

        Assert.True(harness.Request.IsCompleted);
        Assert.Equal(Answer, harness.Request.Answer);
        Assert.Equal(before, harness.Goal.CriterionEvidenceObligations.ToArray());
        Assert.Contains($"obligation {harness.Obligation.Id} state=Pending", timelineOutcome, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonOperatorCriterionWaitAnswerOutcomeIsApplied()
    {
        using var harness = new Harness(CriterionEvidenceOwner.Acceptance);

        var (timelineOutcome, appliedOutcome) = await harness.ApplyAnswer();

        Assert.Equal("applied", timelineOutcome);
        Assert.Equal($"Applied answer to goal {harness.Goal.Id.Value[..8]}.", appliedOutcome);
    }

    [Fact]
    public async Task SatisfiedOperatorObligationAnswerOutcomeIsApplied()
    {
        using var harness = new Harness(CriterionEvidenceOwner.Operator);
        var satisfied = harness.Kernel.RecordCriterionEvidence(harness.Goal.Id, harness.Obligation.Id,
            CriterionEvidenceOwner.Operator, Candidate, "passed-observation", Scope, true, "Observed the candidate.");
        Assert.True(satisfied.HasSatisfiedEvidenceFor(Candidate));

        var (timelineOutcome, appliedOutcome) = await harness.ApplyAnswer();

        Assert.Equal("applied", timelineOutcome);
        Assert.Equal($"Applied answer to goal {harness.Goal.Id.Value[..8]}.", appliedOutcome);
    }

    [Fact]
    public async Task StaleOperatorObligationAnswerReportsRecordedStateAndBoundCandidate()
    {
        using var harness = new Harness(CriterionEvidenceOwner.Operator);
        var satisfied = harness.Kernel.RecordCriterionEvidence(harness.Goal.Id, harness.Obligation.Id,
            CriterionEvidenceOwner.Operator, Candidate, "passed-observation", Scope, true, "Observed the candidate.");
        Assert.True(satisfied.HasSatisfiedEvidenceFor(Candidate));
        harness.GoalHead = "fedcba9876543210fedcba9876543210fedcba98";

        var (timelineOutcome, appliedOutcome) = await harness.ApplyAnswer();

        Assert.Contains($"obligation {satisfied.Id} state=Satisfied", timelineOutcome, StringComparison.Ordinal);
        Assert.Contains($"`criterion-evidence-record --goal {harness.Goal.Id.Value} {satisfied.Id} operator " +
            $"{Candidate} <receipt-id> \"{Scope}\" <passed|failed> <detail>`", timelineOutcome, StringComparison.Ordinal);
        Assert.EndsWith(timelineOutcome, appliedOutcome, StringComparison.Ordinal);
    }

    private const string NewHead = "fedcba9876543210fedcba9876543210fedcba98";

    [Fact]
    public async Task StaleOperatorObligationAnswerAfterHeadGateRebindsToGatedHead()
    {
        using var harness = new Harness(CriterionEvidenceOwner.Operator) { GoalHead = NewHead };
        harness.WriteGate();
        var (outcome, _) = await harness.ApplyAnswer();

        Assert.Equal(NewHead, harness.Current.ExpectedCandidateSha);
        Assert.Contains($"criterion-evidence-record --goal {harness.Goal.Id.Value} {harness.Obligation.Id} operator {NewHead} <receipt-id>", outcome);
        Assert.DoesNotContain($"operator {Candidate} <receipt-id>", outcome);
    }

    [Fact]
    public async Task AnswerDrivenRebindOmitsMapCommandAndReplayRebindsOnce()
    {
        using var harness = new Harness(CriterionEvidenceOwner.Operator) { GoalHead = NewHead };
        harness.WriteGate();
        var (first, replay) = await harness.ApplyAndReplay();

        Assert.Contains($"rebound from {Candidate} to gated candidate {NewHead}", first);
        Assert.DoesNotContain("criterion-evidence-map", first);
        Assert.DoesNotContain("rebound from", replay);
        Assert.DoesNotContain("criterion-evidence-map", replay);
        Assert.Contains($"operator {NewHead} <receipt-id>", replay);
        Assert.Equal(NewHead, harness.Current.ExpectedCandidateSha);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnswerLeavesObligationUnchangedWhenAlreadyBoundOrHeadUngated(bool alreadyBound)
    {
        using var harness = new Harness(CriterionEvidenceOwner.Operator);
        if (alreadyBound)
            harness.WriteGate();
        else
            harness.GoalHead = NewHead;

        var (outcome, _) = await harness.ApplyAnswer();

        Assert.Equal(harness.Obligation, harness.Current);
        Assert.Contains($"criterion-evidence-record --goal {harness.Goal.Id.Value} {harness.Obligation.Id} operator {Candidate} <receipt-id>", outcome);
    }

    [Fact]
    public async Task AnswerDrivenRebindCarriesEligibleSatisfiedOperatorRecord()
    {
        var repository = CreateGitRepository();
        try
        {
            ReadGit(repository, "checkout", "-b", "original");
            AppendCommit(repository, "src/change.txt", "change");
            var original = ReadGit(repository, "rev-parse", "HEAD");
            ReadGit(repository, "checkout", "main");
            AppendCommit(repository, "advance.txt", "advance");
            ReadGit(repository, "checkout", "-b", "replacement");
            AppendCommit(repository, "src/change.txt", "change");
            var replacement = ReadGit(repository, "rev-parse", "HEAD");

            using var harness = new Harness(CriterionEvidenceOwner.Operator, original, repository);
            harness.Kernel.RecordCriterionEvidence(harness.Goal.Id, harness.Obligation.Id,
                CriterionEvidenceOwner.Operator, original, "observation", Scope, true, "Observed the candidate.");
            harness.GoalHead = replacement;
            harness.WriteGate();

            var (outcome, _) = await harness.ApplyAnswer();

            Assert.Equal(replacement, harness.Current.ExpectedCandidateSha);
            Assert.True(harness.Current.HasSatisfiedEvidenceFor(replacement));
            Assert.Equal($"observation:carried:{replacement}", harness.Current.ReceiptId);
            Assert.Contains($"rebound from {original} to gated candidate {replacement}", outcome);
        }
        finally
        {
            TryDeleteDirectory(repository);
        }
    }

    private sealed class Harness : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"operator-evidence-answer-{Guid.NewGuid():N}");
        private readonly SqliteOperatorIntentStore _intents;
        private readonly OperatorIntentCoordinator _coordinator;

        internal Harness(CriterionEvidenceOwner owner, string initial = Candidate, string? repository = null)
        {
            const string criterion = "Observe the candidate";
            const string question = "Can you provide evidence for the second criterion?";
            const string evidenceKey = "candidate-observation";
            const int criterionNumber = 2;
            var planner = new TaskSpec(TaskId.New(), "Plan", AgentRole.Planner);
            Goal = Kernel.CreateGoal("Verify the candidate", [planner]);
            var isOperator = owner == CriterionEvidenceOwner.Operator;
            var spec = new RefinedSpec("Verify two criteria", ["Check the implementation", criterion],
                VerificationClass.TestVerifiable, [], [])
            {
                OperatorOwnedAcceptanceCriteria = isOperator ? [criterion] : []
            };
            var version = Kernel.RecordGoalRefinement(Goal.Id, spec);
            Obligation = Kernel.MapCriterionEvidenceOwner(Goal.Id, criterionNumber - 1, version.Version, owner,
                "operator", isOperator ? Scope : null, expectedCandidateSha: initial);
            Kernel.ActivateGoal(Goal.Id, AgentCatalog.Default().Agents);

            var evidenceOwner = isOperator ? "operator" : "acceptance-gate";
            var evidence = new PlannerEvidencePayload(criterionNumber, evidenceKey, "post-implementation",
                evidenceOwner, criterion, "Collect evidence for the candidate", null, null, null);
            var identity = new PlannerEvidenceIdentity(Goal.Id.Value, planner.Id.Value, Goal.AuthoritativeBrief.Version,
                criterionNumber, evidenceKey);
            Request = Kernel.RequestHumanInputDeduplicated(Goal.Id, null, question,
                kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: evidenceOwner,
                plannerIdentity: identity, plannerEvidence: evidence).Request;

            Directory.CreateDirectory(_root);
            var workspace = OrchestratorWorkspace.ForDirectory(_root);
            _directory = workspace.OrchestratorDirectory;
            _intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
            _coordinator = CreateCoordinator(repository);
        }

        private readonly string _directory;
        internal CriterionEvidenceObligation Current => Assert.Single(Goal.CriterionEvidenceObligations);

        private OperatorIntentCoordinator CreateCoordinator(string? repository = null) =>
            new(_intents, goalHeadResolver: _ => GoalHead, orchestratorDirectory: _directory,
                decisions: CollaborationItemStore.ForDirectory(_directory), goalStateVersionResolver: _ => 0,
                rebindCarryContext: repository is null ? null : _ => (repository, "main"));

        internal void WriteGate()
        {
            var directory = Path.Combine(_directory, "acceptance-gate-attempts", Goal.Id.Value);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "head.trx"), "<TestRun />");
            File.WriteAllText(Path.Combine(directory, "head.attempt.json"), JsonSerializer.Serialize(new
            {
                attemptId = "head", goalId = Goal.Id.Value, kind = "gate", branchHeadSha = GoalHead,
                outcome = ConductorParallelAcceptanceAttemptOutcome.Passed,
                testResultPaths = new[] { "head.trx" }, completedAt = DateTimeOffset.UtcNow
            }));
        }

        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal Goal Goal { get; }
        internal string GoalHead { get; set; } = Candidate;
        internal CriterionEvidenceObligation Obligation { get; }
        internal HumanInputRequest Request { get; }

        private async Task<OperatorIntentRecord> EnqueueAnswer()
        {
            var payload = new AnswerOperatorIntentPayload(OperatorAnswerTargetKind.HumanInput, Request.Id.Value,
                Goal.Id.Value, $"  {Answer}  ", OperatorActorKind.Human);
            return await _intents.EnqueueAsync(new OperatorIntentRecord(Guid.NewGuid().ToString("N"),
                Guid.NewGuid().ToString("N"), OperatorIntentVerbs.Answer, Goal.Id.Value, null,
                JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [],
                "operator", "cli", "local-process", DateTimeOffset.UtcNow));
        }

        internal async Task<(string First, string Replay)> ApplyAndReplay()
        {
            var intent = await EnqueueAnswer();
            Assert.True(_coordinator.ExecutePending(Kernel, Goal).MutatedGoalState);
            var first = Assert.Single(Goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == intent.Id);
            var snapshot = Kernel.ExportSnapshot();
            var stored = Assert.Single(snapshot.Goals);
            var restored = AgentOrchestratorKernel.FromSnapshot(snapshot with
            {
                Goals = [stored with { Timeline = stored.Timeline.Where(entry => entry.OperatorIntentApplied?.IntentId != intent.Id).ToArray() }]
            });
            var goal = restored.GetGoal(Goal.Id);
            var coordinator = CreateCoordinator();
            Assert.True(coordinator.ExecutePending(restored, goal).MutatedGoalState);
            coordinator.CompletePersisted([goal.Id]);
            var replay = Assert.Single(goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == intent.Id);
            Assert.Equal(NewHead, Current.ExpectedCandidateSha);
            var replayed = Assert.Single(goal.CriterionEvidenceObligations);
            Assert.Equal(Current.ExpectedCandidateSha, replayed.ExpectedCandidateSha);
            Assert.Equal(Current.RecordedAt, replayed.RecordedAt);
            Assert.Equal(Current.PriorReceipts?.Count, replayed.PriorReceipts?.Count);
            return (Assert.IsType<string>(first.OperatorIntentApplied!.Outcome),
                Assert.IsType<string>(replay.OperatorIntentApplied!.Outcome));
        }

        internal async Task<(string Timeline, string Applied)> ApplyAnswer()
        {
            var intent = await EnqueueAnswer();
            Assert.True(_coordinator.ExecutePending(Kernel, Goal).MutatedGoalState);
            _coordinator.CompletePersisted([Goal.Id]);

            var applied = await _intents.GetAsync(intent.Id);
            Assert.NotNull(applied);
            Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
            Assert.NotNull(applied.Outcome);
            var marker = Assert.Single(Goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == intent.Id);
            return (Assert.IsType<string>(marker.OperatorIntentApplied!.Outcome), applied.Outcome);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
