using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using HeartbeatFixture = AttributionOccupancyHeartbeatTests.HeartbeatFixture;

// Parallel-safe: heartbeat storage and the clock belong to the fixture.
public sealed class FocusedAttributionActivationScenarioTests : AcceptanceCohortWorkflowTests
{
    [Fact]
    public void Census_AttributionMember_IsLiveWithoutDuplicatingCohortOccupancy()
    {
        using var fixture = new HeartbeatFixture();
        using var probe = ReadHeartbeatFiles(fixture.Storage, fixture.Clock);
        var baseline = Census(HeartbeatFixture.Cohort, HeartbeatFixture.Goal, "peer", []);
        using var writer = fixture.Start();
        var occupants = GateLoadContextProbe.CaptureLiveGateOccupants(fixture.Storage, fixture.Clock.GetUtcNow());
        Assert.Single(occupants);
        Assert.Equal(1, occupants.Count(occupant => occupant.CountsAsAcceptanceOccupant));
        Assert.Equal(1, baseline.OccupiedCount);
        Assert.Equal(baseline.OccupiedCount,
            Census(HeartbeatFixture.Cohort, HeartbeatFixture.Goal, "peer", occupants).OccupiedCount);

        GateHeartbeatArtifacts.Write(fixture.Path, fixture.Snapshot() with { RunClass = GateHeartbeatRunClass.FocusedEvidence });
        var focused = GateLoadContextProbe.CaptureLiveGateOccupants(fixture.Storage, fixture.Clock.GetUtcNow());
        Assert.Single(focused);
        Assert.Equal(0, focused.Count(occupant => occupant.CountsAsAcceptanceOccupant));
    }

    private static IDisposable ReadHeartbeatFiles(DotnetBuildStorageRoot storage, ManualRemoteLaneClock clock) =>
        GateLoadContextProbe.PushLiveGateOccupantProbe(() => GateLoadContextProbe.ReadLiveGateOccupants(storage, clock.GetUtcNow()));

    private static ConductorBatchLoop.LiveAcceptanceCensus Census(string cohort, string first, string second,
        IReadOnlyList<GateLoadContextProbe.LiveGateOccupant> occupants) =>
        ConductorBatchLoop.BuildLiveAcceptanceCensus([], new HashSet<string>(),
            new([new(cohort, new HashSet<string> { first, second })]), occupants);
}
