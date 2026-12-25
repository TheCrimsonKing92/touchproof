using System.Collections.Immutable;

namespace Mcg.AgentOrchestrator.Core;

using static ProviderBudgetHoldSchedules;

// Dispatch indices are local to a goal. Preserve stored order even if the clock moved backwards.
public sealed record ProviderHoldDispatchFact(string TaskId, DateTimeOffset DispatchedAt,
    string Provider, string? Credential, string? Model)
{
    internal ProviderHoldBinding Binding => new(Provider, Credential, Model: null);
}

public sealed record ProviderHoldObservationFact(int DispatchIndex, DateTimeOffset CompletedAt,
    ProviderFailureKind Kind, string? ScopedModel, DateTimeOffset? ResetAt);

public sealed record ProviderHoldSupersessionFact(int DispatchIndex, DateTimeOffset DispatchedAt,
    DateTimeOffset CompletedAt);

public sealed record ProviderHoldRecoveryFact(int DispatchIndex, DateTimeOffset At);

// Parsed markers have an internal identity which the default serializer skips.
// Preserve its two discriminators separately, leaving legacy markers unresolved until evaluation.
public sealed record ProviderHoldNoteFact(int Index, string? TaskId, DateTimeOffset OccurredAt,
    string BindingKey, string? Scope, string? Model, ProbeMarker? Probe, ResetMarker? Reset,
    StandaloneResult? Result, bool CanReserve);

public sealed record ProviderHoldScheduleFacts(
    ImmutableArray<ProviderHoldDispatchFact> Dispatches,
    ImmutableArray<ProviderHoldObservationFact> Observations,
    ImmutableArray<ProviderHoldSupersessionFact> Supersessions,
    ImmutableArray<ProviderHoldRecoveryFact> Recoveries,
    ImmutableArray<ProviderHoldNoteFact> Notes)
{
    internal bool IsComplete() =>
        !Dispatches.IsDefault && !Observations.IsDefault && !Supersessions.IsDefault &&
        !Recoveries.IsDefault && !Notes.IsDefault &&
        Dispatches.All(item => item is { TaskId: not null, Provider: not null }) &&
        Observations.All(item => item is not null && ValidIndex(item.DispatchIndex)) &&
        Supersessions.All(item => item is not null && ValidIndex(item.DispatchIndex) &&
            Dispatches[item.DispatchIndex].DispatchedAt == item.DispatchedAt) &&
        Recoveries.All(item => item is not null && ValidIndex(item.DispatchIndex)) &&
        Notes.All(note => note is { BindingKey: not null } &&
            (note.Scope is "provider-only" or "provider+credential" || note.Scope is null && note.Model is null) &&
            (note.Probe, note.Reset, note.Result) switch
            {
                ({ ResetSource: not null } probe, null, null) => probe.BindingKey == note.BindingKey,
                (null, { IntentId: not null } reset, null) => reset.BindingKey == note.BindingKey,
                (null, null, { Outcome: not null, Reason: not null } result) => result.BindingKey == note.BindingKey,
                _ => false
            });

    private bool ValidIndex(int index) => index >= 0 && index < Dispatches.Length;
}
