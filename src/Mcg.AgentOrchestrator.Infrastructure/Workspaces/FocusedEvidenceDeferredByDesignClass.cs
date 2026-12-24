using static Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class FocusedEvidenceDeferredByDesignClass
{
    internal const string Reason = "skipped-by-design";

    internal static bool IsDeferred(string selector, IEnumerable<string> trxPaths,
        Func<FocusedEvidenceTraitExclusionDiscovery?> discovery)
    {
        var token = new FocusedEvidenceFilterToken(selector, selector, FocusedEvidenceTokenKind.Class, selector, selector);
        return FocusedEvidenceAllSkippedSelectionClassifier.Classify([token], trxPaths).Count == 1 &&
            discovery()?.ProveTraitOnEveryTest(selector, "Category", "LocalHostOnly") == true;
    }
}
