using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;

// Parallel-safe: all lane inventories and session inputs are in memory.
public sealed class AcceptanceSelectedExecutionBuildSystemLaneTests
{
    private const string Guard = "Candidate.Rebuild";
    private const string Constraint = "MtpManagedProjectRebuild";
    private const string GatedLane = Constraint + " 1";
    private static readonly AcceptanceTestLane Gated = new(GatedLane, "FullyQualifiedName=" + Guard)
        { RequiresBuildSystemChange = true };
    private static readonly AcceptanceTestLane Ordinary = new("Balanced 1", "FullyQualifiedName=Candidate.A");
    private static readonly AcceptanceTestClassDescriptor[] Classes =
        [new("Candidate.A", null), new(Guard, null, Constraint)];

    [Fact]
    public void NoBuildSystemChange_GuardClassOnlyInGatedLane_KeepsScopedPlanAndRecordsReason()
    {
        var plan = AcceptanceSelectedExecutionPlan.Create(["src/Example.cs"],
            ReverseDependencyTestSelection.Resolved([Guard]), [], Classes, [], [Guard],
            buildSystemSkippedLanes: [Gated, Gated with { Name = "Other" }]);

        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, plan.Outcome);
        Assert.Null(plan.FullGateReason);
        Assert.Empty(plan.ExecutionLanes);
        Assert.Empty(plan.GuardClasses);
        var record = Assert.Single(plan.Lanes);
        Assert.Equal(GatedLane, record.Name);
        Assert.Equal(Guard, Assert.Single(record.SkippedClasses));
        Assert.Equal("no-build-system-change", record.ClassSkipReason);
    }

    [Fact]
    public void NoBuildSystemChange_SessionPassesSkippedGatedLaneIntoPlan()
    {
        var (execution, record) = Run("src/Mcg.AgentOrchestrator.App/Example.cs");

        Assert.True(record.Applied, record.FullGateReason);
        Assert.Contains(execution, lane => lane.Name == "Balanced 1");
        Assert.DoesNotContain(execution, lane => AcceptanceLaneMembership.CreateClassMatcher(lane)(Guard));
        var lane = Assert.Single(record.Lanes, item => item.Name == GatedLane);
        Assert.Equal(Guard, Assert.Single(lane.SkippedClasses));
        Assert.Equal("no-build-system-change", lane.ClassSkipReason);
    }

    [Fact]
    public void BuildSystemChange_SchedulesGatedLaneWithGuardClass()
    {
        var (execution, record) = Run("Directory.Build.props");

        Assert.True(record.Applied, record.FullGateReason);
        var scheduled = Assert.Single(execution, lane => lane.Name == GatedLane);
        Assert.True(AcceptanceLaneMembership.CreateClassMatcher(scheduled)(Guard));
        var lane = Assert.Single(record.Lanes, item => item.Name == GatedLane);
        Assert.Equal("retained", lane.Disposition);
        Assert.Contains(Guard, lane.SelectedClasses);
        Assert.Empty(lane.SkippedClasses);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GuardClassWithoutLane_StillFallsBackToFull(bool unrelatedGate)
    {
        var plan = AcceptanceSelectedExecutionPlan.Create(["src/Example.cs"],
            ReverseDependencyTestSelection.Resolved(["A"]), [Ordinary], Classes, [], [Guard],
            buildSystemSkippedLanes: unrelatedGate ? [Gated with { Filter = Ordinary.Filter }] : [Ordinary]);

        Assert.False(plan.HasPlan);
        Assert.Equal(ReverseDependencySelectionOutcome.Abandoned, plan.Outcome);
        Assert.Equal("UnmappedTestClass: " + Guard, plan.FullGateReason);
        Assert.Equal(Ordinary, Assert.Single(plan.ExecutionLanes));
    }

    [Fact]
    public void MixedLanes_GuardClassRunsInOrdinaryLaneWithoutSkipRecord()
    {
        var ordinary = Ordinary with { Filter = "FullyQualifiedName=Candidate.A|FullyQualifiedName=" + Guard };
        var plan = AcceptanceSelectedExecutionPlan.Create(["src/Example.cs"],
            ReverseDependencyTestSelection.Resolved(["A"]), [ordinary], Classes, [], [Guard],
            buildSystemSkippedLanes: [Gated]);

        Assert.True(plan.HasPlan, plan.FullGateReason);
        Assert.Equal(ordinary.Name, Assert.Single(plan.ExecutionLanes).Name);
        var lane = Assert.Single(plan.Lanes);
        Assert.Contains(Guard, lane.SelectedClasses);
        Assert.Empty(lane.SkippedClasses);
        Assert.Null(lane.ClassSkipReason);
    }

    private static (IReadOnlyList<AcceptanceTestLane>, AcceptanceSelectedExecutionRecord) Run(string change)
    {
        var settings = new AcceptanceGateEngineSettings
        {
            BalancedLanePool = new()
            {
                IsolationConstraints = [new() { Name = Constraint, RequiresBuildSystemChange = true }]
            }
        };
        var candidates = AcceptanceBalancedLaneExpander.Expand([], Classes, new Dictionary<string, double>(),
            settings.BalancedLanePool).Lanes;
        var policy = BuildPolicyShardPlan([change], new(FullShards: false, ChangeScoped: true));
        var lanes = SelectInfrastructureTestLanes(candidates, [change], policy);
        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce,
            "candidate", [change], read: (_, _) => new(ReverseDependencyTestSelection.Resolved(["A"]),
                Classes, [Guard]), engineSettings: settings);
        var execution = session.Transform(lanes);
        var observation = session.Observe(new(AcceptanceGateLanePlan.CurrentSchemaVersion, "attempt",
            execution.Select(lane => lane.Name).ToArray(), []));
        return (execution, observation.SelectedExecution!);
    }
}
