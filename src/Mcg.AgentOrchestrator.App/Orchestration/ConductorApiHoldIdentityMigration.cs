using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorApiHoldIdentityMigration
{
    private readonly ConditionalWeakTable<TaskSpec, LegacyHistory> _legacyHistory = new();

    internal Func<string, string?> ReadEnvironment { get; init; } = Environment.GetEnvironmentVariable;
    internal ClaudeApiHoldFingerprint? Fingerprint { get; init; }

    internal IReadOnlyList<GoalId> Apply(AgentOrchestratorKernel kernel)
    {
        var apiKey = ReadEnvironment(ClaudeCredentialSource.ApiKeyEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(apiKey))
            return [];

        var fingerprint = Fingerprint ?? ClaudeApiHoldFingerprint.ForMachine();
        var replacements = new List<(GoalId GoalId, TaskId TaskId, DateTimeOffset DispatchedAt, string Identity)>();
        foreach (var goal in kernel.Goals)
        foreach (var task in goal.Tasks)
        foreach (var dispatch in GetLegacyDispatches(task))
        {
            var rewritten = ClaudeApiHoldIdentityRewriter.Rewrite(dispatch, apiKey, fingerprint);
            if (!ReferenceEquals(rewritten, dispatch))
                replacements.Add((goal.Id, task.Id, dispatch.DispatchedAt, rewritten.ClaudeApiHoldIdentity!));
        }

        // Finish history reads and fingerprint computation before mutating any goal.
        var changedGoals = new HashSet<GoalId>();
        foreach (var (goalId, taskId, dispatchedAt, identity) in replacements)
        {
            if (kernel.ReplaceDispatchClaudeApiHoldIdentity(goalId, taskId, dispatchedAt, identity))
                changedGoals.Add(goalId);
        }

        return changedGoals.ToArray();
    }

    private TaskDispatchRecord[] GetLegacyDispatches(TaskSpec task)
    {
        if (_legacyHistory.TryGetValue(task, out var scanned) && scanned.Revision == task.DispatchHoldIdentityRevision)
            return scanned.Dispatches;

        // Tick reload can defer history to SQLite. Reuse the candidates while this task's attempts are stable.
        var candidates = task.DispatchHistory.Where(dispatch =>
            dispatch.ClaudeApiHoldIdentity is { Length: 68 } identity &&
            identity.StartsWith("api-", StringComparison.Ordinal)).ToArray();
        _legacyHistory.AddOrUpdate(task, new(task.DispatchHoldIdentityRevision, candidates));
        return candidates;
    }

    private sealed record LegacyHistory(int Revision, TaskDispatchRecord[] Dispatches);
}
