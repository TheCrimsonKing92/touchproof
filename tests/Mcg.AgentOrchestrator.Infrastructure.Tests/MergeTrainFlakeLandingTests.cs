using System.Diagnostics;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using static AcceptanceFlakeLandingPolicyTests;

public sealed class MergeTrainFlakeLandingTests(MergeTrainFixtureSnapshot<MergeTrainFlakeLandingTests> snapshot)
    : AcceptanceCohortWorkflowTests, IClassFixture<MergeTrainFixtureSnapshot<MergeTrainFlakeLandingTests>>
{
    private const string FirstPath = "tests/Mcg.AgentOrchestrator.Core.Tests/FirstMember.cs";
    private const string SecondPath = "src/Mcg.AgentOrchestrator.Core/Domain/SecondMember.cs";
    private const string TestsPath = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/TrainFixtureTests.cs";
    private const string Project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
    private const string CheckName = "recorded-train-tests";
    private const string FirstTest = "Fixture.TrainFixtureTests.FailsOnce1";
    private const string SecondTest = "Fixture.TrainFixtureTests.FailsOnce2";
    private const string ThirdTest = "Fixture.TrainFixtureTests.FailsOnce3";
    private const string DistinctTestLimitReason = "The gate exceeds the 5-test flake limit.";
    private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Permissive;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProvenTrainLandsFromPersistedReceipt(bool infrastructureFailure)
    {
        using var fixture = new TrainFixture(snapshot, infrastructureFailure: infrastructureFailure);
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
        using var fixture = new TrainFixture(snapshot, infrastructureFailure: true);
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
        using var fixture = new TrainFixture(snapshot, infrastructureFailure: true);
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
        using var fixture = new TrainFixture(snapshot, defect, infrastructureFailure);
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
        using var fixture = new TrainFixture(snapshot, defect);
        var (raw, refused) = RunAgainstRawReceipt(fixture, blockSidecar: defect == "sidecar write failure");

        Assert.Equal(MergeTrainGateOutcome.Failed, raw.Receipt.Outcome);
        Assert.Equal(raw.Payload, refused.Payload);
        Assert.Equal(raw.Verdict, refused.Verdict);
        Assert.Null(MergeTrainFlakeLandingPolicy.TryRead(refused.Receipt));
        Assert.False(File.Exists(MergeTrainFlakeLandingPolicy.SidecarPath(refused.Receipt)));
    }

    [Fact]
    public void TrainLimitRefusalInvokesStabilizationWithAllIdentities()
    {
        using var fixture = new TrainFixture(snapshot, testCount: 6);
        var stabilization = new StabilizationRecorder();
        var (raw, refused) = RunAgainstRawReceipt(fixture, stabilization.Record);

        var call = Assert.Single(stabilization.Calls);
        Assert.Same(fixture.Goals[0], call.Goal);
        Assert.Equal(fixture.Verifier.Owner!.AttemptId, call.Summary.AttemptId);
        Assert.Equal(fixture.Verifier.Owner.VerifyingCommitSha, call.Summary.BranchHeadSha);
        Assert.Equal(DistinctTestLimitReason, call.Refusal.Reason);
        Assert.Equal(fixture.Identities, call.Refusal.StabilizationCandidates);
        Assert.Equal(MergeTrainGateOutcome.Failed, refused.Receipt.Outcome);
        Assert.Equal(1, refused.Receipt.GateExitCode);
        Assert.Equal(raw.Payload, refused.Payload);
        Assert.Equal(raw.Verdict, refused.Verdict);
    }

    [Fact]
    public void TrainRecurrenceRefusalInvokesStabilizationForRecurrentIdentity()
    {
        using var fixture = new TrainFixture(snapshot, testCount: 2);
        SeedRecentPasses(fixture, 3);
        using var workspace = fixture.CreateTrainWorkspace();
        var stabilization = new StabilizationRecorder();

        var receipt = RunReceiptGate(fixture, workspace, "evaluated", new(fixture.Index, fixture.Goals[0], stabilization.Record));

        var call = Assert.Single(stabilization.Calls);
        Assert.Contains("recurrence limit", call.Refusal.Reason, StringComparison.Ordinal);
        Assert.Equal([FirstTest], call.Refusal.StabilizationCandidates);
        Assert.Equal(MergeTrainGateOutcome.Failed, receipt.Outcome);
        Assert.False(receipt.ValidForLanding);
    }

    [Theory]
    [InlineData("", MergeTrainGateOutcome.Passed)]
    [InlineData("failed", MergeTrainGateOutcome.Failed)]
    [InlineData("missing baseline", MergeTrainGateOutcome.Failed)]
    public void AcceptedOrCandidatelessTrainDoesNotInvokeStabilization(string defect, MergeTrainGateOutcome expected)
    {
        var stabilization = new StabilizationRecorder();
        using var control = new TrainFixture(snapshot);
        SeedRecentPasses(control, 3);
        using var controlWorkspace = control.CreateTrainWorkspace();
        var controlReceipt = RunReceiptGate(control, controlWorkspace, "evaluated",
            new(control.Index, control.Goals[0], stabilization.Record));
        Assert.Equal(MergeTrainGateOutcome.Failed, controlReceipt.Outcome);
        Assert.Equal([FirstTest], Assert.Single(stabilization.Calls).Refusal.StabilizationCandidates);
        stabilization.Calls.Clear();

        using var fixture = new TrainFixture(snapshot, defect, testCount: 5);
        using var workspace = fixture.CreateTrainWorkspace();
        var receipt = RunReceiptGate(fixture, workspace, "evaluated", new(fixture.Index, fixture.Goals[0], stabilization.Record));

        Assert.Equal(expected, receipt.Outcome);
        Assert.Equal(expected == MergeTrainGateOutcome.Passed, receipt.ValidForLanding);
        Assert.Contains(fixture.Index.Read(), row => row.Kind == AcceptanceFailingTestIndexKinds.GateCompleted &&
            row.GateAttemptId == fixture.Verifier.Owner!.AttemptId);
        Assert.Empty(stabilization.Calls);
    }

    [Fact]
    public void ConductorTrainRefusalFilesFixItemPerIdentity()
    {
        var store = new RecurringTestFixItemFilerTests.FakeStore();
        using var fixture = new TrainFixture(snapshot, testCount: 6, stabilizationStore: store);

        var receipt = fixture.ReadReceipt(fixture.Run(gateOnly: true));

        Assert.Equal(MergeTrainGateOutcome.Failed, receipt.Outcome);
        Assert.Equal(fixture.Identities.Count, store.Items.Count);
        foreach (var identity in fixture.Identities)
        {
            var prefix = RecurringTestFixItemFiler.Prefix(CrossGoalTestFailureHistory.TestKey(identity));
            var item = Assert.Single(store.Find(prefix));
            Assert.Equal(BacklogItemStatus.Open, item.Status);
            Assert.Contains($"Flake landing refused (stabilization): {DistinctTestLimitReason}", item.Body, StringComparison.Ordinal);
        }
        Assert.Empty(store.Notes);
    }

    [Fact]
    public void ThrowingStabilizationCallbackPreservesRawReceipt()
    {
        using var fixture = new TrainFixture(snapshot, testCount: 6);
        var calls = 0;
        var (raw, refused) = RunAgainstRawReceipt(fixture, (_, _, _) =>
        {
            calls++;
            throw new InvalidOperationException("Fixture stabilization callback failed.");
        });

        Assert.Equal(1, calls);
        Assert.Equal(MergeTrainGateOutcome.Failed, refused.Receipt.Outcome);
        Assert.Equal(raw.Payload, refused.Payload);
        Assert.Equal(raw.Verdict, refused.Verdict);
    }

    [Theory]
    [InlineData(5, 0, true)]
    [InlineData(6, 0, false)]
    [InlineData(1, 2, true)]
    [InlineData(1, 3, false)]
    public void SharedBoundsControlTrainReceipt(int testCount, int recentPasses, bool accepted)
    {
        using var fixture = new TrainFixture(snapshot, testCount: testCount);
        SeedRecentPasses(fixture, recentPasses);

        var result = fixture.Run(gateOnly: true);
        var receipt = fixture.ReadReceipt(result);
        Assert.Equal(accepted ? MergeTrainGateOutcome.Passed : MergeTrainGateOutcome.Failed, receipt.Outcome);
        Assert.Equal(accepted ? 0 : 1, receipt.GateExitCode);
        Assert.Equal(accepted, File.Exists(MergeTrainFlakeLandingPolicy.SidecarPath(receipt)));
        Assert.Equal(accepted, receipt.HasAuthoritativeLandingEvidence);
    }

    private static void SeedRecentPasses(TrainFixture fixture, int recentPasses)
    {
        var history = Enumerable.Range(1, 11).Select(ago => Completion($"goal-{ago}", $"gate-{ago}",
            Now.AddMinutes(-ago), ago <= recentPasses || ago == 11 ? [FirstTest] : []));
        Assert.True(fixture.Index.TryAppend(history.ToArray(), Now));
    }

    private static (PersistedGateReceipt Raw, PersistedGateReceipt Evaluated) RunAgainstRawReceipt(
        TrainFixture fixture, Action<Goal, AcceptanceVerificationSummary, AcceptanceFlakeLandingDecision.Refuse>? stabilize = null,
        bool blockSidecar = false)
    {
        using var workspace = fixture.CreateTrainWorkspace();
        var raw = Run("original", null);
        var evidenceDirectory = Path.GetDirectoryName(VerdictPath(raw.Receipt))!;
        // Free the original artifact paths while retaining the bytes from the first run.
        Directory.Move(evidenceDirectory, evidenceDirectory + "-original");
        if (blockSidecar)
            Directory.CreateDirectory(MergeTrainFlakeLandingPolicy.SidecarPath(raw.Receipt)!);
        var evaluated = Run("evaluated", new(fixture.Index, fixture.Goals[0], stabilize));
        return (raw, evaluated);

        PersistedGateReceipt Run(string storeName, MergeTrainFlakeLandingContext? context)
        {
            var receipt = RunReceiptGate(fixture, workspace, storeName, context);
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = fixture.ReceiptDatabase(storeName),
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT CAST(payload_json AS BLOB) FROM merge_train_receipts WHERE train_id=$train;";
            command.Parameters.AddWithValue("$train", receipt.Identity.Value);
            return new(receipt, Assert.IsType<byte[]>(command.ExecuteScalar()), File.ReadAllBytes(VerdictPath(receipt)));
        }

        static string VerdictPath(MergeTrainReceipt receipt) =>
            Assert.Single(receipt.GateEvidenceArtifacts, artifact => artifact.Kind == "gate-verdict").Path;
    }

    private static MergeTrainReceipt RunReceiptGate(TrainFixture fixture, MergeTrainWorkspace workspace, string storeName,
        MergeTrainFlakeLandingContext? context)
    {
        var paths = workspace.Members.SelectMany(member => member.LandingPaths).ToArray();
        var identity = MergeTrainIdentity.Create(workspace.Members, fixture.MainBefore, workspace.TreeRevision, "fixture-plan");
        var database = fixture.ReceiptDatabase(storeName);
        var store = new MergeTrainAcceptanceStore(database);
        var prefix = Path.Combine(Path.GetDirectoryName(database)!, "verifier");
        var storage = fixture.Cleanup.BuildStorageRoot!;
        using var lease = AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(storage.RootPath);
        // The stopped clock holds the serialized duration constant for byte comparisons.
        var result = MergeTrainGateReceiptExecution.Run(fixture.Verifier, workspace.Path, identity, paths, store,
            lease, Policy, new Stopwatch(), () => Now, default, "train-gate-attempt", storage,
            new(ResultsPrefix: prefix, IntegrationBranch: fixture.Workspace.IntegrationBranch), context);
        return Assert.IsType<MergeTrainReceipt>(store.TryReadReceipt(result.Identity.Value));
    }

    private sealed record PersistedGateReceipt(MergeTrainReceipt Receipt, byte[] Payload, byte[] Verdict);

    private sealed class StabilizationRecorder
    {
        internal List<(Goal Goal, AcceptanceVerificationSummary Summary, AcceptanceFlakeLandingDecision.Refuse Refusal)> Calls { get; } = [];

        internal void Record(Goal goal, AcceptanceVerificationSummary summary, AcceptanceFlakeLandingDecision.Refuse refusal) =>
            Calls.Add((goal, summary, refusal));
    }

    private sealed class TrainFixture : IDisposable
    {
        private readonly AgentOrchestratorKernel _kernel = new();
        private readonly ConductorDriver _driver;
        private readonly string _defect;
        private readonly bool _infrastructureFailure;
        private readonly string[] _identities;
        private readonly IRecurringTestFixItemStore? _stabilizationStore;

        internal TrainFixture(MergeTrainFixtureSnapshot<MergeTrainFlakeLandingTests> snapshot, string defect = "",
            bool infrastructureFailure = false, int testCount = 1, IRecurringTestFixItemStore? stabilizationStore = null)
        {
            _defect = defect;
            _infrastructureFailure = infrastructureFailure;
            _stabilizationStore = stabilizationStore;
            _identities = Enumerable.Range(1, infrastructureFailure ? 3 : testCount)
                .Select(index => $"Fixture.TrainFixtureTests.FailsOnce{index}").ToArray();
            var recipe = defect switch
            {
                "second member test path" or "second member changed type" => defect,
                _ => "default"
            };
            var copy = snapshot.Open(recipe, 2, (repo, ids) => PrepareRepository(repo, ids, recipe));
            Repo = copy.Repo;
            try
            {
                Workspace = OrchestratorWorkspace.ForDirectory(Repo);
                Cleanup = CreateIsolatedCleanupContext(Repo).Hooks;
                Index = new(AcceptanceFailingTestIndex.PathForOrchestratorDirectory(Workspace.OrchestratorDirectory));
                MainBefore = ReadMain();

                Goals = [copy.CreateCompletedGoal(_kernel, 0, "First flake train member"),
                    copy.CreateCompletedGoal(_kernel, 1, "Second flake train member")];
                foreach (var goal in Goals)
                    _kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                        ["The full acceptance gate passes"], VerificationClass.TestVerifiable, [], [])
                    {
                        AcceptanceGateOwnedAcceptanceCriteria = ["The full acceptance gate passes"]
                    });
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

        private static void PrepareRepository(string repo, GoalId[] ids, string recipe)
        {
            // Match the checkout bytes to the hermetic index refresh on Git for Windows.
            RunGit(repo, "config", "--local", "core.autocrlf", "false");
            AddAcceptanceManifest(repo);
            var methods = string.Join("\n", Enumerable.Range(1, 6).Select(i => $"public void FailsOnce{i}() {{ }}"));
            var reference = recipe == "second member changed type" ? "public SecondMember? Member;" : "";
            var source = $"namespace Fixture; public class TrainFixtureTests {{ {reference} {methods} }}";
            var testsFile = Path.Combine(repo, TestsPath);
            Directory.CreateDirectory(Path.GetDirectoryName(testsFile)!);
            File.WriteAllText(testsFile, source);
            RunGit(repo, "add", TestsPath);
            RunGit(repo, "commit", "-m", "Seed recorded test definitions");
            CreateWorktreeCandidate(repo, ids[0], FirstPath, "public class FirstMember { }");
            if (recipe == "second member test path")
                CreateWorktreeCandidate(repo, ids[1], TestsPath, source + "\n// Member changes the failing test file.");
            else
                CreateWorktreeCandidate(repo, ids[1], SecondPath, "public class SecondMember { }");
        }

        internal string Repo { get; }
        internal OrchestratorWorkspace Workspace { get; }
        internal GoalWorktreeCleanupHooks Cleanup { get; }
        internal string MainBefore { get; }
        internal AcceptanceFailingTestIndex Index { get; }
        internal Goal[] Goals { get; }
        internal IReadOnlyList<string> Identities => _identities;
        internal RecordedVerifier Verifier { get; }
        internal ConductorMergeTrainSelection Selection { get; }

        internal string ReadMain() => FixtureRefFileReader.Read(Repo, "main");

        internal MergeTrainWorkspace CreateTrainWorkspace() =>
            GoalWorktrees.CreateMergeTrainWorkspace(Repo, MainBefore, Selection.BindMembers(), Workspace.IntegrationBranch, Cleanup);

        internal string ReceiptDatabase(string storeName) =>
            Path.Combine(Workspace.OrchestratorDirectory, "direct-gate", storeName + ".db");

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
            var driver = new ConductorDriver(_kernel, Workspace, Verifier, AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(),
                cleanupHooks: Cleanup, utcNow: () => Now, parallelAcceptanceAttemptCoordinator: coordinator)
            {
                MergeTrainBisectionRunner = (_, _, _, _) => null
            };
            if (_stabilizationStore is { } store)
                driver.RecurringUnrelatedTests = new RecurringUnrelatedTestDisposition(_ => [], () => [],
                    new RecurringTestFixItemFiler(store, (_, _) => { }, _ => { }), (_, _) => 0, (_, _, _) => true, () => Now);
            return driver;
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
