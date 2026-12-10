using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum PreTesterDeferredEvidenceExit
{
    PriorOutcomeNotStarted,
    NoTestClassChanged,
    ChangedClassesNotRunnable,
    RefreshUnusableContinues
}

internal static class PreTesterDeferredEvidenceExitNote
{
    public static string FormatSkipped(
        string testsField,
        PreTesterDeferredEvidenceExit exit,
        string? priorOutcome,
        IReadOnlyList<string> notRun)
    {
        var slug = Slug(exit);
        var parsed = DeveloperDeferredTestClassNames.Parse(testsField);
        var reason = exit switch
        {
            PreTesterDeferredEvidenceExit.NoTestClassChanged =>
                " reason=The diff changed no test class, and no resolvable test classes were declared.",
            PreTesterDeferredEvidenceExit.ChangedClassesNotRunnable =>
                " reason=The changed test classes have no configured focused evidence project, and no runnable test classes were declared.",
            _ => ""
        };
        return $"pre-tester-deferred-evidence skipped: exit={slug} " +
            $"prior={priorOutcome ?? "<none>"} parsed={FormatNames(parsed)} not_run={FormatNames(notRun)}{reason}";
    }

    public static string FormatSelected(PreTesterEvidenceEntry entry) =>
        $"pre-tester-deferred-evidence selected: diff={FormatOrigins(entry.DiffSelections)} " +
        $"declared={FormatOrigins(entry.DeclaredSelections)} receipt={entry.ReceiptId}";

    private static string FormatOrigins(IReadOnlyList<string>? names) =>
        names is null ? "<unknown>" : FormatNames(names);

    private static string FormatNames(IEnumerable<string> names) =>
        string.Join(",", names.Distinct(StringComparer.Ordinal).DefaultIfEmpty("<none>"));

    public static string FormatContinuation(string candidateSha, string supersededReceiptId, string freshReceiptId)
    {
        var slug = Slug(PreTesterDeferredEvidenceExit.RefreshUnusableContinues);
        return $"pre-tester-deferred-evidence continued: exit={slug} " +
            PreTesterEvidenceRefreshRule.DescribeContinueAfterUnusableRefresh(candidateSha, supersededReceiptId, freshReceiptId);
    }

    private static string Slug(PreTesterDeferredEvidenceExit exit) => exit switch
    {
        PreTesterDeferredEvidenceExit.PriorOutcomeNotStarted => "prior-outcome-not-started",
        PreTesterDeferredEvidenceExit.NoTestClassChanged => "no-test-class-changed",
        PreTesterDeferredEvidenceExit.ChangedClassesNotRunnable => "changed-classes-not-runnable",
        PreTesterDeferredEvidenceExit.RefreshUnusableContinues => "refresh-unusable-continues",
        _ => throw new InvalidDataException("Unknown pre-Tester deferred-evidence exit.")
    };
}
