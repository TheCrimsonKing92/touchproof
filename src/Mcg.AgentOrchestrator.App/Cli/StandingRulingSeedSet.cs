using Mcg.AgentOrchestrator.App.Orchestration;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class StandingRulingSeedSet
{
    private const string Decider = "owner";
    private const string SourceAnswerId = "d7662ee805674bac92a66f3c9171ae8d";

    private static readonly Seed[] Seeds =
    [
        new("standing-ruling-file-identity-cache-key", "file-identity-cache-key",
            "File identity for an in-process cache is the resolved path, file length and last-write time. " +
            "The cache never reads file content to establish identity.",
            ["external-contract", "observable-behavior"], "In-process caches keyed on file identity",
            "fb49f5ab", ["a13308af"]),
        new("standing-ruling-outcome-metric-not-gate", "outcome-metric-gating",
            "An outcome metric is judged after landing and is never an acceptance gate.",
            ["observable-behavior", "other"], "Goal outcome metrics",
            "be651e6f", ["371da160", "d33c934a"]),
        new("standing-ruling-test-lane-placement", "test-lane-placement",
            "A test class's lane placement carries an explicit manifest filter and a coverage pin.",
            ["ownership-lifecycle", "other"], "Test-class lane placement",
            "c72dda60", ["fb49f5ab"])
    ];

    internal static async Task<StandingRulingMutationResult> ApplyAsync(StandingRulingStore store,
        Func<DateTimeOffset> utcNow, TextWriter output, CancellationToken cancellationToken = default)
    {
        var current = await store.ListAllAsync(cancellationToken).ConfigureAwait(false);
        foreach (var seed in Seeds)
        {
            var existing = current.FirstOrDefault(ruling => ruling.Id == seed.Id);
            if (existing is null)
            {
                var result = await store.RecordAsync(seed.ToRuling(utcNow()), cancellationToken).ConfigureAwait(false);
                if (result.Succeeded)
                {
                    output.WriteLine($"recorded {seed.Id} (supporting goals: {string.Join(", ", seed.SupportingGoalIds)})");
                    continue;
                }

                if (result.Failure != $"Standing ruling '{seed.Id}' already exists.")
                    return result;

                // The id can be installed by another invocation between the list and write.
                current = await store.ListAllAsync(cancellationToken).ConfigureAwait(false);
                existing = current.FirstOrDefault(ruling => ruling.Id == seed.Id);
                if (existing is null)
                    return result;
            }

            if (!seed.Matches(existing))
                return new(false, $"conflict {seed.Id}: existing standing ruling differs from the seed.");

            output.WriteLine($"unchanged {seed.Id}");
        }

        return new(true, null);
    }

    private sealed record Seed(string Id, string TopicKey, string Decision, IReadOnlyList<string> ForkKinds,
        string ScopeDescription, string SourceGoalId, IReadOnlyList<string> SupportingGoalIds)
    {
        public StandingRuling ToRuling(DateTimeOffset recordedAt) =>
            new(Id, TopicKey, Decision, new StandingRulingScope(ForkKinds, [TopicKey], ScopeDescription),
                SourceAnswerId, SourceGoalId, Decider, recordedAt);

        public bool Matches(StandingRuling ruling) =>
            ruling.QuestionPattern == TopicKey &&
            ruling.Decision == Decision &&
            ruling.Scope.Description == ScopeDescription &&
            ruling.Scope.ForkKinds.SequenceEqual(ForkKinds, StringComparer.OrdinalIgnoreCase) &&
            (ruling.Scope.TopicKeys ?? []).SequenceEqual([TopicKey], StringComparer.OrdinalIgnoreCase) &&
            ruling.SourceAnswerId == SourceAnswerId &&
            ruling.SourceGoalId == SourceGoalId &&
            ruling.DecidedBy == Decider;
    }
}
