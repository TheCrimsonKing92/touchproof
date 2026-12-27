using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class CancelDispatchSupport
{
    internal static (AgentOrchestratorKernel Kernel, Goal Goal, TaskSpec Task) RunningTask(
        DateTimeOffset? startedAt = null, AgentRole role = AgentRole.Developer)
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("operator cancel race", [new TaskSpec(TaskId.New(), "developer", role)]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        var task = goal.Tasks.Single();
        var now = startedAt ?? DateTimeOffset.UtcNow;
        kernel.RecordTaskDispatch(goal.Id, task.Id,
            new TaskDispatchRecord("worker", "worker command", "C:\\goal", now));
        kernel.RecordTaskProcessStarted(goal.Id, task.Id,
            new TaskProcessRecord(4242, "worker command", "C:\\goal", "out.log", "err.log",
                Path.Combine(Path.GetTempPath(), $"missing-cancel-exit-{Guid.NewGuid():N}"), now, null, null));
        return (kernel, goal, task);
    }

    internal static OperatorIntentRecord Intent(Goal goal, TaskSpec task)
    {
        var process = task.LastProcess!;
        var payload = new CancelDispatchOperatorIntentPayload(process.ProcessId, process.StartedAt,
            BackgroundDispatchRunner.BuildDispatchId(goal.Id, task.Id, task.LastDispatch!));
        return new OperatorIntentRecord(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"),
            OperatorIntentVerbs.CancelDispatch, goal.Id.Value, task.Id.Value,
            JsonSerializer.Serialize(payload), [], "operator", "cli", "local-process", DateTimeOffset.UtcNow);
    }
}

internal sealed class CancelDispatchIntentTestStore : IOperatorIntentStore
{
    private readonly List<OperatorIntentRecord> _items = [];
    public bool ThrowOnEnqueue { get; set; }
    public Action? BeforeEnqueue { get; set; }

    public void Add(OperatorIntentRecord intent) => _items.Add(intent);

    public Task<IReadOnlyList<OperatorIntentRecord>> CaptureGoalBatchAsync(string claimOwner,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<OperatorIntentRecord>>(_items
            .Where(item => item.GoalId != OperatorIntentScopes.Workspace &&
                (item.Status == OperatorIntentStatus.Pending ||
                 item.Status == OperatorIntentStatus.Claimed && item.ClaimOwner == claimOwner))
            .OrderBy(item => item.CreatedAt).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray());

    public Task<OperatorIntentRecord?> ClaimNextInBatchAsync(string goalId, string claimOwner,
        IReadOnlySet<string> intentIds, bool pendingOnly = false, string? verb = null,
        CancellationToken cancellationToken = default)
    {
        var intent = _items.Where(item => item.GoalId == goalId && intentIds.Contains(item.Id) &&
                (verb is null || item.Verb == verb) &&
                (item.Status == OperatorIntentStatus.Pending ||
                 !pendingOnly && item.Status == OperatorIntentStatus.Claimed && item.ClaimOwner == claimOwner))
            .OrderBy(item => item.Status == OperatorIntentStatus.Claimed ? 0 : 1)
            .ThenBy(item => item.CreatedAt).ThenBy(item => item.Id, StringComparer.Ordinal).FirstOrDefault();
        if (intent is null) return Task.FromResult<OperatorIntentRecord?>(null);
        var index = _items.FindIndex(item => item.Id == intent.Id);
        _items[index] = intent with { Status = OperatorIntentStatus.Claimed, ClaimOwner = claimOwner,
            ClaimedAt = intent.ClaimedAt ?? DateTimeOffset.UtcNow };
        return Task.FromResult<OperatorIntentRecord?>(_items[index]);
    }

    public Task<OperatorIntentRecord> EnqueueAsync(OperatorIntentRecord intent, CancellationToken cancellationToken = default)
    {
        BeforeEnqueue?.Invoke();
        if (ThrowOnEnqueue) throw new IOException("intent append failed");
        _items.Add(intent);
        return Task.FromResult(intent);
    }

    public Task<OperatorIntentRecord?> ClaimNextAsync(string goalId, string claimOwner, CancellationToken cancellationToken = default)
    {
        var index = _items.FindIndex(item => item.GoalId == goalId && item.Status == OperatorIntentStatus.Pending);
        if (index < 0) return Task.FromResult<OperatorIntentRecord?>(null);
        _items[index] = _items[index] with { Status = OperatorIntentStatus.Claimed, ClaimOwner = claimOwner };
        return Task.FromResult<OperatorIntentRecord?>(_items[index]);
    }

    public Task<OperatorIntentRecord?> ClaimNextPendingAsync(string goalId, string claimOwner, CancellationToken cancellationToken = default) =>
        ClaimNextAsync(goalId, claimOwner, cancellationToken);

    public Task<OperatorIntentRecord?> ClaimNextByVerbAsync(string goalId, string verb, string claimOwner, CancellationToken cancellationToken = default) =>
        Task.FromResult<OperatorIntentRecord?>(null);

    public Task CompleteAsync(string intentId, string claimOwner, OperatorIntentStatus status, string outcome,
        DateTimeOffset completedAt, CancellationToken cancellationToken = default)
    {
        var index = _items.FindIndex(item => item.Id == intentId);
        _items[index] = _items[index] with { Status = status, Outcome = outcome, CompletedAt = completedAt };
        return Task.CompletedTask;
    }

    public Task<OperatorIntentRecord?> GetAsync(string intentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<OperatorIntentRecord?>(_items.FirstOrDefault(item => item.Id == intentId));

    public Task<IReadOnlyList<OperatorIntentRecord>> ListForGoalAsync(string goalId, int limit = 20,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<OperatorIntentRecord>>(_items.Where(item => item.GoalId == goalId).Take(limit).ToArray());

    public Task<IReadOnlyList<string>> ListActionableGoalIdsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>(_items.Where(item => item.Status is OperatorIntentStatus.Pending or OperatorIntentStatus.Claimed)
            .Select(item => item.GoalId).Distinct().ToArray());

    public Task<IReadOnlyDictionary<string, ActionableOperatorIntentSummary>> ListActionableSummariesAsync(
        IReadOnlyCollection<string> goalIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, ActionableOperatorIntentSummary>>(
            new Dictionary<string, ActionableOperatorIntentSummary>());

    public void AcknowledgeWake(string intentId) { }
}
