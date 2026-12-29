using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class TerminalGoalSweepGoalEventsTests : CliCommandTestBase
{
    [Xunit.Fact]
    public async Task FailedEventAppendWarnsWithoutUndoingTerminalTaskClosure()
    {
        var root = CreateTempDirectory();
        var workspace = CreateRefinedWorkspace(root);
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Stale work", AgentRole.Developer);
        var goal = kernel.CreateGoal("Superseded stale work", [task]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        kernel = WithGoalStatus(kernel, goal.Id, GoalStatus.Superseded);
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        await repository.SaveAsync(kernel);
        var eventsPath = Path.Combine(workspace.GoalLifecycleEventsDirectory, $"{goal.Id.Value}.jsonl");
        using var blocked = File.Open(eventsPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var providers = new InMemoryModelProviderRegistry([]);
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = goal;

        var output = CaptureConsoleError(() => CaptureConsole(() => CliPersistentStateRunner.ExecuteCommand(
            ["conduct", "--loop", "--max-iterations", "0"],
            repository, workspace, ref agents, providers, ref profiles, ref currentGoal)));
        var persisted = (await repository.LoadGoalAsync(goal.Id))!;

        Xunit.Assert.Equal(GoalStatus.Superseded, persisted.Status);
        Xunit.Assert.Equal(WorkTaskStatus.Cancelled, persisted.Tasks.Single().Status);
        Xunit.Assert.Contains("Goal timeline delivery pending for", output, StringComparison.Ordinal);
        Xunit.Assert.Contains(Path.GetFileName(workspace.SqliteStatePath), output, StringComparison.Ordinal);
        Xunit.Assert.Contains(goal.Id.Value, output, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public async Task StartupSweepPersistsFailedGoalReopenDecisionToGoalJsonl()
    {
        var root = CreateAcceptanceRepository();
        var workspace = CreateRefinedWorkspace(root);
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Stale assigned work", AgentRole.Developer);
        var goal = kernel.CreateGoal("Failed stale task", [task]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        kernel = WithGoalStatus(kernel, goal.Id, GoalStatus.Failed);
        CommitGoalWork(root, goal.Id, "src/failed-goal-work.txt", "unmerged goal work");
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        await repository.SaveAsync(kernel);
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var providers = new InMemoryModelProviderRegistry([]);
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = goal;

        CaptureConsole(() => CliPersistentStateRunner.ExecuteCommand(
            ["conduct", goal.Id.Value[..8], "--loop", "--max-iterations", "1"],
            repository, workspace, ref agents, providers, ref profiles, ref currentGoal));

        var persisted = (await repository.LoadAsync()).GetGoal(goal.Id);
        Xunit.Assert.Equal(GoalStatus.Active, persisted.Status);
        var eventsPath = Path.Combine(workspace.GoalLifecycleEventsDirectory, $"{goal.Id.Value}.jsonl");
        Xunit.Assert.True(File.Exists(eventsPath));
        var events = File.ReadAllLines(eventsPath).Select(line => JsonDocument.Parse(line)).ToArray();
        try
        {
            Xunit.Assert.Contains(events, evt =>
                evt.RootElement.GetProperty("eventType").GetString() == "GoalLifecycleDecision" &&
                evt.RootElement.TryGetProperty("message", out var message) &&
                message.GetString()!.Contains("reopened terminal goal", StringComparison.Ordinal));
        }
        finally
        {
            foreach (var evt in events) evt.Dispose();
        }
    }

    [Xunit.Fact]
    public async Task StartupSweepPersistsTerminalTaskClosureEventsToGoalJsonl()
    {
        var root = CreateTempDirectory();
        var workspace = CreateRefinedWorkspace(root);
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Stale work", AgentRole.Developer);
        var failedTask = new TaskSpec(TaskId.New(), "Earlier failed work", AgentRole.Tester);
        var goal = kernel.CreateGoal("Superseded stale task", [task, failedTask]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        kernel.ReportTaskProgress(goal.Id, failedTask.Id, WorkTaskStatus.Failed, "Earlier failure");
        kernel = WithGoalStatus(kernel, goal.Id, GoalStatus.Superseded);
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        await repository.SaveAsync(kernel);
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var providers = new InMemoryModelProviderRegistry([]);
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = goal;

        var output = CaptureConsole(() => CliPersistentStateRunner.ExecuteCommand(
            ["conduct", "--loop", "--max-iterations", "1"],
            repository, workspace, ref agents, providers, ref profiles, ref currentGoal));
        Xunit.Assert.DoesNotContain("blocked by stale dispatch recovery", output, StringComparison.Ordinal);

        var eventsPath = Path.Combine(workspace.GoalLifecycleEventsDirectory, $"{goal.Id.Value}.jsonl");
        Xunit.Assert.True(File.Exists(eventsPath));
        var events = File.ReadAllLines(eventsPath).Select(line => JsonDocument.Parse(line)).ToArray();
        try
        {
            Xunit.Assert.Contains(events, evt =>
                evt.RootElement.GetProperty("eventType").GetString() == "GoalLifecycleDecision" &&
                evt.RootElement.TryGetProperty("message", out var message) &&
                message.GetString()!.Contains("Superseded", StringComparison.Ordinal));
            Xunit.Assert.Contains(events, evt =>
                evt.RootElement.TryGetProperty("progressKind", out var kind) && kind.GetString() == "TaskCancelled" &&
                evt.RootElement.GetProperty("taskId").GetString() == task.Id.Value);
            Xunit.Assert.Contains(events, evt =>
                evt.RootElement.TryGetProperty("progressKind", out var kind) && kind.GetString() == "TaskCancelled" &&
                evt.RootElement.GetProperty("taskId").GetString() == failedTask.Id.Value);
        }
        finally
        {
            foreach (var evt in events) evt.Dispose();
        }
    }
}
