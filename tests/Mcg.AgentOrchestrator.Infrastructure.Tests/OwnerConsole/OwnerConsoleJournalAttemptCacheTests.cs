using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: each test owns its journal directory, cache and read counter.
public sealed class OwnerConsoleJournalAttemptCacheTests : IDisposable
{
    private const string Candidate = "62f41de062f41de062f41de062f41de062f41de0";
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddHours(2);
    private static readonly JsonSerializerOptions JournalJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly string _directory = SharedTestSupport.CreateTempDirectory();
    private int _reads;

    [Fact]
    public void Attempts_ReadsOnceAfterEachJournalFileChange()
    {
        var goal = GoalId.New();
        var path = GoalOperationJournal.PathFor(_directory, goal);
        var archive = GoalOperationJournal.ArchivePathFor(_directory, goal);
        var cache = new OwnerConsoleJournalAttemptCache(_directory, ReadAttempts);

        Append(Attempt(goal, 1));
        AssertOneRead("attempt-1");

        Append(Attempt(goal, 2));
        AssertOneRead("attempt-1", "attempt-2");

        using (var file = File.Create(path + ".gz"))
        using (var gzip = new GZipStream(file, CompressionMode.Compress))
        using (var writer = new StreamWriter(gzip))
            writer.WriteLine(JsonSerializer.Serialize(Attempt(goal, 3), JournalJson));
        AssertOneRead("attempt-1", "attempt-2", "attempt-3");

        Directory.CreateDirectory(GoalOperationJournal.ArchiveDirectoryFor(_directory));
        File.Delete(path + ".gz");
        File.Move(path, archive);
        AssertOneRead("attempt-1", "attempt-2");

        File.Delete(archive);
        AssertOneRead();

        void AssertOneRead(params string[] expectedKeys)
        {
            var before = _reads;
            var attempts = cache.Attempts(goal);
            Assert.Equal(before + 1, _reads);
            Assert.Same(attempts, cache.Attempts(goal));
            Assert.Equal(before + 1, _reads);
            Assert.Equal(expectedKeys, attempts.Select(entry => entry.IdempotencyKey));
            Assert.Equal(GoalOperationJournal.Read(_directory, goal).Entries.AsEnumerable(), attempts);
        }
    }

    [Fact]
    public void Board_MatchesDirectJournalReadBeforeAndAfterSupersedingFailure()
    {
        var harness = new OwnerConsoleHarness(new OwnerConsoleTestClock { Now = Now });
        harness.AddGoal("66767abd000000000000000000000000", "held landing", AgentRole.Developer);
        var snapshot = harness.Kernel.ExportSnapshot();
        harness.Kernel.ReplaceWithSnapshot(snapshot with
        {
            Goals = snapshot.Goals.Select(goal => goal with
            {
                Status = GoalStatus.Verified,
                Tasks = goal.Tasks.Select(task => task with { Status = WorkTaskStatus.Completed }).ToArray(),
                LandingBlocker = new("untyped/AcceptanceQueue", "hold reason", "hold", Now.AddMinutes(-90), "unmapped", "unmapped")
            }).ToArray()
        });
        var goal = Assert.Single(harness.Kernel.Goals);
        var cache = new OwnerConsoleJournalAttemptCache(_directory);

        Append(Attempt(goal.Id, 1));
        var before = OwnerConsolePassedGateHold.Board(goal, Now, Candidate, cache.Attempts(goal.Id));
        Assert.NotNull(before);
        Assert.Equal(OwnerConsolePassedGateHold.Board(goal, Now, Candidate,
            GoalOperationJournal.Read(_directory, goal.Id).Entries), before);

        Append(Attempt(goal.Id, 2, "failed"));
        var after = OwnerConsolePassedGateHold.Board(goal, Now, Candidate, cache.Attempts(goal.Id));
        Assert.Equal(OwnerConsolePassedGateHold.Board(goal, Now, Candidate,
            GoalOperationJournal.Read(_directory, goal.Id).Entries), after);
        Assert.Null(after);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Attempts_RetriesAfterReadThrows(bool refresh)
    {
        var goal = GoalId.New();
        var failure = new IOException("unreadable journal");
        var failRead = false;
        var cache = new OwnerConsoleJournalAttemptCache(_directory, (directory, id) =>
        {
            if (failRead)
            {
                _reads++;
                throw failure;
            }

            return ReadAttempts(directory, id);
        });

        if (refresh)
            Assert.Empty(cache.Attempts(goal));
        Append(Attempt(goal, 1));
        var before = _reads;
        failRead = true;
        Assert.Same(failure, Assert.Throws<IOException>(() => cache.Attempts(goal)));
        Assert.Equal(0, cache.Count);
        Assert.Equal(before + 1, _reads);

        failRead = false;
        var attempts = cache.Attempts(goal);
        Assert.Equal("attempt-1", Assert.Single(attempts).IdempotencyKey);
        Assert.Same(attempts, cache.Attempts(goal));
        Assert.Equal(before + 2, _reads);
    }

    [Fact]
    public void Attempts_EvictsLeastRecentlyUsedGoalAtCapacity()
    {
        var goals = Enumerable.Range(0, 65).Select(_ => GoalId.New()).ToArray();
        var cache = new OwnerConsoleJournalAttemptCache(_directory, ReadAttempts);
        foreach (var goal in goals.Take(64))
            Assert.Empty(cache.Attempts(goal));
        Assert.Equal(64, _reads);

        Assert.Empty(cache.Attempts(goals[0]));
        Assert.Equal(64, _reads);
        Assert.Empty(cache.Attempts(goals[64]));
        Assert.Equal(65, _reads);
        Assert.Equal(64, cache.Count);

        Assert.Empty(cache.Attempts(goals[0]));
        Assert.Equal(65, _reads);
        Assert.Empty(cache.Attempts(goals[1]));
        Assert.Equal(66, _reads);
        Assert.Equal(64, cache.Count);
    }

    [Fact]
    public void Attempts_RereadsAfterAppendInsideReadDelegate()
    {
        var goal = GoalId.New();
        Append(Attempt(goal, 1));
        var cache = new OwnerConsoleJournalAttemptCache(_directory, (directory, id) =>
        {
            var attempts = ReadAttempts(directory, id);
            if (_reads == 1)
                Append(Attempt(id, 2));
            return attempts;
        });

        Assert.Equal("attempt-1", Assert.Single(cache.Attempts(goal)).IdempotencyKey);
        Assert.Equal(1, _reads);
        var refreshed = cache.Attempts(goal);
        Assert.Equal(new[] { "attempt-1", "attempt-2" }, refreshed.Select(entry => entry.IdempotencyKey));
        Assert.Equal(2, _reads);
        Assert.Same(refreshed, cache.Attempts(goal));
        Assert.Equal(2, _reads);
    }

    private IReadOnlyList<GoalOperationJournalEntry> ReadAttempts(string directory, GoalId goal)
    {
        _reads++;
        return GoalOperationJournal.Read(directory, goal).Entries;
    }

    private void Append(GoalOperationJournalEntry entry)
    {
        var path = GoalOperationJournal.PathFor(_directory, entry.GoalId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.AppendAllText(path, JsonSerializer.Serialize(entry, JournalJson) + Environment.NewLine);
    }

    private static GoalOperationJournalEntry Attempt(GoalId goal, int sequence, string outcome = "passed") =>
        new($"attempt-{sequence}", goal, "acceptance",
            outcome == "failed" ? GoalOperationStatus.Failed : GoalOperationStatus.Completed,
            Now.AddMinutes(sequence - 10), "gate result", BranchHeadSha: Candidate, AcceptanceOutcome: outcome);

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_directory);
}
