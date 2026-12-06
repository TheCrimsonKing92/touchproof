using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliPlannerEvidenceQueryCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static void Execute(IReadOnlyList<string> args, IOrchestratorStateQueries stateQueries)
    {
        CliCommandHelp.ThrowIfInvalidFlags(args);
        if (args.Count != 2 || string.IsNullOrWhiteSpace(args[1]) || args[1].StartsWith('-'))
            throw new ArgumentException(CliCommandHelp.PlannerEvidenceUsage);

        var goal = CliTaskQueryCommand.ResolveGoalByPrefix(stateQueries, args[1]);
        var kernel = stateQueries.LoadGoalsAsync([goal.Id]).GetAwaiter().GetResult();
        var obligations = kernel.GetGoal(goal.Id).GateTestObligations
            .Where(item => item.PlannerEvidence is not null)
            .Select(item => (Payload: item.PlannerEvidence!, Id: item.PlannerIdentity?.StableId ?? item.Id, Kind: "obligation"));
        var requests = kernel.HumanInputRequests
            .Where(item => item.GoalId == goal.Id && item.PlannerEvidence is not null)
            .Select(item => (Payload: item.PlannerEvidence!, Id: item.PlannerIdentity?.StableId ?? item.Id.Value, Kind: "request"));
        var evidence = obligations.Concat(requests)
            .OrderBy(item => item.Payload.CriterionIndex)
            .ThenBy(item => item.Payload.EvidenceKey, StringComparer.Ordinal)
            .ToArray();
        if (evidence.Length == 0)
        {
            Console.WriteLine("Planner evidence: none.");
            return;
        }

        foreach (var (payload, id, kind) in evidence)
        {
            var reference = payload.StoreReference;
            var json = JsonSerializer.Serialize(new
            {
                stable_id = id,
                record = kind,
                criterion_index = payload.CriterionIndex,
                evidence_key = payload.EvidenceKey,
                availability = payload.Availability,
                needed = payload.Needed,
                reason = payload.Reason,
                store_ref = reference is null ? null : $"{reference.Kind}:{reference.Locator}" +
                    (reference.Selector is null ? string.Empty : $"#{reference.Selector}"),
                store = payload.Store,
                tests = payload.Selectors is { Count: > 0 } ? payload.Selectors : null,
                repository = payload.Repository,
                owner = payload.Owner
            }, JsonOptions);
            Console.WriteLine($"PLANNER_EVIDENCE_REQUEST: {json}");
        }
    }
}
