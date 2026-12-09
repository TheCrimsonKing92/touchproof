using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: unique repository and database path, with local console capture.
public sealed class ConductorStartupCohortLandingRetirementTests : AcceptanceCohortWorkflowTests
{
    [Fact]
    public void Startup_WithFinalizedCohortHistory_DoesNotAccessIntentsOrRecordRecovery()
    {
        var repository = CreateAcceptanceCohortRepository();
        try
        {
            AddAcceptanceManifest(repository);
            var workspace = OrchestratorWorkspace.ForDirectory(repository);
            var kernel = new AgentOrchestratorKernel();
            var first = CreateCompletedGoal(kernel, "First cohort member", repository);
            var second = CreateCompletedGoal(kernel, "Second cohort member", repository);
            var main = RunGitOutput(repository, "rev-parse", "main").Trim();
            var tree = RunGitOutput(repository, "rev-parse", "main^{tree}").Trim();
            AcceptanceCohortMemberBinding[] members =
            [
                Bind(first.Id, main, "src/First.cs", "first"),
                Bind(second.Id, main, "src/Second.cs", "second")
            ];
            var path = Path.Combine(workspace.OrchestratorDirectory, "cohort-acceptance.db");
            var store = new CohortAcceptanceStore(path);
            var trx = WritePassingTrx(repository, "passed.trx");
            AcceptanceCohortReceipt SavePassed(string id, string manifest) => store.SaveGateReceipt(new(
                id, AcceptanceCohortIdentity.Create(members, main, tree, manifest), AcceptanceCohortGateOutcome.Passed,
                DateTimeOffset.UnixEpoch.AddDays(1), 1, [], 0, [trx], ValidForLanding: true));

            var historical = SavePassed("finalized-cohort", "historical-manifest");
            var unlanded = SavePassed("unlanded-cohort", "unlanded-manifest");
            Assert.Equal(2, FinalizedCohortLandingFixture.SeedFinalized(store, historical, main));
            Assert.True(unlanded.HasAuthoritativeLandingEvidence);
            AssertRecorderSeesReadsAndWrites(path, store);

            var recovered = new List<ConductorLandingReceipt>();
            string output;
            var recorder = new CohortDatabaseAccessRecorder(path);
            using (recorder)
            {
                output = AsyncLocalConsoleRouter.Capture(() =>
                {
                    var driver = new ConductorDriver(
                        kernel, workspace,
                        FakeAcceptanceVerifier.Throws(new InvalidOperationException("Startup must not run a gate.")),
                        AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(),
                        cleanupHooks: CreateIsolatedCleanupContext(repository).Hooks);
                    driver.SuccessfulLandingSink = recovered.Add;
                });
            }

            Assert.Null(recorder.Failure);
            Assert.True(recorder.TableReads > 0, "Expected to observe cohort database schema reads during startup.");
            Assert.Empty(recorder.IntentActions);
            Assert.DoesNotContain("COHORT_RECOVERY_HELD", output, StringComparison.Ordinal);
            Assert.Empty(recovered);
            var lifecycleText = Directory.Exists(workspace.GoalLifecycleEventsDirectory)
                ? string.Join('\n', Directory.EnumerateFiles(workspace.GoalLifecycleEventsDirectory, "*.jsonl")
                    .Select(File.ReadAllText))
                : string.Empty;
            Assert.DoesNotContain("\"eventType\":\"GoalLanded\"", lifecycleText, StringComparison.Ordinal);
            foreach (var member in members)
            {
                Assert.False(GoalOperationJournal.HasCompletedLandingEvidence(
                    GoalOperationJournal.Read(repository, member.GoalId)));
                Assert.Equal(new GoalFinalizedLanding("cohort-receipt", historical.ReceiptId, main, main),
                    Assert.Single(store.ReadFinalizedLandingsForGoal(member.GoalId)));
            }
            var remaining = Assert.IsType<AcceptanceCohortReceipt>(store.TryReadReceipt(unlanded.Identity.Value));
            Assert.Null(remaining.Invalidation);
            Assert.True(remaining.HasAuthoritativeLandingEvidence);
        }
        finally
        {
            DeleteDirectory(repository);
        }
    }

    private static void AssertRecorderSeesReadsAndWrites(string path, CohortAcceptanceStore store)
    {
        using var recorder = new CohortDatabaseAccessRecorder(path);
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT state FROM cohort_landing_intents;";
        using (var rows = command.ExecuteReader())
        {
            Assert.True(rows.Read());
            Assert.Equal("finalized", rows.GetString(0));
            Assert.False(rows.Read());
        }
        command.CommandText = "UPDATE cohort_landing_intents SET state=state WHERE 0;";
        Assert.Equal(0, command.ExecuteNonQuery());
        Assert.Null(recorder.Failure);
        Assert.Contains(SQLitePCL.raw.SQLITE_READ, recorder.IntentActions);
        Assert.Contains(SQLitePCL.raw.SQLITE_UPDATE, recorder.IntentActions);
    }
}
