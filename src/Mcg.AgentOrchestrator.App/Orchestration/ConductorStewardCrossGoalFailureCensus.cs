using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorStewardCrossGoalFailureCensus
{
    // Same window as gate-stats failures in CliGateStatsQueryCommand.
    private const int RecentAttempts = 20;

    internal sealed record TestCensus(string Test, IReadOnlySet<string> FailedGoals, IReadOnlySet<string> PassedGoals)
    {
        internal bool Positive => FailedGoals.Count >= 2 && PassedGoals.Count >= 1;
        internal string Reference => $"cross-goal-census={Test}|failed-goals={FailedGoals.Count}|passed-goals={PassedGoals.Count}";
    }

    internal sealed record Result(IReadOnlyList<TestCensus> Tests, string? Unreadable)
    {
        internal bool Positive => Unreadable is null && Tests.Count > 0 && Tests.All(test => test.Positive);
    }

    internal static Result Evaluate(string directory, string goalPrefix, IReadOnlyCollection<string> failingTests)
    {
        var tests = failingTests.Distinct(StringComparer.Ordinal).ToArray();
        Result Unreadable(string reason) => new(tests.Select(test => new TestCensus(test,
            new HashSet<string>(), new HashSet<string>())).ToArray(), reason);

        if (tests.Length == 0) return new([], null);
        try
        {
            var problems = new List<string>();
            var attempts = GateFailureClassificationReader.Read(directory, RecentAttempts, problems, out var skipped);
            if (problems.Count > 0 || skipped > 0)
                return Unreadable(problems.FirstOrDefault() ?? $"Skipped {skipped} entries");

            var outcomes = tests.ToDictionary(test => test, _ => (
                Failed: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                Passed: new HashSet<string>(StringComparer.OrdinalIgnoreCase)), StringComparer.Ordinal);
            foreach (var attempt in attempts)
            {
                if (attempt.Exclusion is not null || goalPrefix.Equals(attempt.GoalPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                if ((attempt.Problems.FirstOrDefault() ?? attempt.ResultProblems.FirstOrDefault()) is { } problem)
                    return Unreadable($"{attempt.Id}: {problem}");

                foreach (var result in attempt.Runs.SelectMany(run => run.Results))
                {
                    if (!outcomes.TryGetValue(result.Test ?? result.Class, out var goals)) continue;
                    if (AcceptanceTrxOutcomeTaxonomy.IsFatal(result.Outcome)) goals.Failed.Add(attempt.GoalPrefix);
                    if (result.Outcome == "Passed") goals.Passed.Add(attempt.GoalPrefix);
                }
            }
            return new(outcomes.Select(pair => new TestCensus(pair.Key, pair.Value.Failed, pair.Value.Passed)).ToArray(), null);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return Unreadable($"{ex.GetType().Name}: {ex.Message}");
        }
    }
}
