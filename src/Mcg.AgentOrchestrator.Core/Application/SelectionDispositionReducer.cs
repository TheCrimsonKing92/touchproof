namespace Mcg.AgentOrchestrator.Core;

public static class SelectionDispositionReducer
{
    // First matching guard wins. Keep the order aligned with M9.
    public static SelectionDisposition Reduce(SelectionDispositionEvidence? evidence)
    {
        if (evidence is null || string.IsNullOrWhiteSpace(evidence.PlannedSelector)
            || evidence.ExpectedIdentities is not { } expected
            || evidence.DiscoveredIdentities is not { } discovered
            || evidence.ExecutedIdentities is not { } executed
            || evidence.FailingIdentities is not { } failing
            || evidence.SkippedIdentities is not { } skipped)
        {
            return SelectionDisposition.AmbiguousOrMissingResults;
        }

        bool hasUnexecutedOrSkippedMembers = failing.IsEmpty
            && (!skipped.IsEmpty || !discovered.IsSubsetOf(executed));
        if (evidence.HasCompilerOrBuildDiagnostic && !hasUnexecutedOrSkippedMembers)
        {
            return SelectionDisposition.CompilerDiagnostic;
        }

        if (evidence.HasInfrastructureFailure)
        {
            return SelectionDisposition.InfrastructureFailure;
        }

        if (failing.Overlaps(executed))
        {
            return SelectionDisposition.ExecutedFailure;
        }

        if (discovered.IsEmpty && executed.IsEmpty && failing.IsEmpty && skipped.IsEmpty)
        {
            return SelectionDisposition.ZeroMatch;
        }

        if (!failing.IsEmpty || expected.IsEmpty || (!executed.IsEmpty && !evidence.ResultFilesPresent)
            || expected.Any(identity => !executed.Contains(identity) && !skipped.Contains(identity)))
        {
            return SelectionDisposition.AmbiguousOrMissingResults;
        }

        if (evidence.IsGateOnlyExecution)
        {
            return SelectionDisposition.GateOnlyExecution;
        }

        // Coverage above proves that every remaining unexecuted obligation is skipped.
        bool allExecuted = expected.IsSubsetOf(executed);
        if (evidence.IsAllSkipped && !allExecuted)
        {
            return SelectionDisposition.ProvenStaticSkip;
        }

        return allExecuted
            ? SelectionDisposition.ExecutedPass
            : SelectionDisposition.AmbiguousOrMissingResults;
    }
}
