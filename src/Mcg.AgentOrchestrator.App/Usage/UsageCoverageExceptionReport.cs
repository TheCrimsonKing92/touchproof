using System.Globalization;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Usage;

internal sealed record MatchedUsageException(string GoalId, string TaskId, int Sequence, DateTimeOffset DispatchTime,
    string StreamPath, long? InputTokens, long? CachedInputTokens, long? OutputTokens);

internal sealed record UnmatchedUsageException(string GoalId, string TaskId, int Sequence, DateTimeOffset DispatchTime,
    string? StreamPath, string Reason);

internal sealed record UsageCoverageExceptionSummary(int MatchedCount, int UnmatchedCount, decimal MatchedInputTotal);

internal sealed record UsageCoverageExceptionReport(
    IReadOnlyList<MatchedUsageException> Matched,
    IReadOnlyList<UnmatchedUsageException> Unmatched,
    UsageCoverageExceptionSummary Summary)
{
    internal static UsageCoverageExceptionReport Build(DispatchUsagePopulation population, DispatchStreamUsageMatcher matcher)
    {
        var matched = new List<MatchedUsageException>();
        var unmatched = new List<UnmatchedUsageException>();
        var attempts = population.Attempts
            .Where(attempt => attempt.Role == AgentRole.Developer &&
                DispatchUsageValues.RecordedUsage(attempt.Dispatch)?.InputTokens.State != ProviderUsageState.Reported)
            .OrderBy(attempt => attempt.Dispatch.DispatchedAt)
            .ThenBy(attempt => attempt.Identity.GoalId, StringComparer.Ordinal)
            .ThenBy(attempt => attempt.Identity.TaskId, StringComparer.Ordinal)
            .ThenBy(attempt => attempt.Identity.Sequence);
        foreach (var attempt in attempts)
        {
            var (goalId, taskId, sequence) = attempt.Identity;
            var dispatchedAt = attempt.Dispatch.DispatchedAt;
            switch (matcher.Match(attempt))
            {
                case StreamUsageMatch.Matched match:
                    matched.Add(new(goalId, taskId, sequence, dispatchedAt, match.StreamPath, match.Usage.InputTokens,
                        match.Usage.CachedInputTokens, match.Usage.OutputTokens));
                    break;
                case StreamUsageMatch.Unmatched miss:
                    unmatched.Add(new(goalId, taskId, sequence, dispatchedAt, miss.StreamPath, miss.Reason));
                    break;
            }
        }
        return new(matched, unmatched, new(matched.Count, unmatched.Count, matched.Sum(row => (decimal?)row.InputTokens) ?? 0));
    }

    internal void WriteText(TextWriter output)
    {
        output.WriteLine(FormattableString.Invariant(
            $"Usage coverage exceptions: matched={Summary.MatchedCount} matched-input={Summary.MatchedInputTotal} unmatched={Summary.UnmatchedCount}"));
        foreach (var row in Matched)
            output.WriteLine(FormattableString.Invariant(
                $"Matched: goal={row.GoalId} task={row.TaskId} sequence={row.Sequence} dispatch-time={row.DispatchTime:O} stream={row.StreamPath} input={Count(row.InputTokens)} cached={Count(row.CachedInputTokens)} output={Count(row.OutputTokens)}"));
        foreach (var row in Unmatched)
            output.WriteLine(FormattableString.Invariant(
                $"Unmatched: goal={row.GoalId} task={row.TaskId} sequence={row.Sequence} dispatch-time={row.DispatchTime:O} stream={row.StreamPath ?? "unknown"} reason={row.Reason}"));
    }

    private static string Count(long? count) => count?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
}
