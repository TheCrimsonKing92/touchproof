using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each scenario owns its repository, databases and circuit identity.
public sealed class AcceptanceCohortWorkflowTestsSoloMainSuspect : AcceptanceCohortWorkflowTests
{
    internal const string TestA = AcceptanceCohortWorkflowTestsMainSuspect.TestA;
    internal const string TestB = AcceptanceCohortWorkflowTestsMainSuspect.TestB;
    internal const string TestC = "Fixture.OtherMainRedTests.FailsC";
    internal const string OtherSource = "tests/MainSuspectFixture/OtherMainRedTests.cs";

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealSoloInheritedFailure_CorroboratesMainAndRequiresCurrentRevisionsToLinkRepairs(bool hasCurrentRevisions)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        if (hasCurrentRevisions)
            CreateWorktreeCandidate(fixture.Repo, fixture.Goal.Id, "README.md", "repair-dependent candidate");
        await fixture.Produce(baselineFails: true,
            candidateWorktree: GoalWorktrees.TryResolve(fixture.Repo, fixture.Goal.Id));
        var summary = fixture.Summary;
        Assert.True(summary.RequiresSoloFailureReceipt);
        var envelope = Assert.IsType<SoloAcceptanceFailureReceipt>(summary.SoloFailureReceipt);
        var attributions = summary.RequiredUnmetCriteria
            .SelectMany(check => check.FailingTestAttributions ?? []).ToArray();
        Assert.NotEmpty(attributions);
        Assert.All(attributions, attribution =>
        {
            Assert.Equal(AcceptanceTestFailureOrigin.Inherited, attribution.Origin);
            Assert.Equal($"same focused identity failed at merge-base {envelope.MainSha}", attribution.Evidence);
        });
        var candidate = ConductorParallelAcceptanceCandidate.Create(fixture.Goal, 0, ["README.md"],
            envelope.CandidateSha, envelope.MainSha);
        using var scenario = new Scenario(fixture.Repo, fixture.Kernel, [fixture.Goal],
            [candidate], ["README.md"], envelope.MainSha);

        await new PortfolioStore(scenario.Workspace.PortfolioStorePath).AddEpicAsync("baseline-maintenance");
        var result = scenario.Complete(0, summary, expectLegacyHold: false);

        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        var decision = Assert.IsType<PolicyDecisionRecord>(held.Decision);
        var repairStore = Path.Combine(scenario.Workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        if (hasCurrentRevisions)
        {
            Assert.Equal(SoloHoldReasons.RepairPending, decision.DiscriminatingEvidence);
            Assert.Equal(GoalStatus.AcceptanceFailed, fixture.Goal.Status);
            Assert.Equal(2, SoloRepairReplaySupport.Count(repairStore, "solo_repair_dependency"));
        }
        else
        {
            Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, decision.DiscriminatingEvidence);
            Assert.Contains("Current candidate and integration revisions are required.", held.Reason, StringComparison.Ordinal);
            Assert.Equal(ConductorHoldOwner.Operator, held.Owner);
            Assert.Equal(GoalStatus.Verified, fixture.Goal.Status);
            Assert.Equal(0, SoloRepairReplaySupport.Count(repairStore, "solo_repair_dependency"));
            var unresolved = new SoloBaselineRepairStore(repairStore).ReadFindings(fixture.Goal.Id.Value);
            Assert.Equal(new[] { SoloAttributedFailureRouteFixture.First, SoloAttributedFailureRouteFixture.Long },
                unresolved.Select(finding => finding.Identity).Order(StringComparer.Ordinal).ToArray());
            Assert.All(unresolved, finding =>
            {
                Assert.False(finding.Inherited);
                Assert.Equal(SoloHoldReasons.RevisionMismatch, finding.Reason);
                Assert.Equal(envelope.Evidence, finding.Proof);
            });
        }
        var receipt = Assert.Single(scenario.ReadReceipts());
        Assert.Equal(fixture.Goal.Id, receipt.GoalId);
        Assert.Equal(envelope.CandidateSha, receipt.CandidateRevision);
        Assert.Equal(envelope.MainSha, receipt.ObservedMainRevision);
        Assert.Equal(envelope.MainSha, receipt.MergeBaseRevision);
        Assert.Equal(new[] { SoloAttributedFailureRouteFixture.First, SoloAttributedFailureRouteFixture.Long }, receipt.InheritedTests);
        Assert.Equal(0, fixture.Goal.AutomaticAcceptanceRetryCount);
        Assert.DoesNotContain(fixture.Goal.Timeline, evt => evt.Kind == ProgressKind.TaskRetried);
        Assert.Empty(await scenario.Events.ReadAllAsync());
        Assert.Equal(AcceptanceEngineHealth.Healthy, (await scenario.Circuit.ReadAsync()).Health);

        // The receipt reader must release its database before fixture cleanup on Windows.
        File.Delete(scenario.StorePath);
        Assert.False(File.Exists(scenario.StorePath));
    }

    [Fact]
    public async Task TwoSoloGoals_MissingRequiredReceipts_DoNotCorroborateMainSuspect()
    {
        using var scenario = CreateScenario();
        scenario.Complete(0, scenario.Summary(0, [TestA]) with { RequiresSoloFailureReceipt = true }, expectLegacyHold: false);
        scenario.RestartDriver();
        scenario.Complete(1, scenario.Summary(1, [TestA]) with { RequiresSoloFailureReceipt = true }, expectLegacyHold: false);

        Assert.Empty(scenario.ReadReceipts());
        Assert.Empty(await scenario.Events.ReadAllAsync());
        Assert.Equal(AcceptanceEngineHealth.Healthy, (await scenario.Circuit.ReadAsync()).Health);
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData(null)]
    [InlineData("contract")]
    [InlineData("baseline-trx")]
    public async Task DistinctCandidateAfterRestart_CorroboratesOnlyVerifiedSoloExecution(string? defect)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var first = fixture.Goal;
        var second = CreateCompletedGoal(fixture.Kernel, "Second solo inherited goal", fixture.Repo);
        var firstRevision = CreateWorktreeCandidate(fixture.Repo, first.Id, "README.md", "first candidate");
        await fixture.Produce(baselineFails: true, singleRow: true, attemptId: "first-solo-attempt",
            candidateWorktree: GoalWorktrees.TryResolve(fixture.Repo, first.Id));
        var firstFailure = fixture.Summary;
        var firstEnvelope = Assert.IsType<SoloAcceptanceFailureReceipt>(firstFailure.SoloFailureReceipt);
        Assert.Equal(firstRevision, firstEnvelope.CandidateSha);
        if (defect == "contract")
            firstFailure = firstFailure with { SoloFailureReceipt = firstEnvelope with { ContractVersion = 0 } };
        if (defect == "baseline-trx")
        {
            var evidence = Assert.IsType<SoloAcceptanceFailureEvidence>(
                JsonSerializer.Deserialize<SoloAcceptanceFailureEvidence>(File.ReadAllBytes(firstEnvelope.Evidence.Path)));
            var trx = Assert.Single(Assert.Single(evidence.BaselineChecks).Artifacts);
            File.AppendAllText(trx.Path, " ");
        }

        await fixture.Produce(baselineFails: true, singleRow: true, attemptId: "second-solo-attempt", goal: second);
        var secondFailure = fixture.Summary;
        var secondEnvelope = Assert.IsType<SoloAcceptanceFailureReceipt>(secondFailure.SoloFailureReceipt);
        Assert.NotEqual(firstRevision, secondEnvelope.CandidateSha);
        Assert.Equal(firstEnvelope.MainSha, secondEnvelope.MainSha);
        Assert.Equal(firstEnvelope.MainSha, secondEnvelope.BaselineSha);
        var candidates = new[]
        {
            ConductorParallelAcceptanceCandidate.Create(first, 0, ["README.md"], firstRevision, firstEnvelope.MainSha),
            ConductorParallelAcceptanceCandidate.Create(second, 1, ["README.md"], secondEnvelope.CandidateSha, secondEnvelope.MainSha)
        };
        var request = $"{SoloAttributedFailureRouteFixture.Project}: FullyQualifiedName~{SoloAttributedFailureRouteFixture.First}";
        var verifier = new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root)
        {
            UnresolvedAttributionRequests = defect is null ? [] : [request]
        };
        using var scenario = new Scenario(fixture.Repo, fixture.Kernel, [first, second], candidates, ["README.md"],
            firstEnvelope.MainSha, verifier);
        await new PortfolioStore(scenario.Workspace.PortfolioStorePath).AddEpicAsync("baseline-maintenance");
        scenario.Complete(0, firstFailure, expectLegacyHold: false);
        Assert.Empty(await scenario.Events.ReadAllAsync());
        scenario.RestartDriver();
        scenario.Complete(1, secondFailure, expectLegacyHold: false);

        var receipts = scenario.ReadReceipts();
        var events = await scenario.Events.ReadAllAsync();
        if (defect is null)
        {
            Assert.Empty(verifier.FocusedRuns);
            Assert.Equal(new[] { first.Id, second.Id }, receipts.Select(receipt => receipt.GoalId));
            Assert.Equal(new[] { SoloAttributedFailureRouteFixture.First }, Assert.Single(events).Payload.SharedFailingTests);
            Assert.Equal(AcceptanceEngineHealth.Unhealthy, (await scenario.Circuit.ReadAsync()).Health);
        }
        else
        {
            Assert.Equal((request, firstRevision), Assert.Single(verifier.FocusedRuns));
            Assert.Equal(second.Id, Assert.Single(receipts).GoalId);
            Assert.Empty(events);
            Assert.Equal(AcceptanceEngineHealth.Healthy, (await scenario.Circuit.ReadAsync()).Health);
        }
    }

    [Fact]
    public async Task TwoSoloGoals_SharedUntouchedFailure_TripCircuit()
    {
        using var scenario = CreateScenario();
        scenario.Complete(0, scenario.Summary(0, [TestB, TestA]));
        Assert.Empty(await scenario.Events.ReadAllAsync());
        Assert.Equal(AcceptanceEngineHealth.Healthy, (await scenario.Circuit.ReadAsync()).Health);

        // Recreate the production driver to prove that corroboration survives its lifetime.
        scenario.RestartDriver();
        scenario.Complete(1, scenario.Summary(1, [TestC, TestA]));

        var failure = Assert.Single(await scenario.Events.ReadAllAsync());
        Assert.Equal(PostLandingCanaryEventKind.Failed, failure.Kind);
        Assert.StartsWith($"post-landing-canary:{scenario.MainSha}:main-suspect:solo:", failure.EventId);
        Assert.Equal(PostLandingCanaryEventPayload.CanaryTag, failure.Payload.Tag);
        Assert.Equal(scenario.MainSha, failure.Payload.LandingSha);
        Assert.Equal(ConductorAcceptanceCohortMainSuspect.FailureToken, failure.Payload.FailureReason);
        Assert.Empty(failure.Payload.TriggeringPaths);
        Assert.Null(failure.Payload.StartedAt);
        Assert.Equal(1, failure.Payload.ExecutedTestCount);
        Assert.Equal(new[] { TestA }, failure.Payload.SharedFailingTests);
        Assert.Equal(AcceptanceEngineHealth.Unhealthy, (await scenario.Circuit.ReadAsync()).Health);
        var line = Assert.Single(scenario.SoloLines());
        Assert.Contains($"CANARY_GATE sha={scenario.MainSha} result=failed reason=main-suspect source=solo", line.Detail);
        Assert.Contains($"goals={scenario.Goals[0].Id.Value[..8]},{scenario.Goals[1].Id.Value[..8]} tests={TestA}", line.Detail);
        Assert.All(scenario.Goals, goal =>
        {
            Assert.Equal(GoalStatus.Verified, goal.Status);
            Assert.NotNull(goal.LatestAcceptanceFailure);
            Assert.Equal(0, goal.Tasks.Single().CriterionRetryCount);
        });
    }

    [Fact]
    public async Task SoloInheritedReceipts_AfterMigration_WriteAndReadOnlyOwnStore()
    {
        using var scenario = CreateScenario();
        scenario.Complete(0, scenario.Summary(0, [TestA]));
        Assert.True(File.Exists(scenario.StorePath));
        Assert.Equal(scenario.Goals[0].Id, Assert.Single(scenario.ReadReceipts()).GoalId);
        Assert.Empty(await scenario.Events.ReadAllAsync());

        var cohortPath = Path.Combine(scenario.Workspace.OrchestratorDirectory, "cohort-acceptance.db");
        using (var cohort = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = cohortPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            cohort.Open();
            using var command = cohort.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_schema WHERE type='table' AND name='solo_inherited_receipts';";
            Assert.Null(command.ExecuteScalar());
            command.CommandText = "CREATE TABLE solo_inherited_receipts(broken TEXT);";
            command.ExecuteNonQuery();
        }

        scenario.RestartDriver();
        scenario.Complete(1, scenario.Summary(1, [TestA]));

        var failure = Assert.Single(await scenario.Events.ReadAllAsync());
        Assert.Equal(ConductorAcceptanceCohortMainSuspect.FailureToken, failure.Payload.FailureReason);
        Assert.Equal(new[] { TestA }, failure.Payload.SharedFailingTests);
        Assert.Equal(scenario.Goals.Select(goal => goal.Id), scenario.ReadReceipts().Select(receipt => receipt.GoalId));
        Assert.DoesNotContain(scenario.ReadLog(), evt => evt.EventKind == "solo-main-suspect");
    }

    [Fact]
    public async Task OneSoloGoal_InheritedFailure_PreservesHoldAndHealthyCircuit()
    {
        using var scenario = CreateScenario();
        scenario.Complete(0, scenario.Summary(0, [TestA]));

        Assert.Empty(await scenario.Events.ReadAllAsync());
        Assert.Empty(scenario.SoloLines());
        Assert.Equal(AcceptanceEngineHealth.Healthy, (await scenario.Circuit.ReadAsync()).Health);
        var receipt = Assert.Single(scenario.ReadReceipts());
        Assert.Equal(scenario.Goals[0].Id, receipt.GoalId);
        Assert.Equal(scenario.Candidates[0].BranchHeadSha, receipt.CandidateRevision);
        Assert.Equal(scenario.MainSha, receipt.ObservedMainRevision);
        Assert.Equal(scenario.MainSha, receipt.MergeBaseRevision);
        Assert.Equal(new[] { TestA }, receipt.InheritedTests);
        Assert.Contains(scenario.Paths[0], receipt.ChangedPaths);
    }

    [Fact]
    public async Task ReplayedCompletion_SameSharedSet_AppendsAndLogsOnce()
    {
        using var scenario = CreateScenario();
        scenario.Complete(0, scenario.Summary(0, [TestA]));
        var second = scenario.Summary(1, [TestA]);
        scenario.Complete(1, second);
        scenario.Complete(1, second);
        scenario.Complete(1, second);

        Assert.Single(await scenario.Events.ReadAllAsync());
        Assert.Single(scenario.SoloLines());
        Assert.Equal(2, scenario.ReadReceipts().Count);
    }

    [Fact]
    public async Task SharedFailures_OneSourceTouched_KeepsOnlyUntouchedIdentity()
    {
        using var scenario = CreateScenario(firstTouchesSource: true);
        scenario.Complete(0, scenario.Summary(0, [TestC, TestA]));
        scenario.Complete(1, scenario.Summary(1, [TestA, TestC]));

        var failure = Assert.Single(await scenario.Events.ReadAllAsync());
        Assert.Equal(new[] { TestC }, failure.Payload.SharedFailingTests);
    }

    [Fact]
    public async Task ReceiptStorageFault_PreservesHold_ReportsError()
    {
        using var scenario = CreateScenario();
        SoloInheritedReceiptStore.Setup(scenario.StorePath);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = scenario.StorePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE solo_inherited_receipts; CREATE TABLE solo_inherited_receipts(broken TEXT);";
            command.ExecuteNonQuery();
        }

        scenario.Complete(0, scenario.Summary(0, [TestA]));

        Assert.Empty(await scenario.Events.ReadAllAsync());
        Assert.Equal(AcceptanceEngineHealth.Healthy, (await scenario.Circuit.ReadAsync()).Health);
        var error = Assert.Single(scenario.ReadLog().Where(evt => evt.EventKind == "solo-main-suspect"));
        Assert.Contains("result=error reason=SqliteException", error.Detail);

        // The fault-injection connection also owns no handles after disposal.
        File.Delete(scenario.StorePath);
        Assert.False(File.Exists(scenario.StorePath));
    }

    internal static Scenario CreateScenario(bool firstTouchesSource = false, bool secondTouchesSource = false)
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        try
        {
            AddAcceptanceManifest(repo);
            foreach (var (path, name) in new[]
                     {
                         (AcceptanceCohortWorkflowTestsMainSuspect.SharedSource, "SharedMainRedTests"),
                         (OtherSource, "OtherMainRedTests")
                     })
            {
                var fullPath = Path.Combine(repo, path);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                File.WriteAllText(fullPath, $"namespace Fixture; public class {name} {{ }}");
                RunGit(repo, "add", path);
            }
            RunGit(repo, "commit", "-m", "Seed solo inherited sources on main");
            var main = RunGitOutput(repo, "rev-parse", "main").Trim();
            var kernel = new AgentOrchestratorKernel();
            var goals = new[]
            {
                CreateCompletedGoal(kernel, "First solo inherited goal", repo),
                CreateCompletedGoal(kernel, "Second solo inherited goal", repo)
            };
            var paths = new[]
            {
                firstTouchesSource ? AcceptanceCohortWorkflowTestsMainSuspect.SharedSource : "src/First.cs",
                secondTouchesSource ? AcceptanceCohortWorkflowTestsMainSuspect.SharedSource : "src/Second.cs"
            };
            var candidates = goals.Select((goal, i) => ConductorParallelAcceptanceCandidate.Create(
                goal, i, [paths[i]], CreateWorktreeCandidate(repo, goal.Id, paths[i], $"// candidate {i}"), main)).ToArray();
            Assert.NotEqual(goals[0].Id, goals[1].Id);
            Assert.NotEqual(candidates[0].BranchHeadSha, candidates[1].BranchHeadSha);
            return new Scenario(repo, kernel, goals, candidates, paths, main);
        }
        catch { DeleteDirectory(repo); throw; }
    }

    internal sealed class Scenario : IDisposable
    {
        private readonly SoloRepairWorkflowTests.ControlledVerifier _verifier;

        internal Scenario(string repo, AgentOrchestratorKernel kernel, Goal[] goals,
            ConductorParallelAcceptanceCandidate[] candidates, string[] paths, string mainSha,
            SoloRepairWorkflowTests.ControlledVerifier? verifier = null)
        {
            Repo = repo;
            Kernel = kernel;
            Goals = goals;
            Candidates = candidates;
            Paths = paths;
            MainSha = mainSha;
            Workspace = OrchestratorWorkspace.ForDirectory(repo);
            InfrastructureTestSupport.SetUpStateDatabase(Workspace.SqliteStatePath);
            StorePath = Path.Combine(Workspace.OrchestratorDirectory, "solo-inherited-receipts.db");
            Events = new(new SqliteRunEventStore(Workspace.RunEventStorePath), Workspace.RunEventStorePath);
            Circuit = new(Events);
            _verifier = verifier ?? new(repo);
            RestartDriver();
        }

        internal string Repo { get; }
        internal AgentOrchestratorKernel Kernel { get; }
        internal OrchestratorWorkspace Workspace { get; }
        internal Goal[] Goals { get; }
        internal ConductorParallelAcceptanceCandidate[] Candidates { get; }
        internal string[] Paths { get; }
        internal string MainSha { get; }
        internal string StorePath { get; }
        internal PostLandingCanaryEventStore Events { get; }
        internal AcceptanceEngineCircuitBreaker Circuit { get; }
        private ConductorDriver _driver = null!;

        internal void RestartDriver()
        {
            _driver = new ConductorDriver(Kernel, Workspace, _verifier,
                AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(),
                runAcceptanceAttemptsInCurrentProcess: true,
                cleanupHooks: CreateIsolatedCleanupContext(Repo).Hooks,
                repairIntake: new CliSoloBaselineRepairIntake(Workspace));
        }

        internal AcceptanceVerificationSummary Summary(int index, string[] tests,
            string? mainSha = null, string? baselineSha = null, bool unconfirmed = false)
        {
            var main = mainSha ?? MainSha;
            var attributions = tests.Select(test => new AcceptanceTestFailureAttribution(test,
                AcceptanceTestFailureOrigin.Inherited,
                $"same focused identity failed at merge-base {baselineSha ?? main}")).ToList();
            if (unconfirmed)
                attributions.Add(new(TestC, AcceptanceTestFailureOrigin.UnconfirmedIntroduced,
                    "candidate rerun passed", new("Passed", "candidate-rerun-receipt")));
            var check = new AcceptanceCheckResult("solo inherited tests", false, 1, "inherited failure",
                FailingTestIdentities: attributions.Select(item => item.TestIdentity).ToArray(),
                FailingTestAttributions: attributions) { LaneToolResolution = new() };
            return new(false, [check], FailedChecks: [check.Name],
                BranchHeadSha: Candidates[index].BranchHeadSha, MainHeadSha: main);
        }

        internal ConductorAdvanceResult Complete(int index, AcceptanceVerificationSummary summary, bool expectLegacyHold = true)
        {
            // Retain the failed gate evidence as the background completion path does.
            Kernel.RecordAcceptanceFailure(Goals[index].Id, summary.FailedChecks ?? [],
                summary.BranchHeadSha, summary.MainHeadSha);
            var result = _driver.CompleteParallelLandingAcceptance(Candidates[index],
                ConductorAutonomyPolicy.Permissive, summary, out var leaseHeld);
            Assert.False(leaseHeld);
            var held = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
            if (expectLegacyHold)
            {
                Assert.Contains("pre-existing/main-red", held.Reason, StringComparison.Ordinal);
                Assert.Equal(GoalStatus.Verified, Goals[index].Status);
            }
            Assert.Empty(_verifier.NormalRuns);
            Assert.Equal(0, Goals[index].Tasks.Single().CriterionRetryCount);
            return result;
        }

        internal sealed record Receipt(GoalId GoalId, string CandidateRevision, string ObservedMainRevision,
            string MergeBaseRevision, IReadOnlyList<string> InheritedTests, IReadOnlyList<string> ChangedPaths);

        internal IReadOnlyList<Receipt> ReadReceipts()
        {
            // Inspect the durable artifact independently of the store API.
            if (!File.Exists(StorePath)) return [];
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = StorePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT goal_id, candidate_revision, observed_main_revision, merge_base_revision,
                    inherited_tests_json, changed_paths_json
                FROM solo_inherited_receipts WHERE observed_main_revision=$main ORDER BY sequence;
                """;
            command.Parameters.AddWithValue("$main", MainSha);
            using var reader = command.ExecuteReader();
            var receipts = new List<Receipt>();
            while (reader.Read())
                receipts.Add(new(new GoalId(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), JsonSerializer.Deserialize<string[]>(reader.GetString(4))!,
                    JsonSerializer.Deserialize<string[]>(reader.GetString(5))!));
            return receipts;
        }

        internal ConductEventRecord[] ReadLog() => File.Exists(Workspace.ConductEventsLogPath)
            ? File.ReadAllLines(Workspace.ConductEventsLogPath)
                .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!).ToArray()
            : [];

        internal ConductEventRecord[] SoloLines() => ReadLog().Where(evt =>
            evt.EventKind == "canary-gate" && evt.Detail.Contains("source=solo", StringComparison.Ordinal)).ToArray();

        public void Dispose()
        {
            PostLandingCanaryEmergencyCircuit.Clear(Events.Identity);
            DeleteDirectory(Repo);
        }
    }
}
