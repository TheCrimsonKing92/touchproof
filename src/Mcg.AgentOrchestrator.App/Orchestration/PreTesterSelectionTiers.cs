using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Tier membership follows the class across project-label normalization. The augmented
// request remains authoritative for ordering and the project used for execution.
internal sealed record PreTesterSelectionTiers(
    IReadOnlySet<string> Bound, IReadOnlySet<string> Blanket)
{
    internal sealed record Deferred(FindingEvidenceSelection Selection, string Reason);

    internal IEnumerable<FindingEvidenceSelection> BlanketOnly(
        IEnumerable<FindingEvidenceSelection> full, IEnumerable<FindingEvidenceSelection> declared)
    {
        var required = declared.Select(item => item.TestClass).ToHashSet(StringComparer.Ordinal);
        return full.Where(item => Blanket.Contains(item.TestClass) &&
            !Bound.Contains(item.TestClass) && !required.Contains(item.TestClass));
    }
}
