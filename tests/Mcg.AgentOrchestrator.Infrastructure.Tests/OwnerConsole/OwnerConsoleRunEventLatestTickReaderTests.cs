using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class OwnerConsoleRunEventLatestTickReaderTests : IDisposable
{
    private static readonly DateTimeOffset FirstTick = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly string _root = Directory.CreateTempSubdirectory("run-event-tick-").FullName;
    private string StorePath => Path.Combine(_root, "run-events.db");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_UnchangedStore_SecondReadRunsNoQuery(bool hasTick)
    {
        var store = new SqliteRunEventStore(StorePath);
        if (hasTick)
            await AppendTick(store, FirstTick);
        DateTimeOffset? expected = hasTick ? FirstTick : null;
        using var observation = new SqliteStoreChangeObservation(StorePath);
        var queryCount = 0;
        var reader = new OwnerConsoleRunEventLatestTickReader(StorePath, observation.Observe, path =>
        {
            queryCount++;
            return ConductorStatusSnapshotReader.ReadLatestTick(path);
        });

        Assert.Equal(expected, reader.Read());
        Assert.Equal(1, queryCount);
        Assert.Equal(expected, reader.Read());
        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 2, queryCount);
    }

    [Fact]
    public async Task Read_AppendedTick_ReturnsNewerTick()
    {
        var store = new SqliteRunEventStore(StorePath);
        await AppendTick(store, FirstTick);
        using var observation = new SqliteStoreChangeObservation(StorePath);
        var reader = new OwnerConsoleRunEventLatestTickReader(StorePath, observation.Observe);
        Assert.Equal(FirstTick, reader.Read());

        var newer = FirstTick.AddMinutes(1);
        await AppendTick(store, newer);

        Assert.Equal(newer, reader.Read());
    }

    [Fact]
    public async Task Read_MissingThenCreatedStore_ReadsCreatedTick()
    {
        using var observation = new SqliteStoreChangeObservation(StorePath);
        var reader = new OwnerConsoleRunEventLatestTickReader(StorePath, observation.Observe);
        Assert.Null(reader.Read());
        Assert.Null(reader.Read());
        Assert.False(File.Exists(StorePath));

        await AppendTick(new SqliteRunEventStore(StorePath), FirstTick);

        Assert.Equal(FirstTick, reader.Read());
    }

    [Fact]
    public void Read_VersionlessObservation_QueriesEveryReadAndInvalidatesRetainedVersion()
    {
        var versions = new Queue<string?>(["v1", null, null, "v1"]);
        var queryCount = 0;
        var reader = new OwnerConsoleRunEventLatestTickReader(
            StorePath, versions.Dequeue, _ => FirstTick.AddMinutes(++queryCount));

        Assert.Equal(FirstTick.AddMinutes(1), reader.Read());
        Assert.Equal(FirstTick.AddMinutes(2), reader.Read());
        Assert.Equal(FirstTick.AddMinutes(3), reader.Read());
        Assert.Equal(FirstTick.AddMinutes(4), reader.Read());
        Assert.Equal(4, queryCount);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(-1, 0)]
    [InlineData(null, 0)]
    public void Read_CombinesLogAndStore_ReturnsLatestTick(int? logOffsetMinutes, int expectedOffsetMinutes)
    {
        var logPath = Path.Combine(_root, "conduct-events.log");
        if (logOffsetMinutes is { } offset)
        {
            var line = JsonSerializer.Serialize(new
            {
                timestamp = FirstTick.AddMinutes(offset),
                eventKind = "tick",
                detail = ""
            });
            File.WriteAllText(logPath, line + "\n");
        }

        var runEvents = new OwnerConsoleRunEventLatestTickReader(StorePath, () => "v1", _ => FirstTick);
        var reader = new OwnerConsoleLatestTickReader(new OwnerConsoleJsonlTail(logPath), runEvents);

        Assert.Equal(FirstTick.AddMinutes(expectedOffsetMinutes), reader.Read());
    }

    private static Task<RunEventRecord> AppendTick(SqliteRunEventStore store, DateTimeOffset at) =>
        store.AppendAsync(new(RunEventTypes.ConductorTick, null, "tick", "complete", "", null, at));

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);
}
