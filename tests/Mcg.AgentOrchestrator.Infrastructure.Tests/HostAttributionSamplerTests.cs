using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class HostAttributionSamplerTests
{
    [Fact]
    public void AlignsEveryResourceToTheClockAndKeepsCountingWhenTheGateEnds()
    {
        var clock = new HostAttributionTestClock();
        using var registry = new ProcessOwnerRegistry();
        var native = new AttributionTestReader();
        var sampler = new HostAttributionSampler(clock, registry, native);
        var worker = Add(ProcessOwnerKind.Worker, new(0, 0, 0, 0, 0));
        var evidence = Add(ProcessOwnerKind.Evidence, new(0, 0, 0, 0, 0));
        var repair = Add(ProcessOwnerKind.Repair, new(0, 0, 0, 0, 0));
        var gate = Add(ProcessOwnerKind.Gate, new(0, 0, 0, 0, 0));
        Assert.Null(sampler.TakeSample());

        clock.Advance(TimeSpan.FromSeconds(5));
        native.Host = new(500_000_000, 2000, null, 1000, 1000);
        native.Conductor = new(25_000_000, 20, 0, 11, 22);
        native.Groups[worker] = new(new(150_000_000, 300, 5, 130, 100),
            new(100_000_000, 100, 1, 10, 20), true, true);
        native.Groups[evidence] = new(new(25_000_000, 50, 4, 35, 36), default, true, true);
        native.Groups[repair] = new(new(50_000_000, 70, 2, 45, 46), default, true, true);
        native.Groups[gate] = new(new(100_000_000, 400, 8, 55, 56), default, true, true);

        var withGate = Assert.IsType<HostAttributionSample>(sampler.TakeSample());
        Assert.True(withGate.GateRunning);
        Assert.Equal(clock.GetUtcNow(), withGate.ObservedAt);
        Assert.Equal(new(10000, 2000, null, 1000, 1000), withGate.Host);
        Assert.Equal(new(2000, 100, 1, 10, 20), withGate.Owners["workerModel"]);
        Assert.Equal(new(1000, 200, 4, 120, 80), withGate.Owners["workerBuildTest"]);
        Assert.Equal(new(500, 50, 4, 35, 36), withGate.Owners["evidence"]);
        Assert.Equal(new(1000, 70, 2, 45, 46), withGate.Owners["repair"]);
        Assert.Equal(new(2000, 400, 8, 55, 56), withGate.Owners["gate"]);
        Assert.Equal(new(500, 20, 0, 11, 22), withGate.Owners["conductor"]);
        Assert.Equal(new(3000, 1160, null, 724, 740), withGate.Owners["nonOrchestrator"]);

        registry.Drop(gate);
        clock.Advance(TimeSpan.FromSeconds(5));
        native.Host = new(800_000_000, 1700, null, 1500, 1480);
        native.Conductor = new(50_000_000, 30, 0, 21, 42);
        native.Groups[worker] = new(new(250_000_000, 240, 12, 190, 120),
            new(125_000_000, 90, 1, 15, 25), true, true);
        native.Groups[evidence] = new(new(50_000_000, 60, 5, 40, 41), default, true, true);
        native.Groups[repair] = new(new(75_000_000, 80, 4, 47, 55), default, true, true);
        var withoutGate = Assert.IsType<HostAttributionSample>(sampler.TakeSample());
        Assert.False(withoutGate.GateRunning);
        Assert.Equal(new(6000, 1700, null, 500, 480), withoutGate.Host);
        Assert.Equal(new(500, 90, 0, 5, 5), withoutGate.Owners["workerModel"]);
        Assert.Equal(new(1500, 150, 7, 55, 15), withoutGate.Owners["workerBuildTest"]);
        Assert.Equal(new(500, 60, 1, 5, 5), withoutGate.Owners["evidence"]);
        Assert.Equal(new(500, 80, 2, 2, 9), withoutGate.Owners["repair"]);
        Assert.Equal(HostAttributionMeters.Zero, withoutGate.Owners["gate"]);
        Assert.Equal(new(500, 30, 0, 10, 20), withoutGate.Owners["conductor"]);
        Assert.Equal(new(2500, 1290, null, 423, 426), withoutGate.Owners["nonOrchestrator"]);

        long Add(ProcessOwnerKind owner, HostAttributionCounters initial)
        {
            var id = registry.Register(owner, new SafeFileHandle((nint)123, ownsHandle: false));
            native.Groups[id] = new(initial, HostAttributionCounters.Zero, true, true);
            return id;
        }
    }

    [Fact]
    public void UsesActualElapsedTimeAndAccountsForJobsThatEndBetweenSamples()
    {
        var clock = new HostAttributionTestClock();
        using var registry = new ProcessOwnerRegistry();
        var native = new AttributionTestReader();
        var sampler = new HostAttributionSampler(clock, registry, native);
        Assert.Null(sampler.TakeSample());

        registry.RegisterNamed(ProcessOwnerKind.Gate, "fast-gate", existing: false);
        registry.CompleteNamed("fast-gate", new(100_000_000, 7, 1000, 2000, 0));
        clock.Advance(TimeSpan.FromSeconds(10));
        native.Host = new(300_000_000, 4000, null, 2000, 4000);
        var row = Assert.IsType<HostAttributionSample>(sampler.TakeSample());

        Assert.True(row.GateRunning);
        Assert.Equal(new(1000, 0, 7, 1000, 2000), row.Owners["gate"]);
        Assert.Equal(new(2000, 4000, null, 1000, 2000), row.Owners["nonOrchestrator"]);
        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public void ResumesGroupDeltasOnlyAfterConsecutiveSuccessfulReads()
    {
        var clock = new HostAttributionTestClock();
        using var registry = new ProcessOwnerRegistry();
        var native = new AttributionTestReader();
        var sampler = new HostAttributionSampler(clock, registry, native);
        var worker = registry.Register(ProcessOwnerKind.Worker, new SafeFileHandle((nint)123, ownsHandle: false));
        native.Groups[worker] = new(HostAttributionCounters.Zero, HostAttributionCounters.Zero, true, true);
        Assert.Null(sampler.TakeSample());

        native.Groups[worker] = new(new(50_000_000, 300, 4, 70, 80),
            new(25_000_000, 100, 1, 10, 20), true, true);
        var beforeFailure = Tick();
        Assert.Equal(new(500, 100, 1, 10, 20), beforeFailure.Owners["workerModel"]);
        Assert.Equal(new(500, 200, 3, 60, 60), beforeFailure.Owners["workerBuildTest"]);

        native.Groups[worker] = default;
        var failed = Tick();
        Assert.Equal(default, failed.Owners["workerModel"]);
        Assert.Equal(default, failed.Owners["workerBuildTest"]);

        native.Groups[worker] = new(new(150_000_000, 310, 12, 170, 180),
            new(75_000_000, 110, 3, 50, 60), true, true);
        var recovered = Tick();
        Assert.Equal(new(null, 110, null, null, null), recovered.Owners["workerModel"]);
        Assert.Equal(new(null, 200, null, null, null), recovered.Owners["workerBuildTest"]);

        native.Groups[worker] = new(new(200_000_000, 320, 15, 210, 230),
            new(100_000_000, 120, 4, 60, 80), true, true);
        var resumed = Tick();
        Assert.Equal(new(500, 120, 1, 10, 20), resumed.Owners["workerModel"]);
        Assert.Equal(new(500, 200, 2, 30, 30), resumed.Owners["workerBuildTest"]);

        HostAttributionSample Tick()
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            return Assert.IsType<HostAttributionSample>(sampler.TakeSample());
        }
    }
}
