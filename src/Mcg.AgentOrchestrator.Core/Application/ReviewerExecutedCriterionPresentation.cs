namespace Mcg.AgentOrchestrator.Core;

// Presentation only: the typed evidence obligations keep their execution authority.
internal static class ReviewerExecutedCriterionPresentation
{
    internal static bool ShowAsGateOwned(AgentRole role, string criterion, IReadOnlyList<string> operatorOwned)
    {
        if (operatorOwned.Contains(criterion, StringComparer.OrdinalIgnoreCase)) return false;
        if (role != AgentRole.Reviewer) return true;
        return BriefOwnerSentence.Inspect(criterion, requireFinal: false).ExecutorResult != "reviewer";
    }
}
