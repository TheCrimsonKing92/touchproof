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
    ImmutableArray<ProviderHoldSeedAttempt> RecoveryAttempts,
    ProviderHoldScheduleFacts Schedule);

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
            [.. ProviderHoldHistory.SeedAttempts(goal)], [.. ProviderHoldHistory.SeedRecoveryAttempts(goal)], ExtractSchedule(goal));
    }

    private static ProviderHoldScheduleFacts ExtractSchedule(Goal goal)
    {
        var dispatches = ImmutableArray.CreateBuilder<ProviderHoldDispatchFact>();
        var observations = ImmutableArray.CreateBuilder<ProviderHoldObservationFact>();
        var supersessions = ImmutableArray.CreateBuilder<ProviderHoldSupersessionFact>();
        var recoveries = ImmutableArray.CreateBuilder<ProviderHoldRecoveryFact>();
        var notes = ImmutableArray.CreateBuilder<ProviderHoldNoteFact>();
        foreach (var task in goal.Tasks)
        {
            // The schedule uses the history matcher, which also handles legacy start times.
            var attempts = new ProviderHoldBinding.DispatchIndex();
            var indices = new Dictionary<TaskDispatchRecord, int>();
            foreach (var dispatch in task.DispatchHistory)
            {
                attempts.Add(dispatch);
                indices[dispatch] = dispatches.Count;
                var binding = ProviderHoldBinding.From(dispatch);
                dispatches.Add(new(task.Id.Value, dispatch.DispatchedAt, binding.Provider, binding.Credential, dispatch.ModelName));
            }
            foreach (var verification in task.VerificationHistory)
            {
                if (attempts.MatchVerification(verification) is not { } dispatch) continue;
                var index = indices[dispatch];
                var evidence = ProviderHoldEvidence.Read(verification);
                observations.Add(new(index, verification.CompletedAt, evidence.Kind, evidence.ScopedModel(dispatch), evidence.ResetAt));
                if (ProviderLimitSignals.HasAvailabilityEvidence(verification))
                    supersessions.Add(new(index, dispatch.DispatchedAt, verification.CompletedAt));
            }
            if (task.LatestProviderBudgetRecoveryAt is { } at && attempts.LastStoredAtOrBefore(at) is { } recovered)
                recoveries.Add(new(indices[recovered], at));
        }

        for (var index = 0; index < goal.Timeline.Count; index++)
        {
            var evt = goal.Timeline[index];
            if (ProviderBudgetHoldSchedules.ReadMarkerBinding(evt) is not { } binding) continue;
            ProviderBudgetHoldSchedules.TryParseProbe(evt, out var probe);
            ProviderBudgetHoldSchedules.TryParseReset(evt, out var reset);
            ProviderBudgetHoldSchedules.TryParseStandaloneResult(evt, out var result);
            var canReserve = probe is not null && !goal.IsTerminal &&
                goal.Tasks.Any(task => task.Id == evt.TaskId && task.Status == WorkTaskStatus.Assigned && task.AssignedAgentId is not null) &&
                !goal.Timeline.Skip(index + 1).Any(later => ProviderBudgetHoldSchedules.InvalidatesProbeReservation(later, evt.TaskId));
            notes.Add(new(index, evt.TaskId?.Value, evt.OccurredAt, binding.Text, binding.Identity?.Scope,
                binding.Identity?.Model, probe, reset, result, canReserve));
        }
        return new(dispatches.ToImmutable(), observations.ToImmutable(), supersessions.ToImmutable(),
            recoveries.ToImmutable(), notes.ToImmutable());
    }

    // Preserve every matched dispatch in storage. Only the scope-level answer is distinct.
    internal static IEnumerable<ProviderHoldBinding> MergeBindings(IEnumerable<ProviderHoldFacts> scope) =>
        scope.SelectMany(row => row.Exhaustions).Select(item => item.ToBinding()).DistinctBy(binding => binding.ScopedKey);
}
