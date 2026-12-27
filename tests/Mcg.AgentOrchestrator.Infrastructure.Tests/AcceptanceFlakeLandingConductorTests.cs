using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static AcceptanceFlakeLandingPolicyTests;
using static ConductorDriverSharedHelpers;

public sealed class AcceptanceFlakeLandingConductorTests
{
    private const string Attempt = "fixture-gate-20261214180000000";
    private const string FirstKey = "FirstTests.FailsOnce";
    private const string First = "Fixture." + FirstKey;
    private const string Second = "Fixture.SecondTests.FailsOnce";
    private const string SecondPath = "tests/Fixture.Tests/SecondTests.cs";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QualifyingFlakes_LandWithoutRegateAndRecordFlakes(bool requiresSoloReceipt)
    {
        using var fixture = new Fixture(useRepository: true) { RequiresSoloReceipt = requiresSoloReceipt };
        fixture.Summary = Red(Attempt, Check("test lane", Attribution(Second), Attribution(First)),
            Check("overlap", Attribution(First)));

        var outcome = Assert.IsType<ConductorAdvanceOutcome.Executed>(fixture.Advance());
        Assert.Equal(1, fixture.LandCalls);
        Assert.Equal(0, fixture.RetryCalls);
        Assert.StartsWith("Landed:", outcome.Description, StringComparison.Ordinal);
        Assert.Contains($"passed-with-flakes: {First}, {Second}", outcome.Description, StringComparison.Ordinal);
        var rows = fixture.Index.Read();
        Assert.DoesNotContain(rows, row => row.Kind == AcceptanceFailingTestIndexKinds.ApparatusRegate);
        var completion = Assert.Single(rows.Where(row => row.Kind == AcceptanceFailingTestIndexKinds.GateCompleted));
        Assert.Equal(Attempt, completion.GateAttemptId);
        Assert.Equal([First, Second], completion.CandidateRerunPassedTests!.Order(StringComparer.Ordinal).ToArray());
        Assert.True(fixture.IsPublished);
        AssertLandedFlakes(fixture);
    }

    [Theory]
    [InlineData("failed", "retry")]
    [InlineData("not executed", "retry")]
    [InlineData("inherited", "excluded hold")]
    [InlineData("unattributed", "retry")]
    [InlineData("changed type", "retry")]
    [InlineData("changed test path", "retry")]
    [InlineData("message path", "retry")]
    [InlineData("missing baseline", "regate")]
    [InlineData("missing rerun receipt", "retry")]
    public void NegativeControl_ReachesExistingRoute(string defect, string expectedRoute)
    {
        using var fixture = new Fixture();
        var first = Check("first", Attribution(First));
        var second = Check("second", Disqualify(Attribution(Second), defect));
        if (defect == "changed type")
            fixture.Write(SecondPath, "namespace Fixture; public class SecondTests { CandidateChanged? field; }");
        if (defect == "changed test path")
            fixture.ChangedPaths = [ChangedPath, SecondPath];
        if (defect == "message path")
            second = second with { OutputTail = $"Failure from {ChangedPath}." };
        fixture.Summary = Red(Attempt, first, second);

        var outcome = fixture.Advance();
        Assert.Equal(0, fixture.LandCalls);
        var rows = fixture.Index.Read();
        Assert.DoesNotContain(rows, row => row.Kind == AcceptanceFailingTestIndexKinds.FlakeLanded);
        Assert.Equal(expectedRoute == "retry" ? 1 : 0, fixture.RetryCalls);
        if (expectedRoute == "retry")
        {
            Assert.IsType<ConductorAdvanceOutcome.Executed>(outcome);
            Assert.DoesNotContain(rows, row => row.Kind == AcceptanceFailingTestIndexKinds.ApparatusRegate);
        }
        else
        {
            var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(outcome);
            if (expectedRoute == "regate")
            {
                Assert.Contains(ApparatusRedClassifier.CandidateRerunEvidenceKind, hold.Reason, StringComparison.Ordinal);
                Assert.Single(rows.Where(row => row.Kind == AcceptanceFailingTestIndexKinds.ApparatusRegate));
            }
            else
            {
                Assert.Contains("outside this goal's attributable scope", hold.Reason, StringComparison.Ordinal);
                Assert.DoesNotContain(rows, row => row.Kind == AcceptanceFailingTestIndexKinds.ApparatusRegate);
            }
        }
    }

    [Fact]
    public void AllTrxReceiptsReadable_AllowsFlakeLanding()
    {
        using var fixture = new Fixture(useRepository: true);
        fixture.Summary = Red(Attempt, Check("test lane", Attribution(First)) with
        {
            TestResultPaths = [
                fixture.WriteReceipt("failure.trx", $"<TestRun><Results><UnitTestResult testName=\"{First}\" outcome=\"Failed\" /></Results></TestRun>"),
                fixture.WriteReceipt("passed.trx", """
                    <TestRun>
                      <Results><UnitTestResult testName="Other.Test" outcome="Passed" /></Results>
                      <ResultSummary outcome="Completed"><Counters total="1" failed="0" /></ResultSummary>
                    </TestRun>
                    """)]
        });

        var outcome = Assert.IsType<ConductorAdvanceOutcome.Executed>(fixture.Advance());
        Assert.Contains($"passed-with-flakes: {First}", outcome.Description, StringComparison.Ordinal);
        Assert.True(fixture.IsPublished);
    }

    [Theory]
    [InlineData(1, 1, false)]
    [InlineData(2, 2, false)]
    [InlineData(1, 2, false)]
    [InlineData(2, 2, true)]
    public void ProjectedTrx_RequiresCompleteSummary(int total, int executed, bool legacySidecar)
    {
        using var fixture = new Fixture(useRepository: true);
        var trx = fixture.WriteReceipt("failure.trx", $"""
            <TestRun>
              <Results><UnitTestResult testName="{First}" outcome="Failed" /></Results>
              <ResultSummary outcome="Failed"><Counters total="{total}" executed="{executed}" failed="{total}" /></ResultSummary>
            </TestRun>
            """);
        var check = NormalizedGateResultStep.Apply(
            Check("test lane", Attribution(First)) with { TestResultPaths = [trx] },
            trx, NormalizedGateResultStep.TrxSourceLabel);
        Assert.True(check.TrxFailureProjectionValidated);
        Assert.Null(check.NormalizedTestResultPaths);
        if (legacySidecar)
        {
            var sidecar = NormalizedTestResultWriter.PathFor(trx);
            var projection = Assert.IsType<TestResultReadResult>(NormalizedGateResultStep.ReadProjection(trx));
            NormalizedTestResultWriter.Write(sidecar, NormalizedGateResultStep.TrxSourceLabel, projection.Records);
            check = check with { NormalizedTestResultPaths = [sidecar] };
            Assert.True(ReceiptTestFailureReader.TryReadNormalized(check, out _));
        }
        fixture.Summary = Red(Attempt, check);

        if (total != 1 || executed != 1)
        {
            AssertRegatesWithoutLanding(fixture);
            return;
        }

        var landed = Assert.IsType<ConductorAdvanceOutcome.Executed>(fixture.Advance());
        Assert.Contains($"passed-with-flakes: {First}", landed.Description, StringComparison.Ordinal);
        Assert.Equal(1, fixture.LandCalls);
        Assert.True(fixture.IsPublished);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("<TestRun>")]
    [InlineData("<WrongRoot />")]
    [InlineData($"<TestRun><Results><UnitTestResult testName=\"{First}\" /></Results></TestRun>")]
    [InlineData($"<TestRun><Results><UnitTestResult testName=\"{First}\" outcome=\" \" /></Results></TestRun>")]
    [InlineData($"<TestRun><Results><UnitTestResult testName=\"{First}\" outcome=\"Unknown\" /></Results></TestRun>")]
    [InlineData("""
        <TestRun>
          <Results />
          <ResultSummary outcome="Failed"><Counters total="1" failed="1" /></ResultSummary>
        </TestRun>
        """)]
    [InlineData("""
        <TestRun>
          <Results><UnitTestResult testName="Other.Test" outcome="Passed" /></Results>
          <ResultSummary outcome="Failed"><Counters total="1" failed="1" /></ResultSummary>
        </TestRun>
        """)]
    [InlineData("""
        <TestRun>
          <Results><UnitTestResult testName="Other.Test" outcome="Passed" /></Results>
          <ResultSummary outcome="Failed"><Counters total="1" failed="0" error="1" /></ResultSummary>
        </TestRun>
        """)]
    [InlineData("""
        <TestRun>
          <Results><UnitTestResult testName="Other.Test" outcome="Passed" /></Results>
          <ResultSummary outcome="Completed"><Counters total="1" failed="0" error="1" /></ResultSummary>
        </TestRun>
        """)]
    [InlineData("""
        <TestRun>
          <Results><UnitTestResult testName="Other.Test" outcome="Passed" /></Results>
          <ResultSummary outcome="Completed">
            <Counters total="1" failed="0" />
            <RunInfos><RunInfo outcome="Error" /></RunInfos>
          </ResultSummary>
        </TestRun>
        """)]
    public void IncompleteTrxReceipts_ReachExistingRegate(string? secondReceipt)
    {
        using var fixture = new Fixture();
        fixture.Summary = Red(Attempt, Check("test lane", Attribution(First)) with
        {
            TestResultPaths = [
                fixture.WriteReceipt("failure.trx", $"<TestRun><Results><UnitTestResult testName=\"{First}\" outcome=\"Failed\" /></Results></TestRun>"),
                fixture.WriteReceipt("second.trx", secondReceipt)]
        });

        AssertRegatesWithoutLanding(fixture);
    }

    private static void AssertRegatesWithoutLanding(Fixture fixture)
    {
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(fixture.Advance());
        Assert.Contains(ApparatusRedClassifier.CandidateRerunEvidenceKind, hold.Reason, StringComparison.Ordinal);
        Assert.Equal(0, fixture.LandCalls);
        Assert.Single(fixture.Index.Read().Where(row => row.Kind == AcceptanceFailingTestIndexKinds.ApparatusRegate));
    }

    [Fact]
    public void RecurrentRefusal_FilesStabilizationItemAndKeepsRoute()
    {
        var store = new RecurringTestFixItemFilerTests.FakeStore();
        using var baseline = new Fixture();
        using var fixture = new Fixture { StabilizationStore = store };
        SeedRecurrentFlake(baseline);
        SeedRecurrentFlake(fixture);

        AssertSameRefusalRoute(baseline, fixture);

        var item = Assert.Single(store.Items.Values);
        Assert.StartsWith(RecurringTestFixItemFiler.Prefix(FirstKey), item.Id, StringComparison.Ordinal);
        Assert.Equal(BacklogItemStatus.Open, item.Status);
        Assert.Contains($"goal={fixture.GoalId} attempt={Attempt}", item.Body, StringComparison.Ordinal);
        Assert.Contains("recurrence limit", item.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void PerGateLimitRefusal_FilesOneItemPerFlakeWithoutLanding()
    {
        string[] testKeys = ["FirstTests.A", "FirstTests.B", "FirstTests.C", "SecondTests.A", "SecondTests.B", "SecondTests.C"];
        var identities = testKeys.Select(key => $"Fixture.{key}").ToArray();
        var store = new RecurringTestFixItemFilerTests.FakeStore();
        using var fixture = new Fixture { StabilizationStore = store };
        fixture.Summary = Red(Attempt, Check("test lane", identities.Select(identity => Attribution(identity)).ToArray()),
            Check("overlap", Attribution(identities[0])));

        fixture.Advance();

        Assert.Equal(testKeys.Length, store.Items.Count);
        foreach (var key in testKeys)
        {
            var prefix = RecurringTestFixItemFiler.Prefix(key);
            var item = Assert.Single(store.Items.Values.Where(item => item.Id.StartsWith(prefix, StringComparison.Ordinal)));
            Assert.Equal(BacklogItemStatus.Open, item.Status);
            Assert.Contains("flake limit", item.Body, StringComparison.Ordinal);
        }
        Assert.Empty(store.Notes);
        Assert.Equal(0, fixture.LandCalls);
        Assert.DoesNotContain(fixture.Index.Read(), row => row.Kind == AcceptanceFailingTestIndexKinds.FlakeLanded);
    }

    [Fact]
    public void RepeatedRecurrentRefusal_AppendsNoteWithoutSecondItem()
    {
        const string secondAttempt = "fixture-gate-20261214180100000";
        var store = new RecurringTestFixItemFilerTests.FakeStore();
        using var fixture = new Fixture { StabilizationStore = store };
        SeedRecurrentFlake(fixture);

        AssertRegatesWithoutLanding(fixture);
        var original = Assert.Single(store.Items.Values);
        Assert.Equal(BacklogItemStatus.Open, original.Status);
        Assert.Empty(store.Notes);

        fixture.Summary = Red(secondAttempt, Check("test lane", Attribution(First)));
        fixture.Advance();

        Assert.Equal(original, Assert.Single(store.Items.Values));
        var note = Assert.Single(store.Notes);
        Assert.Contains($"goal={fixture.GoalId} attempt={secondAttempt}", note, StringComparison.Ordinal);
        Assert.Contains("recurrence limit", note, StringComparison.Ordinal);
        Assert.Equal(0, fixture.LandCalls);
    }

    [Fact]
    public void NoStabilizationCandidates_FileNoBacklogItem()
    {
        var store = new RecurringTestFixItemFilerTests.FakeStore();
        using var qualifying = new Fixture(useRepository: true) { StabilizationStore = store };
        using var incomplete = new Fixture { StabilizationStore = store };
        incomplete.Summary = Red(Attempt, Check("test lane", Disqualify(Attribution(First), "missing baseline")));

        var landed = Assert.IsType<ConductorAdvanceOutcome.Executed>(qualifying.Advance());
        Assert.Contains($"passed-with-flakes: {First}", landed.Description, StringComparison.Ordinal);
        Assert.Equal(1, qualifying.LandCalls);
        Assert.True(qualifying.IsPublished);
        var flake = Assert.Single(qualifying.Index.Read().Where(row => row.Kind == AcceptanceFailingTestIndexKinds.FlakeLanded));
        Assert.Equal(First, flake.TestIdentity);
        Assert.Empty(store.Items);
        Assert.Empty(store.Notes);

        AssertRegatesWithoutLanding(incomplete);
        Assert.Empty(store.Items);
        Assert.Empty(store.Notes);

        // Positive control for the same store and filing path.
        using var recurrent = new Fixture { StabilizationStore = store };
        SeedRecurrentFlake(recurrent);
        AssertRegatesWithoutLanding(recurrent);
        Assert.Single(store.Items);
    }

    [Fact]
    public void StabilizationStoreFailure_KeepsRouteAndDoesNotThrow()
    {
        var store = new RejectingStabilizationStore();
        using var baseline = new Fixture();
        using var fixture = new Fixture { StabilizationStore = store };
        SeedRecurrentFlake(baseline);
        SeedRecurrentFlake(fixture);

        AssertSameRefusalRoute(baseline, fixture);

        var attemptedItem = Assert.Single(store.InsertAttempts);
        Assert.StartsWith(RecurringTestFixItemFiler.Prefix(FirstKey), attemptedItem.Id, StringComparison.Ordinal);
    }

    private static void SeedRecurrentFlake(Fixture fixture) =>
        fixture.Index.Append(Enumerable.Range(1, 10).Select(index =>
            Completion($"prior-goal-{index}", $"prior-attempt-{index}", Now.AddMinutes(-index),
                index <= 3 ? [First] : [], fixture.CandidateSha)).ToArray(), Now);

    private static void AssertSameRefusalRoute(Fixture baseline, Fixture withFiling)
    {
        var expected = Assert.IsType<ConductorAdvanceOutcome.Held>(baseline.Advance());
        var actual = Assert.IsType<ConductorAdvanceOutcome.Held>(withFiling.Advance());
        Assert.Contains(ApparatusRedClassifier.CandidateRerunEvidenceKind, expected.Reason, StringComparison.Ordinal);
        Assert.Equal(expected.Decision!.Action, actual.Decision!.Action);
        Assert.Equal(baseline.RetryCalls, withFiling.RetryCalls);
        Assert.Equal(0, baseline.LandCalls);
        Assert.Equal(0, withFiling.LandCalls);
        Assert.Single(baseline.Index.Read().Where(row => row.Kind == AcceptanceFailingTestIndexKinds.ApparatusRegate));
        Assert.Single(withFiling.Index.Read().Where(row => row.Kind == AcceptanceFailingTestIndexKinds.ApparatusRegate));
    }

    private sealed class RejectingStabilizationStore : IRecurringTestFixItemStore
    {
        internal List<BacklogItem> InsertAttempts { get; } = [];

        public IReadOnlyList<BacklogItem> Find(string prefix) => [];

        public bool Insert(BacklogItem item)
        {
            InsertAttempts.Add(item);
            throw new IOException("fixture rejected the stabilization item");
        }

        public void AppendNote(string id, string text) => throw new InvalidOperationException("No open item exists.");
    }

    [Fact]
    public void HeldLandingDoesNotRecordFlakes()
    {
        using var fixture = new Fixture { LandingHeld = true };

        Assert.IsType<ConductorAdvanceOutcome.Escalated>(fixture.Advance());
        Assert.Equal(1, fixture.LandCalls);
        Assert.DoesNotContain(fixture.Index.Read(), row => row.Kind == AcceptanceFailingTestIndexKinds.FlakeLanded);
    }

    [Fact]
    public void CleanGateAddsACompletionToTheCensus()
    {
        using var fixture = new Fixture { Summary = new(true, [], BranchHeadSha: Candidate, AttemptId: Attempt) };

        Assert.IsType<ConductorAdvanceOutcome.Executed>(fixture.Advance());
        var row = Assert.Single(fixture.Index.Read());
        Assert.Equal(AcceptanceFailingTestIndexKinds.GateCompleted, row.Kind);
        Assert.Equal(Attempt, row.GateAttemptId);
        Assert.Empty(row.CandidateRerunPassedTests!);
    }

    [Fact]
    public void ConfirmedLandingReplayFillsMissingFlakeRows()
    {
        using var fixture = new Fixture(useRepository: true)
        {
            InterruptAfterPublication = true,
            Summary = Red(Attempt, Check("test lane", Attribution(First), Attribution(Second)))
        };
        var interruption = Assert.Throws<InvalidOperationException>(() => fixture.Advance());
        Assert.Equal("Interrupted after publication.", interruption.Message);
        Assert.True(fixture.IsPublished);
        Assert.DoesNotContain(fixture.Index.Read(), row => row.Kind == AcceptanceFailingTestIndexKinds.FlakeLanded);
        fixture.SeedLandedFlake(First);

        Assert.IsType<ConductorAdvanceOutcome.Done>(fixture.Advance());
        Assert.IsType<ConductorAdvanceOutcome.Done>(fixture.Advance());
        Assert.Equal(1, fixture.LandCalls);
        Assert.Equal(1, fixture.GateCalls);
        AssertLandedFlakes(fixture);
    }

    [Fact]
    public void MissingTombstonedLandingCommit_DoesNotHoldCensusRecovery()
    {
        using var fixture = new Fixture(useRepository: true)
        {
            InterruptAfterPublication = true,
            Summary = Red(Attempt, Check("test lane", Attribution(First), Attribution(Second)))
        };
        fixture.SeedTombstonedFlakeIntent();

        var interruption = Assert.Throws<InvalidOperationException>(() => fixture.Advance());
        Assert.Equal("Interrupted after publication.", interruption.Message);
        Assert.True(fixture.IsPublished);

        Assert.IsType<ConductorAdvanceOutcome.Done>(fixture.Advance());
        Assert.Equal(1, fixture.LandCalls);
        Assert.Equal(1, fixture.GateCalls);
        AssertLandedFlakes(fixture);
    }

    private static void AssertLandedFlakes(Fixture fixture)
    {
        var flakes = fixture.Index.Read().Where(row => row.Kind == AcceptanceFailingTestIndexKinds.FlakeLanded).ToArray();
        Assert.Equal([First, Second], flakes.Select(row => row.TestIdentity).ToArray());
        Assert.All(flakes, row =>
        {
            Assert.Equal(Attempt, row.GateAttemptId);
            Assert.Equal(fixture.CandidateSha, row.CandidateSha);
        });
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root;
        private readonly string _sourceRoot;
        private readonly OrchestratorWorkspace? _workspace;
        private readonly AgentOrchestratorKernel _kernel;
        private readonly Goal _goal;

        internal Fixture(bool useRepository = false)
        {
            const string firstPath = "tests/Fixture.Tests/FirstTests.cs";
            const string firstSource = "namespace Fixture; public class FirstTests { }";
            const string secondSource = "namespace Fixture; public class SecondTests { }";
            const string changedSource = "public class CandidateChanged { }";
            if (useRepository)
            {
                _root = LandingExecutorGitFixture.CreateGitRepository();
                _workspace = OrchestratorWorkspace.ForDirectory(_root);
                (_kernel, _goal) = LandingExecutorGitFixture.CreateVerifiedGoal(_root);
                LandingExecutorGitFixture.AppendCommit(_root, firstPath, firstSource);
                LandingExecutorGitFixture.AppendCommit(_root, SecondPath, secondSource);
                LandingExecutorGitFixture.AddGoalBranchCommit(_root, GoalWorktrees.BranchName(_goal.Id), ChangedPath, changedSource);
                _sourceRoot = GoalWorktrees.Ensure(_root, _goal.Id);
                CandidateSha = FixtureRefFileReader.Read(_sourceRoot, "HEAD");
                MainSha = FixtureRefFileReader.Read(_root, "main");
                Index = new AcceptanceFailingTestIndex(
                    AcceptanceFailingTestIndex.PathForOrchestratorDirectory(_workspace.OrchestratorDirectory));
            }
            else
            {
                _root = _sourceRoot = ConductorDriverTests.CreateTempDirectory();
                (_kernel, _goal) = SimpleGoal();
                PassVerification(_kernel, _goal, _goal.Tasks.Single());
                Index = new AcceptanceFailingTestIndex(Path.Combine(_root, AcceptanceFailingTestIndex.FileName));
                CandidateSha = Candidate;
                MainSha = Red(Attempt).MainHeadSha!;
                Write(firstPath, firstSource);
                Write(SecondPath, secondSource);
                Write(ChangedPath, changedSource);
            }
        }

        internal AcceptanceVerificationSummary Summary { get; set; } =
            Red(Attempt, Check("test lane", Attribution(First)));
        internal IReadOnlyList<string> ChangedPaths { get; set; } = [ChangedPath];
        internal AcceptanceFailingTestIndex Index { get; }
        internal GoalId GoalId => _goal.Id;
        internal string CandidateSha { get; }
        internal string MainSha { get; }
        internal bool IsPublished => _workspace is not null && FixtureRefFileReader.Read(_root, "main") != MainSha;
        internal bool InterruptAfterPublication { get; set; }
        internal bool RequiresSoloReceipt { get; init; }
        internal bool LandingHeld { get; set; }
        internal int LandCalls { get; private set; }
        internal int RetryCalls { get; private set; }
        internal int GateCalls { get; private set; }
        internal IRecurringTestFixItemStore? StabilizationStore { get; init; }

        internal ConductorAdvanceOutcome Advance()
        {
            var driver = MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true, IsMerged: IsPublished,
                    IsRecorded: IsPublished, IsCleanedUp: IsPublished),
                executionDirectory: _root,
                resolveAcceptanceHeads: _ => (CandidateSha, MainSha),
                runAcceptanceSummary: goal =>
                {
                    GateCalls++;
                    if (_workspace is null)
                        return Summary;
                    GoalOperationJournal.AcceptanceFailed(_root, goal, "conductor:acceptance", CandidateSha, MainSha);
                    Assert.False(GoalAcceptanceStatusProjector.Build(_kernel, goal, _root, "main").IsAccepted);
                    return Summary with
                    {
                        BranchHeadSha = CandidateSha,
                        MainHeadSha = MainSha,
                        RequiresSoloFailureReceipt = RequiresSoloReceipt,
                        SoloFailureReceipt = RequiresSoloReceipt
                            ? new SoloAcceptanceFailureReceipt(1, goal.Id.Value, Attempt, CandidateSha,
                                FixtureRefFileReader.Read(_sourceRoot, "HEAD"), MainSha, MainSha,
                                _root, new SoloAcceptanceArtifact("failure.json", "fixture-digest"))
                            : null,
                        UnmetCriteria = Summary.UnmetCriteria.Select(check => check with
                        {
                            FailingTestAttributions = check.FailingTestAttributions!
                                .Select(test => Attribution(test.TestIdentity, MainSha)).ToArray()
                        }).ToArray()
                    };
                },
                getLandingFileScopes: _ => ChangedPaths,
                apparatusRedGate: new ApparatusRedGate(Index, _ => _sourceRoot, () => Now),
                recordCriterionRetryFeedback: _kernel.RecordCriterionRetryFeedback,
                retryTaskWithCause: (goalId, taskId, message, roundKind, cause) =>
                {
                    RetryCalls++;
                    return _kernel.RetryTask(goalId, taskId, message, retryRoundKind: roundKind, retryCause: cause);
                },
                land: goal =>
                {
                    LandCalls++;
                    if (_workspace is not null)
                    {
                        var result = LandingExecutor.Execute(_kernel, goal, _workspace);
                        Assert.True(result.MainAdvanced, result.Message);
                        if (InterruptAfterPublication)
                            throw new InvalidOperationException("Interrupted after publication.");
                        return result;
                    }
                    LandingDecision decision = LandingHeld ? new LandingDecision.Escalate("fixture landing refused") :
                        new LandingDecision.Promote();
                    return new LandingResult(goal.Id.Value, goal.Id.Value[..8], decision, "integration",
                        MainAdvanced: !LandingHeld, Message: "fixture landing");
                });
            if (StabilizationStore is { } store)
                driver.RecurringUnrelatedTests = new RecurringUnrelatedTestDisposition(_ => [], () => [],
                    new RecurringTestFixItemFiler(store, (_, _) => { }, _ => { }), (_, _) => 0, (_, _, _) => true, () => Now);
            return driver.AdvanceOnce(_goal, ConductorAutonomyPolicy.Conservative).Outcome;
        }

        internal void Write(string relativePath, string source)
        {
            var path = Path.Combine(_root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, source);
        }

        internal void SeedLandedFlake(string identity) =>
            Index.Append([new AcceptanceFailingTestIndexRecord(AcceptanceFailingTestIndex.ContractVersion,
                AcceptanceFailingTestIndexKinds.FlakeLanded, _goal.Id.Value, Now, CandidateSha: CandidateSha,
                TestIdentity: identity, GateAttemptId: Attempt)], Now);

        internal void SeedTombstonedFlakeIntent()
        {
            const string missingMerge = "1111111111111111111111111111111111111111";
            var probe = InfrastructureTestSupport.RunGitProbe(_root, ["cat-file", "-e", missingMerge]);
            Assert.Equal(1, probe.ExitCode);
            GoalOperationJournal.RecordLandingIntent(_root, _goal, GoalWorktrees.BranchName(_goal.Id),
                "integration", missingMerge, "fixture", flakeExemption: new("older-gate", CandidateSha, [First]));
            GoalOperationJournal.TombstoneLandingIntent(_root, _goal, "landing publication blocked after intent write");
        }

        internal string WriteReceipt(string name, string? content)
        {
            var path = Path.Combine(_root, ".orchestrator", name);
            if (content is not null)
                Write(Path.Combine(".orchestrator", name), content);
            return path;
        }

        public void Dispose() => LandingExecutorGitFixture.TryDeleteDirectory(_root);
    }
}
