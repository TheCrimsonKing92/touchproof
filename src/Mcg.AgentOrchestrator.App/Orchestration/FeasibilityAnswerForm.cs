using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class FeasibilityAnswerForm
{
    internal sealed record Form(string Keyword, string Kind, string? ValueHint = null)
    {
        internal string Display => ValueHint is null ? Keyword : Example($"<{ValueHint}>");

        internal string Example(string value) => ValueHint is null ? Keyword : $"{Keyword}: {value}";
    }

    internal static IReadOnlyList<Form> Forms { get; } = Array.AsReadOnly<Form>(
    [
        new(FeasibilityDisposition.OperatorOwnedAnswer, FeasibilityDisposition.OperatorOwned),
        new(FeasibilityDisposition.ReScope, FeasibilityDisposition.ReScope, "replacement criterion"),
        new(FeasibilityDisposition.ReproducingScenario, FeasibilityDisposition.ReproducingScenario, "worker-accessible scenario")
    ]);

    internal static string Text { get; } = string.Join(" | ", Forms.Select(form => form.Display));

    internal static bool IsFeasibilityClarification(CollaborationItem item) =>
        item.Type == CollaborationItemType.Clarification &&
        string.Equals(GoalRefinementService.ExtractForkKindFromBody(item.Body), AcceptanceCriterionFeasibility.ForkKind,
            StringComparison.OrdinalIgnoreCase);

    internal static CollaborationItem RequireSubmittable(CollaborationItem item, string answer, bool routed)
    {
        if (!routed && IsFeasibilityClarification(item) && !AcceptanceCriterionFeasibility.TryParseDisposition(answer, out _))
            throw new ArgumentException($"Feasibility clarification '{item.Id}' requires one of these answer forms: {Text}", nameof(answer));

        return item;
    }
}
