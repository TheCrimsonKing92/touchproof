using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum PreTesterDeferredEvidenceExit
{
    PriorOutcomeNotStarted,
    NoTestClassChanged,
    ChangedClassesNotRunnable,
    RefreshUnusableContinues,
    PredictedOverBound,
    RepeatedOverdue
}

internal static class PreTesterDeferredEvidenceExitNote
{
    public static string FormatSkipped(
        string testsField,
        PreTesterDeferredEvidenceExit exit,
        string? priorOutcome,
        IReadOnlyList<string> notRun,
        string? detail = null)
    {
        var slug = Slug(exit);
        var parsed = DeveloperDeferredTestClassNames.Parse(testsField);
        var reason = exit switch
        {
            PreTesterDeferredEvidenceExit.NoTestClassChanged =>
                " reason=The diff changed no test class, and no resolvable test classes were declared.",
            PreTesterDeferredEvidenceExit.ChangedClassesNotRunnable =>
                " reason=The changed test classes have no configured focused evidence project, and no runnable test classes were declared.",
            PreTesterDeferredEvidenceExit.PredictedOverBound =>
                $" reason={RequireDetail(detail)}",
            PreTesterDeferredEvidenceExit.RepeatedOverdue =>
                " reason=Focused evidence for this receipt and branch head was cancelled overdue repeatedly; " +
                $"route=tester-focused-tests full-gate-backstop {RequireDetail(detail)}",
            _ => ""
        };
        return $"pre-tester-deferred-evidence skipped: exit={slug} " +
            $"prior={priorOutcome ?? "<none>"} parsed={FormatNames(parsed)} not_run={FormatNames(notRun)}{reason}";
    }

    private static string RequireDetail(string? detail) =>
        detail ?? throw new InvalidDataException("A pre-Tester serial evidence exit requires numeric detail.");

    internal static string FormatCostUnavailable(string reason)
    {
        var oneLineReason = OneLineText.Flatten(reason, new(CollapseCrLf: false, ReplaceTab: false, ReplaceNel: false));
        return $"pre-tester-deferred-evidence cost-unavailable: route=serial-launch reason={oneLineReason}";
    }

    internal static string FormatParallelLanes(PreTesterSerialEvidenceCostGuard.Decision cost) =>
        FormattableString.Invariant($"pre-tester-deferred-evidence route: route=parallel-lanes {FormatLanePrediction(cost)} serial_predicted_seconds={cost.PredictedSeconds:G} bound_seconds={cost.BoundSeconds:G}");

    internal static string FormatLanePrediction(PreTesterSerialEvidenceCostGuard.Decision cost) =>
        cost.ParallelPlan is { } plan
            ? FormattableString.Invariant($"lanes={plan.LaneCount} slowest_lane_predicted_seconds={plan.SlowestSeconds:G}")
            : $"lane_prediction=unavailable reason={cost.LanePredictionUnavailable}";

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
        PreTesterDeferredEvidenceExit.PredictedOverBound => "predicted-over-bound",
        PreTesterDeferredEvidenceExit.RepeatedOverdue => "repeated-overdue",
        _ => throw new InvalidDataException("Unknown pre-Tester deferred-evidence exit.")
    };
}
