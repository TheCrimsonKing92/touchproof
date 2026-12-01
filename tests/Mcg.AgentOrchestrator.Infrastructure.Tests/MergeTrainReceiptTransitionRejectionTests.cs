using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.MergeTrainReceiptTransitions;

public sealed class MergeTrainReceiptTransitionRejectionTests : IDisposable
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"train-transition-{Guid.NewGuid():N}");
    private readonly ManualClock _clock = new();
    private string Database => Path.Combine(_root, "merge-train-acceptance.db");

    [Fact]
    public void PrepareRejectsTerminalAndConflictingIntentAndReplaysTheExactIntent()
    {
        var store = new MergeTrainAcceptanceStore(Database, _clock);
        var saved = store.SaveGateReceipt(Receipt(Start));
        var train = saved.Identity.Value;
        var commit = new string('c', 40);
        var prior = new string('d', 40);
        store.PrepareLanding(saved, commit, prior);
        _clock.Now = Start.AddMinutes(1);
        store.PrepareLanding(saved, commit, prior);
        Assert.Throws<InvalidOperationException>(() => store.PrepareLanding(saved, prior, prior));
        Assert.Throws<InvalidOperationException>(() => store.PrepareLanding(saved, commit, null));
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT updated_at FROM merge_train_landings;";
            Assert.Equal(Start.ToString("O"), command.ExecuteScalar());
        }
        store.CompleteLandingEffects(train, saved.ReceiptId);
        Assert.Throws<InvalidOperationException>(() => store.PrepareLanding(saved, commit, prior));
        Assert.Equal(train, Assert.Single(store.ReadFinalizedLandingTrainIds()));
        Assert.Empty(store.ReadReplayCandidatesForGoal(saved.Identity.Members[0].GoalId));
        Assert.Single(store.ReadPassedReceiptsForGoal(saved.Identity.Members[0].GoalId));
    }

    [Fact]
    public void InvalidatedGenerationRejectsRevivalButSameIdFreshCompletionCanPrepare()
    {
        var store = new MergeTrainAcceptanceStore(Database, _clock);
        var original = store.SaveGateReceipt(Receipt(Start));
        var train = original.Identity.Value;
        var commit = new string('c', 40);
        store.InvalidateLanding(train, MergeTrainInvalidationReason.BindingChanged, "Main changed.");
        var reopened = new MergeTrainAcceptanceStore(Database, _clock);
        Assert.Throws<InvalidOperationException>(() => reopened.PrepareLanding(original, commit, null));
        Assert.Throws<InvalidOperationException>(() => reopened.SaveGateReceipt(original));
        Assert.Throws<InvalidOperationException>(() => reopened.SaveGateReceipt(original with { CompletedAt = Start.AddSeconds(1) }));
        Assert.Null(reopened.TryReadReceipt(train));
        Assert.Equal("Main changed.", reopened.TryReadInvalidation(train)?.Detail);

        var replacement = reopened.SaveGateReceipt(Receipt(Start.AddSeconds(1)));
        Assert.Equal(original.ReceiptId, replacement.ReceiptId);
        Assert.Equal(Start.AddSeconds(1), replacement.CompletedAt);
        Assert.Null(reopened.TryReadInvalidation(train));
        Assert.Throws<InvalidOperationException>(() => reopened.PrepareLanding(original, commit, null));
        reopened.PrepareLanding(replacement, commit, null);
        Assert.Equal(2, reopened.FinalizeLanding(train, replacement.ReceiptId).Count);
    }

    [Fact]
    public void MemberDeadlineSurvivesStoreReopenAndNeverPreparesLanding()
    {
        var store = new MergeTrainAcceptanceStore(Database, _clock);
        var receipt = store.SaveGateReceipt(Receipt(Start));
        Assert.True(store.ObserveMemberWait(receipt, released: false));
        _clock.Now = Start.AddMinutes(29);
        var reopened = new MergeTrainAcceptanceStore(Database, _clock);
        Assert.True(reopened.ObserveMemberWait(receipt, released: false));
        _clock.Now = Start.AddMinutes(30);
        Assert.Throws<InvalidOperationException>(() => reopened.PrepareLanding(receipt, new string('c', 40), null));
        Assert.Equal(MergeTrainInvalidationReason.MemberWaitExpired, reopened.TryReadInvalidation(receipt.Identity.Value)?.Reason);
        Assert.Throws<InvalidOperationException>(() => reopened.FinalizeLanding(receipt.Identity.Value, receipt.ReceiptId));
    }

    [Fact]
    public void UnusedPassTicksSurviveRestartAndIgnoreActiveHoldsAndReplay()
    {
        var store = new MergeTrainAcceptanceStore(Database, _clock);
        var saved = store.SaveGateReceipt(Receipt(Start));
        var generation = MergeTrainAcceptanceStore.GenerationOf(saved);
        var train = saved.Identity.Value;
        var held = new HashSet<Generation> { generation };
        var unheld = new HashSet<Generation>();
        for (var tick = 1; tick < UnusedPassedTickLimit; tick++)
        {
            var pass = new Guid(tick, 0, 0, new byte[8]);
            Assert.Contains(generation, store.ReconcilePassedReceipts(pass, unheld).Waiting);
            Assert.Contains(generation, store.ReconcilePassedReceipts(pass, unheld).Waiting);
            Assert.Contains(generation, store.ReconcilePassedReceipts(Guid.Empty, held).Waiting);
        }
        var reopened = new MergeTrainAcceptanceStore(Database, _clock);
        Assert.NotNull(reopened.TryReadReceipt(train));
        Assert.Contains(generation, reopened.ReconcilePassedReceipts(new Guid(1, 0, 0, new byte[8]), unheld).Waiting);
        Assert.Empty(reopened.ReconcilePassedReceipts(new Guid(UnusedPassedTickLimit, 0, 0, new byte[8]), unheld).Waiting);
        Assert.Equal(MergeTrainInvalidationReason.UnusedPassedExpired, reopened.TryReadInvalidation(train)?.Reason);
    }

    [Fact]
    public void GuardExpiryFiltersReadsAndKeepsOriginalEvidenceAcrossRenewal()
    {
        var store = new MergeTrainAcceptanceStore(Database, _clock);
        var goal = new GoalId(new string('a', 32));
        var candidate = new string('b', 40);
        var firstMain = new string('c', 40);
        var secondMain = new string('d', 40);
        store.RecordTrainImplicatedCandidate(goal, candidate, "first", firstMain);
        store.SuppressPair("pair", "first");
        _clock.Now = Start.AddDays(7).AddTicks(-1);
        store.SuppressPair("pair", "replay");
        Assert.Single(store.ReadSuppressedPairs());
        _clock.Now = Start.AddDays(7);
        var reopened = new MergeTrainAcceptanceStore(Database, _clock);
        Assert.Empty(reopened.ReadSuppressedPairs());
        Assert.Empty(reopened.ReadTrainImplicatedCandidateKeys());
        reopened.SuppressPair("pair", "renewed");
        Assert.Single(reopened.ReadSuppressedPairs());
        reopened.RecordTrainImplicatedCandidate(goal, candidate, "second", secondMain);
        Assert.Single(reopened.ReadTrainImplicatedCandidateKeys());
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Database};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT train_id FROM merge_train_pair_suppressions;";
        Assert.Equal("first", command.ExecuteScalar());
        command.CommandText = "SELECT observed_main_revision FROM merge_train_implicated_candidates;";
        Assert.Equal(firstMain, command.ExecuteScalar());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreparedRecoveryRequiresUnchangedStagingRefBeforeAbandoning(bool stagingMoved)
    {
        var store = new MergeTrainAcceptanceStore(Database, _clock);
        var receipt = store.SaveGateReceipt(Receipt(Start));
        var directory = Path.Combine(_root, "repo");
        Directory.CreateDirectory(directory);
        string Git(params string[] args)
        {
            var result = GitCli.Run(directory, args);
            Assert.True(result.ExitCode == 0, result.Error);
            return result.Output.Trim();
        }
        Git("init", "--initial-branch=main");
        Git("-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgSign=false",
            "commit", "--allow-empty", "-m", "main");
        var prior = Git("rev-parse", "HEAD");
        Git("branch", "integration");
        Git("switch", "--detach");
        Git("-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgSign=false",
            "commit", "--allow-empty", "-m", "tested");
        var commit = Git("rev-parse", "HEAD");
        store.PrepareLanding(receipt, commit, prior);
        if (stagingMoved) Git("update-ref", "refs/heads/integration", commit, prior);

        _clock.Now = Start.AddMinutes(30).AddTicks(-1);
        using (var allowed = store.TryLockPreparedRefUpdate(receipt, commit, prior))
            Assert.NotNull(allowed);
        Assert.Empty(store.RecoverPreparedLandings(directory, "main", "integration"));
        Assert.NotNull(store.TryReadReceipt(receipt.Identity.Value));
        _clock.Now = Start.AddMinutes(30);
        Assert.Null(store.TryLockPreparedRefUpdate(receipt, commit, prior));

        var reopened = new MergeTrainAcceptanceStore(Database, _clock);
        var escalation = new List<string>();
        Assert.Empty(reopened.RecoverPreparedLandings(directory, "main", "integration", escalation.Add));
        Assert.Empty(reopened.RecoverPreparedLandings(directory, "main", "integration", escalation.Add));
        Assert.Null(reopened.TryReadReceipt(receipt.Identity.Value));
        Assert.Equal(prior, Git("rev-parse", "main"));
        Assert.Equal(stagingMoved ? commit : prior, Git("rev-parse", "integration"));
        if (stagingMoved)
        {
            Assert.Contains("MERGE_TRAIN_RECOVERY_ESCALATED", Assert.Single(escalation), StringComparison.Ordinal);
            Assert.Null(reopened.TryReadInvalidation(receipt.Identity.Value));
        }
        else
        {
            Assert.Empty(escalation);
            Assert.Equal(MergeTrainInvalidationReason.PreparedRecoveryExpired, reopened.TryReadInvalidation(receipt.Identity.Value)?.Reason);
        }
    }

    private MergeTrainReceipt Receipt(DateTimeOffset completed)
    {
        Directory.CreateDirectory(_root);
        var trx = Path.Combine(_root, $"{completed.UtcTicks}.trx");
        File.WriteAllText(trx, $$"""
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results><UnitTestResult testName="Gate{{completed.UtcTicks}}" outcome="Passed" /></Results>
              <ResultSummary><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
            </TestRun>
            """);
        var identity = MergeTrainIdentity.Create([Binding('a'), Binding('b')], new string('d', 40),
            new string('e', 40), "manifest");
        return new("merge-train-receipt-" + identity.Value, identity, MergeTrainGateOutcome.Passed,
            completed, 1, [], 0, [trx], ValidForLanding: true);
    }

    private static MergeTrainMemberBinding Binding(char id)
    {
        var revision = new string(id, 40);
        return new(new GoalId(new string(id, 32)), revision, revision, ["src/Build.cs"], [],
            ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto, "Clean", "NoConflictsDetected", revision);
    }

    public void Dispose()
    {
        SharedTestSupport.RemoveTempDirectory(_root);
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Start;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
