// Parallel-safe: private files and a fixed clock.
using System.Text.Json;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class OwnerConsoleGateLanePlanCacheTests : IDisposable
{
    private const string Attempt = "41a09434-0-20261105131307015-97f069e446d6477bb6d563c41853a816";
    private const string OtherAttempt = "41a09434-1-20261105131307015-97f069e446d6477bb6d563c41853a816";
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 13, 31, 0, TimeSpan.Zero);
    private static readonly OwnerConsoleGateManifestLane[] Manifest = [new("Console", 60)];
    private readonly string _root = SharedTestSupport.CreateTempDirectory();
    private readonly OwnerConsoleGateLanePlanReader _reader = new();
    private int _reads;

    private string Artifact => Path.Combine(_root, Attempt + AcceptanceGateLanePlan.ArtifactSuffix);
    private string Log => Path.Combine(_root, "conduct.jsonl");
    private string Heartbeat => Path.Combine(_root, Attempt + ".console.gate-heartbeat.json");

    [Fact]
    public void Load_ReusesLanePlanUntilFileStampChanges()
    {
        WriteEvents(Progress());
        WritePlan(Attempt, "Console");
        var loader = CreateLoader();

        AssertScheduled(Load(loader), "Console");
        AssertScheduled(Load(loader), "Console");
        Assert.Equal(1, _reads);

        WritePlan(Attempt, "Console", "Build");
        AssertScheduled(Load(loader), "Console", "Build");
        Assert.Equal(2, _reads);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("attempt-mismatch")]
    public void Load_InvalidPlanMatchesUncachedReaderAndRecoversOnStampChange(string fault)
    {
        if (fault == "malformed") File.WriteAllText(Artifact, "{");
        if (fault == "attempt-mismatch") WritePlan(OtherAttempt, "Console");
        var progress = Progress();
        WriteEvents(progress);
        var loader = CreateLoader();

        Assert.Null(_reader.Read(Artifact, Attempt));
        var uncached = OwnerConsoleGateProgress.Build(Now, [progress], Manifest, [], planReader: _reader);
        AssertUnavailableLike(uncached, Load(loader));
        AssertUnavailableLike(uncached, Load(loader));
        Assert.Equal(1, _reads);

        WritePlan(Attempt, "Console", "Build");
        AssertScheduled(Load(loader), "Console", "Build");
        Assert.Equal(2, _reads);
    }

    [Fact]
    public void Load_EmptyLanePlanHeartbeatMatchesUncachedReader()
    {
        var progress = Progress();
        var emptyPlan = progress with { Detail = $"PHASE_PROGRESS phase=lane-plan execution={Attempt}" };
        WriteEvents(progress, emptyPlan);
        WritePlan(Attempt, "Console", "Build");

        Assert.Null(_reader.Read("", Attempt));
        var uncached = OwnerConsoleGateProgress.Build(Now, [progress, emptyPlan], Manifest, [], planReader: _reader);
        AssertUnavailableLike(uncached, Load(CreateLoader()));
        Assert.Equal(1, _reads);
    }

    [Fact]
    public void Load_StampChangesDuringRead_RefreshesOnNextLoad()
    {
        WriteEvents(Progress());
        WritePlan(Attempt, "Console");
        var loader = CreateLoader(afterRead: () =>
        {
            if (_reads == 1) WritePlan(Attempt, "Console", "Build");
        });

        AssertScheduled(Load(loader), "Console");
        Assert.Equal(1, _reads);
        AssertScheduled(Load(loader), "Console", "Build");
        Assert.Equal(2, _reads);
    }

    [Fact]
    public void Load_SamePathForOtherAttempt_ValidatesAgainAndPrunesPreviousAttempt()
    {
        var plan = PlanEvent(Attempt);
        var otherPlan = PlanEvent(OtherAttempt);
        WriteEvents(plan, otherPlan);
        WritePlan(Attempt, "Console", "Build");
        var loader = CreateLoader();

        var both = Load(loader);
        AssertScheduled(Assert.IsType<OwnerConsoleGateProgress>(both.ForExecution(Attempt)), "Console", "Build");
        Assert.False(Assert.IsType<OwnerConsoleGateProgress>(both.ForExecution(OtherAttempt)).LanePlanAvailable);
        Assert.Equal(2, _reads);

        WriteEvents(otherPlan);
        // Make the final rewrite shrink the log even when both events have the same length and tail probe.
        File.AppendAllText(Log, Environment.NewLine);
        var other = Load(loader);
        Assert.Equal(OtherAttempt, other.ExecutionId);
        Assert.False(other.LanePlanAvailable);
        Assert.Equal(2, _reads);

        WriteEvents(plan);
        AssertScheduled(Load(loader), "Console", "Build");
        Assert.Equal(3, _reads);
    }

    private OwnerConsoleGateProgressLoader CreateLoader(Action? afterRead = null)
    {
        var manifest = Path.Combine(_root, "manifest.json");
        File.WriteAllText(manifest, """{"engine":{"infrastructureTestLanes":[{"name":"Console","estimatedSerialSeconds":60}]}}""");
        return new(Log, manifest, Path.Combine(_root, "durations.jsonl"), new OwnerConsoleTestClock { Now = Now },
            readLanePlan: (path, attempt) =>
            {
                _reads++;
                var plan = _reader.Read(path, attempt);
                afterRead?.Invoke();
                return plan;
            });
    }

    private static OwnerConsoleGateProgress Load(OwnerConsoleGateProgressLoader loader) =>
        Assert.IsType<OwnerConsoleGateProgress>(loader.Load(new Dictionary<string, string>()));

    private static void AssertScheduled(OwnerConsoleGateProgress gate, params string[] lanes)
    {
        Assert.True(gate.LanePlanAvailable);
        Assert.Equal(lanes, gate.Lanes.Where(lane => lane.IsScheduled == true).Select(lane => lane.Name));
    }

    private static void AssertUnavailableLike(OwnerConsoleGateProgress uncached, OwnerConsoleGateProgress cached)
    {
        Assert.False(uncached.LanePlanAvailable);
        Assert.False(cached.LanePlanAvailable);
        Assert.Equal("Console", Assert.Single(uncached.Lanes).Name);
        Assert.Equal(uncached.Lanes.ToArray(), cached.Lanes.ToArray());
    }

    private OwnerConductEvent Progress() => new(Now.AddSeconds(-10), "gate-progress", "41a09434",
        $"PHASE_PROGRESS phase=verification-check target=Console heartbeat={JsonSerializer.Serialize(Heartbeat)} execution={Attempt}");

    private OwnerConductEvent PlanEvent(string attempt) => new(Now.AddSeconds(-10), "gate-progress", "41a09434",
        $"PHASE_PROGRESS phase=lane-plan execution={attempt} heartbeat={JsonSerializer.Serialize(Artifact)}");

    private void WriteEvents(params OwnerConductEvent[] events) => File.WriteAllLines(Log, events.Select(item =>
        JsonSerializer.Serialize(new { timestamp = item.Timestamp, eventKind = item.EventKind, goalId = item.GoalId, detail = item.Detail })));

    private void WritePlan(string attempt, params string[] lanes) => File.WriteAllText(Artifact,
        new AcceptanceGateLanePlan(AcceptanceGateLanePlan.CurrentSchemaVersion, attempt, lanes, []).ToJson());

    public void Dispose() => Directory.Delete(_root, true);
}
