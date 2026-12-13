namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class OutOfScopePathBriefSettlement
{
    internal const string ForkKind = nameof(BriefGapKind.OutOfScopePath);

    internal static bool TrySettle(string? forkKind, string? question, string? objective,
        out OwnedBriefOwnershipSettlement.Settlement settlement)
    {
        settlement = null!;
        if (!string.Equals(forkKind?.Trim(), ForkKind, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(objective))
            return false;

        var brief = BriefScopeReferenceClassifier.ReadBrief(objective);
        if (BriefScopeReferenceClassifier.ReadQuestionPath(question, BriefGapCheck.ScopeQuestion, brief) is not { } path)
            return false;

        var explanation = BriefScopeReferenceClassifier.Classify(brief, path) switch
        {
            BriefScopeReference.DirectoryHoldingScopeEntry => "The referenced directory contains declared Scope entries.",
            BriefScopeReference.ReadOnlyReference => "The brief cites this path as a read-only reference.",
            _ => null
        };
        if (explanation is null)
            return false;

        var citation = BriefScopeReferenceClassifier.LinesMentioning(brief, path).FirstOrDefault(line =>
            line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length >= 5);
        if (citation is null)
            return false;

        settlement = new($"No Scope change is needed. {explanation}\n\n{citation}", [citation]);
        return true;
    }
}
