using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns its repository, databases, request launcher, and clock.
public sealed class AttributionResolutionCarryForwardTests
{
    private const string TestPath = "tests/Sample.Tests/SoloTests.cs";

    [Fact]
    public void AutomaticAccepted_IntegratedMainMoves_UntouchedSource_CarryWithoutWaitOrCheck()
    {
        using var fixture = new Fixture(escalateSource: false);
        var classified = fixture.AcceptAutomatically();
        var first = fixture.MoveAndIntegrateMain();

        fixture.Advance();
        fixture.AssertAutomaticCarry(classified, fixture.Source, first);

        fixture.Store.Retain(fixture.Goal.Id.Value, [classified]);
        fixture.Advance();
        fixture.AssertAutomaticCarry(classified, fixture.Source, first);

        var second = fixture.MoveAndIntegrateMain();
        fixture.Advance();
        fixture.AssertAutomaticCarry(classified, first, second);
    }

    [Fact]
    public void AutomaticAccepted_InheritedCarry_ReleasesAdmissionAfterMainValidationPasses()
    {
        using var fixture = new Fixture(escalateSource: false);
        var classified = fixture.AcceptAutomatically("inherited");
        var destination = fixture.MoveAndIntegrateMain();

        fixture.Advance(maxConcurrentChecks: 2);

        Assert.Equal(destination, fixture.ReadFinding(inherited: true).CarriedAttributionPair);
        Assert.Equal(SoloRepairAttributionState.AttributionAccepted, fixture.ReadAttribution(destination).State);
        var validation = Assert.Single(fixture.Launches.Skip(1));
        Assert.Equal(SoloBaselineRepairStore.ValidationKey(classified, destination.Main), validation.Key);
        Assert.False(validation.RunBaseline);
        Assert.Equal(destination.Main, validation.CheckoutSha);
        Assert.Equal(destination.Main, validation.BaselineSha);
        Assert.Equal(SoloHoldReasons.RepairPending, fixture.AdmissionDecline());

        SoloRepairWorkflowTests.RecordPassedValidation(fixture.Store, classified, destination.Main);

        Assert.Null(fixture.Advance());
        Assert.Null(fixture.AdmissionDecline());
        Assert.Equal(2, fixture.Launches.Count);
        Assert.Empty(fixture.AttributionEscalations);
    }

    [Fact]
    public void AutomaticAccepted_LongIntegrationChain_Carries()
    {
        using var fixture = new Fixture(escalateSource: false);
        var classified = fixture.AcceptAutomatically();
        fixture.MoveAndIntegrateMain();
        var destination = fixture.IntegrateEmptyMainMoves(200);

        fixture.Advance();

        fixture.AssertAutomaticCarry(classified, fixture.Source, destination);
    }

    [Fact]
    public void AutomaticAccepted_IntegratedMainMove_TouchedSource_RechecksWithFreshPairWait()
    {
        using var fixture = new Fixture(escalateSource: false);
        var classified = fixture.AcceptAutomatically();
        var first = fixture.MoveAndIntegrateMain(touchTest: true);
        var firstWait = fixture.Clock.GetUtcNow().UtcTicks;

        fixture.Advance(maxConcurrentChecks: 3);
        fixture.AssertAutomaticRecheck(classified, first, firstWait);

        fixture.Clock.Advance(SoloBaselineRepairTransitions.AttributionBudget + TimeSpan.FromTicks(1));
        var second = fixture.MoveAndIntegrateMain();
        var secondWait = fixture.Clock.GetUtcNow().UtcTicks;

        fixture.Advance(maxConcurrentChecks: 3);
        fixture.AssertAutomaticRecheck(classified, second, secondWait);
        Assert.Equal(SoloRepairAttributionState.Superseded, fixture.ReadAttribution(first).State);

        fixture.Clock.Advance(SoloBaselineRepairTransitions.AttributionBudget - TimeSpan.FromTicks(1));
        fixture.Advance(maxConcurrentChecks: 3);
        fixture.AssertAutomaticRecheck(classified, second, secondWait);
    }

    [Fact]
    public void AutomaticAccepted_GoalSideCommitBeforeIntegration_DeclinesCarry()
    {
        using var fixture = new Fixture(escalateSource: false);
        var classified = fixture.AcceptAutomatically();
        fixture.ChangeCandidateTest();
        var destination = fixture.MoveAndIntegrateMain();

        fixture.Advance();

        Assert.NotEqual(SoloRepairAttributionState.AttributionAccepted, fixture.ReadAttribution(destination).State);
        Assert.Null(fixture.ReadFinding(inherited: false).CarriedAttributionPair);

        // The same main move qualifies when the first-parent chain starts at the accepted candidate.
        var cleanDestination = fixture.IntegrateMainFromSource();
        Assert.Equal(destination.Main, cleanDestination.Main);
        Assert.NotEqual(destination.Candidate, cleanDestination.Candidate);
        fixture.Advance();
        fixture.AssertAutomaticCarry(classified, fixture.Source, cleanDestination);
    }

    [Fact]
    public async Task Inherited_UntouchedSource_CarriesWithoutAnotherIntent()
    {
        using var fixture = new Fixture();
        var original = await fixture.Resolve("inherited");
        var destination = fixture.MoveMain();

        fixture.Advance();

        fixture.AssertCarried(destination, original, inherited: true);
        Assert.Equal(original.IntentId, Assert.Single(await fixture.Intents.ListForGoalAsync(fixture.Goal.Id.Value)).Id);
        Assert.Equal(original.IntentId, fixture.ReadResolution(fixture.Source)!.IntentId);
    }

    [Fact]
    public async Task Introduced_SuccessiveMainMoves_PreserveClassificationAndEvidence()
    {
        using var fixture = new Fixture();
        var original = await fixture.Resolve("introduced");
        var destination = fixture.MoveMain();
        Assert.Equal(SoloHoldReasons.RepairPending, fixture.AdmissionDecline());

        fixture.Advance();
        var finding = fixture.AssertCarried(destination, original, inherited: false);
        Assert.Equal(original.Explanation, finding.Feedback);
        Assert.Equal(SoloHoldReasons.RepairPending, fixture.AdmissionDecline());

        var next = fixture.MoveMain();
        fixture.Advance();
        fixture.AssertCarried(next, original, inherited: false);
        Assert.Equal(original.IntentId, Assert.Single(await fixture.Intents.ListForGoalAsync(fixture.Goal.Id.Value)).Id);
    }

    [Theory]
    [InlineData("inherited")]
    [InlineData("introduced")]
    public async Task TouchedSource_PendingCheckEscalatesAtDestinationDeadline(string resolution)
    {
        using var fixture = new Fixture(prepareTouchedMain: true);
        var original = await fixture.Resolve(resolution);
        fixture.Clock.Advance(SoloBaselineRepairTransitions.AttributionBudget);
        var destination = fixture.MoveMain();
        Assert.Equal(destination.Main, fixture.MergeBase(destination));
        var firstWaitAt = fixture.Clock.GetUtcNow().UtcTicks;

        fixture.Advance();

        var request = Assert.Single(fixture.Launches);
        Assert.Equal(SoloBaselineRepairStore.AttributionKey(destination.Goal, fixture.Finding, destination.Candidate, destination.Main),
            request.Key);
        Assert.Equal(destination.Candidate, request.CheckoutSha);
        Assert.Equal(destination.Main, request.BaselineSha);
        Assert.True(request.RunBaseline);
        Assert.True(fixture.HasLiveRechecks());
        Assert.Equal(SoloRepairAttributionState.AttributionWaiting, fixture.ReadAttribution(destination).State);
        Assert.Equal(firstWaitAt, fixture.ReadAttribution(destination).FirstWaitAt);
        Assert.Null(fixture.ReadResolution(destination));
        Assert.Null(fixture.ReadEscalation(destination));

        fixture.Clock.Advance(SoloBaselineRepairTransitions.AttributionBudget - TimeSpan.FromTicks(1));
        fixture.Advance();
        Assert.Single(fixture.Launches);
        Assert.Equal(SoloRepairAttributionState.AttributionWaiting, fixture.ReadAttribution(destination).State);
        Assert.Null(fixture.ReadEscalation(destination));

        fixture.Clock.Advance(TimeSpan.FromTicks(1));
        fixture.Advance();
        Assert.Equal(SoloRepairAttributionState.AttributionEscalated, fixture.ReadAttribution(destination).State);
        Assert.Equal(firstWaitAt, fixture.ReadAttribution(destination).FirstWaitAt);
        Assert.NotNull(fixture.ReadEscalation(destination));
        Assert.Single(fixture.Launches);
        Assert.Equal(original.IntentId, fixture.ReadResolution(fixture.Source)!.IntentId);
        Assert.Equal(fixture.Source, fixture.ReadFinding(resolution == "inherited").OperatorAttributionPair);
    }

    [Fact]
    public async Task FailedRecheck_AllowsNewOperatorResolutionOfInheritedFinding()
    {
        using var fixture = new Fixture(prepareTouchedMain: true);
        var original = await fixture.Resolve("inherited");
        var destination = fixture.MoveMain();
        fixture.Advance();

        var request = Assert.Single(fixture.Launches);
        Assert.True(fixture.Store.TryClaimCheck(request.Key));
        fixture.Store.CompleteCheck(request.Key, new("unresolved", "Focused check could not settle attribution.", []));
        fixture.Advance();
        Assert.Equal(SoloRepairAttributionState.ProofUnresolved, fixture.ReadAttribution(destination).State);

        fixture.Clock.Advance(SoloBaselineRepairTransitions.AttributionBudget);
        fixture.Advance();
        Assert.NotNull(fixture.ReadEscalation(destination));

        var replacement = await fixture.Resolve("introduced");
        Assert.NotEqual(original.IntentId, replacement.IntentId);
        Assert.Equal(destination, fixture.ReadFinding(inherited: false).OperatorAttributionPair);
        Assert.Equal(original.IntentId, fixture.ReadResolution(fixture.Source)!.IntentId);
        Assert.Null(fixture.ReadEscalation(destination));
    }

    [Fact]
    public async Task TouchedSource_CandidateBehindMain_WaitsForPreparation()
    {
        using var fixture = new Fixture(prepareTouchedMain: true, candidateIncludesTouchedMain: false);
        await fixture.Resolve("inherited");
        var destination = fixture.MoveMain();
        Assert.Equal(fixture.Source.Main, fixture.MergeBase(destination));

        fixture.Advance();

        Assert.Equal(1, fixture.PreparationCount);
        Assert.Empty(fixture.Launches);
        Assert.Equal(SoloRepairAttributionState.AttributionWaiting, fixture.ReadAttribution(destination).State);
        Assert.Null(fixture.ReadResolution(destination));
        Assert.Null(fixture.ReadEscalation(destination));
    }

    [Fact]
    public async Task UnavailableMainDiff_StartsRecheckAndRetriesDiffUntilItSucceeds()
    {
        var diffReads = 0;
        using var fixture = new Fixture(prepareTouchedMain: true,
            readMainDiff: (_, _) => ++diffReads == 1 ? null : [TestPath]);
        await fixture.Resolve("inherited");
        var destination = fixture.MoveMain();

        fixture.Advance();
        var request = Assert.Single(fixture.Launches);
        Assert.Equal(destination.Main, request.BaselineSha);
        Assert.Equal(SoloRepairAttributionState.AttributionWaiting, fixture.ReadAttribution(destination).State);
        Assert.Null(fixture.ReadResolution(destination));
        Assert.Null(fixture.ReadEscalation(destination));

        fixture.Advance();
        fixture.Advance();
        Assert.Equal(2, diffReads);
        Assert.Single(fixture.Launches);
    }

    [Fact]
    public async Task RejectedCarry_FallsBackToFocusedAttribution()
    {
        using var fixture = new Fixture(prepareTouchedMain: true, readMainDiff: (_, _) => []);
        await fixture.Resolve("inherited");
        fixture.Clock.Advance(SoloBaselineRepairTransitions.AttributionBudget);
        fixture.MarkSourceWaitUnresolved();
        var destination = fixture.MoveMain();

        fixture.Advance();

        var request = Assert.Single(fixture.Launches);
        Assert.Equal(destination.Main, request.BaselineSha);
        Assert.Equal(SoloRepairAttributionState.AttributionWaiting, fixture.ReadAttribution(destination).State);
        Assert.Null(fixture.ReadResolution(destination));
        Assert.Null(fixture.ReadEscalation(destination));
    }

    [Theory]
    [InlineData(SoloRepairRecheckScopeReader.CleanlinessPendingReason, "Waiting for the candidate cleanliness check.")]
    [InlineData(SoloRepairRecheckScopeReader.BaseDiffPendingReason, "Waiting for the candidate scope read.")]
    [InlineData(SoloRepairRecheckScopeReader.SelectionPendingReason, "Waiting for the candidate scope read.")]
    public async Task MainMove_PendingScope_ReportsThePendingOperation(string reason, string detail)
    {
        using var fixture = new Fixture();
        await fixture.Resolve("inherited");
        var destination = fixture.MoveMain();
        fixture.Scope = SoloRepairRecheckScope.Unknown with { Reason = reason };

        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(fixture.Advance()!.Outcome);

        Assert.Contains(detail, hold.Reason);
        Assert.Null(fixture.ReadResolution(destination));
        Assert.Null(fixture.ReadEscalation(destination));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CandidateMove_DeclinesCarry(bool alsoMoveMain)
    {
        using var fixture = new Fixture();
        await fixture.Resolve("introduced");
        if (alsoMoveMain) fixture.MoveMain();
        var destination = fixture.MoveCandidate();
        var finding = fixture.ReadFinding(inherited: false);

        Assert.Equal(SoloRepairOperatorResolutionCarryForward.Decision.Decline,
            SoloRepairOperatorResolutionCarryForward.Decide(finding, destination.Candidate, destination.Main,
                fixture.Scope.TestSources, []));
        fixture.Advance();

        Assert.Null(fixture.ReadResolution(destination));
        Assert.Equal(fixture.Source, fixture.ReadFinding(inherited: false).OperatorAttributionPair);
    }

    [Fact]
    public async Task AgedWait_StaysAcceptedAcrossMainMoveAndRepeatedTick()
    {
        using var fixture = new Fixture();
        var original = await fixture.Resolve("inherited");
        fixture.Clock.Advance(TimeSpan.FromMinutes(30));
        Assert.True(fixture.Clock.GetUtcNow().UtcTicks - fixture.FirstWaitAt >
            SoloBaselineRepairTransitions.AttributionBudget.Ticks);
        var destination = fixture.MoveMain();

        fixture.Advance();
        fixture.AssertCarried(destination, original, inherited: true);
        Assert.Equal(fixture.FirstWaitAt, fixture.ReadAttribution(destination).FirstWaitAt);

        fixture.Clock.Advance(TimeSpan.FromMinutes(110));
        fixture.Advance();
        fixture.AssertCarried(destination, original, inherited: true);
        Assert.Equal(fixture.FirstWaitAt, fixture.ReadAttribution(destination).FirstWaitAt);
        Assert.Empty(fixture.AttributionEscalations);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("tests/other.cs")]
    public void Decision_RequiresSourceEvidenceAndChecksEveryMappedPath(string? changed)
    {
        var finding = SoloRepairReplaySupport.Finding();
        var source = new SoloRepairAttributionPair("goal", SoloBaselineRepairStore.AttributionFindingKey(finding),
            finding.Candidate, finding.Main);
        finding = finding with { OperatorAttributionPair = source };
        var newMain = new string('d', 40);
        var paths = changed is null ? null : new[] { changed };
        var mapping = new Dictionary<string, IReadOnlyList<string>>();
        Assert.Equal(SoloRepairOperatorResolutionCarryForward.Decision.Recheck,
            SoloRepairOperatorResolutionCarryForward.Decide(finding, source.Candidate, newMain, mapping, paths));

        mapping.Add("Sample.Tests.SoloTests", [TestPath, @"tests\Other.cs"]);
        Assert.Equal(SoloRepairOperatorResolutionCarryForward.Decision.Recheck,
            SoloRepairOperatorResolutionCarryForward.Decide(finding, source.Candidate, newMain, mapping, paths));
        Assert.Equal(SoloRepairOperatorResolutionCarryForward.Decision.Carry,
            SoloRepairOperatorResolutionCarryForward.Decide(finding, source.Candidate, newMain, mapping, ["src/notes.cs"]));
    }

    [Fact]
    public void Decision_UnchangedPairOrUnusableSourceEvidence_CannotCarry()
    {
        var finding = SoloRepairReplaySupport.Finding();
        var source = new SoloRepairAttributionPair("goal", SoloBaselineRepairStore.AttributionFindingKey(finding),
            finding.Candidate, finding.Main);
        finding = finding with { OperatorAttributionPair = source };
        var newMain = new string('d', 40);
        var mapping = new Dictionary<string, IReadOnlyList<string>> { ["Sample.Tests.SoloTests"] = [TestPath] };

        Assert.Equal(SoloRepairOperatorResolutionCarryForward.Decision.NotApplicable,
            SoloRepairOperatorResolutionCarryForward.Decide(finding, source.Candidate, source.Main, mapping, []));
        Assert.Equal(SoloRepairOperatorResolutionCarryForward.Decision.Recheck,
            SoloRepairOperatorResolutionCarryForward.Decide(finding with { Identity = "Fails" }, source.Candidate, newMain, mapping, []));

        mapping["Sample.Tests.SoloTests"] = [TestPath, " "];
        Assert.Equal(SoloRepairOperatorResolutionCarryForward.Decision.Recheck,
            SoloRepairOperatorResolutionCarryForward.Decide(finding, source.Candidate, newMain, mapping, []));
    }

    private sealed class Fixture : IDisposable
    {
        private const string Explanation = "Reviewed the candidate and main evidence.";
        private const string Evidence = "receipt:focused-comparison";
        private readonly SoloAttributedFailureRouteFixture _fixture = new();
        private readonly OrchestratorWorkspace _workspace;
        private readonly AgentOrchestratorKernel _kernel;
        private readonly SqliteOrchestratorStateRepository _repository;
        private readonly ConductorParallelAcceptanceAttemptCoordinator _acceptanceAttempts;
        private readonly OperatorIntentCoordinator _intents;
        private readonly SoloBaselineRepairCoordinator _repair;
        private string? _preparedMain;
        private SoloRepairAttributionPair _current;

        internal Fixture(bool prepareTouchedMain = false, bool candidateIncludesTouchedMain = true,
            Func<string, string, IReadOnlyList<string>?>? readMainDiff = null, bool escalateSource = true)
        {
            if (prepareTouchedMain)
            {
                // Keep main at M1 until the move. The verifier can use M2 as the candidate's merge base.
                _fixture.Git("switch", "-c", "next-main", "main");
                File.AppendAllText(Path.Combine(_fixture.Repo, TestPath), "\n// Main changes the test source.\n");
                _fixture.Git("add", TestPath);
                _fixture.Git("commit", "-m", "Update the test on main");
                _preparedMain = _fixture.Git("rev-parse", "HEAD");
                _fixture.Git("switch", "candidate");
                if (candidateIncludesTouchedMain) _fixture.Git("rebase", "next-main");
            }

            _workspace = SoloRepairWorkflowTests.Workspace(_fixture);
            var snapshot = _fixture.Kernel.ExportSnapshot();
            _kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
            {
                Goals = snapshot.Goals.Select(goal => goal with { Status = GoalStatus.Verified }).ToArray()
            });
            _repository = InfrastructureTestSupport.CreateMigratedStateRepository(_workspace.SqliteStatePath);
            _repository.SaveAsync(_kernel).GetAwaiter().GetResult();
            Intents = SqliteOperatorIntentStore.ForDirectories(_workspace.OrchestratorDirectory, _workspace.LogDirectory);
            var storePath = Path.Combine(_workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
            Store = new(storePath);
            _acceptanceAttempts = new(Path.Combine(_workspace.OrchestratorDirectory, "acceptance-gate-attempts"),
                _workspace.IntegrationBranch, _workspace.ExecutionDirectory);
            _intents = new(Intents, utcNow: Clock.GetUtcNow) { AttributionResolution = new(storePath, _ => LivePair) };

            var candidate = _fixture.Git("rev-parse", "candidate");
            var main = _fixture.Git("rev-parse", "main");
            Finding = SoloRepairReplaySupport.Finding() with
            {
                Candidate = candidate, Main = main, Baseline = main,
                Identity = SoloAttributedFailureRouteFixture.First,
                Inherited = false, Reason = "Unresolved verifier evidence"
            };
            _current = Source = new(Goal.Id.Value, SoloBaselineRepairStore.AttributionFindingKey(Finding), candidate, main);
            Store.Retain(Goal.Id.Value, [Finding]);
            FirstWaitAt = Clock.GetUtcNow().UtcTicks;
            Assert.Equal(SoloRepairAttributionState.AttributionWaiting, ObserveSourceWait().State);
            if (escalateSource)
            {
                Clock.Advance(SoloBaselineRepairTransitions.AttributionBudget);
                Assert.Equal(SoloRepairAttributionState.AttributionEscalated, ObserveSourceWait().State);
            }

            var attempts = new SoloRepairCheckAttemptCoordinator(_workspace,
                new DotnetBuildStorageRoot(Path.Combine(_workspace.OrchestratorDirectory, "build")), (path, _) =>
                {
                    var attempt = Assert.IsType<SoloRepairCheckAttempt>(
                        JsonSerializer.Deserialize<SoloRepairCheckAttempt>(File.ReadAllText(path)));
                    Launches.Add(attempt.Request);
                    return new SpawnProcessIdentity(1, DateTimeOffset.UnixEpoch, "test-child");
                }, _ => SpawnTrackedProcessStatus.LiveMatch);
            var failureHandler = new SoloAcceptanceFailureHandler(() => _kernel,
                (_, _, _, _, _, _) => throw new InvalidOperationException("Unexpected failure record."),
                Clock.GetUtcNow, _ => null, _kernel.RecordCriterionRetryFeedback,
                (goal, prefix, policy, route) => new(goal.Id.Value, prefix, policy.Name,
                    new ConductorAdvanceOutcome.Executed(GoalLifecycleState.Verified, route.Feedback!)),
                (_, _, _) => throw new InvalidOperationException("Unexpected correction hold."));
            _repair = new(_workspace, _kernel, new SoloRepairWorkflowTests.ControlledVerifier(_fixture.Root),
                _ => LivePair, _ => null, () => failureHandler,
                _ => GoalLifecycleFacts.None, (_, _, message, key) =>
                {
                    if (message.Contains("Open escalated attribution findings", StringComparison.Ordinal))
                        AttributionEscalations.Add(key);
                    return LandingEscalationWriteResult.CompletedWithoutExternalSinks;
                },
                (_, _) => throw new InvalidOperationException("Unexpected inline verification."),
                prepareAttribution: (_, _, _) =>
                {
                    PreparationCount++;
                    return null;
                },
                checkAttempts: attempts, readRecheckScope: (_, _, _) => Scope, clock: Clock, readMainDiff: readMainDiff);
        }

        internal Goal Goal => _kernel.GetGoal(_fixture.Goal.Id);
        private GateReadyCandidateRevisionPair LivePair => new(_current.Candidate, _current.Main);
        internal SoloBaselineRepairStore Store { get; }
        internal SqliteOperatorIntentStore Intents { get; }
        internal SoloRepairFinding Finding { get; }
        internal SoloRepairAttributionPair Source { get; }
        internal long FirstWaitAt { get; }
        internal SoloRepairCheckTestDatabase.ManualClock Clock { get; } = new();
        internal List<SoloRepairCheckRequest> Launches { get; } = [];
        internal List<string> AttributionEscalations { get; } = [];
        internal int PreparationCount { get; private set; }
        internal SoloRepairRecheckScope Scope { get; set; } = new(true, ["README.md"],
            ReverseDependencyTestSelection.Resolved([]), new Dictionary<string, IReadOnlyList<string>>
            {
                ["Sample.Tests.SoloTests"] = [TestPath]
            }) { Reason = "resolved" };

        internal async Task<SoloRepairOperatorResolution> Resolve(string resolution)
        {
            var path = Path.Combine(_fixture.Root, "operator-explanation.txt");
            File.WriteAllText(path, Explanation);
            using var output = new StringWriter();
            var exitCode = CliResolveAttributionCommand.Run(
                ["resolve-attribution", Goal.Id.Value[..8], resolution, "--text-file", path, "--evidence", Evidence],
                _workspace, output, output, Clock);
            Assert.True(exitCode == 0, output.ToString());
            var intent = Assert.Single(await Intents.ListForGoalAsync(Goal.Id.Value), item => item.Status == OperatorIntentStatus.Pending);
            var application = OperatorIntentGoalApplication.ApplyPending(_kernel, Goal, _intents, _acceptanceAttempts);
            Assert.True(application.Result.MutatedGoalState, string.Join(Environment.NewLine, application.Lines));
            await _repository.SaveAsync(_kernel);
            _intents.CompletePersisted([Goal.Id]);
            Assert.Equal(OperatorIntentStatus.Applied, (await Intents.GetAsync(intent.Id))!.Status);
            var audit = Assert.IsType<SoloRepairOperatorResolution>(ReadResolution(_current));
            Assert.Equal(intent.Id, audit.IntentId);
            Assert.Equal(Explanation, audit.Explanation);
            Assert.Equal(Evidence, Assert.Single(audit.Evidence));
            return audit;
        }

        internal void MarkSourceWaitUnresolved() => SoloRepairReplaySupport.ExecuteSql(
            Path.Combine(_workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName),
            "UPDATE solo_repair_attribution_wait SET state = 'ProofUnresolved'");

        internal SoloRepairAttributionPair MoveMain(bool touchTest = false)
        {
            string main;
            if (_preparedMain is { } prepared)
            {
                _fixture.Git("update-ref", "refs/heads/main", prepared, _current.Main);
                _preparedMain = null;
                main = prepared;
            }
            else
            {
                _fixture.Git("switch", "main");
                var path = touchTest ? TestPath : "main-notes.md";
                File.AppendAllText(Path.Combine(_fixture.Repo, path), "\n// Main revision.\n");
                _fixture.Git("add", path);
                _fixture.Git("commit", "-m", touchTest ? "Update the test on main" : "Advance main without changing the test");
                main = _fixture.Git("rev-parse", "HEAD");
                _fixture.Git("switch", "candidate");
            }
            Assert.NotEqual(_current.Main, main);
            Assert.Equal(_current.Candidate, _fixture.Git("rev-parse", "candidate"));
            return _current = _current with { Main = main };
        }

        internal SoloRepairAttributionPair MoveAndIntegrateMain(bool touchTest = false)
        {
            MoveMain(touchTest);
            return IntegrateMain();
        }

        internal SoloRepairAttributionPair IntegrateEmptyMainMoves(int count)
        {
            // Both branches retain their previous trees. Each candidate commit integrates a new main commit.
            const string metadata = "committer Solo Route Fixture <solo@example.invalid> 1700000000 +0000\ndata 0\n";
            var history = new StringBuilder();
            var main = _current.Main;
            var candidate = _current.Candidate;
            for (var index = 0; index < count; index++)
            {
                var nextMain = $":{2 * index + 1}";
                var nextCandidate = $":{2 * index + 2}";
                history.Append($"commit refs/heads/main\nmark {nextMain}\n{metadata}from {main}\n\n");
                history.Append($"commit refs/heads/candidate\nmark {nextCandidate}\n{metadata}from {candidate}\nmerge {nextMain}\n\n");
                main = nextMain;
                candidate = nextCandidate;
            }

            var imported = GitCli.RunWithStandardInput(_fixture.Repo, GitCli.DefaultTimeoutMilliseconds,
                history.ToString(), "fast-import", "--quiet");
            Assert.True(imported.Succeeded && !imported.DrainTimedOut, imported.Error);
            return _current = _current with { Candidate = _fixture.Git("rev-parse", "candidate"), Main = _fixture.Git("rev-parse", "main") };
        }

        internal void ChangeCandidateTest()
        {
            File.AppendAllText(Path.Combine(_fixture.Repo, TestPath), "\n// Goal changes the test source.\n");
            _fixture.Git("add", TestPath);
            _fixture.Git("commit", "-m", "Change the test on the goal");
            _current = _current with { Candidate = _fixture.Git("rev-parse", "HEAD") };
        }

        internal SoloRepairAttributionPair IntegrateMainFromSource()
        {
            _fixture.Git("switch", "-c", "clean-candidate", Source.Candidate);
            _current = _current with { Candidate = Source.Candidate };
            return IntegrateMain();
        }

        private SoloRepairAttributionPair IntegrateMain()
        {
            _fixture.Git("merge", "--no-ff", "--no-edit", "-m",
                $"Integrate main into goal/{Goal.Id.Value[..8]} before acceptance", _current.Main);
            var candidate = _fixture.Git("rev-parse", "HEAD");
            Assert.Equal($"{candidate} {_current.Candidate} {_current.Main}", _fixture.Git("rev-list", "--parents", "-n", "1", candidate));
            return _current = _current with { Candidate = candidate };
        }

        internal SoloRepairAttributionPair MoveCandidate()
        {
            _fixture.Git("commit", "--allow-empty", "-m", "Move candidate independently");
            var candidate = _fixture.Git("rev-parse", "candidate");
            Assert.NotEqual(_current.Candidate, candidate);
            return _current = _current with { Candidate = candidate };
        }

        internal string MergeBase(SoloRepairAttributionPair pair) => _fixture.Git("merge-base", pair.Candidate, pair.Main);

        internal ConductorAdvanceResult? Advance(int? maxConcurrentChecks = null) =>
            _repair.TryAdvance(Goal, Goal.Id.Value[..8], maxConcurrentChecks is { } limit
                ? ConductorAutonomyPolicy.Permissive with { MaxConcurrentSoloRepairChecks = limit }
                : ConductorAutonomyPolicy.Permissive, pass: Guid.NewGuid());

        internal string? AdmissionDecline() =>
            _repair.TryDeclineAdmission(Goal, _current.Candidate, _current.Main, out var reason) ? reason : null;

        internal bool HasLiveRechecks() => _repair.HasLiveRechecks(Goal);

        internal SoloRepairAttributionTransitionOutcome ReadAttribution(SoloRepairAttributionPair pair) =>
            SoloBaselineRepairTransitions.ReadAttribution(Store, pair);

        internal SoloRepairOperatorResolution? ReadResolution(SoloRepairAttributionPair pair) =>
            SoloBaselineRepairTransitions.ReadOperatorResolution(Store, pair);

        internal string? ReadEscalation(SoloRepairAttributionPair pair) =>
            SoloBaselineRepairTransitions.ReadEscalatedAttribution(Store, pair.Goal, pair.Candidate, pair.Main);

        internal SoloRepairFinding ReadFinding(bool inherited) => Assert.Single(Store.ReadFindings(Goal.Id.Value, introduced: !inherited));

        internal SoloRepairFinding AcceptAutomatically(string outcome = "introduced")
        {
            Advance();
            var check = Assert.Single(Launches);
            Assert.True(Store.TryClaimCheck(check.Key));
            var request = new SoloRepairAttributionRequest(check.Key, check.ProofIdentity, MovedPair: false);
            Store.CompleteCheck(check.Key, SoloBaselineRepairAttributionModelTests.WriteProof(Store, request, outcome));
            Advance();

            Assert.Equal(SoloRepairAttributionState.AttributionAccepted, ReadAttribution(Source).State);
            Assert.Null(ReadResolution(Source));
            var classified = ReadFinding(outcome == "inherited");
            Assert.Null(classified.Reason);
            Assert.Equal(Source, classified.AutomaticAttributionPair(Goal.Id.Value));
            Clock.Advance(TimeSpan.FromTicks(1));
            return classified;
        }

        internal void AssertAutomaticCarry(SoloRepairFinding classified, SoloRepairAttributionPair from, SoloRepairAttributionPair destination)
        {
            var accepted = ReadAttribution(destination);
            Assert.Equal(SoloRepairAttributionState.AttributionAccepted, accepted.State);
            Assert.Contains($"{from.Candidate} / {from.Main}", accepted.Detail);
            Assert.Equal(FirstWaitAt, accepted.FirstWaitAt);
            Assert.Null(ReadResolution(destination));
            Assert.Null(ReadEscalation(destination));
            Assert.Empty(AttributionEscalations);
            Assert.Single(Launches);
            Assert.False(HasLiveRechecks());
            var finding = ReadFinding(classified.Inherited);
            Assert.Null(finding.Reason);
            Assert.Null(finding.OperatorAttributionPair);
            Assert.Equal(classified.Proof, finding.Proof);
            Assert.Equal(destination, finding.CarriedAttributionPair);
            Assert.Equal(destination.Candidate, finding.ClassifiedCandidate);
            Assert.Equal(destination.Main, finding.ClassifiedMain);

            using var db = Store.Open();
            using var counts = SoloBaselineRepairStore.Command(db, """
                SELECT COUNT(*) FROM solo_repair_attribution_wait
                WHERE goal = $goal AND state IN ('AttributionWaiting', 'ProofUnresolved', 'AttributionEscalated')
                """, ("$goal", destination.Goal));
            Assert.Equal(0L, Assert.IsType<long>(counts.ExecuteScalar()));
        }

        internal void AssertAutomaticRecheck(SoloRepairFinding classified, SoloRepairAttributionPair pair, long firstWait)
        {
            var key = SoloBaselineRepairStore.AttributionKey(pair.Goal, classified, pair.Candidate, pair.Main);
            var request = Assert.Single(Launches, launch => launch.Key == key);
            Assert.Equal(pair.Candidate, request.CheckoutSha);
            Assert.Equal(pair.Main, request.BaselineSha);
            Assert.True(request.RunBaseline);
            var attribution = ReadAttribution(pair);
            Assert.Equal(SoloRepairAttributionState.AttributionWaiting, attribution.State);
            Assert.Equal(firstWait, attribution.FirstWaitAt);
            Assert.Null(ReadFinding(inherited: false).CarriedAttributionPair);
            Assert.Null(ReadEscalation(pair));
            Assert.Empty(AttributionEscalations);
        }

        internal SoloRepairFinding AssertCarried(SoloRepairAttributionPair destination, SoloRepairOperatorResolution original,
            bool inherited)
        {
            Assert.Equal(SoloRepairAttributionState.AttributionAccepted, ReadAttribution(destination).State);
            Assert.Null(ReadEscalation(destination));
            var audit = Assert.IsType<SoloRepairOperatorResolution>(ReadResolution(destination));
            Assert.Equal(original.Resolution, audit.Resolution);
            Assert.Equal(original.Explanation, audit.Explanation);
            Assert.Equal(original.Evidence, audit.Evidence);
            Assert.Equal(original.IntentId, audit.IntentId);
            Assert.Equal(original.AtUtcTicks, audit.AtUtcTicks);
            var finding = ReadFinding(inherited);
            Assert.Equal(destination, finding.OperatorAttributionPair);
            Assert.Equal(destination.Main, finding.ClassifiedMain);
            Assert.Equal(inherited, finding.Inherited);
            Assert.Null(finding.Reason);
            return finding;
        }

        private SoloRepairAttributionTransitionOutcome ObserveSourceWait() =>
            SoloBaselineRepairTransitions.Apply(Store,
                new SoloRepairAttributionEvent.WaitObserved(Source, Guid.NewGuid(), "Wait for verifier"), Clock);

        public void Dispose() => _fixture.Dispose();
    }
}
