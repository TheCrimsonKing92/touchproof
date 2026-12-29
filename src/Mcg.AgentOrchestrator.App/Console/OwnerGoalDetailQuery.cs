using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.App.Orchestration;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed class OwnerGoalDetailQuery(IOrchestratorStateQueries state, IGoalEventTail tail,
    Func<OwnerConsoleGateProgress?>? gate = null, OwnerGoalChangeSummaryQuery? summary = null,
    OwnerConsoleEvidenceAttemptProgressReader? evidence = null,
    Func<string, IReadOnlyList<CostGoalOutcomeAttentionView.Row>>? outcomes = null,
    string? orchestratorDirectory = null, string? repositoryDirectory = null, string? integrationBranch = null)
{
    internal const int SummaryMemoCapacity = 4;
    private sealed record Identity(string UpdatedAt, string GoalRevision, string MainRevision);
    private sealed record Entry(string Id, Identity Version, OwnerGoalChangeSummary Summary);
    private readonly List<Entry> _recent = [];
    private readonly Dictionary<string, GoalGate> _active = new(StringComparer.Ordinal);
    private sealed class GoalGate
    {
        internal readonly SemaphoreSlim Ready = new(1, 1);
        internal int Users;
    }

    private readonly OwnerGoalChangeSummaryQuery _summary = summary ?? new();
    private readonly Func<string, IReadOnlyList<CostGoalOutcomeAttentionView.Row>> _outcomes =
        outcomes ?? (orchestratorDirectory is { } directory
            ? id => CostGoalOutcomeAttentionView.Read([id], directory)
            : _ => []);

    internal async Task<OwnerGoalChangeSummary?> LoadSummaryAsync(string goalId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(repositoryDirectory) || string.IsNullOrWhiteSpace(integrationBranch))
            return await ReadSummaryAsync(goalId, token);

        GoalGate gateForGoal;
        lock (_active)
        {
            if (!_active.TryGetValue(goalId, out var existing))
                _active.Add(goalId, existing = new());
            gateForGoal = existing;
            gateForGoal.Users++;
        }
        try
        {
            await gateForGoal.Ready.WaitAsync(token);
            try { return await ValidateSummaryAsync(goalId, token); }
            finally { gateForGoal.Ready.Release(); }
        }
        finally
        {
            lock (_active)
            {
                if (--gateForGoal.Users == 0)
                {
                    _active.Remove(goalId);
                    gateForGoal.Ready.Dispose();
                }
            }
        }
    }

    private async Task<OwnerGoalChangeSummary?> ValidateSummaryAsync(string goalId, CancellationToken token)
    {
        var before = await ReadIdentityAsync(goalId, token);
        lock (_recent)
        {
            token.ThrowIfCancellationRequested();
            var prior = _recent.Find(entry => entry.Id == goalId);
            if (prior is not null)
            {
                _recent.Remove(prior);
                if (prior.Version == before)
                {
                    _recent.Add(prior);
                    return prior.Summary;
                }
            }
        }

        var loaded = await ReadSummaryAsync(goalId, token);
        token.ThrowIfCancellationRequested();
        if (loaded is null || before is null) return loaded;
        var after = await ReadIdentityAsync(goalId, token);
        token.ThrowIfCancellationRequested();
        if (after != before) return loaded.AsStale();
        lock (_recent)
        {
            if (_recent.Count == SummaryMemoCapacity) _recent.RemoveAt(0);
            _recent.Add(new(goalId, before, loaded));
        }
        return loaded;
    }

    private async Task<Identity?> ReadIdentityAsync(string goalId, CancellationToken token)
    {
        try
        {
            var rows = await state.ListGoalMetadataAsync(token);
            var updated = rows.FirstOrDefault(row => row.Id == goalId)?.UpdatedAt;
            if (string.IsNullOrWhiteSpace(updated)) return null;
            var revision = OwnerConsoleCandidateRevision.Read(repositoryDirectory!, new GoalId(goalId));
            if (revision is null || !GitRefFileResolver.TryResolve(repositoryDirectory!,
                $"refs/heads/{integrationBranch}", out var main)) return null;
            return new(updated, revision, main);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Metadata is an optimization. The full goal read remains authoritative.
            return null;
        }
    }

    private async Task<OwnerGoalChangeSummary?> ReadSummaryAsync(string goalId, CancellationToken token)
    {
        var selected = await state.LoadGoalsAsync([new GoalId(goalId)], token);
        var goal = selected.Goals.SingleOrDefault(item => item.Id.Value == goalId);
        return goal is null ? null : await _summary.LoadAsync(goal, token);
    }

    internal Task<string?> ResolveGoalIdAsync(string idOrPrefix, OwnerConsoleCapturedOutput output,
        CancellationToken cancellationToken) =>
        OwnerConsoleGoalDetail.ResolveAsync(state, idOrPrefix, output, cancellationToken);

    internal async Task<OwnerGoalDetailSnapshot?> LoadAsync(string goalId, CancellationToken cancellationToken)
    {
        var kernel = await state.LoadGoalsAsync([new GoalId(goalId)], cancellationToken);
        var goal = kernel.Goals.SingleOrDefault(goal => goal.Id.Value == goalId);
        if (goal is null) return null;
        int? position = null;
        if (goal.Status == GoalStatus.Verified && goal.CurrentHold is null)
        {
            var queued = await state.ListAcceptanceQueueFactsAsync(cancellationToken);
            var ordered = queued.OrderByDescending(item => item.Priority).ThenBy(item => item.VerifiedAt)
                .ThenBy(item => item.CreatedAt).ThenBy(item => item.GoalId, StringComparer.Ordinal).ToList();
            var index = ordered.FindIndex(item => item.GoalId == goalId);
            if (index >= 0) position = index + 1;
        }
        var roles = goal.Tasks.ToDictionary(task => task.Id.Value, task => task.RequiredRole);
        var events = tail.ReadLast(goalId, 100)
            .Select(line => OwnerGoalLifecycleEvent.TryParse(line, goalId, out var item) ? item : null)
            .Where(item => item is not null).Select(item => OwnerGoalLifecycleEvent.WithRole(item!, roles)).ToArray();
        return Observe(new OwnerGoalDetailSnapshot(goal, position, events,
            Changes: await _summary.LoadAsync(goal, cancellationToken),
            Outcomes: _outcomes(goal.Id.Value).ToArray()), gate?.Invoke());
    }

    internal OwnerGoalDetailSnapshot Observe(OwnerGoalDetailSnapshot detail, OwnerConsoleGateProgress? observed) =>
        detail.WithGate(observed) with { Evidence = evidence?.Read(detail.Goal.Id.Value, observed) };
}
