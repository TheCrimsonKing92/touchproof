using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns its repository, state and intent databases, and console capture.
public sealed class AttributionResolutionIntentTests
{
    [Theory]
    [InlineData("inherited")]
    [InlineData("introduced")]
    [InlineData("retired")]
    public async Task CliSubmission_TickAppliesResolutionAndPreservesEscalationAudit(string resolution)
    {
        using var fixture = new Fixture();
        var before = fixture.ReadAttribution();
        var intent = await fixture.SubmitFromCli(resolution);
        Assert.Equal(before, fixture.ReadAttribution());
        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, fixture.AdmissionDecline(fixture.LivePair!));

        await fixture.ApplyTick(intent, OperatorIntentStatus.Applied);

        var reopened = new SoloBaselineRepairStore(fixture.StorePath);
        var after = SoloBaselineRepairTransitions.ReadAttribution(reopened, fixture.EscalatedPair);
        Assert.Equal(SoloRepairAttributionState.AttributionAccepted, after.State);
        Assert.Equal(before.Detail, after.Detail);
        Assert.Equal(before.FirstWaitAt, after.FirstWaitAt);
        var audit = Assert.IsType<SoloRepairOperatorResolution>(
            SoloBaselineRepairTransitions.ReadOperatorResolution(reopened, fixture.EscalatedPair));
        Assert.Equal(resolution, audit.Resolution);
        Assert.Equal(Fixture.Explanation, audit.Explanation);
        Assert.Equal(Fixture.Evidence, audit.Evidence);
        Assert.Equal(intent.Id, audit.IntentId);
        Assert.Equal(Fixture.Now.UtcTicks, audit.AtUtcTicks);
        Assert.Null(SoloBaselineRepairTransitions.ReadEscalatedAttribution(
            reopened, fixture.Goal.Id.Value, fixture.EscalatedPair.Candidate, fixture.EscalatedPair.Main));

        var goal = fixture.Goal.Id.Value;
        if (resolution == "inherited")
        {
            var inherited = Assert.Single(reopened.ReadRepairCandidates(goal).Active);
            Assert.True(inherited.Inherited);
            Assert.Null(inherited.Reason);
            Assert.Equal(fixture.Finding.Proof, inherited.Proof);
            Assert.Equal(fixture.Finding.Key, inherited.Key);
            Assert.Equal(SoloRepairLinkState.Linked, reopened.ReadDependencies(goal)[inherited.GroupKey].State);
        }
        else if (resolution == "introduced")
        {
            var introduced = Assert.Single(reopened.ReadFindings(goal, introduced: true));
            Assert.False(introduced.Inherited);
            Assert.Null(introduced.Reason);
            Assert.Equal(fixture.Finding.Proof, introduced.Proof);
            Assert.Equal(fixture.Finding.Key, introduced.Key);
            Assert.Equal(SoloHoldReasons.RepairPending, fixture.AdmissionDecline(fixture.LivePair!));
        }
        else
        {
            var retirement = Assert.Single(reopened.ReadRetiredFindings(goal));
            Assert.Equal(fixture.Finding.Key, retirement.Finding.Key);
            Assert.Equal($"operator-resolution:{intent.Id}", retirement.SupersedingAttempt);
            Assert.Empty(reopened.ReadRepairCandidates(goal).Active);
        }
    }

    [Fact]
    public async Task OfflineApplication_LeavesResolutionPendingForTick()
    {
        using var fixture = new Fixture();
        var pending = await fixture.SubmitFromCli("retired");
        var before = fixture.ReadAttribution();

        Assert.IsType<OperatorIntentOfflineOutcome.Refused>(await fixture.ApplyOffline());
        Assert.Equal(OperatorIntentStatus.Pending, (await fixture.Intents.GetAsync(pending.Id))!.Status);
        Assert.Equal(before, fixture.ReadAttribution());
        Assert.Null(fixture.ReadResolution());
    }

    internal sealed class Fixture : IDisposable
    {
        internal const string Explanation = "  Reviewed the candidate and main results.\n";
        internal static readonly IReadOnlyList<string> Evidence = ["receipt:123", "artifact:comparison"];
        internal static readonly DateTimeOffset Now = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);
        private readonly SoloAttributedFailureRouteFixture _fixture = new();
        private readonly OrchestratorWorkspace _workspace;
        private readonly SqliteOrchestratorStateRepository _repository;
        private readonly AgentOrchestratorKernel _kernel;
        private readonly OperatorIntentCoordinator _coordinator;
        private readonly SoloBaselineRepairCoordinator _repair;
        private readonly ConductorParallelAcceptanceAttemptCoordinator _attempts;

        internal Fixture(bool escalate = true, bool movedAttribution = false)
        {
            _workspace = SoloRepairWorkflowTests.Workspace(_fixture);
            var snapshot = _fixture.Kernel.ExportSnapshot();
            _kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
            {
                Goals = snapshot.Goals.Select(goal => goal with { Status = GoalStatus.Verified }).ToArray()
            });
            _repository = InfrastructureTestSupport.CreateMigratedStateRepository(_workspace.SqliteStatePath);
            _repository.SaveAsync(_kernel).GetAwaiter().GetResult();
            Intents = SqliteOperatorIntentStore.ForDirectories(_workspace.OrchestratorDirectory, _workspace.LogDirectory);
            _attempts = new(Path.Combine(_workspace.OrchestratorDirectory, "acceptance-gate-attempts"),
                _workspace.IntegrationBranch, _workspace.ExecutionDirectory);
            _coordinator = new(Intents, utcNow: () => Now)
            {
                AttributionResolution = new(StorePath, _ => LivePair)
            };
            Store = new(StorePath);
            var current = _fixture.Context;
            LivePair = new(current.CandidateSha, current.MainSha);
            Finding = SoloRepairReplaySupport.Finding() with
            {
                Candidate = movedAttribution ? new string('1', 40) : current.CandidateSha,
                Main = current.MainSha,
                Baseline = current.MainSha,
                Identity = SoloAttributedFailureRouteFixture.First,
                Inherited = false,
                Reason = "Unresolved verifier evidence"
            };
            Store.Retain(Goal.Id.Value, [Finding]);
            EscalatedPair = new(Goal.Id.Value, SoloBaselineRepairStore.AttributionFindingKey(Finding),
                current.CandidateSha, current.MainSha);
            if (escalate)
            {
                var clock = new SoloRepairCheckTestDatabase.ManualClock();
                Assert.Equal(SoloRepairAttributionState.AttributionWaiting, SoloBaselineRepairTransitions.Apply(Store,
                    new SoloRepairAttributionEvent.WaitObserved(EscalatedPair, Guid.NewGuid(), "Wait for verifier"), clock).State);
                clock.Advance(SoloBaselineRepairTransitions.AttributionBudget);
                Assert.Equal(SoloRepairAttributionState.AttributionEscalated, SoloBaselineRepairTransitions.Apply(Store,
                    new SoloRepairAttributionEvent.WaitObserved(EscalatedPair, Guid.NewGuid(), "Deadline reached"), clock).State);
            }
            var failureHandler = new SoloAcceptanceFailureHandler(() => _kernel,
                (_, _, _, _, _, _) => throw new InvalidOperationException("Unexpected failure record."),
                () => Now, _ => null, _kernel.RecordCriterionRetryFeedback,
                (goal, prefix, policy, route) =>
                {
                    DeveloperRoutes.Add(route);
                    return new(goal.Id.Value, prefix, policy.Name,
                        new ConductorAdvanceOutcome.Executed(GoalLifecycleState.Verified, route.Feedback!));
                },
                (_, _, _) => throw new InvalidOperationException("Unexpected correction hold."));
            _repair = new(_workspace, _kernel, new SoloRepairWorkflowTests.ControlledVerifier(_fixture.Root),
                _ => LivePair, _ => null, () => failureHandler,
                _ => GoalLifecycleFacts.None, (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
                (_, _) => throw new InvalidOperationException("Unexpected inline verification."));
        }

        internal Goal Goal => _kernel.GetGoal(_fixture.Goal.Id);
        internal GateReadyCandidateRevisionPair? LivePair { get; set; }
        internal SoloRepairAttributionPair EscalatedPair { get; }
        internal SoloRepairFinding Finding { get; }
        internal SoloBaselineRepairStore Store { get; }
        internal string StorePath => Path.Combine(_workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        internal SqliteOperatorIntentStore Intents { get; }
        internal List<AttributedFailureRouteDecision> DeveloperRoutes { get; } = [];

        internal SoloRepairAttributionTransitionOutcome ReadAttribution() =>
            SoloBaselineRepairTransitions.ReadAttribution(Store, EscalatedPair);

        internal SoloRepairOperatorResolution? ReadResolution() =>
            SoloBaselineRepairTransitions.ReadOperatorResolution(Store, EscalatedPair);

        internal string? AdmissionDecline(GateReadyCandidateRevisionPair pair)
        {
            var declined = _repair.TryDeclineAdmission(Goal, pair.BranchRevision, pair.MainRevision, out var reason);
            Assert.Equal(reason is not null, declined);
            return reason;
        }

        internal ConductorAdvanceResult? TryAdvance() =>
            _repair.TryAdvance(Goal, Goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive, pass: Guid.NewGuid());

        internal async Task<OperatorIntentRecord> SubmitFromCli(string resolution)
        {
            var path = Path.Combine(_fixture.Root, "operator-explanation.txt");
            File.WriteAllText(path, Explanation);
            InfrastructureTestSupport.CaptureConsole(() => Assert.Equal(0, CliResolveAttributionCommand.Run(
                ["resolve-attribution", Goal.Id.Value[..8], resolution, "--text-file", path,
                    "--evidence", Evidence[0], "--evidence", Evidence[1]], _workspace)));
            File.Delete(path);
            return Assert.Single(await Intents.ListForGoalAsync(Goal.Id.Value),
                intent => intent.Status == OperatorIntentStatus.Pending);
        }

        internal Task<OperatorIntentRecord> Enqueue(string resolution, string? explanation, IReadOnlyList<string>? evidence)
        {
            var id = Guid.NewGuid().ToString("N");
            return Intents.EnqueueAsync(new(id, id, OperatorIntentVerbs.AttributionResolve, Goal.Id.Value, null,
                JsonSerializer.Serialize(new AttributionResolutionOperatorIntentPayload(resolution, explanation!, evidence!),
                    OperatorIntentJson.Options), [], "operator", "cli", "local", Now));
        }

        internal Task<OperatorIntentOfflineOutcome> ApplyOffline() =>
            OperatorIntentGoalApplication.ApplyOffline(_workspace, _repository, _coordinator, _attempts, Goal.Id);

        internal async Task<OperatorIntentRecord> ApplyTick(OperatorIntentRecord intent, OperatorIntentStatus expected)
        {
            var application = OperatorIntentGoalApplication.ApplyPending(_kernel, Goal, _coordinator, _attempts);
            Assert.True(application.Result.MutatedGoalState == (expected == OperatorIntentStatus.Applied),
                string.Join(Environment.NewLine, application.Lines));
            if (application.Result.MutatedGoalState)
            {
                await _repository.SaveAsync(_kernel);
                _coordinator.CompletePersisted([Goal.Id]);
            }
            var completed = Assert.IsType<OperatorIntentRecord>(await Intents.GetAsync(intent.Id));
            Assert.Equal(expected, completed.Status);
            return completed;
        }

        public void Dispose() => _fixture.Dispose();
    }
}
