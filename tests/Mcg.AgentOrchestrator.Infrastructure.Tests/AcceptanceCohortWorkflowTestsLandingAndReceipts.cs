using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class AcceptanceCohortWorkflowTestsLandingAndReceipts(CohortCandidateTemplate template)
    : AcceptanceCohortWorkflowTests, IClassFixture<CohortCandidateTemplate>
{
    [Fact]
    public void Store_PersistsReceiptAndMembers_AndFairnessSurvivesRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), $"cohort-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var databasePath = Path.Combine(root, "cohort.db");
            var first = Bind(new GoalId("11111111111111111111111111111111"), new string('b', 40), "src/A.cs", "resource:a");
            var second = Bind(new GoalId("22222222222222222222222222222222"), new string('c', 40), "tests/B.cs", "resource:b");
            var identity = AcceptanceCohortIdentity.Create(
                [first, second],
                new string('a', 40),
                new string('d', 40),
                "manifest-v1");
            var receipt = new AcceptanceCohortReceipt(
                "receipt-1",
                identity,
                AcceptanceCohortGateOutcome.Passed,
                DateTimeOffset.Parse("2026-08-11T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
                123,
                [],
                ValidForLanding: true,
                GateExitCode: 0,
                GateTestResultPaths: [WritePassingTrx(root, "cohort.trx")]);
            var store = new CohortAcceptanceStore(databasePath);

            var persistedReceipt = store.SaveGateReceipt(receipt);
            Assert.True(persistedReceipt.HasAuthoritativeLandingEvidence);
            Assert.NotEqual(receipt.GateTestResultPaths.Single(), persistedReceipt.GateTestResultPaths.Single());
            Assert.All(persistedReceipt.GateEvidenceArtifacts, artifact =>
            {
                Assert.True(File.Exists(artifact.Path));
                Assert.Equal(64, artifact.Sha256.Length);
            });
            File.WriteAllText(receipt.GateTestResultPaths.Single(), "later stable-slot output");
            Assert.True(persistedReceipt.HasAuthoritativeLandingEvidence);
            var reloadedReceipt = store.SaveGateReceipt(receipt);
            Assert.Equal(receipt.ReceiptId, reloadedReceipt.ReceiptId);
            Assert.Equal(receipt.Identity, reloadedReceipt.Identity);
            Assert.Equal(first, reloadedReceipt.Identity.Members[0]);
            Assert.Equal(second, reloadedReceipt.Identity.Members[1]);
            Assert.Equal(receipt.Outcome, reloadedReceipt.Outcome);
            Assert.Equal(receipt.FailedChecks, reloadedReceipt.FailedChecks);
            Assert.Equal(receipt.ValidForLanding, reloadedReceipt.ValidForLanding);
            Assert.Equal(0, reloadedReceipt.GateExitCode);
            Assert.Equal(persistedReceipt.GateTestResultPaths.ToArray(), reloadedReceipt.GateTestResultPaths.ToArray());
            Assert.Equal(persistedReceipt.GateEvidenceArtifacts.ToArray(), reloadedReceipt.GateEvidenceArtifacts.ToArray());
            var landingCommit = new string('e', 40);
            Assert.Equal(2, FinalizedCohortLandingFixture.SeedFinalized(store, persistedReceipt, landingCommit));
            store.RecordOvertake(first.GoalId);
            store.SuppressPair("pair-1", identity.Value);

            using (var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT (SELECT COUNT(*) FROM cohort_receipts), (SELECT COUNT(*) FROM cohort_members);";
                using var reader = command.ExecuteReader();
                Assert.True(reader.Read());
                Assert.Equal(1, reader.GetInt32(0));
                Assert.Equal(2, reader.GetInt32(1));
            }

            var reopened = new CohortAcceptanceStore(databasePath);
            Assert.Equal(1, reopened.ReadOvertakeCount(first.GoalId));
            Assert.Contains("pair-1", reopened.ReadSuppressedPairs());
            Assert.Equal(identity.Value, reopened.TryReadReceipt(identity.Value)?.Identity.Value);
            Assert.All(identity.Members, member =>
                Assert.Equal(new GoalFinalizedLanding("cohort-receipt", receipt.ReceiptId, member.CandidateRevision, landingCommit),
                    Assert.Single(reopened.ReadFinalizedLandingsForGoal(member.GoalId))));
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public void Store_InfrastructureCauseRoundTripsLegacyUnknown()
    {
        var root = Path.Combine(Path.GetTempPath(), $"cohort-store-cause-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var databasePath = Path.Combine(root, "cohort.db");
            var members = new[]
            {
                Bind(new GoalId("11111111111111111111111111111111"), new string('b', 40), "src/A.cs", "resource:a"),
                Bind(new GoalId("22222222222222222222222222222222"), new string('c', 40), "tests/B.cs", "resource:b")
            };
            var legacyIdentity = AcceptanceCohortIdentity.Create(
                members,
                new string('a', 40),
                new string('d', 40),
                "manifest-v1");
            using (var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False"))
            {
                connection.Open();
                using (var create = connection.CreateCommand())
                {
                    create.CommandText = """
                        CREATE TABLE cohort_receipts(
                            cohort_id TEXT PRIMARY KEY,
                            receipt_id TEXT NOT NULL UNIQUE,
                            main_revision TEXT NOT NULL,
                            combined_tree_revision TEXT NOT NULL,
                            manifest_identity TEXT NOT NULL,
                            outcome TEXT NOT NULL,
                            attribution TEXT NOT NULL,
                            valid_for_landing INTEGER NOT NULL,
                            completed_at TEXT NOT NULL,
                            gate_elapsed_ms INTEGER NOT NULL,
                            failed_checks_json TEXT NOT NULL,
                            gate_exit_code INTEGER NULL,
                            gate_test_result_paths_json TEXT NOT NULL DEFAULT '[]',
                            gate_evidence_artifacts_json TEXT NOT NULL DEFAULT '[]');
                        CREATE TABLE cohort_members(
                            cohort_id TEXT NOT NULL,
                            member_ordinal INTEGER NOT NULL,
                            goal_id TEXT NOT NULL,
                            branch_revision TEXT NOT NULL,
                            candidate_revision TEXT NOT NULL,
                            landing_paths_json TEXT NOT NULL,
                            resource_keys_json TEXT NOT NULL,
                            risk_tier TEXT NOT NULL,
                            promotion_disposition TEXT NOT NULL,
                            merge_status TEXT NOT NULL,
                            merge_reason TEXT NOT NULL,
                            landed INTEGER NOT NULL DEFAULT 0,
                            PRIMARY KEY(cohort_id, member_ordinal));
                        """;
                    create.ExecuteNonQuery();
                }
                using (var receipt = connection.CreateCommand())
                {
                    receipt.CommandText = """
                        INSERT INTO cohort_receipts(
                            cohort_id, receipt_id, main_revision, combined_tree_revision, manifest_identity,
                            outcome, attribution, valid_for_landing, completed_at, gate_elapsed_ms,
                            failed_checks_json, gate_exit_code, gate_test_result_paths_json, gate_evidence_artifacts_json)
                        VALUES ($cohort, 'legacy-receipt', $main, $tree, 'manifest-v1', 'InfrastructureFailure',
                            'NotApplicable', 0, $completed, 50, '["legacy infrastructure check"]', 2, '[]', '[]');
                        """;
                    receipt.Parameters.AddWithValue("$cohort", legacyIdentity.Value);
                    receipt.Parameters.AddWithValue("$main", legacyIdentity.ObservedMainRevision);
                    receipt.Parameters.AddWithValue("$tree", legacyIdentity.CombinedTreeRevision);
                    receipt.Parameters.AddWithValue("$completed", DateTimeOffset.UtcNow.ToString("O"));
                    receipt.ExecuteNonQuery();
                }
                for (var index = 0; index < members.Length; index++)
                {
                    var member = members[index];
                    using var insertMember = connection.CreateCommand();
                    insertMember.CommandText = """
                        INSERT INTO cohort_members(
                            cohort_id, member_ordinal, goal_id, branch_revision, candidate_revision,
                            landing_paths_json, resource_keys_json, risk_tier, promotion_disposition,
                            merge_status, merge_reason, landed)
                        VALUES ($cohort, $ordinal, $goal, $branch, $candidate, $paths, $resources,
                            $risk, $promotion, $mergeStatus, $mergeReason, 0);
                        """;
                    insertMember.Parameters.AddWithValue("$cohort", legacyIdentity.Value);
                    insertMember.Parameters.AddWithValue("$ordinal", index);
                    insertMember.Parameters.AddWithValue("$goal", member.GoalId.Value);
                    insertMember.Parameters.AddWithValue("$branch", member.BranchRevision);
                    insertMember.Parameters.AddWithValue("$candidate", member.CandidateRevision);
                    insertMember.Parameters.AddWithValue("$paths", JsonSerializer.Serialize(member.LandingPaths));
                    insertMember.Parameters.AddWithValue("$resources", JsonSerializer.Serialize(member.ResourceKeys));
                    insertMember.Parameters.AddWithValue("$risk", member.ChangeRiskTier.ToString());
                    insertMember.Parameters.AddWithValue("$promotion", member.AutoPromotionDisposition.ToString());
                    insertMember.Parameters.AddWithValue("$mergeStatus", member.MergeStatus);
                    insertMember.Parameters.AddWithValue("$mergeReason", member.MergeReason);
                    insertMember.ExecuteNonQuery();
                }
            }

            var store = new CohortAcceptanceStore(databasePath);
            var legacy = store.TryReadReceipt(legacyIdentity.Value);
            Assert.NotNull(legacy);
            Assert.Equal(AcceptanceCohortInfrastructureReasonCodes.LegacyUnknown, legacy.InfrastructureReasonCode);
            Assert.Null(legacy.InfrastructureDetail);

            var currentIdentity = AcceptanceCohortIdentity.Create(
                members,
                legacyIdentity.ObservedMainRevision,
                new string('e', 40),
                legacyIdentity.ManifestIdentity);
            _ = store.SaveGateReceipt(new AcceptanceCohortReceipt(
                "current-receipt",
                currentIdentity,
                AcceptanceCohortGateOutcome.InfrastructureFailure,
                DateTimeOffset.UtcNow,
                75,
                ["infrastructure tests"],
                GateExitCode: 2,
                GateTestResultPaths: [],
                InfrastructureReasonCode: AcceptanceCohortInfrastructureReasonCodes.TrxEvidenceIncoherent,
                InfrastructureDetail: "The TRX result set was incomplete."));

            var current = new CohortAcceptanceStore(databasePath).TryReadReceipt(currentIdentity.Value);
            Assert.NotNull(current);
            Assert.Equal(AcceptanceCohortInfrastructureReasonCodes.TrxEvidenceIncoherent, current.InfrastructureReasonCode);
            Assert.Equal("The TRX result set was incomplete.", current.InfrastructureDetail);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public void Store_RejectsPassingReceiptWithoutAuthoritativeEvidence()
    {
        var root = Path.Combine(Path.GetTempPath(), $"cohort-store-guard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var identity = AcceptanceCohortIdentity.Create(
                [
                    Bind(new GoalId("11111111111111111111111111111111"), new string('b', 40), "src/A.cs", "resource:a"),
                    Bind(new GoalId("22222222222222222222222222222222"), new string('c', 40), "tests/B.cs", "resource:b")
                ],
                new string('a', 40),
                new string('d', 40),
                "manifest-v1");
            var store = new CohortAcceptanceStore(Path.Combine(root, "cohort.db"));
            var validTrx = WritePassingTrx(root, "valid.trx");
            var missingFile = Path.GetFullPath(Path.Combine(root, "missing.trx"));
            var malformedTrx = Path.GetFullPath(Path.Combine(root, "malformed.trx"));
            var incoherentTrx = Path.GetFullPath(Path.Combine(root, "incoherent.trx"));
            File.WriteAllText(malformedTrx, "not xml");
            File.WriteAllText(incoherentTrx, """
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results><UnitTestResult testId="1" testName="Passes" outcome="Passed" /></Results>
                  <ResultSummary outcome="Completed"><Counters total="2" executed="2" passed="2" failed="0" /></ResultSummary>
                </TestRun>
                """);

            var missingExit = new AcceptanceCohortReceipt(
                "missing-exit", identity, AcceptanceCohortGateOutcome.Passed,
                DateTimeOffset.UtcNow, 1, [], null, [validTrx],
                ValidForLanding: true);
            var missingTrx = missingExit with
            {
                ReceiptId = "missing-trx",
                GateExitCode = 0,
                GateTestResultPaths = []
            };
            var unnormalizedTrx = missingTrx with
            {
                ReceiptId = "unnormalized-trx",
                GateTestResultPaths = ["relative.trx"]
            };
            var absentTrx = missingExit with
            {
                ReceiptId = "absent-trx",
                GateExitCode = 0,
                GateTestResultPaths = [missingFile]
            };
            var malformed = absentTrx with
            {
                ReceiptId = "malformed-trx",
                GateTestResultPaths = [malformedTrx]
            };
            var incoherent = absentTrx with
            {
                ReceiptId = "incoherent-trx",
                GateTestResultPaths = [incoherentTrx]
            };

            Assert.Throws<ArgumentException>(() => store.SaveGateReceipt(missingExit));
            Assert.Throws<ArgumentException>(() => store.SaveGateReceipt(missingTrx));
            Assert.Throws<ArgumentException>(() => store.SaveGateReceipt(unnormalizedTrx));
            Assert.Throws<ArgumentException>(() => store.SaveGateReceipt(absentTrx));
            Assert.Throws<ArgumentException>(() => store.SaveGateReceipt(malformed));
            Assert.Throws<ArgumentException>(() => store.SaveGateReceipt(incoherent));
            Assert.Null(store.TryReadReceipt(identity.Value));
        }
        finally
        {
            DeleteDirectory(root);
        }
    }
}
