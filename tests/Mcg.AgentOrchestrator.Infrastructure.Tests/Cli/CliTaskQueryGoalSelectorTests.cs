using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class CliTaskQueryGoalSelectorTests : CliTaskQueryTestSupport, IDisposable
{
    private readonly string _root = CreateTempDirectory();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitGoalSelectsOlderTasksAndPreservesFilters(bool named)
    {
        var repository = CreateRepository();
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        var baseline = ExecuteReadOnly(repository, workspace, "tasks");
        Assert.Contains("Goal abc20000", baseline);
        Assert.DoesNotContain("Goal abc10000", baseline);
        Assert.Contains("Goal abc20000", ExecuteReadOnly(repository, workspace, "tasks", "role", "Tester"));

        string[] target = named ? ["tasks", "--goal", "abc10000"] : ["tasks", "abc10000"];
        var selected = ExecuteReadOnly(repository, workspace, target);
        Assert.Contains("Goal abc10000", selected);
        Assert.DoesNotContain("Goal abc20000", selected);
        Assert.Contains("Tasks matched: 2", selected);
        Assert.Contains("1. develop1 [Pending] Developer", selected);
        Assert.Contains("2. planning [Pending] Planner", selected);

        var filtered = ExecuteReadOnly(repository, workspace, [.. target, "role", "Planner", "status", "Pending"]);
        Assert.Contains("Goal abc10000", filtered);
        Assert.Contains("Tasks matched: 1", filtered);
        Assert.Contains("2. planning [Pending] Planner", filtered);
        Assert.DoesNotContain("Developer", filtered);
        Assert.Equal(0, repository.MutationAttempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnknownAndAmbiguousPrefixesReportDistinctErrors(bool named)
    {
        var repository = CreateRepository();
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        string[] Args(string prefix) => named ? ["tasks", "--goal", prefix] : ["tasks", prefix];
        var missing = Assert.Throws<KeyNotFoundException>(() => ExecuteReadOnly(repository, workspace, Args("deadbeef")));
        Assert.Equal("Goal 'deadbeef' was not found.", missing.Message);
        var ambiguous = Assert.Throws<InvalidOperationException>(() => ExecuteReadOnly(repository, workspace, Args("abc")));
        Assert.Equal("Goal prefix 'abc' is ambiguous.", ambiguous.Message);
    }

    [Theory]
    [InlineData("tasks", "--goal", "abc10000", "--goal", "abc20000")]
    [InlineData("tasks", "abc10000", "--goal", "abc20000")]
    [InlineData("tasks", "--goal", "abc10000", "abc20000")]
    public void CompetingSelectorsFail(params string[] args)
    {
        var repository = CreateRepository();
        var error = Assert.Throws<ArgumentException>(
            () => ExecuteReadOnly(repository, OrchestratorWorkspace.ForDirectory(_root), args));
        Assert.StartsWith("Usage: tasks ", error.Message);
        Assert.Equal(0, repository.LoadGoalsCount);
    }

    private static ProbeStateRepository CreateRepository()
    {
        var clock = new FixtureClock();
        var kernel = new AgentOrchestratorKernel(clock);
        kernel.CreateGoal(new GoalId("abc10000aaaaaaaaaaaaaaaaaaaaaaaa"), "Older goal",
        [
            new TaskSpec(new TaskId("develop1aaaaaaaaaaaaaaaaaaaaaaaa"), "Develop", AgentRole.Developer),
            new TaskSpec(new TaskId("planningbbbbbbbbbbbbbbbbbbbbbbbb"), "Plan", AgentRole.Planner)
        ]);
        clock.UtcNow = clock.UtcNow.AddDays(1);
        kernel.CreateGoal(new GoalId("abc20000bbbbbbbbbbbbbbbbbbbbbbbb"), "Newest goal",
            [new TaskSpec(new TaskId("testing1cccccccccccccccccccccccc"), "Test", AgentRole.Tester)]);
        return new ProbeStateRepository(kernel) { ThrowOnOutbox = true };
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class FixtureClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }
}
