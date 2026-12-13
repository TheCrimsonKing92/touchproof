using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests.ConductorCrossTickTests;

[Xunit.Collection(TestCollections.DotnetBuildSlots)]
[Xunit.Trait("Category", "CrossTick")]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class SoloRepairSupersededFindingAdmissionCrossTickTests
{
    private const string SupersedingAttempt = "later-passing-gate";

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task AdmitsHighGoalAheadOfNormalWhenEveryRetainedFindingIsSuperseded()
    {
        await using var scenario = new Scenario();
        scenario.RetainAndRecordPassingGate(scenario.OlderFindings);

        var lines = scenario.Tick();

        Assert.Equal([Prefix(scenario.High)], StartedGoals(lines));
        Assert.DoesNotContain(lines, line => IsRepairPending(line, scenario.High));
        Assert.Empty(scenario.Launches);
        Assert.Empty(scenario.Store.ReadFindings(scenario.High.Id.Value));
        AssertRetired(scenario.OlderFindings, scenario.RetirementsAtCandidatePreparation[scenario.High.Id]);
        AssertRetired(scenario.OlderFindings, scenario.Store.ReadRetiredFindings(scenario.High.Id.Value));
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task HoldsHighGoalRepairPendingWhenARetainedFindingIsOnTheCurrentCandidate()
    {
        await using var scenario = new Scenario();
        var current = scenario.CurrentFinding;
        scenario.RetainAndRecordPassingGate([.. scenario.OlderFindings, current]);

        var lines = scenario.Tick();

        Assert.Contains(lines, line => IsRepairPending(line, scenario.High));
        Assert.Equal([Prefix(scenario.Normal)], StartedGoals(lines));
        Assert.Equal(current.Key, Assert.Single(scenario.Store.ReadFindings(scenario.High.Id.Value)).Key);
        AssertRetired(scenario.OlderFindings, scenario.RetirementsAtCandidatePreparation[scenario.Normal.Id]);
        AssertRetired(scenario.OlderFindings, scenario.Store.ReadRetiredFindings(scenario.High.Id.Value));
        Assert.Equal(current.Key, Assert.Single(scenario.Launches).Finding.Key);
    }

    private static void AssertRetired(IEnumerable<SoloRepairFinding> expected, IReadOnlyList<SoloRepairFindingRetirement> retired)
    {
        Assert.Equal(expected.Select(finding => finding.Key).Order(), retired.Select(item => item.Finding.Key).Order());
        Assert.All(retired, item => Assert.Equal(SupersedingAttempt, item.SupersedingAttempt));
    }

    private static string Prefix(Goal goal) => goal.Id.Value[..8];

    private static bool IsRepairPending(string line, Goal goal) =>
        line.StartsWith("ADMISSION ", StringComparison.Ordinal) &&
        line.Contains($"result=held reason=parallel-acceptance-candidate-none goal={Prefix(goal)} detail={SoloHoldReasons.RepairPending} ts=",
            StringComparison.Ordinal);

    private static string[] StartedGoals(IEnumerable<string> lines) => lines
        .Where(line => line.StartsWith("ACCEPTANCE goal=", StringComparison.Ordinal) &&
            line.Contains("result=started", StringComparison.Ordinal))
        .Select(line => line.Substring("ACCEPTANCE goal=".Length, 8))
        .ToArray();

    private sealed class ScenarioClock(TimeProvider time) : IClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private static readonly JsonSerializerOptions JournalJson = new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly ManualConductorTimeProviderForTests _time = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        private readonly SoloAttributedFailureRouteFixture _fixture = new();
        private readonly AgentOrchestratorKernel _kernel;
        private readonly OrchestratorWorkspace _workspace;
        private readonly ConductorDriver _driver;
        private readonly HoldingAcceptanceAttemptsAcrossTicksFixture _attempts;

        internal Scenario()
        {
            _workspace = SoloRepairWorkflowTests.Workspace(_fixture);
            Store = new(Path.Combine(_workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
            _kernel = new(new ScenarioClock(_time));
            High = NewReadyGoal(GoalPriority.High);
            Normal = NewReadyGoal(GoalPriority.Normal);
            OlderFindings = new[] { '1', '2', '3' }
                .Select(digit => Finding(new string(digit, 40), $"original-{digit}")).ToArray();
            _attempts = new(_time);
            _driver = new(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getRunningPaidWorkerCount: () => 0,
                createWorkspace: _ => _fixture.Repo,
                dispatchAndStart: _ => throw new InvalidOperationException("This fixture uses already-verified goals."),
                startRecordedDispatches: null,
                buildServerShutdown: null,
                runAcceptanceVerification: _ => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
                runAdvisorySemanticAcceptance: null,
                retryTask: null,
                recordTaskNote: null,
                recordCriterionRetryFeedback: null,
                clearCriterionRetryFeedback: null,
                rebaseOntoMain: _ => new GoalWorktreeRebaseResult(
                    GoalWorktreeRebaseStatus.AlreadyFastForwardable, "goal/test", "OK", [], null),
                land: (goal, _) => new LandingResult(goal.Id.Value, Prefix(goal), new LandingDecision.Promote(), "integration", true, "ok"),
                afterSuccessfulLanding: (goal, _) => _kernel.CompleteGoal(goal.Id, "Fixture landing finished."),
                record: _ => { },
                cleanup: _ => new GoalWorktreeRemoveResult("Workspace cleaned up.", null, [], null),
                writeEscalation: (_, _, _) => { },
                classifyChangeRisk: _ => null,
                getLandingFileScopes: goal =>
                {
                    RetirementsAtCandidatePreparation.TryAdd(goal.Id, Store.ReadRetiredFindings(High.Id.Value));
                    return [$"src/{goal.Id.Value}.cs"];
                },
                runAcceptanceVerificationWithSlot: (_, _) => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
                parallelAcceptanceAttemptCoordinator: _attempts.AttemptCoordinator,
                getAcceptanceSlotCount: _ => 1,
                resolveAcceptanceHeads: goal => (CandidateFor(goal), Main),
                isVerificationGateSatisfied: _ => true,
                utcNow: _time.GetUtcNow);

            var checkAttempts = new SoloRepairCheckAttemptCoordinator(_workspace,
                new DotnetBuildStorageRoot(Path.Combine(_workspace.OrchestratorDirectory, "build")),
                launch: (path, _) =>
                {
                    var attempt = Assert.IsType<SoloRepairCheckAttempt>(
                        JsonSerializer.Deserialize<SoloRepairCheckAttempt>(File.ReadAllBytes(path)));
                    Launches.Add(attempt.Request);
                    return new SoloRepairCheckLaunch(1, new SpawnProcessIdentity(1, _time.GetUtcNow(), "fixture-repair-check"));
                },
                classifyHolder: _ => SpawnTrackedProcessStatus.LiveMatch,
                clock: _time);
            GateReadyCandidateRevisionPair ReadRevisions(Goal goal) => new(CandidateFor(goal), Main);
            var repair = new SoloBaselineRepairCoordinator(_workspace, _kernel, _fixture.CreateVerifier(_fixture.Repo),
                ReadRevisions, _ => null, () => throw new InvalidOperationException("Unexpected repair routing."),
                _ => new(WorkspaceExists: true), (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
                (_, _) => throw new InvalidOperationException("Expected a background focused check."),
                checkAttempts: checkAttempts, readRecheckScope: (_, _, _) => SoloRepairRecheckScope.Unknown, clock: _time);
            var field = typeof(ConductorDriver).GetField(nameof(ConductorDriver._soloBaselineRepair),
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            field.SetValue(_driver, repair);
            _driver.CohortAttributionRevisionReader = ReadRevisions;
        }

        internal Goal High { get; }
        internal Goal Normal { get; }
        internal SoloBaselineRepairStore Store { get; }
        internal SoloRepairFinding[] OlderFindings { get; }
        internal SoloRepairFinding CurrentFinding => Finding(_fixture.Context.CandidateSha, "current");
        internal List<SoloRepairCheckRequest> Launches { get; } = [];
        internal Dictionary<GoalId, IReadOnlyList<SoloRepairFindingRetirement>> RetirementsAtCandidatePreparation { get; } = [];
        private string Main => _fixture.Context.MainSha;

        internal void RetainAndRecordPassingGate(SoloRepairFinding[] findings)
        {
            Store.Retain(High.Id.Value, findings);
            Assert.Equal(findings.Select(finding => finding.Key).Order(),
                Store.ReadFindings(High.Id.Value).Select(finding => finding.Key).Order());

            var journal = GoalOperationJournal.PathFor(_workspace.ExecutionDirectory, High.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
            void Append(GoalOperationJournalEntry entry) =>
                File.AppendAllText(journal, JsonSerializer.Serialize(entry, JournalJson) + Environment.NewLine);
            DateTimeOffset NextJournalTime()
            {
                _time.AdvanceForTests(TimeSpan.FromSeconds(1));
                return _time.GetUtcNow();
            }

            foreach (var finding in findings)
                Append(new($"failure-{finding.Attempt}", High.Id, "acceptance:partition-verdict",
                    GoalOperationStatus.Failed, NextJournalTime(), null, finding.Candidate, Main,
                    PartitionVerdict: "RED", PartitionAttemptId: finding.Attempt));

            var trx = Path.Combine(_fixture.Root, $"{SupersedingAttempt}.trx");
            SoloAttributedFailureRouteFixture.WriteTrx(trx, passed: true, findings[0].Identity);
            var candidate = _fixture.Context.CandidateSha;
            var tree = _fixture.Context.CandidateTreeSha;
            var pairKey = $"{High.Id.Value}:acceptance:{tree}:{Main}";
            const string operation = "conductor:acceptance";
            var startedAt = NextJournalTime();
            Append(new(GoalOperationJournal.Key(High.Id, operation), High.Id, operation, GoalOperationStatus.Begin,
                NextJournalTime(), "Starting acceptance."));
            Append(new($"{SupersedingAttempt}-partition", High.Id, "acceptance:partition-verdict",
                GoalOperationStatus.Completed, NextJournalTime(), null, tree, Main,
                PartitionPairKey: pairKey, PartitionId: "sample", PartitionVerdict: "GREEN", PartitionAttemptId: SupersedingAttempt,
                PartitionTestResultPaths: [trx]));
            Append(new($"{SupersedingAttempt}-aggregate", High.Id, "acceptance:partition-verdict-cache",
                GoalOperationStatus.Completed, NextJournalTime(), $"partition-verdict-cache aggregate_verdict=GREEN verifying_commit_sha={candidate}",
                tree, Main, PartitionPairKey: pairKey, PartitionVerdict: "GREEN", PartitionAttemptId: SupersedingAttempt));
            GoalOperationJournal.AcceptancePassed(_workspace.ExecutionDirectory, High, operation, candidate, Main,
                attemptStartedAt: startedAt);
        }

        internal string[] Tick()
        {
            _attempts.AdvanceTimeForTests(TimeSpan.FromSeconds(1));
            BatchTickSummary? summary = null;
            _attempts.RunTickForTests(_kernel, _driver, tick => summary = tick);
            Assert.Equal(0, _attempts.ProcessSpawnCount);
            return Assert.IsType<BatchTickSummary>(summary).ProgressLines!.ToArray();
        }

        private Goal NewReadyGoal(GoalPriority priority)
        {
            _time.AdvanceForTests(TimeSpan.FromSeconds(1));
            var goal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(_kernel, AgentCatalog.Default().Agents,
                $"Update src/{priority}.cs");
            var completedAt = _time.GetUtcNow();
            var task = goal.Tasks.Single();
            _kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord("test-worker", "test.exe", _fixture.Repo, completedAt));
            _kernel.RecordTaskVerification(goal.Id, task.Id,
                new TaskVerificationRecord("test.exe", _fixture.Repo, 0, "ok", string.Empty, completedAt));
            _kernel.RecordGoalPolicyDecision(goal.Id, "Verified before acceptance admission.");
            _kernel.SetGoalPriority(goal.Id, priority, "test", "Set acceptance order for the scenario.");
            return _kernel.GetGoal(goal.Id);
        }

        private string CandidateFor(Goal goal) =>
            goal.Id == High.Id ? _fixture.Context.CandidateSha : goal.Id.Value.PadRight(40, 'f');

        private SoloRepairFinding Finding(string candidate, string attempt) => SoloRepairReplayTests.Finding() with
        {
            Candidate = candidate, Main = Main, Baseline = Main, Attempt = attempt,
            Inherited = false, Reason = "capture unavailable", BaselineCheck = attempt
        };

        public async ValueTask DisposeAsync()
        {
            try { await _attempts.DisposeAsync(); }
            finally { _fixture.Dispose(); }
        }
    }
}
