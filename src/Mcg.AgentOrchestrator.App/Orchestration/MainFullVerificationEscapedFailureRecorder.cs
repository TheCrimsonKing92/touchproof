namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MainFullVerificationEscapedFailureRecorder
{
    internal static string MissId(string mainCommit) => $"main-full-verification:{mainCommit}";

    internal static async Task<int> RecordAsync(EscapedFailureLedger ledger, MainFullVerificationResult result,
        string mainCommit, IReadOnlyList<SelectedExecutionBackstopLanding> landings, DateTimeOffset now)
    {
        if (result is not { Outcome: "failed", Failures: { } failures })
            return 0;

        var recorded = 0;
        var missId = MissId(mainCommit);
        foreach (var failure in failures)
        {
            if (string.IsNullOrWhiteSpace(failure.Goal) || string.IsNullOrWhiteSpace(failure.Landing))
                continue;

            var matching = landings.Where(landing => landing.Applied &&
                string.Equals(landing.GoalId, failure.Goal, StringComparison.Ordinal) &&
                string.Equals(landing.Commit, failure.Landing, StringComparison.OrdinalIgnoreCase));
            if (!SelectedExecutionBackstopMissClassifier.Classify([failure.Test], matching).IsMiss)
                continue;

            if (await ledger.RecordAsync(failure.Goal, failure.Test, failure.Landing, missId, now).ConfigureAwait(false))
                recorded++;
        }

        return recorded;
    }
}
