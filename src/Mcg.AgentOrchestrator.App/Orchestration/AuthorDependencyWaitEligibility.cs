using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AuthorDependencyWaitEligibility
{
    internal static string FormatDependencyHeldLine(string label, string holdReason, AgentOrchestratorKernel kernel,
        bool authorEnabled, DateTimeOffset now)
    {
        var eligible = IsEligible(holdReason, kernel.Goals, kernel.HumanInputRequests, authorEnabled, now);
        var field = eligible ? " author-eligible=true" : string.Empty;
        return $"GOAL goal={label} result=held{field} reason={ConductorBatchLoop.SanitizeReason(holdReason)}";
    }

    internal static bool IsEligible(string holdText, IEnumerable<Goal> goals,
        IEnumerable<HumanInputRequest> requests, bool authorEnabled, DateTimeOffset now)
    {
        const string prefix = "dependency escalated: ";
        if (!authorEnabled || holdText.Length != prefix.Length + 8 ||
            !holdText.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        var reference = holdText[prefix.Length..];
        if (!reference.All(Uri.IsHexDigit))
            return false;

        var matches = goals.Where(goal => goal.Id.Value.StartsWith(reference, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (matches.Length != 1)
            return false;

        var dependency = matches[0];
        var foundOpen = false;
        foreach (var request in requests)
        {
            if (request.GoalId != dependency.Id || request.IsCompleted || request.AuthoritativeAnswer is not null)
                continue;

            if (!ConductorAuthorItems.IsAuthorOfferedHumanInput(request, dependency)
                || request.RequestedAt == default || request.RequestedAt > now
                || now - request.RequestedAt >= AuthorWaitEligibility.AuthorDecisionWindow)
                return false;

            foundOpen = true;
        }
        return foundOpen;
    }
}
