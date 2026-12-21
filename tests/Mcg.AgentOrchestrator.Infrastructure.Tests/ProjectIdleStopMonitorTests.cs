using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ProjectIdleStopMonitorTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    private static readonly JsonSerializerOptions EventJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public void EmptyObservationsRequestStopOnce()
    {
        var clock = new ManualClock();
        var monitor = new ProjectIdleStopMonitor(TimeSpan.FromMinutes(30), clock);
        var observations = new[] { 0, 10, 29, 31, 45, 90 }.Select(minute =>
        {
            clock.SetMinutes(minute);
            return monitor.Observe(0, 0, []);
        }).ToArray();

        Assert.Equal(new TimeSpan?[] { null, null, null, TimeSpan.FromMinutes(31), null, null }, observations);
        Assert.Null(monitor.Observe(1, 0, []));
        clock.SetMinutes(150);
        Assert.Null(monitor.Observe(0, 0, []));
    }

    [Theory]
    [InlineData(1, 0, null)]
    [InlineData(0, 1, null)]
    [InlineData(0, 0, "gate-holders:1")]
    [InlineData(0, 0, "running-workers:1")]
    [InlineData(0, 0, "pending-operator-intent")]
    public void NonIdleObservationsNeverRequestStop(int goals, int backlog, string? blocker)
    {
        var clock = new ManualClock();
        var monitor = new ProjectIdleStopMonitor(TimeSpan.FromMinutes(30), clock);
        IReadOnlyList<string> blockers = blocker is null ? [] : [blocker];
        foreach (var minute in new[] { 0, 30, 60, 120 })
        {
            clock.SetMinutes(minute);
            Assert.Null(monitor.Observe(goals, backlog, blockers));
        }
    }

    [Theory]
    [InlineData(0, 1, null, false)]
    [InlineData(null, 0, null, false)]
    [InlineData(0, null, null, false)]
    [InlineData(0, 0, null, true)]
    [InlineData(0, 0, "idle-state-unavailable:IOException", false)]
    public void NonIdleOrUnreadableObservationRestartsWindow(int? goals, int? backlog, string? blocker, bool unreadableBlockers)
    {
        var clock = new ManualClock();
        var monitor = new ProjectIdleStopMonitor(TimeSpan.FromMinutes(30), clock);
        Assert.Null(monitor.Observe(0, 0, []));
        clock.SetMinutes(25);
        IReadOnlyList<string>? blockers = unreadableBlockers ? null : blocker is null ? [] : [blocker];
        Assert.Null(monitor.Observe(goals, backlog, blockers));
        clock.SetMinutes(26);
        Assert.Null(monitor.Observe(0, 0, []));
        clock.SetMinutes(55);
        Assert.Null(monitor.Observe(0, 0, []));
        clock.SetMinutes(56);
        Assert.Equal(TimeSpan.FromMinutes(30), monitor.Observe(0, 0, []));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ProjectLoopPersistsBeforeDrainingAndEmitsOneOutcome(bool isHome, bool failFirstWrite)
    {
        using var fixture = new ProjectFleetSupervisorTests.Fixture();
        var registeredProject = fixture.Project("sample");
        var workspace = registeredProject.ResolveWorkspace();
        var homeRoot = isHome ? workspace.ExecutionDirectory : fixture.Project("home").RootDirectory;
        var home = OrchestratorHome.Resolve(homeRoot, _ => null);
        Directory.CreateDirectory(workspace.OrchestratorDirectory);
        var policyJson = JsonNode.Parse(ConductorAutonomyPolicy.Conservative.ToJson())!.AsObject();
        policyJson["projectIdleStopMinutes"] = 15.25;
        File.WriteAllText(Path.Combine(workspace.OrchestratorDirectory, "conductor-policy.json"), policyJson.ToJsonString());
        var policy = ConductorAutonomyPolicy.LoadFromOrchestratorDirectory(new DirectoryInfo(workspace.OrchestratorDirectory));
        var drainPath = ConductorDrainSignal.PathFor(workspace.ConductorStopFilePath);
        var eventPath = workspace.ConductEventsLogPath;
        var clock = new ManualClock();
        var writes = 0;
        var sleeps = 0;

        var summary = new ConductorBatchLoop(workspace: workspace, drainClock: clock,
            conductEventLogWriter: new ConductEventLogWriter(eventPath), loadTrxCoherenceVerdicts: _ => { })
            .Run(new AgentOrchestratorKernel(), MakeDriver(), policy,
                workspace.ConductorStopFilePath, watchInterval: TimeSpan.FromMinutes(8), keepAliveWhenIdle: true,
                projectIdleStopHome: home,
                recordProjectIdleStop: name =>
                {
                    Assert.Equal("sample", name);
                    Assert.False(File.Exists(drainPath));
                    if (++writes == 1 && failFirstWrite) throw new IOException("Registry write failed.");
                    return true;
                },
                sleepFunc: _ =>
                {
                    Assert.False(File.Exists(drainPath));
                    Assert.DoesNotContain(ReadEvents(eventPath), entry => entry.Detail.StartsWith("PROJECT_IDLE_STOPPED", StringComparison.Ordinal));
                    clock.SetMinutes(++sleeps * 8);
                    return sleeps == 4;
                });

        var events = ReadEvents(eventPath);
        var startup = Assert.Single(events.Where(entry => entry.EventKind == "loop-start"));
        Assert.Contains(" projectIdleStopMinutes=15.25 ", startup.Detail, StringComparison.Ordinal);
        var outcomes = events.Where(entry =>
            entry.Detail.StartsWith("PROJECT_IDLE_STOPPED", StringComparison.Ordinal)).ToArray();
        if (isHome)
        {
            Assert.Equal(4, sleeps);
            Assert.Equal(0, writes);
            Assert.Equal("stop-while-idle", summary.StopReason);
            Assert.False(File.Exists(drainPath));
            Assert.Empty(outcomes);
            return;
        }

        Assert.Equal(failFirstWrite ? 2 : 1, writes);
        Assert.Equal(failFirstWrite ? 3 : 2, sleeps);
        Assert.Equal("drained", summary.StopReason);
        Assert.True(File.Exists(drainPath));
        var outcome = Assert.Single(outcomes);
        Assert.Equal("PROJECT_IDLE_STOPPED project=sample idleMinutes=16 projectIdleStopMinutes=15.25", outcome.Detail);
        Assert.Equal("project-idle-stop", outcome.EventKind);
        Assert.Equal("outcome", outcome.Operator);
    }

    [Theory]
    [InlineData("project-idle-stop", "PROJECT_IDLE_STOPPED_EXTRA project=sample idleMinutes=30")]
    [InlineData("project-idle-stop", " PROJECT_IDLE_STOPPED project=sample idleMinutes=30")]
    [InlineData("loop-handoff", "PROJECT_IDLE_STOPPED project=sample idleMinutes=30")]
    public void ClassifierRequiresExactIdleStopTokenAndKind(string kind, string detail) =>
        Assert.Null(ConductEventOperatorClassifier.Classify(kind, detail));

    [Fact]
    public async Task ReadyBacklogPreventsAdmissionUntilAFullEmptyWindow()
    {
        using var fixture = new ProjectFleetSupervisorTests.Fixture();
        var workspace = fixture.Project("sample").ResolveWorkspace();
        var home = OrchestratorHome.Resolve(fixture.Project("home").RootDirectory, _ => null);
        Directory.CreateDirectory(workspace.OrchestratorDirectory);
        var backlog = new BacklogStore(workspace.BacklogStorePath);
        var item = await backlog.AddAsync("Ready for intake");
        var clock = new ManualClock();
        var observations = 0;
        var admissions = 0;
        var summary = new ConductorBatchLoop(workspace: workspace, drainClock: clock, loadTrxCoherenceVerdicts: _ => { })
            .Run(new AgentOrchestratorKernel(), MakeDriver(), ConductorAutonomyPolicy.Conservative,
                workspace.ConductorStopFilePath, keepAliveWhenIdle: true, watchInterval: TimeSpan.FromMinutes(31),
                projectIdleStopHome: home, recordProjectIdleStop: _ =>
                {
                    Assert.Equal(3, observations);
                    admissions++;
                    return true;
                },
                sleepFunc: _ =>
                {
                    observations++;
                    if (observations == 2) backlog.CloseAsync(item.Id).GetAwaiter().GetResult();
                    clock.SetMinutes(observations * 31);
                    return observations > 3;
                });

        Assert.Equal("drained", summary.StopReason);
        Assert.Equal(1, admissions);
    }

    private static IReadOnlyList<ConductEventRecord> ReadEvents(string path) =>
        File.Exists(path)
            ? File.ReadLines(path).Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, EventJson)!).ToArray()
            : [];

    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        internal void SetMinutes(double minutes) => _timestamp = TimeSpan.FromMinutes(minutes).Ticks;
    }
}
