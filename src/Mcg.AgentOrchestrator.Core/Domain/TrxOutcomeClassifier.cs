namespace Mcg.AgentOrchestrator.Core;

internal static class TrxOutcomeClassifier
{
    internal static bool IsFatal(string? outcome)
    {
        var value = outcome?.Trim();
        return string.Equals(value, "Failed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "Error", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "Timeout", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "Aborted", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "NotRunnable", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsPassed(string? outcome) =>
        string.Equals(outcome?.Trim(), "Passed", StringComparison.OrdinalIgnoreCase);

    internal static bool IsNotRun(string? outcome)
    {
        var value = outcome?.Trim();
        return string.Equals(value, "NotExecuted", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "Skipped", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSkipped(string? outcome)
    {
        var value = outcome?.Trim();
        return string.Equals(value, "NotExecuted", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "Inconclusive", StringComparison.OrdinalIgnoreCase);
    }
}
