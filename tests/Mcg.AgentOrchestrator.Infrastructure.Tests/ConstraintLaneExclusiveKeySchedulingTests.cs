using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

[LiveTreeStructural]
public sealed class ConstraintLaneExclusiveKeySchedulingTests
{
    private const string SharedKey = "machine:fixture-shared";

    [Fact]
    public void ConstraintsSharingAKeyDoNotOverlap() => AssertNoOverlap(FixtureChecks(), honorKeys: true);

    [Fact]
    public void IgnoringKeysFailsTheSameAssertionAndNamesBothLanes()
    {
        var error = Record.Exception(() => AssertNoOverlap(FixtureChecks(), honorKeys: false));
        Assert.NotNull(error);
        Assert.Contains("First 1", error.Message, StringComparison.Ordinal);
        Assert.Contains("Second 1", error.Message, StringComparison.Ordinal);
        Assert.Contains(SharedKey, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShippedConstraintLanesRespectSharedKeys()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var broad = Assert.Single(settings.DeclaredDotnetTestChecks, AcceptancePolicyShardPlanner.IsBroadInfrastructureTestCheck);
        var checks = AcceptanceInfrastructureLaneResolver.ResolveExecution(settings, root).Lanes
            .Select(lane => GoalAcceptanceVerifier.BuildInfrastructureShardCheck(broad, lane)).ToArray();
        Assert.Contains(checks.SelectMany(check => check.ExclusiveResourceKeys).GroupBy(key => key),
            group => group.Count() > 1);
        AssertNoOverlap(checks, honorKeys: true);
    }

    private static Check[] FixtureChecks()
    {
        var settings = new AcceptanceBalancedLanePoolSettings
        {
            IsolationConstraints =
            [
                new() { Name = "First", ExclusiveResourceKeys = [SharedKey] },
                new() { Name = "Second", ExclusiveResourceKeys = [SharedKey] },
                new() { Name = "Independent", ExclusiveResourceKeys = ["machine:fixture-independent"] }
            ]
        };
        var checks = AcceptanceBalancedLaneExpander.Expand(
            [], [new("Fixture.First", null, "First"), new("Fixture.Second", null, "Second"),
                new("Fixture.Independent", null, "Independent")], new Dictionary<string, double>(), settings)
            .Lanes.Where(lane => !lane.AllowsEmptySelection);
        var broad = new Check { Name = "infrastructure tests", Type = "dotnet-test", Project = AcceptancePolicyShardPlanner.InfrastructureTestsProject };
        return checks.Select(lane => GoalAcceptanceVerifier.BuildInfrastructureShardCheck(broad, lane)).ToArray();
    }

    private static void AssertNoOverlap(IReadOnlyList<Check> checks, bool honorKeys)
    {
        var pending = LocalAdmissionOrder.Order(checks, null).Select(item => item.Check).ToList();
        var active = new List<(Check Check, double Finish, IReadOnlyList<string> Keys)>();
        var resources = new InfrastructureShardResources();
        var now = 0d;
        while (pending.Count > 0 || active.Count > 0)
        {
            foreach (var check in pending.Where(check => !honorKeys || resources.CanReserve(check)).ToArray())
            {
                if (active.Count == 4) break;
                if (honorKeys && !resources.CanReserve(check)) continue;

                foreach (var running in active)
                foreach (var key in running.Check.ExclusiveResourceKeys.Intersect(check.ExclusiveResourceKeys,
                             StringComparer.OrdinalIgnoreCase))
                    Assert.Fail($"'{running.Check.Name}' overlaps '{check.Name}' on '{key}'.");
                var keys = honorKeys ? resources.Reserve(check) : [];
                active.Add((check, now + Math.Max(1, check.EstimatedSerialSeconds), keys));
                pending.Remove(check);
            }

            now = active.Min(entry => entry.Finish);
            foreach (var complete in active.Where(entry => entry.Finish == now).ToArray())
            {
                resources.Release(complete.Keys);
                active.Remove(complete);
            }
        }
    }
}
