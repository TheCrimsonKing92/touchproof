namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class FinishedAttemptSummaryReader
{
    internal sealed record AttemptView(string AttemptId, IReadOnlyDictionary<string, TrxEntry> Trx);

    internal sealed record TrxEntry(
        IReadOnlyDictionary<string, string> Counters,
        IReadOnlyList<FailingTest> FailingTests,
        IReadOnlyDictionary<string, double> ExecutedSecondsByClass,
        double UnattributedSeconds,
        bool DurationsComplete,
        IReadOnlyList<string?>? FatalTestIdentities = null,
        IReadOnlyList<string>? SkippedOnlyClasses = null);

    internal sealed record FailingTest(string? Name, string? FailureMessage, string? TopStackFrame);

    internal static AttemptView? TryRead(string goalDirectory, string attemptId)
    {
        if (string.IsNullOrWhiteSpace(attemptId) || attemptId.IndexOfAny(['/', '\\']) >= 0 ||
            attemptId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || attemptId is "." or "..")
            return null;

        try
        {
            return FinishedAttemptEvidenceSummary.ReadValidatedView(Path.GetFullPath(goalDirectory), attemptId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
