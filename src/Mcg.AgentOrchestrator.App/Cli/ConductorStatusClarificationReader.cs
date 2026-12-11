using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class ConductorStatusClarificationReader
{
    internal sealed record Result(bool Readable,
        IReadOnlyDictionary<string, IReadOnlyList<ConductorStatusClarification>> ByGoal);

    internal static Result Read(OrchestratorWorkspace workspace, AgentOrchestratorKernel kernel)
    {
        if (!File.Exists(Path.Combine(workspace.OrchestratorDirectory, "collaboration-items.db")))
            return new(true, new Dictionary<string, IReadOnlyList<ConductorStatusClarification>>());

        try
        {
            var store = CollaborationItemStore.OpenExisting(workspace.OrchestratorDirectory);
            var items = store.GetAttentionQueueSummaryAsync().GetAwaiter().GetResult()
                .Where(item => SpecClarificationKey.IsSpecClarification(item.CorrelationKey) && item.GoalId is not null &&
                    AttentionHumanWaitQuery.IsLiveAttentionGoal(kernel, new GoalId(item.GoalId)));
            var goals = kernel.Goals.ToDictionary(goal => goal.Id.Value, StringComparer.OrdinalIgnoreCase);
            var byGoal = new Dictionary<string, IReadOnlyList<ConductorStatusClarification>>(StringComparer.OrdinalIgnoreCase);
            var historyByGoal = new Lazy<ILookup<string, string>>(() => store.ListSummariesAsync().GetAwaiter().GetResult()
                .Where(item => item.GoalId is not null && SpecClarificationKey.IsSpecClarification(item.CorrelationKey))
                .ToLookup(item => item.GoalId!, item => item.CorrelationKey!, StringComparer.OrdinalIgnoreCase));
            foreach (var group in items.Where(item => item.GoalId is not null && goals.ContainsKey(item.GoalId))
                .GroupBy(item => item.GoalId!, StringComparer.OrdinalIgnoreCase))
            {
                var goal = goals[group.Key];
                var identityKeys = historyByGoal.Value[goal.Id.Value];
                var hold = AuthorOwnerQuestionHold.TryParse(goal.CurrentHold);
                byGoal[goal.Id.Value] = group.OrderBy(item => item.RaisedAt).Select(item =>
                {
                    var id = AttentionClarificationIdentity.DisplayId(item.CorrelationKey!, identityKeys);
                    var reason = hold?.TargetKind == nameof(OperatorAnswerTargetKind.Clarification) &&
                        string.Equals(hold.TargetId, item.Id, StringComparison.OrdinalIgnoreCase)
                        ? "author-owner-question" : "awaiting-clarification";
                    return new ConductorStatusClarification(id, item.RaisedAt, reason,
                        $"attention answer {goal.Id.Value[..8]} {id} <answer>");
                }).ToArray();
            }
            return new(true, byGoal);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(false, new Dictionary<string, IReadOnlyList<ConductorStatusClarification>>());
        }
    }
}
