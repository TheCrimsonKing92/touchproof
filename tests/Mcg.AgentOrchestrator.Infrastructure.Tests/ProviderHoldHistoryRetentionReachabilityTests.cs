using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: private kernels and in-memory repository. The weak probes track only this fixture.
public sealed class ProviderHoldHistoryRetentionReachabilityTests
{
    private const int GoalCount = 500;
    private const int MinimumOutputBytes = 20 * 1024;
    private const string Provider = "Anthropic";
    private const string Model = "fixture-model";
    internal static readonly DateTimeOffset Start = new(2026, 11, 12, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ReplaceReleases500SourceGraphsWhileKeepingTheirSchedules()
    {
        var history = new ProviderHoldHistory();
        var repository = new SeedRepository(GoalCount);
        var expected = SeedThroughReplace(history, repository);

        Assert.Equal(GoalCount, history.Retained.Count);
        AssertReleased(repository);
        Assert.Equal(expected, ReadSchedules(history.Scope([]), repository.GoalIds));
        GC.KeepAlive(repository);
        GC.KeepAlive(history);
    }

    [Fact]
    public void StartupReleases500CanonicalSourceGraphsWhileKeepingTheirSchedules()
    {
        var kernel = new AgentOrchestratorKernel();
        var repository = new SeedRepository(GoalCount);
        var expected = SeedThroughStartup(kernel, repository);

        Assert.Equal(GoalCount, kernel.ProviderHoldHistory.Retained.Count);
        AssertReleased(repository);
        Assert.Equal(expected, ReadSchedules(kernel.ProviderHoldHistory.Scope([]), repository.GoalIds));
        GC.KeepAlive(repository);
        GC.KeepAlive(kernel);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ProviderBudgetHoldSchedule[] SeedThroughReplace(ProviderHoldHistory history, SeedRepository repository)
    {
        var goals = repository.LoadGoalsAsync(repository.GoalIds).GetAwaiter().GetResult().Goals;
        history.Replace(goals);
        return repository.LoadedSchedules;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ProviderBudgetHoldSchedule[] SeedThroughStartup(AgentOrchestratorKernel kernel, SeedRepository repository)
    {
        var lines = new List<string>();
        var result = ProviderHoldHistoryStartupSeed.Apply(kernel, repository, lines.Add);
        Assert.True(result is not null, string.Join(Environment.NewLine, lines));
        return repository.LoadedSchedules;
    }

    private static ProviderBudgetHoldSchedule[] ReadSchedules(IReadOnlyCollection<Goal> goals, IReadOnlyCollection<GoalId> ids)
    {
        var index = ProviderHoldSeedIndex.Evaluate([], [], goals, ids.Select(id => id.Value).ToHashSet(StringComparer.Ordinal));
        Assert.Equal(ids.Count, index.Evaluations.Count);
        return index.Evaluations.Values.Select(evaluation => Assert.IsType<ProviderBudgetHoldSchedule>(evaluation.Schedule))
            .OrderBy(schedule => schedule.Hold.BindingKey, StringComparer.Ordinal).ToArray();
    }

    private static void AssertReleased(SeedRepository repository)
    {
        Assert.Equal(GoalCount, repository.LoadedGraphs.Count);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var liveGoals = repository.LoadedGraphs.Count(graph => graph.Goal.IsAlive);
        var liveTasks = repository.LoadedGraphs.Count(graph => graph.Task.IsAlive);
        var liveDispatches = repository.LoadedGraphs.Count(graph => graph.Dispatch.IsAlive);
        var liveVerifications = repository.LoadedGraphs.Count(graph => graph.Verification.IsAlive);
        // The unchanged test at base 75b4814ea should report 500 live objects of each type.
        Assert.True(liveGoals == 0 && liveTasks == 0 && liveDispatches == 0 && liveVerifications == 0,
            $"After collection, {liveGoals}/{GoalCount} goals, {liveTasks}/{GoalCount} tasks, " +
            $"{liveDispatches}/{GoalCount} dispatches and {liveVerifications}/{GoalCount} verifications are still alive.");
    }

    internal sealed record SourceGraph(WeakReference Goal, WeakReference Task, WeakReference Dispatch, WeakReference Verification);

    internal sealed class SeedRepository(int goalCount) : IOrchestratorStateRepository
    {
        internal GoalId[] GoalIds { get; } = Enumerable.Range(0, goalCount).Select(index => new GoalId($"{index:x32}")).ToArray();
        internal List<SourceGraph> LoadedGraphs { get; } = [];
        internal ProviderBudgetHoldSchedule[] LoadedSchedules { get; private set; } = [];

        public Task<IReadOnlyList<ModelFitHistoryRow>> ListModelFitHistoryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ModelFitHistoryRow>>(GoalIds.Select(id =>
                new ModelFitHistoryRow(id.Value, id.Value, AgentRole.Tester, Provider, Model, null, null,
                    WorkTaskStatus.Failed, ModelFitHistory.Unknown, Start.AddMinutes(1),
                    TaskOutcomeRules.ProviderBudgetExhausted.Token, TaskOutcomeClass.Environmental)).ToArray());

        public Task<AgentOrchestratorKernel> LoadGoalsAsync(IReadOnlyCollection<GoalId> goalIds,
            CancellationToken cancellationToken = default)
        {
            var loaded = new AgentOrchestratorKernel();
            foreach (var id in goalIds)
            {
                var task = new TaskSpec(new TaskId(id.Value), "Verify fixture", AgentRole.Tester);
                var goal = loaded.CreateGoal(id, "Finished provider hold source", [task]);
                // Each source has a distinct binding, so startup pruning needs all 500 goals.
                task.RecordDispatch(new("claude-cli", "fixture", @"C:\fixture", Start,
                    ProviderName: Provider, ModelName: Model, ClaudeCredentialSourceDirectory: $@"C:\fixture\{id.Value}"));
                var stdout = id.Value + "\n" + string.Concat(Enumerable.Repeat(new string('x', 80) + "\n", 256));
                task.RecordVerification(new("fixture", @"C:\fixture", 1, stdout, "Provider budget exhausted.",
                    Start.AddMinutes(1), ProviderFailureKind: ProviderFailureKind.BudgetExhausted, DispatchStartedAt: Start));
                task.SetStatus(WorkTaskStatus.Failed);
                goal.SetStatus(GoalStatus.Failed);
                var verification = task.VerificationHistory.Single();
                var fullOutput = Assert.IsType<string>(verification.AuthoritativeStandardOutput);
                Assert.True(fullOutput.Length >= MinimumOutputBytes,
                    $"Expected at least {MinimumOutputBytes} bytes of ASCII fixture output, got {fullOutput.Length}.");
                LoadedGraphs.Add(new(new(goal), new(task), new(task.DispatchHistory.Single()), new(verification)));
            }

            LoadedSchedules = ReadSchedules(loaded.Goals, goalIds);
            return Task.FromResult(loaded);
        }

        public Task<AgentOrchestratorKernel> LoadAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SaveAsync(AgentOrchestratorKernel kernel, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<GoalId>> ListGoalIdsWithCompletedHumanInputAsync(IReadOnlyCollection<GoalId> goalIds,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ModelFitBestFit?> QueryBestFitForRoleAsync(AgentRole role, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
