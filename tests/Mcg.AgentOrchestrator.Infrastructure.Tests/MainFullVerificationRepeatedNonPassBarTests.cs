using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each case owns its store, clock, collaboration items and log.
public sealed class MainFullVerificationRepeatedNonPassBarTests : IDisposable
{
    private const string Detail = "shard-execution-unproven";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("main-repeat-");
    private readonly DateTimeOffset _start = new(2026, 12, 28, 17, 27, 0, TimeSpan.Zero);
    private string StorePath => Path.Combine(_root.FullName, "run-events.db");
    private string EventsPath => Path.Combine(_root.FullName, "conduct-events.jsonl");

    [Fact]
    public void MatchingPair_BreachesWithBothRecordsInEvidence()
    {
        var store = CreateStore();
        Write(store, 1);
        var single = Read();
        Assert.Equal(CapabilityBarState.Clear, single.State);
        Assert.Contains("eligible=1", single.Evidence);
        Assert.Contains("commit=replay-01", single.Evidence);
        Write(store, 2);

        var pair = Read();
        Assert.Equal(CapabilityBarState.Breached, pair.State);
        Assert.Contains("window=two-newest-whole-suite-completed-records", pair.Evidence);
        Assert.Contains($"commit=replay-02 outcome=incomplete detail={Detail} completed={_start.AddHours(4):O}", pair.Evidence);
        Assert.Contains($"commit=replay-01 outcome=incomplete detail={Detail} completed={_start:O}", pair.Evidence);
    }

    [Theory]
    [InlineData("incomplete", "Shard-execution-unproven")]
    [InlineData("incomplete", "shard-execution-unproven ")]
    [InlineData("failed", Detail)]
    [InlineData("passed", Detail)]
    [InlineData("passed-with-unconfirmed", Detail)]
    public void DifferentPairOrPassingNewest_Clears(string outcome, string detail)
    {
        var store = CreateStore();
        Write(store, 1);
        Write(store, 2);
        Assert.Equal(CapabilityBarState.Breached, Read().State);
        Write(store, 3, outcome, detail);
        Assert.Equal(CapabilityBarState.Clear, Read().State);
        if (outcome is "passed" or "passed-with-unconfirmed")
        {
            Write(store, 4, outcome, detail);
            Assert.Equal(CapabilityBarState.Clear, Read().State);
        }
    }

    [Fact]
    public void NullDetail_MatchesOnlyNull()
    {
        var store = CreateStore();
        Write(store, 1, "failed", "");
        Write(store, 2, "failed", null);
        Assert.Equal(CapabilityBarState.Clear, Read().State);
        Write(store, 3, "failed", null);
        var result = Read();
        Assert.Equal(CapabilityBarState.Breached, result.State);
        Assert.Contains("detail=(null)", result.Evidence);
    }

    [Fact]
    public void ShardLevelAndYieldedRecords_NeitherTriggerNorMask()
    {
        var store = CreateStore();
        Write(store, 1);
        Write(store, 2, shard: 1);
        Write(store, 3, shard: 2);
        Assert.Equal(CapabilityBarState.Clear, Read().State);
        Write(store, 4, "yielded");
        Write(store, 5, "yielded");
        Assert.Equal(CapabilityBarState.Clear, Read().State);
        Write(store, 6);
        Assert.Equal(CapabilityBarState.Breached, Read().State);
        Write(store, 7, "failed", shard: 1);
        Write(store, 8, "yielded");
        Assert.Equal(CapabilityBarState.Breached, Read().State);
    }

    [Fact]
    public void QueryLimit_AppliesBeforeExclusions()
    {
        var store = CreateStore();
        Write(store, 1);
        Write(store, 2);
        for (var index = 3; index <= 50; index++)
            Write(store, index, "yielded");
        Assert.Equal(CapabilityBarState.Breached, Read().State);
        Write(store, 51, "yielded");
        Assert.Equal(CapabilityBarState.Clear, Read().State);
    }

    [Fact]
    public async Task UnreadableStoreAndUndecodableRow_AreUnevaluable()
    {
        var missing = Read();
        Assert.Equal(CapabilityBarState.Clear, missing.State);
        Assert.Contains("eligible=0", missing.Evidence);
        File.WriteAllText(StorePath, "invalid SQLite database");
        var corrupt = Read();
        Assert.Equal(CapabilityBarState.Unevaluable, corrupt.State);
        Assert.Contains("SqliteException", corrupt.Evidence);

        var otherPath = Path.Combine(_root.FullName, "malformed.db");
        var events = new SqliteRunEventStore(otherPath);
        await events.AppendAsync(new("conductor.main-full-verification", null, "completed", "incomplete",
            null, "{", _start, "bad-row"));
        var malformed = MainFullVerificationRepeatedNonPassBar.Create(otherPath).Evaluate(_start);
        Assert.Equal(CapabilityBarState.Unevaluable, malformed.State);
        Assert.Contains("Json", malformed.Evidence);
    }

    [Fact]
    public async Task TwelveRunReplay_RaisesOnceAndRestoresAfterPass()
    {
        var store = CreateStore();
        var items = CollaborationItemStore.ForDirectory(_root.FullName);
        var now = _start;
        var monitor = new CapabilityHealthMonitor([MainFullVerificationRepeatedNonPassBar.Create(StorePath)],
            () => items, new ConductEventLogWriter(EventsPath), () => now,
            failure => throw new InvalidOperationException(failure));

        Write(store, 1);
        now = now.AddMinutes(10);
        Assert.Equal(0, monitor.Evaluate());
        Assert.Empty(await items.ListAsync());
        Assert.Empty(ReadEvents());
        for (var index = 2; index <= 12; index++)
        {
            Write(store, index);
            now = now.AddHours(4);
            Assert.Equal(index == 2 ? 1 : 0, monitor.Evaluate());
            var item = Assert.Single(await items.ListAsync());
            Assert.Equal("capability-health:main-full-verification-repeat", item.CorrelationKey);
            Assert.Equal(CollaborationItemStatus.Raised, item.Status);
            Assert.StartsWith("CAPABILITY_DEGRADED capability=main-full-verification-repeat ", Assert.Single(ReadEvents()).Detail);
        }

        var raised = Assert.Single(await items.ListAsync());
        Write(store, 13, "passed", null);
        now = now.AddHours(4);
        Assert.Equal(1, monitor.Evaluate());
        var resolved = Assert.Single(await items.ListAsync());
        Assert.Equal(raised.Id, resolved.Id);
        Assert.Equal(CollaborationItemStatus.Resolved, resolved.Status);
        Assert.Collection(ReadEvents(),
            degraded => Assert.StartsWith("CAPABILITY_DEGRADED capability=main-full-verification-repeat ", degraded.Detail),
            restored => Assert.StartsWith("CAPABILITY_RESTORED capability=main-full-verification-repeat", restored.Detail));
    }

    [Fact]
    public void DeclaredBars_IncludeRepeatedNonPassBar()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(_root.FullName);
        var bars = CapabilityBars.Declare(workspace, _ => { });
        Assert.Single(bars, bar => bar.Capability == "main-full-verification-repeat");
    }

    private MainFullVerificationStore CreateStore()
    {
        _ = new SqliteRunEventStore(StorePath);
        return new(StorePath);
    }

    private void Write(MainFullVerificationStore store, int index, string outcome = "incomplete",
        string? detail = Detail, int? shard = null)
    {
        var completed = _start.AddHours((index - 1) * 4);
        store.Write("completed", new($"replay-{index:D2}", completed.AddHours(-1), 14400,
            CompletedAt: completed, Result: new(outcome, detail, ShardOrdinal: shard)), completed);
    }

    private CapabilityBarResult Read() => MainFullVerificationRepeatedNonPassBar.Create(StorePath).Evaluate(_start);

    private ConductEventRecord[] ReadEvents() => File.Exists(EventsPath)
        ? File.ReadLines(EventsPath).Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, JsonSerializerOptions.Web)!).ToArray()
        : [];

    public void Dispose() => _root.Delete(recursive: true);
}
