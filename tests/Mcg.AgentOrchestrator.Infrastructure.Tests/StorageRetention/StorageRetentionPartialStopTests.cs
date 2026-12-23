using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each test owns its fixture tree, sweep lease and in-memory database.
public sealed class StorageRetentionPartialStopTests
{
    private const string Acceptance = "acceptance-gate-attempts";
    private const string PreReview = "pre-review-evidence-attempts";
    private const string Undecidable = "goal-directory-sweep-failed";
    private static readonly DateTimeOffset Now = RetentionReclaimFixture.Now;

    [Fact]
    public async Task Run_AcceptanceGoalDirectoryUndecidable_DetailNamesFamilyReasonAndCursor()
    {
        using var fixture = new RetentionReclaimFixture();
        const string first = RetentionReclaimFixture.CompletedId;
        const string second = RetentionReclaimFixture.FailedId;
        SeedAttempts(fixture, [first, second]);
        var failingDirectory = Path.Combine(fixture.AttemptRoot(), first);

        var result = RunSweep(fixture, [first, second], enumerate: directory =>
            string.Equals(directory, failingDirectory, StringComparison.OrdinalIgnoreCase)
                ? throw new InvalidOperationException("fixture directory enumeration failed")
                : Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories));

        Assert.False(result.Failed);
        Assert.Contains(result.Decisions, decision => decision.Path == failingDirectory &&
            decision.Action == EvidenceRetentionAction.RetainedUndecidable && decision.Reason == Undecidable);
        Assert.False(File.Exists(StorageRetentionResumeCursor.PathFor(fixture.OrchestratorDirectory)));
        var detail = RunEventMaintenanceCadence.FormatArtifactRetentionReceipt(result);
        Assert.Contains(" status=partial ", detail);
        Assert.Contains($" partialStop=AcceptanceGateAttempts/{Undecidable}/{Acceptance}:{first} ", detail);

        using var database = new MemoryRunEvents();
        var receipt = await AppendReceipt(database.Store, result);
        Assert.Equal(detail, receipt.Detail);
        using var json = JsonDocument.Parse(receipt.PayloadJson!);
        var stop = json.RootElement.GetProperty("partialStop");
        Assert.Equal("AcceptanceGateAttempts", stop.GetProperty("family").GetString());
        Assert.Equal(Undecidable, stop.GetProperty("reason").GetString());
        Assert.Equal(1, stop.GetProperty("decisionCount").GetInt32());
        Assert.Equal(Acceptance, stop.GetProperty("cursorFamily").GetString());
        Assert.Equal(first, stop.GetProperty("lastCompletedGoalDirectoryName").GetString());
        Assert.True(stop.GetProperty("cursorFamilyComplete").GetBoolean());
    }

    [Fact]
    public async Task Run_InterruptedInPreReviewFamily_PayloadNamesFamilyAndLastCompletedGoal()
    {
        using var fixture = new RetentionReclaimFixture();
        string[] goals = [RetentionReclaimFixture.CompletedId, RetentionReclaimFixture.ActiveId, RetentionReclaimFixture.FailedId];
        SeedAttempts(fixture, goals);
        var interruptedDirectory = Path.Combine(fixture.AttemptRoot(PreReview), goals[2]);
        var result = RunSweep(fixture, goals, beforeDeletion: directory =>
        {
            if (string.Equals(directory, interruptedDirectory, StringComparison.OrdinalIgnoreCase))
                throw new IOException("fixture sweep interrupted");
        });

        Assert.True(result.Failed);
        Assert.True(File.Exists(StorageRetentionResumeCursor.PathFor(fixture.OrchestratorDirectory)));
        using var database = new MemoryRunEvents();
        var receipt = await AppendReceipt(database.Store, result);
        Assert.Equal("Failed", receipt.Status);
        using var json = JsonDocument.Parse(receipt.PayloadJson!);
        var payload = json.RootElement;
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("partialStop").ValueKind);
        Assert.Equal(PreReview, payload.GetProperty("interruptedCursorFamily").GetString());
        var progress = payload.GetProperty("cursorProgress").EnumerateArray();
        var preReview = Assert.Single(progress, entry => entry.GetProperty("family").GetString() == PreReview);
        Assert.Equal(goals[1], preReview.GetProperty("lastCompletedGoalDirectoryName").GetString());
        Assert.False(preReview.GetProperty("complete").GetBoolean());
        var acceptance = Assert.Single(progress, entry => entry.GetProperty("family").GetString() == Acceptance);
        Assert.True(acceptance.GetProperty("complete").GetBoolean());
    }

    [Fact]
    public async Task AppendReceipt_ThreeMatchingPartialPasses_EscalatesOnThird()
    {
        using var database = new MemoryRunEvents();
        var partial = Sweep(Decision(EvidenceArtifactFamily.AcceptanceGateAttempts, Undecidable));

        AssertSequence(await AppendReceipt(database.Store, partial, 0), 1, escalated: false);
        AssertSequence(await AppendReceipt(database.Store, partial, 1), 2, escalated: false);
        AssertSequence(await AppendReceipt(database.Store, partial, 2), 3, escalated: true);
        AssertSequence(await AppendReceipt(database.Store, partial, 3), 4, escalated: true);
    }

    [Fact]
    public async Task AppendReceipt_CompletedPassBetweenPartials_ResetsCount()
    {
        using var database = new MemoryRunEvents();
        var partial = Sweep(Decision(EvidenceArtifactFamily.AcceptanceGateAttempts, Undecidable));

        AssertSequence(await AppendReceipt(database.Store, partial, 0), 1, escalated: false);
        AssertSequence(await AppendReceipt(database.Store, partial, 1), 2, escalated: false);
        AssertSequence(await AppendReceipt(database.Store, Sweep(), 2), 0, escalated: false);
        AssertSequence(await AppendReceipt(database.Store, partial, 3), 1, escalated: false);
    }

    [Fact]
    public async Task AppendReceipt_ChangedFamilyOrReason_ResetsCount()
    {
        using var database = new MemoryRunEvents();
        var gate = Sweep(Decision(EvidenceArtifactFamily.AcceptanceGateAttempts, Undecidable));
        var changedReason = Sweep(Decision(EvidenceArtifactFamily.AcceptanceGateAttempts, Undecidable.ToUpperInvariant()));
        var changedFamily = Sweep(Decision(EvidenceArtifactFamily.PreReviewEvidenceAttempts, Undecidable.ToUpperInvariant()));

        AssertSequence(await AppendReceipt(database.Store, gate, 0), 1, escalated: false);
        AssertSequence(await AppendReceipt(database.Store, gate, 1), 2, escalated: false);
        AssertSequence(await AppendReceipt(database.Store, changedReason, 2), 1, escalated: false);
        AssertSequence(await AppendReceipt(database.Store, changedReason, 3), 2, escalated: false);
        AssertSequence(await AppendReceipt(database.Store, changedFamily, 4), 1, escalated: false);
    }

    [Fact]
    public async Task AppendReceipt_CompletedPass_WritesNoStopAndKeepsExistingFields()
    {
        using var database = new MemoryRunEvents();
        var completed = Sweep(Decision(EvidenceArtifactFamily.AcceptanceGateAttempts, "past-age-bound", EvidenceRetentionAction.Deleted)) with
        {
            Escalations = [new(EvidenceArtifactFamily.AcceptanceGateAttempts, "protected-attempt", "fixture", 320, null)],
            RetainedBytesByReason = new Dictionary<string, long> { ["protected-attempt"] = 320 }
        };

        var receipt = await AppendReceipt(database.Store, completed);
        Assert.Equal("Completed", receipt.Status);
        Assert.Contains(" status=completed ", receipt.Detail);
        Assert.Contains(" partialStop=none partialPassCount=0 partialEscalated=false ", receipt.Detail);
        Assert.Contains(" escalated=1 escalatedBytes=320 ", receipt.Detail);
        Assert.EndsWith(" actions=Deleted:1 reasons=past-age-bound:1 retainedBytesByReason=protected-attempt:320", receipt.Detail);
        AssertSequence(receipt, 0, escalated: false);
        using var json = JsonDocument.Parse(receipt.PayloadJson!);
        var payload = json.RootElement;
        Assert.Equal(1, payload.GetProperty("escalated").GetInt32());
        Assert.Equal(320, payload.GetProperty("escalatedBytes").GetInt64());
        Assert.Equal(320, payload.GetProperty("retainedBytesByReason").GetProperty("protected-attempt").GetInt64());
        var decision = Assert.Single(payload.GetProperty("decisions").EnumerateArray());
        Assert.Equal("past-age-bound", decision.GetProperty("Reason").GetString());
    }

    [Fact]
    public async Task AppendReceipt_TiedMixedActions_UsesOrdinalFamilyAndReason()
    {
        using var database = new MemoryRunEvents();
        var result = Sweep(
            Decision(EvidenceArtifactFamily.PreReviewEvidenceAttempts, "0"),
            Decision(EvidenceArtifactFamily.PreReviewEvidenceAttempts, "0", EvidenceRetentionAction.DeferredLive),
            Decision(EvidenceArtifactFamily.AcceptanceGateAttempts, "a"),
            Decision(EvidenceArtifactFamily.AcceptanceGateAttempts, "a", EvidenceRetentionAction.DeferredLocked),
            Decision(EvidenceArtifactFamily.AcceptanceGateAttempts, "B"),
            Decision(EvidenceArtifactFamily.AcceptanceGateAttempts, "B", EvidenceRetentionAction.DeferredLease),
            Decision(EvidenceArtifactFamily.AcceptanceGateAttempts, "0"),
            Decision(EvidenceArtifactFamily.DispatchLogs, "ignored", EvidenceRetentionAction.Preserved),
            Decision(EvidenceArtifactFamily.DispatchLogs, "ignored", EvidenceRetentionAction.Preserved),
            Decision(EvidenceArtifactFamily.DispatchLogs, "ignored", EvidenceRetentionAction.Preserved));

        var receipt = await AppendReceipt(database.Store, result);
        using var json = JsonDocument.Parse(receipt.PayloadJson!);
        var stop = json.RootElement.GetProperty("partialStop");
        Assert.Equal("AcceptanceGateAttempts", stop.GetProperty("family").GetString());
        Assert.Equal("B", stop.GetProperty("reason").GetString());
        Assert.Equal(2, stop.GetProperty("decisionCount").GetInt32());
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData("{}", 3)]
    [InlineData("{malformed", 1)]
    [InlineData("{\"partialStop\":null}", 1)]
    [InlineData("{\"partialPassCount\":1}", 1)]
    public async Task AppendReceipt_PreviousDetailOnlyOrInvalid_RequiresConsistentEvidence(string? payload, int count)
    {
        using var database = new MemoryRunEvents();
        const string reason = "reason/:%,= \t\u0001";
        const string encoded = "reason%2F%3A%25%2C%3D%20%09%01";
        var result = Sweep(Decision(EvidenceArtifactFamily.RunEvents, reason));
        AssertSequence(await AppendReceipt(database.Store, result, -1), 1, escalated: false);
        await database.Store.AppendAsync(new RunEventAppend(RunEventTypes.EvidenceRetention, null,
            RunEventMaintenanceCadence.ArtifactRetentionOperation, "Partial",
            $"STORAGE_RETENTION status=partial partialStop=RunEvents/{encoded}/<none>:<none> partialPassCount=2 partialEscalated=false",
            payload, OccurredAt: Now));

        var receipt = await AppendReceipt(database.Store, result, 1);
        AssertSequence(receipt, count, escalated: count == 3);
        Assert.Contains($" partialStop=RunEvents/{encoded}/<none>:<none> ", receipt.Detail);
        using var json = JsonDocument.Parse(receipt.PayloadJson!);
        Assert.Equal(reason, json.RootElement.GetProperty("partialStop").GetProperty("reason").GetString());
    }

    private static StorageRetentionResult RunSweep(
        RetentionReclaimFixture fixture,
        string[] goalIds,
        Action<string>? beforeDeletion = null,
        Func<string, IEnumerable<string>>? enumerate = null) =>
        StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory, fixture.ExecutionDirectory,
            goalIds.Select(id => fixture.Goal(id, GoalStatus.Completed)).ToArray(), Now,
            mtpResultsRoot: Path.Combine(fixture.ExecutionDirectory, "empty-mtp"),
            beforeAttemptCandidateDeletionForTests: beforeDeletion,
            attemptDirectoryEnumeratorForTests: enumerate,
            storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(fixture.ExecutionDirectory).Writer,
            workerBuildScopeToolCacheRoot: Path.Combine(fixture.ExecutionDirectory, "empty-build-cache"),
            relaunchBuildCacheParent: Path.Combine(fixture.ExecutionDirectory, "empty-relaunch-cache"));

    private static void SeedAttempts(RetentionReclaimFixture fixture, string[] goalIds)
    {
        foreach (var id in goalIds)
        {
            var previous = fixture.WriteFlatAttempt(id, "previous", 1, 20);
            fixture.WriteFlatAttempt(id, "final", 2, 2);
            var preReview = Path.Combine(fixture.AttemptRoot(PreReview), id);
            Directory.CreateDirectory(preReview);
            foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(previous)!))
            {
                var copy = Path.Combine(preReview, Path.GetFileName(file));
                File.Copy(file, copy);
                File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(file));
            }
        }
    }

    private static StorageRetentionResult Sweep(params EvidenceRetentionDecision[] decisions) =>
        new(0, 0, 0, 0, 0, 0, "fixture-sweep", decisions);

    private static EvidenceRetentionDecision Decision(EvidenceArtifactFamily family, string reason,
        EvidenceRetentionAction action = EvidenceRetentionAction.RetainedUndecidable) =>
        new(family, action, "fixture", null, EvidenceOwnerResolution.Unrecorded, reason);

    private static async Task<RunEventRecord> AppendReceipt(SqliteRunEventStore store, StorageRetentionResult result, int second = 0)
    {
        RunEventMaintenanceCadence.AppendArtifactRetentionReceipt(store, result, Now.AddSeconds(second));
        return Assert.IsType<RunEventRecord>(await store.ReadLatestAsync(
            RunEventTypes.EvidenceRetention, RunEventMaintenanceCadence.ArtifactRetentionOperation));
    }

    private static void AssertSequence(RunEventRecord receipt, int count, bool escalated)
    {
        Assert.Contains($" partialPassCount={count} partialEscalated={(escalated ? "true" : "false")} ", receipt.Detail);
        using var json = JsonDocument.Parse(receipt.PayloadJson!);
        var payload = json.RootElement;
        Assert.Equal(count, payload.GetProperty("partialPassCount").GetInt32());
        Assert.Equal(escalated, payload.GetProperty("partialEscalated").GetBoolean());
        var stop = payload.GetProperty("partialStop");
        if (count == 0)
        {
            Assert.Equal(JsonValueKind.Null, stop.ValueKind);
            return;
        }
        Assert.Equal(count, stop.GetProperty("consecutivePartialPasses").GetInt32());
        Assert.Equal(escalated, stop.GetProperty("escalated").GetBoolean());
    }

    private sealed class MemoryRunEvents : IDisposable
    {
        private readonly SqliteConnection _keepAlive;
        internal SqliteRunEventStore Store { get; }

        internal MemoryRunEvents()
        {
            // The store opens its own connections. This handle keeps the named database alive between calls.
            var source = $"file:retention-{Guid.NewGuid():N}?mode=memory&cache=shared";
            _keepAlive = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Pooling = false }.ToString());
            try
            {
                _keepAlive.Open();
                Store = new SqliteRunEventStore(source);
            }
            catch
            {
                _keepAlive.Dispose();
                throw;
            }
        }

        public void Dispose() => _keepAlive.Dispose();
    }
}
