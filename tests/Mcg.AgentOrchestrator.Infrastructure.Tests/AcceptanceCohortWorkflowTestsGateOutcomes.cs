using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class AcceptanceCohortWorkflowTestsGateOutcomes : AcceptanceCohortWorkflowTests
{

    [Fact]
    public void DeterministicRed_PersistsPartitionsBeforeInteractionClassification()
    {
        var root = Path.Combine(Path.GetTempPath(), $"cohort-attribution-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var databasePath = Path.Combine(root, "cohort.db");
            var first = Bind(new GoalId("11111111111111111111111111111111"), new string('b', 40), "src/A.cs", "resource:a");
            var second = Bind(new GoalId("22222222222222222222222222222222"), new string('c', 40), "tests/B.cs", "resource:b");
            var identity = AcceptanceCohortIdentity.Create(
                [first, second], new string('a', 40), new string('d', 40), "manifest-v1");
            var store = new CohortAcceptanceStore(databasePath);
            _ = store.SaveGateReceipt(new AcceptanceCohortReceipt(
                "combined-red",
                identity,
                AcceptanceCohortGateOutcome.Failed,
                DateTimeOffset.UtcNow,
                100,
                ["combined-check"],
                GateExitCode: 1,
                GateTestResultPaths: [Path.GetFullPath("combined-red.trx")]));
            var partitions = new[]
            {
                new AcceptanceCohortPartitionReceipt(
                    "partition-a", first.GoalId, 0, first.CandidateRevision, identity.ObservedMainRevision,
                    new string('e', 40), identity.ManifestIdentity, AcceptanceCohortGateOutcome.Passed, 10, ["a.trx"]),
                new AcceptanceCohortPartitionReceipt(
                    "partition-b", second.GoalId, 1, second.CandidateRevision, identity.ObservedMainRevision,
                    new string('f', 40), identity.ManifestIdentity, AcceptanceCohortGateOutcome.Passed, 11, ["b.trx"])
            };

            var receipt = store.SaveAttribution(
                identity.Value,
                AcceptanceCohortAttributionOutcome.InteractionOnly,
                partitions,
                "pair-interaction",
                innocentGoalId: null);
            var secondIdentity = AcceptanceCohortIdentity.Create(
                [first, second], new string('a', 40), new string('e', 40), "manifest-v1");
            _ = store.SaveGateReceipt(new AcceptanceCohortReceipt(
                "combined-red-second",
                secondIdentity,
                AcceptanceCohortGateOutcome.Failed,
                DateTimeOffset.UtcNow,
                100,
                ["combined-check"],
                GateExitCode: 1,
                GateTestResultPaths: [Path.GetFullPath("combined-red-second.trx")]));
            _ = store.SaveAttribution(
                secondIdentity.Value,
                AcceptanceCohortAttributionOutcome.InteractionOnly,
                partitions,
                "pair-interaction-second",
                innocentGoalId: null);

            Assert.Equal(AcceptanceCohortAttributionOutcome.InteractionOnly, receipt.Attribution);
            using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM cohort_partition_receipts WHERE cohort_id=$cohort AND outcome='Passed';";
            command.Parameters.AddWithValue("$cohort", identity.Value);
            Assert.Equal(2, Convert.ToInt32(command.ExecuteScalar()));
            command.Parameters.Clear();
            command.CommandText = "SELECT COUNT(*) FROM cohort_partition_receipts;";
            Assert.Equal(4, Convert.ToInt32(command.ExecuteScalar()));
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public void PersistedInfrastructureFailure_UsesBoundedHoldThenOrdinaryFallback_AfterCohortRetirement()
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        try
        {
            AddAcceptanceManifest(repo);
            var kernel = new AgentOrchestratorKernel();
            var firstGoal = CreateCompletedGoal(kernel, "First infrastructure member", repo);
            var secondGoal = CreateCompletedGoal(kernel, "Second infrastructure member", repo);
            _ = CreateWorktreeCandidate(
                repo,
                firstGoal.Id,
                "src/Mcg.AgentOrchestrator.Infrastructure/First.cs",
                "first");
            _ = CreateWorktreeCandidate(repo, secondGoal.Id, "tests/Second.cs", "second");
            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            var verifier = FakeAcceptanceVerifier.Throws(
                new InvalidOperationException("A persisted infrastructure receipt must not rerun the cohort gate."));
            var driver = new ConductorDriver(
                kernel, workspace, verifier, AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(),
                cleanupHooks: CreateIsolatedCleanupContext(workspace.ExecutionDirectory).Hooks);
            var selection = ProjectSelection(driver, firstGoal, secondGoal);
            var bindings = selection.BindMembers(id => kernel.GetGoal(id).AuthoritativeBrief.Version);
            AcceptanceCohortIdentity identity;
            using (var integration = GoalWorktrees.CreateAcceptanceCohortWorkspace(
                       repo, selection.Members[0].MainRevision, bindings, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default))
            {
                identity = AcceptanceCohortIdentity.Create(
                    bindings,
                    selection.Members[0].MainRevision,
                    integration.TreeRevision,
                    GoalAcceptanceVerifier.ComputeEffectiveAcceptancePlanIdentity(
                        integration.Path,
                        bindings.SelectMany(member => member.LandingPaths).ToArray()));
            }
            var store = new CohortAcceptanceStore(Path.Combine(workspace.OrchestratorDirectory, "cohort-acceptance.db"));
            _ = store.SaveGateReceipt(new AcceptanceCohortReceipt(
                "infrastructure-receipt",
                identity,
                AcceptanceCohortGateOutcome.InfrastructureFailure,
                DateTimeOffset.UtcNow,
                100,
                ["infrastructure:runner-loss"],
                GateExitCode: null,
                GateTestResultPaths: [],
                InfrastructureReasonCode: AcceptanceCohortInfrastructureReasonCodes.ExitCodeMissing,
                InfrastructureDetail: "The persisted gate did not report an exit code."));

            var result = driver.RunAcceptanceCohort(
                selection, [firstGoal, secondGoal], ConductorAutonomyPolicy.Permissive);

            Assert.Equal(AcceptanceCohortGateOutcome.InfrastructureFailure, result.Receipt?.Outcome);
            Assert.Null(result.Receipt?.Invalidation);
            Assert.Empty(result.MemberResults);
            Assert.Contains("outcome=refused reason=cohort-gate-retired fallback=ordinary", result.Detail, StringComparison.Ordinal);
            Assert.Empty(store.ReadSuppressedPairs());
            Assert.Equal(0, verifier.RunCount);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Fact]
    public void RatchetBreachWithoutTrx_IsContentFailure()
    {
        var result = new AcceptanceVerificationResult(
            Passed: false,
            Skipped: false,
            ExitCode: 1,
            OutputTail: "source size breach",
            Checks: [new AcceptanceCheckResult("source size ratchet preflight", false, 1, "breach")]);

        Assert.Equal(
            AcceptanceCohortGateOutcome.Failed,
            ConductorDriver.ClassifyCohortVerification(result));
    }

}
