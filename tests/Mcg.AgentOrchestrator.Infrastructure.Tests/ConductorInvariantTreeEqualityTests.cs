using Mcg.AgentOrchestrator.App.Orchestration;
using Fixture = ConductorInvariantSliceTwoWiringTests.Fixture;

// Parallel-safe: injected resolvers and clocks, with per-test storage for monitor ticks.
public sealed class ConductorInvariantTreeEqualityTests
{
    private const string RunningCommit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string MainCommit = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string RunningTree = "cccccccccccccccccccccccccccccccccccccccc";
    private const string OtherTree = "dddddddddddddddddddddddddddddddddddddddd";
    private const string BreachKind = "generation-behind-main";
    private static readonly DateTimeOffset Since = new(2026, 12, 23, 16, 0, 0, TimeSpan.Zero);
    private static readonly IReadOnlyDictionary<string, DateTimeOffset> NoActive =
        new Dictionary<string, DateTimeOffset>();

    [Theory]
    [InlineData(RunningTree)]
    [InlineData(" CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC ")]
    public void Evaluate_RevertWithEqualTrees_RaisesNothing(string mainTree)
    {
        var observation = Candidate() with
        {
            ResolveTree = commit => commit == RunningCommit ? RunningTree : mainTree,
        };

        var result = ConductorInvariantWatchdog.Evaluate(observation, NoActive);

        Assert.Empty(result.Raise);
        Assert.Empty(result.Clear);
        Assert.Empty(result.Active);
    }

    [Fact]
    public void Evaluate_DifferentTrees_RaisesSameBreachAsWithoutResolver()
    {
        var observation = Candidate();
        var baseline = ConductorInvariantWatchdog.Evaluate(observation, NoActive);
        var commits = new List<string>();
        var resolved = ConductorInvariantWatchdog.Evaluate(observation with { ResolveTree = Resolve }, NoActive);

        var breach = Assert.Single(resolved.Raise);
        Assert.Equal(BreachKind, breach.Kind);
        Assert.Equal(Assert.Single(baseline.Raise), breach);
        Assert.Equal(new[] { RunningCommit, MainCommit }, commits);

        string Resolve(string commit)
        {
            commits.Add(commit);
            return commit == RunningCommit ? RunningTree : OtherTree;
        }
    }

    [Theory]
    [InlineData(RunningCommit)]
    [InlineData(MainCommit)]
    public void Evaluate_UnresolvedTree_RaisesBreach(string unresolvedCommit)
    {
        var commits = new List<string>();
        var result = ConductorInvariantWatchdog.Evaluate(Candidate() with { ResolveTree = Resolve }, NoActive);

        Assert.Contains(unresolvedCommit, commits);
        var breach = Assert.Single(result.Raise);
        Assert.Equal(BreachKind, breach.Kind);
        Assert.Equal(MainCommit[..12], breach.Record);

        string? Resolve(string commit)
        {
            commits.Add(commit);
            return commit == unresolvedCommit ? null : RunningTree;
        }
    }

    [Fact]
    public void Evaluate_NoResolver_RaisesBreach()
    {
        var result = ConductorInvariantWatchdog.Evaluate(Candidate(), NoActive);

        var breach = Assert.Single(result.Raise);
        Assert.Equal(BreachKind, breach.Kind);
        Assert.Equal(MainCommit[..12], breach.Record);
    }

    [Fact]
    public void Evaluate_ActiveBreachThenEqualTrees_ClearsBreach()
    {
        var observation = Candidate();
        var raised = ConductorInvariantWatchdog.Evaluate(observation with
        {
            ResolveTree = commit => commit == RunningCommit ? RunningTree : OtherTree,
        }, NoActive);
        Assert.Equal(BreachKind, Assert.Single(raised.Raise).Kind);

        var recovered = ConductorInvariantWatchdog.Evaluate(observation with
        {
            Now = observation.Now.AddMinutes(1),
            ResolveTree = _ => RunningTree,
        }, raised.Active);

        Assert.Empty(recovered.Raise);
        Assert.Equal(new ConductorInvariantBreach(BreachKind, MainCommit[..12], Since, "recovered"),
            Assert.Single(recovered.Clear));
        Assert.Empty(recovered.Active);
    }

    [Theory]
    [InlineData(30, MainCommit, RunningCommit, true)]
    [InlineData(33, "aaaa", RunningCommit, true)]
    [InlineData(33, MainCommit, "bbbb", true)]
    [InlineData(33, " ", RunningCommit, true)]
    [InlineData(33, MainCommit, null, true)]
    [InlineData(33, MainCommit, RunningCommit, false)]
    public void Evaluate_ConditionNotMet_DoesNotInvokeResolver(
        int minutes, string main, string? running, bool hasFailure)
    {
        var observation = Candidate();
        var commits = new List<string>();
        var result = ConductorInvariantWatchdog.Evaluate(observation with
        {
            Now = Since.AddMinutes(minutes),
            MainSha = main,
            Relaunch = observation.Relaunch! with
            {
                RunningBuildCommit = running,
                FailureOutcomeAt = hasFailure ? observation.Relaunch!.FailureOutcomeAt : null,
            },
            ResolveTree = commit => { commits.Add(commit); return RunningTree; },
        }, NoActive);

        Assert.Empty(commits);
        Assert.DoesNotContain(result.Raise, breach => breach.Kind == BreachKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Monitor_RepeatedTicks_ResolvesEachCommitOnce(bool mainUnresolved)
    {
        using var fixture = new Fixture();
        var observation = Candidate();
        var commits = new List<string>();
        var monitor = new ConductorProgramHealthMonitor(fixture.State, () => null, fixture.Writer,
            fixture.Clock, _ => [], fixture.Attention, treeResolver: Resolve);

        fixture.Clock.Now = observation.Now;
        monitor.Evaluate(fixture.Goals, MainCommit, (_, now) => observation with { Now = now });
        fixture.Clock.Now = observation.Now.AddMinutes(1);
        monitor.Evaluate(fixture.Goals, MainCommit, (_, now) => observation with { Now = now });

        Assert.Equal(new[] { RunningCommit, MainCommit }, commits);
        var breaches = fixture.Events("INVARIANT_BREACH");
        if (mainUnresolved)
            Assert.Contains($"kind={BreachKind} record={MainCommit[..12]} ",
                Assert.Single(breaches).GetProperty("detail").GetString());
        else
            Assert.Empty(breaches);

        string? Resolve(string commit)
        {
            commits.Add(commit);
            return mainUnresolved && commit == MainCommit ? null : RunningTree;
        }
    }

    private static ConductorInvariantObservation Candidate() =>
        new(Since.AddMinutes(33), [], null, [],
            Relaunch: new(Since, "goal", null, Since.AddMinutes(2), RunningCommit), MainSha: MainCommit);
}
