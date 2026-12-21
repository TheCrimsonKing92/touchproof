using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class AdjudicationFocusedEvidenceReceiptResolutionTests
{
    private const string ReceiptId = "finding-evidence-2b98aa50ed89d7cd32b4cef6";
    private const string CandidateSha = "33243ef605a4d6426367774756d94108a16b35f0";
    private const string ForeignReceiptId = "finding-evidence-foreign";
    private const string ForeignCandidateSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public void Resolves_recorded_Tester_receipt_by_id_and_candidate_sha()
    {
        var (kernel, goal) = ConductorDriverTests.SoftwareGoal();
        var tester = RecordTesterReceipts(kernel, goal, NewReceipt(ReceiptId, CandidateSha));
        var receipt = Assert.Single(Assert.Single(tester.VerificationHistory).FindingEvidenceReceipts!);
        var resolver = new AdjudicationEvidenceResolver();
        var payload = new AdjudicateOperatorIntentPayload("close", "Reviewed focused results", [], 0, Path.GetTempPath());
        var hash = HashReceipt(receipt);

        foreach (var key in new[] { receipt.ReceiptId, receipt.CandidateSha, receipt.CandidateSha.ToUpperInvariant() })
        {
            var reference = $"focused-evidence:{key}";
            Assert.True(resolver.TryResolve(reference, goal, payload, out var entry));
            Assert.Equal(new EvidenceManifestEntry(reference, hash), entry);
        }

        Assert.False(resolver.TryResolve($"focused-evidence:{receipt.ReceiptId.ToUpperInvariant()}", goal, payload, out _));

        var preReview = RecordPreReviewReceipt(kernel, goal, "receipt-pointer", receipt.CandidateSha);
        var sharedReference = $"focused-evidence:{receipt.CandidateSha}";
        Assert.True(resolver.TryResolve(sharedReference, goal, payload, out var preferredEntry));
        Assert.Equal(new EvidenceManifestEntry(sharedReference, HashReceipt(preReview)), preferredEntry);
    }

    [Theory]
    [InlineData(ForeignReceiptId, "receipt id")]
    [InlineData(ForeignCandidateSha, "candidate sha")]
    public void Focused_miss_names_the_lookup_and_only_the_adjudicated_goals_known_ids(string key, string interpretation)
    {
        var (kernel, goal) = ConductorDriverTests.SoftwareGoal();
        RecordTesterReceipts(kernel, goal, NewReceipt(ReceiptId, CandidateSha));
        RecordPreReviewReceipt(kernel, goal, "receipt-pointer", "pre-review-candidate");
        var (foreignKernel, foreignGoal) = ConductorDriverTests.SoftwareGoal();
        RecordTesterReceipts(foreignKernel, foreignGoal, NewReceipt(ForeignReceiptId, ForeignCandidateSha));

        var resolver = new AdjudicationEvidenceResolver();
        var reference = $"focused-evidence:{key}";
        var root = Path.GetTempPath();
        var payload = new AdjudicateOperatorIntentPayload("close", "Reviewed focused results", [reference], 0, root);
        var expected = $"no focused-evidence receipt for {interpretation} {key} on goal {goal.Id.Value}; " +
            $"known: {ReceiptId}, receipt-pointer";

        Assert.True(resolver.TryResolve(reference, foreignGoal, payload, out _));
        Assert.False(resolver.TryResolve(reference, goal, payload, out _, out var detail));
        Assert.Equal(expected, detail);
        Assert.False(resolver.TryResolveForLesson(reference, root, goal, out _, out var lessonRejection));
        Assert.Equal($"evidence-reference-unresolved {reference}: {expected}", lessonRejection);
    }

    [Fact]
    public void Focused_miss_sorts_deduplicates_and_bounds_known_ids()
    {
        var (kernel, goal) = ConductorDriverTests.SoftwareGoal();
        var ids = Enumerable.Range(0, 12).Select(number => $"finding-evidence-{number:D2}").ToArray();
        RecordTesterReceipts(kernel, goal, ids.Reverse().Select(id => NewReceipt(id, CandidateSha)).ToArray());
        RecordPreReviewReceipt(kernel, goal, ids[0], "pre-review-candidate");

        const string reference = "focused-evidence:missing";
        var resolver = new AdjudicationEvidenceResolver();
        var payload = new AdjudicateOperatorIntentPayload("close", "Reviewed focused results", [reference], 0, Path.GetTempPath());

        Assert.False(resolver.TryResolve(reference, goal, payload, out _, out var detail));
        Assert.Equal($"no focused-evidence receipt for receipt id missing on goal {goal.Id.Value}; " +
            $"known: {string.Join(", ", ids.Take(10))}; omitted: 2", detail);
    }

    [Fact]
    public async Task Coordinator_records_focused_miss_detail_then_applies_close_with_recorded_receipt()
    {
        var root = Directory.CreateTempSubdirectory("mcg-adjudication-focused-").FullName;
        try
        {
            const long version = 7;
            var store = new SqliteOperatorIntentStore(Path.Combine(root, "operator-intents.db"), Path.Combine(root, "logs"));
            var decisions = CollaborationItemStore.ForDirectory(root);
            var coordinator = new OperatorIntentCoordinator(store, decisions: decisions,
                goalStateVersionResolver: _ => version, evidenceResolver: new AdjudicationEvidenceResolver(root));
            var (kernel, goal) = ConductorDriverTests.SoftwareGoal();
            var tester = RecordTesterReceipts(kernel, goal, NewReceipt(ReceiptId, CandidateSha));
            kernel.ReportTaskProgress(goal.Id, tester.Id, WorkTaskStatus.Failed, "Tester found a failure");
            var stored = Assert.Single(Assert.Single(tester.VerificationHistory).FindingEvidenceReceipts!);

            var rejected = await Enqueue("trx:missing.trx", $"focused-evidence:{ForeignCandidateSha}", "focused-evidence:also-missing");
            coordinator.ExecutePending(kernel, goal);
            coordinator.CompletePersisted([goal.Id]);
            var rejectedState = await decisions.GetDecisionStateAsync($"adjudicate-{rejected.Id}");

            Assert.Equal(EffectReceiptStatus.Rejected, rejectedState?.Effect?.Status);
            Assert.Equal($"evidence-reference-unresolved: no focused-evidence receipt for candidate sha {ForeignCandidateSha} " +
                $"on goal {goal.Id.Value}; known: {stored.ReceiptId}", rejectedState!.Effect!.Result);
            Assert.Equal(WorkTaskStatus.Failed, tester.Status);

            var receiptReference = $"focused-evidence:{stored.ReceiptId}";
            var applied = await Enqueue(receiptReference);
            coordinator.ExecutePending(kernel, goal);
            coordinator.CompletePersisted([goal.Id]);
            var appliedState = await decisions.GetDecisionStateAsync($"adjudicate-{applied.Id}");

            Assert.Equal(EffectReceiptStatus.Applied, appliedState?.Effect?.Status);
            Assert.Equal(WorkTaskStatus.Completed, tester.Status);
            Assert.Equal(new EvidenceManifestEntry(receiptReference, HashReceipt(stored)),
                Assert.Single(appliedState!.Request.EvidenceManifest.Entries));

            Task<OperatorIntentRecord> Enqueue(params string[] references)
            {
                var id = Guid.NewGuid().ToString("N");
                var payload = new AdjudicateOperatorIntentPayload("close", "Reviewed focused results", references, version, root);
                return store.EnqueueAsync(new OperatorIntentRecord(id, id, OperatorIntentVerbs.Adjudicate,
                    goal.Id.Value, tester.Id.Value, JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    [], "operator", "cli", "local-process", DateTimeOffset.UtcNow, ActorKind: OperatorActorKind.Human));
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static TaskSpec RecordTesterReceipts(AgentOrchestratorKernel kernel, Goal goal, params FindingEvidenceReceipt[] receipts)
    {
        var tester = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
        ConductorDriverTests.DispatchTask(kernel, goal, tester);
        kernel.RecordTaskVerification(goal.Id, tester.Id, new TaskVerificationRecord(
            "test.exe", Path.GetTempPath(), 1, "", "", DateTimeOffset.UtcNow, FindingEvidenceReceipts: receipts));
        return tester;
    }

    private static PreReviewEvidenceReceipt RecordPreReviewReceipt(AgentOrchestratorKernel kernel, Goal goal, string pointer, string sha)
    {
        var reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
        var receipt = new PreReviewEvidenceReceipt(goal.Id.Value, 1, sha, [], PreReviewEvidenceDisposition.Green,
            1, 0, [new PreReviewEvidenceCheckReceipt("focused", "command", true, 0)],
            [], "focused result", pointer, DateTimeOffset.UtcNow);
        kernel.RecordPreReviewEvidence(goal.Id, reviewer.Id, receipt);
        return receipt;
    }

    private static FindingEvidenceReceipt NewReceipt(string id, string sha) =>
        new(id, sha, new FindingEvidenceRequest([]), true, false, "candidate RED");

    private static string HashReceipt<T>(T receipt) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(receipt)));
}
