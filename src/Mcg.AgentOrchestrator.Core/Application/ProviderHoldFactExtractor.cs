using System.Collections.Immutable;

namespace Mcg.AgentOrchestrator.Core;

public sealed record ProviderHoldExhaustionFact(
    string TaskId, string Provider, string? Credential, string? Model,
    string WorkerName, string? ProviderName, string? ModelName,
    string? ClaudeApiHoldIdentity, string? ClaudeCredentialSourceDirectory,
    DateTimeOffset DispatchedAt, DateTimeOffset? DispatchAttemptAt, DateTimeOffset CompletedAt,
    DateTimeOffset? ResetAt, ProviderFailureKind Kind, string OutcomeRule)
{
    internal ProviderHoldBinding ToBinding() => new(Provider, Credential, Model);
}

public sealed record ProviderHoldFacts(string GoalId,
    ImmutableArray<ProviderHoldExhaustionFact> Exhaustions,
    ImmutableArray<ProviderHoldSeedAttempt> SeedAttempts,
    ImmutableArray<ProviderHoldSeedAttempt> RecoveryAttempts);

public static class ProviderHoldFactExtractor
{
    public static ProviderHoldFacts Extract(ProviderUsageGoalEvidence evidence) =>
        Extract(ProviderHoldSeedPruning.Adapt(evidence));

    public static ProviderHoldFacts Extract(Goal goal)
    {
        var exhaustions = ImmutableArray.CreateBuilder<ProviderHoldExhaustionFact>();
        foreach (var task in goal.Tasks)
        {
            foreach (var verification in task.VerificationHistory)
            {
                var evidence = ProviderHoldEvidence.Read(verification);
                if (!evidence.Confirmed || ProviderHoldBinding.FindDispatch(task, verification) is not { } dispatch)
                    continue;

                var binding = ProviderHoldBinding.From(dispatch, evidence.ScopedModel(dispatch));
                var rule = evidence.Kind == ProviderFailureKind.AuthenticationRequired
                    ? TaskOutcomeRules.ProviderAuthentication : TaskOutcomeRules.ProviderBudgetExhausted;
                exhaustions.Add(new(task.Id.Value, binding.Provider, binding.Credential, binding.Model,
                    dispatch.WorkerName, dispatch.ProviderName, dispatch.ModelName,
                    dispatch.ClaudeApiHoldIdentity, dispatch.ClaudeCredentialSourceDirectory,
                    dispatch.DispatchedAt, verification.DispatchAttemptAt, verification.CompletedAt,
                    evidence.ResetAt, evidence.Kind, rule.Token));
            }
        }
        return new(goal.Id.Value, exhaustions.ToImmutable(),
            [.. ProviderHoldHistory.SeedAttempts(goal)], [.. ProviderHoldHistory.SeedRecoveryAttempts(goal)]);
    }

    // Preserve every matched dispatch in storage. Only the scope-level answer is distinct.
    internal static IEnumerable<ProviderHoldBinding> MergeBindings(IEnumerable<ProviderHoldFacts> scope) =>
        scope.SelectMany(row => row.Exhaustions).Select(item => item.ToBinding()).DistinctBy(binding => binding.ScopedKey);
}
