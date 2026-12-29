using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Each test owns a unique workspace, including its SQLite database.
public sealed class GateClassSampleStoreTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("gate-samples-");
    private readonly string gate;
    private readonly string summary;
    private readonly GateClassSampleStore store;

    public GateClassSampleStoreTests()
    {
        var directory = Directory.CreateDirectory(Path.Combine(root.FullName, AcceptanceGateOutcomeLedger.AttemptRoot, "fixture"));
        gate = Path.Combine(directory.FullName, "gate-20261229120000000-" + Guid.NewGuid().ToString("N"));
        summary = gate + ".first.launch-lock-summary.txt";
        File.WriteAllText(gate + ".result.json", "{}");
        store = Assert.IsType<GateClassSampleStore>(GateClassSampleStore.ForGate(gate));
    }

    public void Dispose() => root.Delete(true);

    private const string Launch = "LAUNCH_LOCK_BY_CLASS pid=1 class=A launches=7 create_ms_total=1 by_entry=GitCli:3";
    private const string Cpu = "LAUNCH_LOCK_CPU_BY_CLASS pid=1 class=A child_cpu_ms=125 inproc_cpu_ms_apportioned=1";

    [Fact]
    public void RelaunchRestoresBothLanesAfterRemoval()
    {
        var other = gate + ".second.launch-lock-summary.txt";
        File.WriteAllLines(summary, [Launch, Cpu]);
        File.WriteAllLines(other, [Launch, Cpu.Replace("class=A", "class=B")]);
        Assert.Equal(Path.Combine(root.FullName, "gate-class-samples.db"), store.DatabasePath);
        var expected = ReadAll(null);
        Assert.Equal(14d, expected.Launches);
        Assert.Equal(14d, expected.Named);
        Assert.Equal(.25d, expected.Cpu);
        Assert.Equal(.125d, expected.NamedCpu);
        Assert.Equal(expected, ReadAll(store));
        Assert.Equal(6m, Assert.IsType<GateClassSampleStore.Samples>(store.Read(gate)).Total.GitLaunches);
        File.Delete(summary);
        File.Delete(other);

        var fresh = new GateClassSampleStore(store.DatabasePath);
        Assert.Equal(expected, ReadAll(fresh));
        // First dictionary lookup for this gate occurs after removal.
        Assert.Equal(new[] { "A", "B" }, CostGoalOutcomeBackScore.GateClassSet(gate, fresh).Order());
    }

    private (double? Launches, double? Named, double? Cpu, double? NamedCpu) ReadAll(GateClassSampleStore? source) =>
        (CostGoalLaunchSampleReader.Sample(gate, null, source), CostGoalLaunchSampleReader.Sample(gate, "A", source),
            CostGoalCpuSampleReader.Sample(gate, null, source), CostGoalCpuSampleReader.Sample(gate, "A", source));

    [Fact]
    public void CpuMissPublishesAllValuesBeforeExclusiveLock()
    {
        File.WriteAllLines(summary, [Launch, Cpu]);
        var expected = ReadAll(null);
        Assert.Null(store.Read(gate));
        Assert.Equal(expected.Cpu, CostGoalCpuSampleReader.Sample(gate, null, store));
        Assert.NotNull(store.Read(gate));
        using var held = File.Open(summary, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Null(CostGoalLaunchSampleReader.Sample(gate, null));
        Assert.Equal(expected, ReadAll(new GateClassSampleStore(store.DatabasePath)));
        Assert.Equal(new[] { "A" }, CostGoalOutcomeBackScore.GateClassSet(gate, store));
    }

    [Fact]
    public void AbsentAndLockedSummariesAllowLaterDiscovery()
    {
        Assert.Empty(CostGoalOutcomeBackScore.GateClassSet(gate, store));
        Assert.Null(store.Read(gate));
        File.WriteAllLines(summary, [Launch, Cpu]);
        using (File.Open(summary, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Null(CostGoalLaunchSampleReader.Sample(gate, null, store));
            Assert.Null(store.Read(gate));
        }
        Assert.Equal(new[] { "A" }, CostGoalOutcomeBackScore.GateClassSet(gate, store));
        Assert.NotNull(store.Read(gate));
        File.Delete(summary);
        Assert.Equal(7d, CostGoalLaunchSampleReader.Sample(gate, null, store));
    }

    [Fact]
    public void DifferentVersionRecomputesAndFirstPublicationWins()
    {
        File.WriteAllLines(summary, [Launch, Cpu]);
        var prior = new GateClassSampleStore.Samples();
        prior.Total.Launches = 42;
        prior.AddClass("Other").Launches = 42;
        const int old = GateClassSampleStore.DerivationVersion - 1;
        Assert.True(store.TryWrite(gate, prior, old));
        Assert.Null(store.Read(gate));
        Assert.Equal(7d, CostGoalLaunchSampleReader.Sample(gate, null, store));
        Assert.False(store.TryWrite(gate, prior));
        File.Delete(summary);
        Assert.Equal(42m, Assert.IsType<GateClassSampleStore.Samples>(store.Read(gate, old)).Total.Launches);
        Assert.Equal(7d, CostGoalLaunchSampleReader.Sample(gate, null, store));
        Assert.Equal(.125d, CostGoalCpuSampleReader.Sample(gate, "A", store));
        Assert.Equal(new[] { "A" }, CostGoalOutcomeBackScore.GateClassSet(gate, store));
    }

    [Fact]
    public void RunningAndPartiallyReadableAttemptsStayMutableUntilComplete()
    {
        File.Delete(gate + ".result.json");
        File.WriteAllText(summary, Launch);
        Assert.Equal(7d, CostGoalLaunchSampleReader.Sample(gate, null, store));
        Assert.Null(store.Read(gate));
        var other = gate + ".second.launch-lock-summary.txt";
        File.WriteAllText(other, Launch);
        File.WriteAllText(gate + ".result.json", "{}");
        using (File.Open(other, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(7d, CostGoalLaunchSampleReader.Sample(gate, null, store));
            Assert.Null(store.Read(gate));
        }
        Assert.Equal(14d, CostGoalLaunchSampleReader.Sample(gate, null, store));
        Assert.Null(CostGoalCpuSampleReader.Sample(gate, "A", store));
        Assert.NotNull(store.Read(gate));
    }
}
