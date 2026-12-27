using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

using Scenario = MergeTrainFocusedRecheckTests.Scenario;

public abstract class MergeTrainFocusedRecheckReceiptSupport(MergeTrainFocusedRecheckSharedGreenTrain shared)
    : AcceptanceCohortWorkflowTests, Xunit.IClassFixture<MergeTrainFocusedRecheckSharedGreenTrain>
{
    internal Scenario? RowTrain { get; private set; }

    private protected void WithSharedTrain(Action<Scenario> assert)
    {
        RowTrain = shared.Train;
        assert(RowTrain);
    }

    private protected void AssertIncompleteOrMismatchedProofRefused(string defect)
    {
        WithSharedTrain(train =>
        {
            var receipt = train.Result.Receipt!;
            var proof = receipt.Recheck!;
            var identity = receipt.Identity;
            var members = identity.Members.ToArray();
            var store = train.Store;
            var database = DatabasePath(train.Repo);
            switch (defect)
            {
                case "red-reference": proof = proof with { RedReceiptId = "" }; break;
                case "red-absent":
                case "red-not-failed":
                    database = CreateRefusalDatabasePath(train.Repo);
                    store = new MergeTrainAcceptanceStore(database);
                    if (defect == "red-not-failed")
                        store.SaveGateReceipt(train.Red with { Outcome = MergeTrainGateOutcome.InfrastructureFailure });
                    break;
                case "red-wrong-receipt": proof = proof with { RedReceiptId = "another-red-receipt" }; break;
                case "red-wrong-attempt": proof = proof with { TrainAttemptId = "another-red-attempt" }; break;
                case "red-check-evidence-missing":
                case "red-check-evidence-incomplete":
                case "red-check-unexplained":
                case "red-check-name":
                case "red-check-identity":
                    database = CreateRefusalDatabasePath(train.Repo);
                    store = new MergeTrainAcceptanceStore(database);
                    var recorded = Assert.Single(train.Red.FailedCheckEvidence!);
                    IReadOnlyList<MergeTrainFailedCheckEvidence>? coverage = defect switch
                    {
                        "red-check-evidence-missing" => null,
                        "red-check-evidence-incomplete" => [],
                        "red-check-unexplained" => [recorded with { ExplainedByFatalTrx = false }],
                        "red-check-name" => [recorded with { CheckName = "another-check" }],
                        _ => [recorded with { FatalTestIdentities = ["Ns.UnselectedTests.Fails"] }]
                    };
                    var storedRed = store.SaveGateReceipt(train.Red with { FailedCheckEvidence = coverage });
                    Assert.True(AcceptanceCohortGateEvidence.HasContentBoundEvidence(
                        storedRed.GateTestResultPaths, storedRed.GateEvidenceArtifacts));
                    break;
                case "recheck-reference": proof = proof with { RecheckAttemptId = "" }; break;
                case "recheck-wrong-attempt": proof = proof with { RecheckAttemptId = "another-recheck" }; break;
                case "selection-missing-failure":
                    proof = proof with { Selection = proof.Selection.Skip(1).ToArray(),
                        ExecutedSelectors = proof.Selection.Skip(1).ToArray() };
                    break;
                case "selection-missing-class":
                    proof = proof with { Selection = proof.Selection.Take(2).ToArray(),
                        ExecutedSelectors = proof.Selection.Take(2).ToArray() };
                    break;
                case "execution-incomplete": proof = proof with { ExecutedSelectors = proof.Selection.Take(2).ToArray() }; break;
                case "execution-not-run": proof = proof with { NotRunSelectionCount = 1 }; break;
                case "composition-order": Array.Reverse(members); break;
                case "composition-member": members[1] = train.Red.Identity.Members[2]; break;
                case "composition-candidate":
                    members[0] = members[0] with { CandidateRevision = train.Red.Identity.Members[2].CandidateRevision };
                    break;
                case "composition-main":
                    identity = MergeTrainIdentity.Create(members, train.Red.Identity.Members[2].CandidateRevision,
                        identity.TrainTreeRevision, identity.ManifestIdentity);
                    proof = proof with { RecheckMainRevision = identity.ObservedMainRevision };
                    break;
                case "recheck-main": proof = proof with { RecheckMainRevision = new string('f', 40) }; break;
                case "recheck-tree": proof = proof with { RecheckTreeRevision = new string('f', 40) }; break;
                case "dependency-abandoned": proof = proof with { DependencySelectionResolved = false }; break;
                case "disjoint-absent": proof = proof with { LandingPathsDisjoint = null }; break;
                case "disjoint-failed": proof = proof with { LandingPathsDisjoint = false }; break;
                case "paths-overlap":
                    members[0] = members[0] with { LandingPaths = train.Red.Identity.Members[2].LandingPaths };
                    break;
                case "unattributed": proof = proof with { AttributionSource = "no-attribution" }; break;
                default: throw new ArgumentOutOfRangeException(nameof(defect));
            }
            if (defect is "composition-order" or "composition-member" or "composition-candidate" or "paths-overlap")
                identity = MergeTrainIdentity.Create(members, identity.ObservedMainRevision,
                    identity.TrainTreeRevision, identity.ManifestIdentity);
            // Re-sign the changed proof so refusal cannot pass merely on a stale digest.
            var invalid = receipt with { Identity = identity, Recheck = proof,
                ReceiptId = MergeTrainFocusedRecheckReceipt.ReceiptId(identity, proof) };
            Assert.True(invalid.HasAuthoritativeLandingEvidence);
            Assert.False(MergeTrainFocusedRecheckReceiptAcceptance.Accepts(invalid, store));
            AssertNoPreparedLanding(database);
            var main = RunGitOutput(train.Repo, "rev-parse", "main").Trim();
            var error = Assert.Throws<InvalidOperationException>(() => LandingExecutor.ExecuteMergeTrain(
                train.Kernel, train.Goals.Take(2).ToArray(), OrchestratorWorkspace.ForDirectory(train.Repo),
                invalid, train.TrainCommit!, store, ConductorAutonomyPolicy.Permissive));
            Assert.Contains("invalid composite evidence", error.Message);
            Assert.Equal(main, RunGitOutput(train.Repo, "rev-parse", "main").Trim());
            Assert.All(train.Goals.Take(2), goal => Assert.Equal(GoalStatus.Verified, goal.Status));
            AssertNoPreparedLanding(database);
        });
    }

    private static string CreateRefusalDatabasePath(string repo)
    {
        // Gate evidence is keyed by receipt identity beside the database, so each row needs its own directory.
        var directory = Directory.CreateDirectory(Path.Combine(repo, ".orchestrator", $"refusal-{Guid.NewGuid():N}"));
        return Path.Combine(directory.FullName, "store.db");
    }

    private protected static string DatabasePath(string repo) => Path.Combine(repo, ".orchestrator", "merge-train-acceptance.db");

    private protected static void AssertNoPreparedLanding(string database)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM merge_train_landings;";
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
    }
}
