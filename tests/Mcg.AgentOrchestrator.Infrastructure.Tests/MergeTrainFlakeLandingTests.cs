using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using static AcceptanceFlakeLandingPolicyTests;

public sealed class MergeTrainFlakeLandingTests : AcceptanceCohortWorkflowTests
{
    private const string FirstPath = "tests/Mcg.AgentOrchestrator.Core.Tests/FirstMember.cs";
    private const string SecondPath = "src/Mcg.AgentOrchestrator.Core/Domain/SecondMember.cs";
    private const string TestsPath = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/TrainFixtureTests.cs";
    private const string Project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
    private const string CheckName = "recorded-train-tests";
    private const string FirstTest = "Fixture.TrainFixtureTests.FailsOnce1";
    private const string SecondTest = "Fixture.TrainFixtureTests.FailsOnce2";
    private const string ThirdTest = "Fixture.TrainFixtureTests.FailsOnce3";
    private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Permissive;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProvenTrainLandsFromPersistedReceipt(bool infrastructureFailure)
    {
        using var fixture = new TrainFixture(infrastructureFailure: infrastructureFailure);
        var gate = fixture.Run(gateOnly: true);
        var receipt = fixture.ReadReceipt(gate);
        Assert.Equal(2, receipt.Identity.Members.Count);
        Assert.Equal(new[] { SecondPath, FirstPath }, fixture.Verifier.ChangedFiles!.Order(StringComparer.Ordinal));
        Assert.Equal(MergeTrainGateOutcome.Passed, receipt.Outcome);
        Assert.True(receipt.ValidForLanding);
        Assert.Equal(0, receipt.GateExitCode);
        Assert.True(receipt.HasAuthoritativeLandingEvidence);
        Assert.Empty(receipt.FailedChecks);
        Assert.Equal(fixture.MainBefore, fixture.ReadMain());
        Assert.DoesNotContain(fixture.Index.Read(), row => row.Kind == AcceptanceFailingTestIndexKinds.FlakeLanded);

        var exemption = Assert.IsType<MergeTrainFlakeLanding>(MergeTrainFlakeLandingPolicy.TryRead(receipt));
        var owner = Assert.IsType<AcceptanceAttemptIdentity>(fixture.Verifier.Owner);
        Assert.Equal(infrastructureFailure ? MergeTrainGateOutcome.InfrastructureFailure : MergeTrainGateOutcome.Failed,
            exemption.RawOutcome);
        Assert.Equal(1, exemption.RawExitCode);
        Assert.Equal([CheckName], exemption.RawFailedChecks);
        var rawCheck = Assert.Single(exemption.RawFailedCheckEvidence);
        Assert.Equal(CheckName, rawCheck.CheckName);
        Assert.True(rawCheck.ExplainedByFatalTrx);
        string[] expected = infrastructureFailure ? [FirstTest, SecondTest, ThirdTest] : [FirstTest];
        Assert.Equal(expected, rawCheck.FatalTestIdentities);
        Assert.Equal(expected, exemption.TestIdentities);
        Assert.Equal(receipt.GateAttemptId, exemption.TrainGateAttemptId);
        Assert.Equal(owner.AttemptId, exemption.VerifierAttemptId);
        Assert.Equal(owner.VerifyingCommitSha, exemption.CandidateSha);
        Assert.Equal(fixture.MainBefore, exemption.MainSha);
        Assert.Equal(fixture.MainBefore, exemption.MergeBaseSha);

        var child = MergeTrainChildOutcome.From(gate);
        Assert.Equal("passed-with-flakes", child.Verdict);
        Assert.Equal("passed-with-flakes", GroupedGateChildCompletionText.RecognizeVerdict(child.Verdict));
        Assert.Equal(gate.Detail, child.Detail);
        Assert.Contains($"passed-with-flakes: {string.Join(", ", expected)} | gate ", child.Detail, StringComparison.Ordinal);

        // A fresh driver must replay the persisted receipt without rerunning the verifier.
        var landed = fixture.Run(landFromReceiptOnly: true, freshDriver: true);
        Assert.Equal(GroupedLandingOutcome.Advanced, landed.LandingOutcome);
        Assert.NotEqual(fixture.MainBefore, fixture.ReadMain());
        Assert.Equal(2, landed.MemberResults.Count);
        Assert.Contains($"passed-with-flakes: {string.Join(", ", expected)} | gate ", landed.Detail, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Verifier.RunCount);
        var rows = fixture.Index.Read().Where(row => row.Kind == AcceptanceFailingTestIndexKinds.FlakeLanded).ToArray();
        Assert.Equal(expected, rows.Select(row => row.TestIdentity!).Order(StringComparer.Ordinal));
        Assert.All(rows, row =>
        {
            Assert.Equal(receipt.GateAttemptId, row.GateAttemptId);
            Assert.Equal(owner.VerifyingCommitSha, row.CandidateSha);
            Assert.Equal(owner.GoalId, row.GoalId);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublishedTrainRetriesFailedCensusAppend(bool retryOnTick)
    {
        using var fixture = new TrainFixture(infrastructureFailure: true);
        var receipt = fixture.ReadReceipt(fixture.Run(gateOnly: true));
        var store = new MergeTrainAcceptanceStore(Path.Combine(fixture.Workspace.OrchestratorDirectory, "merge-train-acceptance.db"));
        var backupIndexPath = fixture.Index.Path + ".backup";
        File.Move(fixture.Index.Path, backupIndexPath);
        Directory.CreateDirectory(fixture.Index.Path);

        var landing = fixture.Run(landFromReceiptOnly: true);
        var main = fixture.ReadMain();
        Assert.Equal(GroupedLandingOutcome.Advanced, landing.LandingOutcome);
        Assert.NotEqual(fixture.MainBefore, main);
        Assert.Contains(AcceptanceFlakeLandingPolicy.CensusRecoveryPending, landing.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(receipt.Identity.Value, store.ReadFinalizedLandingTrainIds());
        Assert.DoesNotContain(fixture.Index.Read(), row => row.Kind == AcceptanceFailingTestIndexKinds.FlakeLanded);

        // Start one recovery while the index is still unavailable to exercise the next-tick retry.
        var driver = retryOnTick ? fixture.CreateDriver() : null;
        Assert.DoesNotContain(receipt.Identity.Value, store.ReadFinalizedLandingTrainIds());
        Directory.Delete(fixture.Index.Path);
        File.Move(backupIndexPath, fixture.Index.Path);

        var notifications = new List<ConductorLandingReceipt>();
        if (driver is null)
        {
            // Recover once without acknowledging effects, then replay the prepared landing on another startup.
            fixture.CreateDriver();
            Assert.DoesNotContain(receipt.Identity.Value, store.ReadFinalizedLandingTrainIds());
            Assert.Equal(3, fixture.Index.Read().Count(row => row.Kind == AcceptanceFailingTestIndexKinds.FlakeLanded));
            driver = fixture.CreateDriver();
        }
        driver.SuccessfulLandingSink = notifications.Add;
        driver.BeginTick();
        driver.BeginTick();

        Assert.Contains(receipt.Identity.Value, store.ReadFinalizedLandingTrainIds());
        Assert.Equal(fixture.Goals.Select(goal => goal.Id.Value).Order(), notifications.Select(item => item.GoalId).Order());
        var rows = fixture.Index.Read().Where(row => row.Kind == AcceptanceFailingTestIndexKinds.FlakeLanded).ToArray();
        Assert.Equal([FirstTest, SecondTest, ThirdTest], rows.Select(row => row.TestIdentity).Order(StringComparer.Ordinal));
        Assert.All(rows, row => Assert.Equal(receipt.GateAttemptId, row.GateAttemptId));
        Assert.Equal(main, fixture.ReadMain());
        Assert.Equal(1, fixture.Verifier.RunCount);
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    [InlineData("locked")]
    [InlineData("malformed")]
    [InlineData("missing")]
    public void PublishedTrainWaitsForFlakeRecordAndRetriesAfterLeaseRefusal(string defect)
    {
        using var fixture = new TrainFixture(infrastructureFailure: true);
        var receipt = fixture.ReadReceipt(fixture.Run(gateOnly: true));
        var store = new MergeTrainAcceptanceStore(Path.Combine(fixture.Workspace.OrchestratorDirectory, "merge-train-acceptance.db"));
        var sidecar = Assert.IsType<string>(MergeTrainFlakeLandingPolicy.SidecarPath(receipt));
        var savedSidecar = File.ReadAllBytes(sidecar);
        using var sidecarLock = defect == "locked" ? File.Open(sidecar, FileMode.Open, FileAccess.Read, FileShare.None) : null;
        if (defect == "malformed")
            File.WriteAllText(sidecar, "{");
        if (defect == "missing")
            File.Delete(sidecar);

        var landing = fixture.Run(landFromReceiptOnly: true);
        var main = fixture.ReadMain();
        Assert.Equal(GroupedLandingOutcome.Advanced, landing.LandingOutcome);
        Assert.NotEqual(fixture.MainBefore, main);
        Assert.Contains(AcceptanceFlakeLandingPolicy.CensusRecoveryPending, landing.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(receipt.Identity.Value, store.ReadFinalizedLandingTrainIds());
        Assert.Empty(LandedRows());

        var notifications = new List<ConductorLandingReceipt>();
        var driver = fixture.CreateDriver();
        driver.SuccessfulLandingSink = notifications.Add;
        driver.BeginTick();
        Assert.Empty(notifications);
        Assert.DoesNotContain(receipt.Identity.Value, store.ReadFinalizedLandingTrainIds());
        Assert.Empty(LandedRows());

        sidecarLock?.Dispose();
        if (defect != "locked")
            File.WriteAllBytes(sidecar, savedSidecar);

        var leases = new ReconcileSweepRemediationStore(fixture.Workspace.SqliteStatePath);
        using (var lease = leases.TryAcquireAcceptanceLease(
            fixture.Goals[1].Id.Value, "fixture-recovery-lease", ConductorDriver.EvidenceMutationLeaseDuration))
        {
            Assert.NotNull(lease);
            driver.BeginTick();
            Assert.Empty(notifications);
            Assert.DoesNotContain(receipt.Identity.Value, store.ReadFinalizedLandingTrainIds());
            Assert.Equal([FirstTest, SecondTest, ThirdTest], LandedRows().Select(row => row.TestIdentity).Order(StringComparer.Ordinal));
        }

        driver.BeginTick();
        driver.BeginTick();
        Assert.Contains(receipt.Identity.Value, store.ReadFinalizedLandingTrainIds());
        Assert.Equal(fixture.Goals.Select(goal => goal.Id.Value).Order(), notifications.Select(item => item.GoalId).Order());
        var rows = LandedRows();
        Assert.Equal([FirstTest, SecondTest, ThirdTest], rows.Select(row => row.TestIdentity).Order(StringComparer.Ordinal));
        Assert.All(rows, row => Assert.Equal(receipt.GateAttemptId, row.GateAttemptId));
        Assert.Equal(main, fixture.ReadMain());
        Assert.Equal(1, fixture.Verifier.RunCount);

        AcceptanceFailingTestIndexRecord[] LandedRows() =>
            fixture.Index.Read().Where(row => row.Kind == AcceptanceFailingTestIndexKinds.FlakeLanded).ToArray();
    }

    [Theory]
    [InlineData("failed", false)]
    [InlineData("not executed", false)]
    [InlineData("missing rerun receipt", false)]
    [InlineData("missing baseline", false)]
    [InlineData("missing baseline", true)]
    [InlineData("stale baseline", false)]
    [InlineData("stale attempt", false)]
    [InlineData("second member test path", false)]
    [InlineData("second member changed type", false)]
    [InlineData("second member message path", false)]
    [InlineData("confirmed lane failure", false)]
    [InlineData("unexplained failure", false)]
    public void MissingOrDisqualifyingProofPreservesTodayOutcome(string defect, bool infrastructureFailure)
    {
        using var fixture = new TrainFixture(defect, infrastructureFailure);
        var result = fixture.Run(gateOnly: true);
        var receipt = fixture.ReadReceipt(result);

        Assert.Equal(infrastructureFailure ? MergeTrainGateOutcome.InfrastructureFailure : MergeTrainGateOutcome.Failed,
            receipt.Outcome);
        Assert.Equal(1, receipt.GateExitCode);
        Assert.Contains(CheckName, receipt.FailedChecks);
        Assert.False(receipt.ValidForLanding);
        Assert.Null(MergeTrainFlakeLandingPolicy.TryRead(receipt));
        Assert.False(File.Exists(MergeTrainFlakeLandingPolicy.SidecarPath(receipt)));
        Assert.Empty(result.MemberResults);
        Assert.Contains("fallback=ordinary", result.Detail, StringComparison.Ordinal);
        var child = MergeTrainChildOutcome.From(result);
        Assert.Equal(infrastructureFailure ? "infrastructure-failure" : "failed", child.Verdict);
        Assert.Equal(result.Detail, child.Detail);
        Assert.DoesNotContain("passed-with-flakes", child.Detail, StringComparison.Ordinal);
        Assert.Equal(fixture.MainBefore, fixture.ReadMain());
        Assert.DoesNotContain(fixture.Index.Read(), row => row.Kind == AcceptanceFailingTestIndexKinds.FlakeLanded);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("sidecar write failure")]
    public void RefusalPersistsByteForByteRawFailedReceipt(string defect)
    {
        using var fixture = new TrainFixture(defect);
        using var workspace = GoalWorktrees.CreateMergeTrainWorkspace(fixture.Repo, fixture.MainBefore,
            fixture.Selection.BindMembers(), fixture.Workspace.IntegrationBranch, fixture.Cleanup);
        var paths = workspace.Members.SelectMany(member => member.LandingPaths).ToArray();
        var identity = MergeTrainIdentity.Create(workspace.Members, fixture.MainBefore, workspace.TreeRevision, "fixture-plan");
        var goal = fixture.Goals.Single(goal => goal.Id == workspace.Members[0].GoalId);
        var raw = Run("original", null);
        var refused = Run("evaluated", new(fixture.Index, goal));

        Assert.Equal(MergeTrainGateOutcome.Failed, raw.Receipt.Outcome);
        Assert.Equal(raw.Payload, refused.Payload);
        Assert.Equal(VerdictBytes(raw.Receipt), VerdictBytes(refused.Receipt));
        Assert.Null(MergeTrainFlakeLandingPolicy.TryRead(refused.Receipt));
        Assert.False(File.Exists(MergeTrainFlakeLandingPolicy.SidecarPath(refused.Receipt)));

        (MergeTrainReceipt Receipt, byte[] Payload) Run(string storeName, MergeTrainFlakeLandingContext? context)
        {
            var root = Path.Combine(fixture.Workspace.OrchestratorDirectory, storeName);
            Directory.CreateDirectory(root);
            var database = Path.Combine(root, "train.db");
            var store = new MergeTrainAcceptanceStore(database);
            var prefix = Path.Combine(root, "verifier");
            if (context is not null && defect == "sidecar write failure")
                Directory.CreateDirectory(prefix + ".flake-landing.json");
            var verifier = new RecordedVerifier(owner => fixture.Verification(owner, root));
            using var lease = AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(fixture.Cleanup.BuildStorageRoot!.RootPath);
            var result = MergeTrainGateReceiptExecution.Run(verifier, workspace.Path, identity, paths, store,
                lease, Policy, Stopwatch.StartNew(), () => Now, default, "train-gate-attempt",
                fixture.Cleanup.BuildStorageRoot, new(ResultsPrefix: prefix, IntegrationBranch: fixture.Workspace.IntegrationBranch),
                context);
            var receipt = Assert.IsType<MergeTrainReceipt>(store.TryReadReceipt(result.Identity.Value));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT payload_json FROM merge_train_receipts WHERE train_id=$train;";
            command.Parameters.AddWithValue("$train", identity.Value);
            var payload = Assert.IsType<string>(command.ExecuteScalar());
            var fixturePath = JsonSerializer.Serialize(root + Path.DirectorySeparatorChar)[1..^1];
            var normalized = JsonNode.Parse(payload.Replace(fixturePath, "fixture/", StringComparison.Ordinal))!.AsObject();
            normalized["gateElapsedMilliseconds"] = 0;
            return (receipt, JsonSerializer.SerializeToUtf8Bytes(normalized));
        }

        static byte[] VerdictBytes(MergeTrainReceipt receipt) => File.ReadAllBytes(
            Assert.Single(receipt.GateEvidenceArtifacts, artifact => artifact.Kind == "gate-verdict").Path);
    }

    [Theory]
    [InlineData(5, 0, true)]
    [InlineData(6, 0, false)]
    [InlineData(1, 2, true)]
    [InlineData(1, 3, false)]
    public void SharedBoundsControlTrainReceipt(int testCount, int recentPasses, bool accepted)
    {
        using var fixture = new TrainFixture(testCount: testCount);
        var history = Enumerable.Range(1, 11).Select(ago => Completion($"goal-{ago}", $"gate-{ago}",
            Now.AddMinutes(-ago), ago <= recentPasses || ago == 11 ? [FirstTest] : []));
        Assert.True(fixture.Index.TryAppend(history.ToArray(), Now));

        var result = fixture.Run(gateOnly: true);
        var receipt = fixture.ReadReceipt(result);
        Assert.Equal(accepted ? MergeTrainGateOutcome.Passed : MergeTrainGateOutcome.Failed, receipt.Outcome);
        Assert.Equal(accepted ? 0 : 1, receipt.GateExitCode);
        Assert.Equal(accepted, File.Exists(MergeTrainFlakeLandingPolicy.SidecarPath(receipt)));
        Assert.Equal(accepted, receipt.HasAuthoritativeLandingEvidence);
    }

    private sealed class TrainFixture : IDisposable
    {
        private readonly AgentOrchestratorKernel _kernel = new();
        private readonly ConductorDriver _driver;
        private readonly string _defect;
        private readonly bool _infrastructureFailure;
        private readonly string[] _identities;

        internal TrainFixture(string defect = "", bool infrastructureFailure = false, int testCount = 1)
        {
            _defect = defect;
            _infrastructureFailure = infrastructureFailure;
            _identities = Enumerable.Range(1, infrastructureFailure ? 3 : testCount)
                .Select(index => $"Fixture.TrainFixtureTests.FailsOnce{index}").ToArray();
            Repo = CreateReducedAcceptanceCohortRepository();
            try
            {
                Workspace = OrchestratorWorkspace.ForDirectory(Repo);
                Cleanup = CreateIsolatedCleanupContext(Repo).Hooks;
                Index = new(AcceptanceFailingTestIndex.PathForOrchestratorDirectory(Workspace.OrchestratorDirectory));
                AddAcceptanceManifest(Repo);
                var methods = string.Join("\n", Enumerable.Range(1, 6).Select(i => $"public void FailsOnce{i}() {{ }}"));
                var reference = defect == "second member changed type" ? "public SecondMember? Member;" : "";
                var source = $"namespace Fixture; public class TrainFixtureTests {{ {reference} {methods} }}";
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Repo, TestsPath))!);
                File.WriteAllText(Path.Combine(Repo, TestsPath), source);
                RunGit(Repo, "add", TestsPath);
                RunGit(Repo, "commit", "-m", "Seed recorded test definitions");
                MainBefore = ReadMain();

                Goals = [CreateCompletedGoal(_kernel, "First flake train member", Repo),
                    CreateCompletedGoal(_kernel, "Second flake train member", Repo)];
                foreach (var goal in Goals)
                    _kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                        ["The full acceptance gate passes"], VerificationClass.TestVerifiable, [], [])
                    {
                        AcceptanceGateOwnedAcceptanceCriteria = ["The full acceptance gate passes"]
                    });
                CreateWorktreeCandidate(Repo, Goals[0].Id, FirstPath, "public class FirstMember { }");
                if (defect == "second member test path")
                    CreateWorktreeCandidate(Repo, Goals[1].Id, TestsPath, source + "\n// Member changes the failing test file.");
                else
                    CreateWorktreeCandidate(Repo, Goals[1].Id, SecondPath, "public class SecondMember { }");

                Verifier = new(owner => Verification(owner, Workspace.OrchestratorDirectory));
                _driver = CreateDriver();
                var projected = ProjectTrainSelection(_driver, Goals);
                Selection = new(projected.Members.OrderBy(member => Array.FindIndex(Goals, goal => goal.Id == member.GoalId)).ToArray());
            }
            catch
            {
                DeleteDirectory(Repo);
                throw;
            }
        }

        internal string Repo { get; }
        internal OrchestratorWorkspace Workspace { get; }
        internal GoalWorktreeCleanupHooks Cleanup { get; }
        internal string MainBefore { get; }
        internal AcceptanceFailingTestIndex Index { get; }
        internal Goal[] Goals { get; }
        internal RecordedVerifier Verifier { get; }
        internal ConductorMergeTrainSelection Selection { get; }

        internal string ReadMain() => RunGitOutput(Repo, "rev-parse", "main").Trim();

        internal ConductorMergeTrainRunResult Run(bool gateOnly = false, bool landFromReceiptOnly = false, bool freshDriver = false) =>
            (freshDriver ? CreateDriver() : _driver).RunMergeTrain(Selection, Goals, Policy,
                gateOnly: gateOnly, landFromReceiptOnly: landFromReceiptOnly);

        internal MergeTrainReceipt ReadReceipt(ConductorMergeTrainRunResult result)
        {
            var recorded = Assert.IsType<MergeTrainReceipt>(result.RecordedReceipt);
            var store = new MergeTrainAcceptanceStore(Path.Combine(Workspace.OrchestratorDirectory, "merge-train-acceptance.db"));
            return Assert.IsType<MergeTrainReceipt>(store.TryReadReceipt(recorded.Identity.Value));
        }

        internal AcceptanceVerificationResult Verification(AcceptanceAttemptIdentity owner, string root)
        {
            var rerun = WriteTrx(root, "candidate-rerun.trx", _identities, null);
            var attributions = _identities.Select(identity => Attribution(identity,
                _defect == "stale baseline" ? OtherMergeBase : MainBefore) with
            {
                CandidateRerun = new("Passed", rerun)
            }).ToArray();
            attributions[0] = Disqualify(attributions[0], _defect);
            var message = _defect == "second member message path" ? $"Assertion failed in {SecondPath}" : "Assertion failed";
            var failed = WriteTrx(root, "gate.trx", _identities, message);
            var check = Check(CheckName, attributions) with
            {
                TestProjectPath = Project,
                TestResultPaths = [failed],
                TestResultAttemptId = owner.AttemptId
            };
            var checks = new List<AcceptanceCheckResult> { check };
            if (_defect == "unexplained failure")
                checks.Add(new("unexplained", false, 1, "Interrupted before any test results"));

            var paths = new List<string> { failed };
            if (_defect == "confirmed lane failure")
            {
                var laneRerun = WriteTrx(root, "lane-rerun.trx", _identities, message);
                paths.Add(laneRerun);
                const string predicate = AcceptanceShardCompletionPredicates.FailingTrx;
                var lane = new AcceptanceLaneRerunEvidence($"{owner.AttemptId}:{CheckName}:1", [failed], _identities,
                    predicate, $"{owner.AttemptId}:{CheckName}:2", [laneRerun], _identities,
                    predicate, AcceptanceLaneRerunEvidence.ConfirmedFailure);
                check = check with
                {
                    TestResultPaths = paths,
                    TestResultRunOrdinal = 2,
                    CompletionDecision = new(false, predicate, false, 1, _identities.Length, _identities.Length, "Failed"),
                    LaneRerun = lane
                };
                checks[0] = AcceptanceLaneRerunAttributionReader.Attach(check, owner.GoalId, owner.VerifyingCommitSha, owner.MainSha);
                Assert.Single(AcceptanceLaneRerunAttributionReader.ReadConfirmedFailures(checks[0],
                    owner.GoalId, owner.VerifyingCommitSha, owner.MainSha, owner.AttemptId));
            }

            return new(false, false, 1, message, Checks: checks, TestResultPaths: paths)
            {
                AttemptId = _defect == "stale attempt" ? "another-gate" : owner.AttemptId,
                RequiredCrosswalkChecks = _infrastructureFailure ? [CheckName] : [],
                RequiresSoloFailureReceipt = true,
                SoloFailureReceipt = new(1, owner.GoalId, owner.AttemptId, owner.VerifyingCommitSha,
                    owner.CandidateTreeSha, owner.MainSha, MainBefore, root, new(rerun, "recorded-fixture"))
            };
        }

        internal ConductorDriver CreateDriver()
        {
            var storage = Cleanup.BuildStorageRoot!;
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                Path.Combine(Workspace.OrchestratorDirectory, "parallel-attempts"), Workspace.IntegrationBranch,
                buildStorageRoot: storage,
                acquireCohortStableSlotRound: (_, _, _, _) => AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(storage.RootPath));
            return new(_kernel, Workspace, Verifier, AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(),
                cleanupHooks: Cleanup, utcNow: () => Now, parallelAcceptanceAttemptCoordinator: coordinator)
            {
                MergeTrainBisectionRunner = (_, _, _, _) => null
            };
        }

        public void Dispose() => DeleteDirectory(Repo);
    }

    private static string WriteTrx(string root, string name, string[] identities, string? failureMessage)
    {
        Directory.CreateDirectory(root);
        var path = Path.GetFullPath(Path.Combine(root, name));
        XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        var failed = failureMessage is not null;
        var outcome = failed ? "Failed" : "Passed";
        new XDocument(new XElement(ns + "TestRun", new XAttribute("id", name),
            new XElement(ns + "Results", identities.Select((identity, index) =>
                new XElement(ns + "UnitTestResult", new XAttribute("testId", index + 1),
                    new XAttribute("testName", identity), new XAttribute("outcome", outcome),
                    failed ? new XElement(ns + "Output",
                        new XElement(ns + "ErrorInfo", new XElement(ns + "Message", failureMessage))) : null))),
            new XElement(ns + "ResultSummary", new XAttribute("outcome", failed ? "Failed" : "Completed"),
                new XElement(ns + "Counters", new XAttribute("total", identities.Length),
                    new XAttribute("executed", identities.Length), new XAttribute("passed", failed ? 0 : identities.Length),
                    new XAttribute("failed", failed ? identities.Length : 0))))).Save(path);
        return path;
    }

    private sealed class RecordedVerifier(Func<AcceptanceAttemptIdentity, AcceptanceVerificationResult> result) : IGoalAcceptanceVerifier
    {
        internal AcceptanceAttemptIdentity? Owner { get; private set; }
        internal IReadOnlyList<string>? ChangedFiles { get; private set; }
        internal int RunCount { get; private set; }

        public Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner)
        {
            RunCount++;
            var owner = Assert.IsType<AcceptanceAttemptExecutionOwner>(executionOwner).Identity;
            Owner = owner;
            ChangedFiles = changedFiles;
            return Task.FromResult(result(owner));
        }

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false) =>
            throw new NotSupportedException("The fixture supplies recorded focused evidence.");
    }
}
