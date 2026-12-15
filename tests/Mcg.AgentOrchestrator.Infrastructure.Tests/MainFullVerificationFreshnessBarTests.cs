using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: every test owns its database and supplies the evaluation time.
public sealed class MainFullVerificationFreshnessBarTests : IDisposable
{
    private const int IntervalSeconds = 6 * 60 * 60;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("main-freshness-");
    private string StorePath => Path.Combine(_root.FullName, "run-events.db");

    [Theory]
    [InlineData("passed", IntervalSeconds, 32400, false)]
    [InlineData("passed", IntervalSeconds, 32401, true)]
    [InlineData("passed-with-unconfirmed", IntervalSeconds, 32400, false)]
    [InlineData("failed", IntervalSeconds, 32400, false)]
    [InlineData("passed", 7200, 10801, true)]
    public void DeliveredVerdict_UsesStrictFreshnessBoundary(
        string outcome, int intervalSeconds, int ageSeconds, bool breached)
    {
        var store = CreateStore();
        var completed = At(12, 19, 19);
        WriteCompletion(store, "completed-main", completed, outcome, eventTime: completed.AddMinutes(1));

        var result = MainFullVerificationFreshnessBar.Create(StorePath, intervalSeconds).Evaluate(completed.AddSeconds(ageSeconds));

        Assert.Equal(breached ? CapabilityBarState.Breached : CapabilityBarState.Clear, result.State);
        Assert.Contains($"outcome={outcome} ", result.Evidence);
        Assert.Contains(FormattableString.Invariant($"thresholdSeconds={intervalSeconds * 1.5} "), result.Evidence);
    }

    [Theory]
    [InlineData("interrupted")]
    [InlineData("incomplete")]
    public void UndeliveredCompletion_UsesEarlierDeliveredVerdict(string undeliveredOutcome)
    {
        var store = CreateStore();
        var completed = At(12, 19, 19);
        WriteCompletion(store, "delivered-main", completed, "passed");
        WriteCompletion(store, "undelivered-main", completed.AddHours(9), undeliveredOutcome);

        var result = Read(completed.AddHours(10));

        Assert.Equal(CapabilityBarState.Breached, result.State);
        Assert.Contains("commit=delivered-main outcome=passed", result.Evidence);
    }

    [Fact]
    public void MissingEmptyAndUndeliveredStores_AreUnevaluable()
    {
        var completed = At(12, 19, 19);
        AssertNoDeliveredRecord(Read(completed));
        Assert.False(File.Exists(StorePath));

        var store = CreateStore();
        AssertNoDeliveredRecord(Read(completed));
        WriteCompletion(store, "interrupted-main", completed, "interrupted");
        WriteCompletion(store, "incomplete-main", completed.AddHours(1), "incomplete");
        AssertNoDeliveredRecord(Read(completed.AddHours(2)));
    }

    [Fact]
    public void Search_ExaminesAtMostTheNewest50CompletedRecords()
    {
        var store = CreateStore();
        var completed = At(12, 19, 19);
        var now = completed.AddHours(1);
        WriteCompletion(store, "delivered-main", completed, "passed");
        for (var index = 1; index < 50; index++)
            WriteCompletion(store, $"interrupted-{index}", completed.AddMinutes(index), "interrupted");
        store.Write("admitted", new("pending-main", now, IntervalSeconds), now);

        var lastWithinLimit = Read(now);
        Assert.Equal(CapabilityBarState.Clear, lastWithinLimit.State);
        Assert.Contains("commit=delivered-main outcome=passed", lastWithinLimit.Evidence);

        WriteCompletion(store, "incomplete-main", completed.AddMinutes(50), "incomplete");

        var outsideLimit = Read(now);
        AssertNoDeliveredRecord(outsideLimit);
        Assert.Contains("newest 50 completed records", outsideLimit.Evidence);
    }

    [Fact]
    public void ReportedGaps_ReplayAgainstStoredCompletions()
    {
        var store = CreateStore();
        WriteCompletion(store, "first-main", At(12, 19, 19), "passed");
        Assert.Equal(CapabilityBarState.Breached, Read(At(13, 5, 0)).State);

        WriteCompletion(store, "second-main", At(13, 23, 28), "failed");
        Assert.Equal(CapabilityBarState.Clear, Read(At(13, 23, 28, 1)).State);
        Assert.Equal(CapabilityBarState.Clear, Read(At(14, 7, 0)).State);
        Assert.Equal(CapabilityBarState.Breached, Read(At(14, 8, 28, 1)).State);

        WriteCompletion(store, "third-main", At(14, 7, 28), "passed-with-unconfirmed");
        Assert.Equal(CapabilityBarState.Clear, Read(At(14, 8, 28, 1)).State);
    }

    private MainFullVerificationStore CreateStore()
    {
        _ = new SqliteRunEventStore(StorePath);
        return new(StorePath);
    }

    private CapabilityBarResult Read(DateTimeOffset now) =>
        MainFullVerificationFreshnessBar.Create(StorePath, IntervalSeconds).Evaluate(now);

    private static void WriteCompletion(MainFullVerificationStore store, string commit, DateTimeOffset completed,
        string outcome, DateTimeOffset? eventTime = null) =>
        store.Write("completed", new(commit, completed.AddHours(-1), IntervalSeconds,
            CompletedAt: completed, Result: new(outcome)), eventTime ?? completed);

    private static DateTimeOffset At(int day, int hour, int minute, int second = 0) =>
        new(2026, 12, day, hour, minute, second, TimeSpan.Zero);

    private static void AssertNoDeliveredRecord(CapabilityBarResult result)
    {
        Assert.Equal(CapabilityBarState.Unevaluable, result.State);
        Assert.Contains("no delivered main full verification record", result.Evidence);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
