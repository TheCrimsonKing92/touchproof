using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.Infrastructure.Tests;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

public sealed class ProcessSpawningHostBoundSplitTests
{
    private const string OriginalLaneName = "ProcessSpawningSerialized 1";
    private const string HostBoundLaneName = "ProcessSpawningHostBound 1";
    [Xunit.Fact]
    public void HostKeyKeepsHostBoundLaneLocalAndRemainingLaneEligible()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var lanes = AcceptanceInfrastructureLaneResolver.ResolveIdentity(AcceptanceGateEngineSettings.Load(root), root).Lanes;
        var hostBoundLane = Xunit.Assert.Single(lanes, lane => lane.Name == HostBoundLaneName);
        var originalLane = Xunit.Assert.Single(lanes, lane => lane.Name == OriginalLaneName);
        Xunit.Assert.Contains("host:ProcessSpawningHostBound", hostBoundLane.ExclusiveResourceKeys);
        Xunit.Assert.Contains("xunit:ProcessSpawning", hostBoundLane.ExclusiveResourceKeys);
        var hostBoundCheck = CreateCheck(hostBoundLane);
        var originalCheck = CreateCheck(originalLane);
        Xunit.Assert.True(GoalAcceptanceVerifier.TryGetInfrastructurePartitionId(hostBoundCheck, out _, out _));
        Xunit.Assert.True(GoalAcceptanceVerifier.TryGetInfrastructurePartitionId(originalCheck, out _, out _));
        var configuration = new RemoteLaneExecutorConfiguration(
            [new("fixture", 60)], [hostBoundCheck.Name, originalCheck.Name], null)
        {
            MachineLocalResourceKeys =
            [
                "xunit:ProcessSpawning", "xunit:EnvMutation",
                "xunit:ProcessSpawningProcessLocal", "xunit:DotnetBuildSlots"
            ]
        };
        var temporaryRoot = Path.Combine(Path.GetTempPath(), $"mcg-host-bound-split-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryRoot);
        try
        {
            var executor = new FakeRemoteLaneExecutor();
            using var coordinator = new RemoteLaneCoordinator(configuration,
                new RemoteLaneCandidateIdentity("attempt", "goal", "commit", "tree", "main", "manifest"),
                temporaryRoot, null, executor, new ManualRemoteLaneClock(), TimeSpan.FromSeconds(1), null);
            Xunit.Assert.False(coordinator.IsEligible(hostBoundCheck));
            Xunit.Assert.True(coordinator.IsEligible(originalCheck));
            Xunit.Assert.Empty(executor.Requests);
        }
        finally
        {
            Directory.Delete(temporaryRoot, recursive: true);
        }
    }

    [Xunit.Fact]
    public void GitCliCaptureExclusionLaneIsHostBoundAndRemoteIneligible()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var census = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(settings, root);
        var captureClass = Xunit.Assert.Single(census,
            item => item.FullName == nameof(ProcessTreeGuiSuppressionTestsGitCliCaptureExclusion));
        Xunit.Assert.Equal("ProcessSpawningHostBound", captureClass.Collection);
        Xunit.Assert.Equal("ProcessSpawningHostBound", captureClass.Constraint);
        var lanes = AcceptanceInfrastructureLaneResolver.ResolveIdentity(settings, root).Lanes;
        var lane = Xunit.Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes, captureClass.FullName));
        Xunit.Assert.Contains("host:ProcessSpawningHostBound", lane.ExclusiveResourceKeys);

        var check = CreateCheck(lane);
        var configuration = new RemoteLaneExecutorConfiguration([new("fixture", 60)], [check.Name], null)
        {
            MachineLocalResourceKeys =
            [
                "xunit:ProcessSpawning", "xunit:EnvMutation",
                "xunit:ProcessSpawningProcessLocal", "xunit:DotnetBuildSlots"
            ]
        };
        var temporaryRoot = Path.Combine(Path.GetTempPath(), $"mcg-capture-split-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryRoot);
        try
        {
            var executor = new FakeRemoteLaneExecutor();
            using var coordinator = new RemoteLaneCoordinator(configuration,
                new RemoteLaneCandidateIdentity("attempt", "goal", "commit", "tree", "main", "manifest"),
                temporaryRoot, null, executor, new ManualRemoteLaneClock(), TimeSpan.FromSeconds(1), null);
            Xunit.Assert.False(coordinator.IsEligible(check));
            Xunit.Assert.Empty(executor.Requests);
        }
        finally
        {
            Directory.Delete(temporaryRoot, recursive: true);
        }
    }

    private static Check CreateCheck(AcceptanceTestLane lane) => new()
    {
        Name = $"infrastructure tests: {lane.Name}",
        Type = "dotnet-test",
        Project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj",
        Arguments = ["--filter", lane.Filter],
        ExclusiveResourceKeys = lane.ExclusiveResourceKeys
    };
}
