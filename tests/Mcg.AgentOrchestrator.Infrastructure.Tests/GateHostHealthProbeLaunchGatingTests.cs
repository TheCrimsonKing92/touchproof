using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: AsyncLocal launch capture and probe override, with ledgers under a unique temporary root.
public sealed class GateHostHealthProbeLaunchGatingTests : IDisposable
{
    private static readonly AcceptanceAttemptIdentityResolvers IdentityResolvers =
        new(_ => "candidate-tree", _ => "main-commit", _ => "candidate-commit");
    private readonly string _root = Directory.CreateTempSubdirectory("gate-launch-probe-").FullName;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompatibilityOwner_SkipsLaunchAndReportsNotMeasured(bool withOverride)
    {
        using var launches = LaunchLockTelemetry.BeginCapture();
        await using var owner = AcceptanceExecutionOwners.CreateAttemptForVerifierCompatibility(
            _root, goalId: null, stableSlotIndex: null, cancellationToken: default,
            settings: new AcceptanceGateEngineSettings(), identityResolvers: IdentityResolvers);
        var overrideCalls = 0;
        using var probe = withOverride ? GateHostHealthProbe.PushProbe(() =>
        {
            overrideCalls++;
            return new(GateLoadSample.Available(250), GateLoadSample.Available(11800));
        }) : null;

        var progress = new List<AcceptanceGateProgress>();
        using (var accountant = AcceptanceGatePhaseAccountant.Start(new RecordingTimeProvider(), "goal", progress.Add))
        {
            accountant.BindHostHealthLedger(Assert.IsType<AcceptanceAttemptExecutionOwner>(owner), _root);
            accountant.MarkCompleted(passed: true);
        }

        Assert.Equal(0L, launches.Snapshot().Launches);
        Assert.Equal(0, overrideCalls);
        Assert.Contains("host_launch_ms=unavailable:not-measured", Assert.Single(progress).CurrentTarget!.Split(';'));
        Assert.Empty(GateHostHealthLedger.ReadRecent(GateHostHealthLedger.ResolveStorePath(_root)));
    }

    [Fact]
    public async Task CreateAttemptOwner_MeasuresAndAppendsLaunchSample()
    {
        using var launches = LaunchLockTelemetry.BeginCapture();
        await using var owner = AcceptanceExecutionOwners.CreateAttempt(
            _root, goalId: null, stableSlotIndex: null, cancellationToken: default,
            options: new AcceptanceRunExecutionOptions(RunId: "attempt", ResultsPrefix: Path.Combine(_root, "results")),
            identityResolvers: IdentityResolvers, settings: new AcceptanceGateEngineSettings());
        var overrideCalls = 0;
        using var probe = GateHostHealthProbe.PushProbe(() =>
        {
            overrideCalls++;
            return new(GateLoadSample.Available(250), GateLoadSample.Available(11800), GateLoadSample.Available(300));
        });

        var progress = new List<AcceptanceGateProgress>();
        using (var accountant = AcceptanceGatePhaseAccountant.Start(new RecordingTimeProvider(), "goal", progress.Add))
        {
            accountant.BindHostHealthLedger(owner, _root);
            accountant.MarkCompleted(passed: true);
        }

        Assert.Equal(0L, launches.Snapshot().Launches);
        Assert.Equal(1, overrideCalls);
        Assert.Contains("host_launch_ms=250", Assert.Single(progress).CurrentTarget!.Split(';'));
        var record = Assert.Single(GateHostHealthLedger.ReadRecent(GateHostHealthLedger.ResolveStorePath(_root)));
        Assert.Equal("attempt", record.GateAttemptId);
        Assert.Equal(250d, record.LaunchMs);
        Assert.Equal(11800d, record.PagedPoolMb);
        Assert.Equal(300d, record.FileCachePagedPoolMb);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
