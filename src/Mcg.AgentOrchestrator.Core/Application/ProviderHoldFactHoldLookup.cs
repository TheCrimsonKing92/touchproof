using System.Collections.Immutable;

namespace Mcg.AgentOrchestrator.Core;

using static ProviderBudgetHoldSchedules;

// Hold equality also depends on two values absent from the persisted schedule.
// Keep them in observation order since even one attempt can have tied completion times.
internal sealed record ProviderHoldFactReceipt(string Path, bool HasUsageLimitDiagnostic, bool Available);

internal sealed record ProviderHoldFactRow(ProviderHoldFacts Facts, ImmutableArray<ProviderHoldFactReceipt> Receipts)
{
    internal bool SameAs(ProviderHoldFactRow other)
    {
        var left = Facts.Schedule;
        var right = other.Facts.Schedule;
        return Facts.GoalId == other.Facts.GoalId &&
            Facts.Exhaustions.SequenceEqual(other.Facts.Exhaustions) &&
            Facts.SeedAttempts.SequenceEqual(other.Facts.SeedAttempts) &&
            Facts.RecoveryAttempts.SequenceEqual(other.Facts.RecoveryAttempts) &&
            left.Dispatches.SequenceEqual(right.Dispatches) &&
            left.Observations.SequenceEqual(right.Observations) &&
            left.Supersessions.SequenceEqual(right.Supersessions) &&
            left.Recoveries.SequenceEqual(right.Recoveries) &&
            left.Notes.SequenceEqual(right.Notes) &&
            Receipts.SequenceEqual(other.Receipts);
    }
}

internal static class ProviderHoldFactHoldLookup
{
    internal static ProviderHoldFactRow Read(Goal goal)
    {
        var facts = ProviderHoldFactExtractor.Extract(goal);
        var receipts = ImmutableArray.CreateBuilder<ProviderHoldFactReceipt>(facts.Schedule.Observations.Length);
        foreach (var task in goal.Tasks)
        {
            var attempts = new ProviderHoldBinding.DispatchIndex();
            foreach (var dispatch in task.DispatchHistory) attempts.Add(dispatch);
            foreach (var verification in task.VerificationHistory)
            {
                if (attempts.MatchVerification(verification) is null) continue;
                var path = string.IsNullOrWhiteSpace(verification.StandardErrorPath)
                    ? $"verification:{verification.CompletedAt:O}" : verification.StandardErrorPath;
                receipts.Add(new(path, ProviderHoldEvidence.Read(verification).HasUsageLimitDiagnostic,
                    ProviderLimitSignals.HasAvailabilityEvidence(verification)));
            }
        }
        return new(facts, receipts.MoveToImmutable());
    }

    internal static ProviderBudgetHoldSchedule? Answer(IReadOnlyCollection<ProviderHoldFactRow> scope,
        ProviderHoldBinding binding) =>
        TryGetExactHold(scope, binding, out var hold)
            ? ProviderHoldFactScheduleEvaluator.Evaluate(scope.Select(row => row.Facts), hold) : null;

    private sealed record Observation(string GoalId, ProviderHoldDispatchFact Dispatch,
        ProviderHoldObservationFact Fact, ProviderHoldFactReceipt Receipt)
    {
        internal DateTimeOffset At => Fact.CompletedAt;
        internal bool Confirmed => Fact.Kind is ProviderFailureKind.BudgetExhausted or ProviderFailureKind.AuthenticationRequired;
        internal SubscriptionLimitEvidence.ProviderBindingKey Identity =>
            (Dispatch.Binding with { Model = Fact.ScopedModel }).ScopedKey;
    }

    private sealed record Note(string GoalId, ProviderHoldNoteFact Fact)
    {
        internal DateTimeOffset At => Fact.OccurredAt;
    }

    internal static bool TryGetExactHold(IReadOnlyCollection<ProviderHoldFactRow> scope, ProviderHoldBinding binding,
        out ProviderBudgetExhaustionHold hold)
    {
        var identity = binding.ScopedKey;
        var observations = new List<Observation>();
        var notes = new List<Note>();
        var recoveries = new Dictionary<(string Goal, string Task), DateTimeOffset>();
        foreach (var row in scope)
        {
            var facts = row.Facts;
            var schedule = facts.Schedule;
            bool Matches(ProviderHoldDispatchFact dispatch) =>
                (dispatch.Binding with { Model = identity.Model is null ? null : dispatch.Model }).ScopedKey == identity;
            for (var i = 0; i < schedule.Observations.Length; i++)
            {
                var fact = schedule.Observations[i];
                observations.Add(new(facts.GoalId, schedule.Dispatches[fact.DispatchIndex], fact, row.Receipts[i]));
            }
            foreach (var recovery in schedule.Recoveries)
            {
                var dispatch = schedule.Dispatches[recovery.DispatchIndex];
                if (Matches(dispatch)) recoveries[(facts.GoalId, dispatch.TaskId)] = recovery.At;
            }
            foreach (var note in schedule.Notes)
                if (note.BindingKey.Equals(identity.RenderedKey, StringComparison.OrdinalIgnoreCase))
                    notes.Add(new(facts.GoalId, note));
        }

        var confirmations = observations.Where(item => item.Confirmed &&
            item.Identity.RenderedKey.Equals(identity.RenderedKey, StringComparison.OrdinalIgnoreCase)).ToArray();
        var candidates = confirmations.Select(item => item.Identity).Distinct().Take(2).ToArray();
        bool OnBinding(Note note)
        {
            if (note.Fact.Scope is { } scopeName)
                return ProviderHoldBinding.Identity(note.Fact.BindingKey, scopeName, note.Fact.Model) == identity;
            var local = confirmations.Where(item => item.GoalId == note.GoalId &&
                item.Dispatch.TaskId == note.Fact.TaskId && item.At <= note.At)
                .Select(item => item.Identity).Distinct().Take(2).ToArray();
            var matches = local.Length == 0 ? candidates : local;
            return matches.Length == 1 && matches[0] == identity;
        }

        var resolved = notes.Where(OnBinding).ToArray();
        var resets = resolved.Where(note => note.Fact.Reset is not null).ToArray();
        ResetGeneration? LatestReset(DateTimeOffset? at = null, Note? before = null) =>
            resets.Where(note => (at is null || note.At <= at) &&
                    (before is null || before.GoalId != note.GoalId || note.Fact.Index < before.Fact.Index))
                .GroupBy(note => note.Fact.Reset!.IntentId, StringComparer.Ordinal)
                .Select(group => group.MinBy(note => note.At)!)
                .OrderBy(note => note.Fact.Reset!.IssuedAt ?? note.At).ThenBy(note => note.At)
                .Select(note => new ResetGeneration(note.Fact.Reset!, note.At)).LastOrDefault();

        var probes = resolved.Where(note => note.Fact.Probe is not null).OrderBy(note => note.At).ToArray();
        var placements = new List<Observation>();
        var quotas = new HashSet<DateTimeOffset>();
        bool Current(Observation item, DateTimeOffset? at, bool placing = false)
        {
            var marker = probes.LastOrDefault(note => note.Fact.TaskId == item.Dispatch.TaskId &&
                note.At <= item.Dispatch.DispatchedAt);
            if (!MatchesGeneration(LatestReset(at), marker?.Fact.Probe, marker?.At, item.Dispatch.DispatchedAt))
                return false;
            return marker?.Fact.Probe?.HoldPlacedAt is not { } placed ||
                !placements.Any(other => other.At > placed && (at is null || other.At <= at) &&
                    (placing || other.GoalId != item.GoalId || other.Fact.DispatchIndex != item.Fact.DispatchIndex) &&
                    (!quotas.Contains(placed) || other.Fact.Kind == ProviderFailureKind.BudgetExhausted));
        }

        // Equal-time refusals compete only with placements in earlier groups.
        var refusals = confirmations.Where(item => item.Identity == identity).ToArray();
        foreach (var group in refusals.GroupBy(item => item.At).OrderBy(group => group.Key))
        {
            var accepted = group.Where(item => Current(item, item.At, placing: true)).ToArray();
            placements.AddRange(accepted);
            if (accepted.Any(item => item.Fact.Kind == ProviderFailureKind.BudgetExhausted)) quotas.Add(group.Key);
        }

        bool Visible(Observation item) => probes.Length == 0 || !probes.Any(note =>
            note.Fact.TaskId == item.Dispatch.TaskId && note.At <= item.Dispatch.DispatchedAt) || Current(item, item.At);
        var held = refusals.Where(Visible).ToArray();
        var successes = observations.Where(item =>
            (item.Dispatch.Binding with { Model = identity.Model is null ? null : item.Dispatch.Model }).ScopedKey == identity &&
            item.Receipt.Available && Visible(item) && Current(item, null)).ToArray();
        var reset = LatestReset();
        var origins = held.Select(item => (item.GoalId, item.Dispatch.TaskId, item.At)).ToHashSet();
        var checkedAt = resolved.Where(note => note.Fact.Result is { Outcome: "available" } result &&
                note.Fact.TaskId is { } task && origins.Contains((note.GoalId, task, result.PlacedAt)) &&
                IsApplicable(result, reset) && IsApplicable(result, LatestReset(note.At, note)))
            .Select(note => (DateTimeOffset?)note.Fact.Result!.StartedAt).Max();

        ProviderBudgetExhaustionHold? latest = null;
        foreach (var item in held)
        {
            if (recoveries.TryGetValue((item.GoalId, item.Dispatch.TaskId), out var recovery) && recovery > item.At ||
                checkedAt >= item.At || successes.Any(success => success.Dispatch.DispatchedAt >= item.At ||
                    success.GoalId == item.GoalId && success.Fact.DispatchIndex == item.Fact.DispatchIndex && success.At > item.At))
                continue;
            if (latest is null || item.Fact.Kind == ProviderFailureKind.BudgetExhausted && latest.Reason != item.Fact.Kind ||
                item.Fact.Kind == latest.Reason && item.At > latest.PlacedAt)
                latest = new(item.Dispatch.Provider, identity.RenderedKey, identity.Scope, new(item.GoalId),
                    new(item.Dispatch.TaskId), item.At, item.Receipt.Path)
                {
                    Reason = item.Fact.Kind,
                    ModelName = item.Fact.ScopedModel,
                    ProviderResetAt = item.Fact.ResetAt,
                    HasUsageLimitDiagnostic = item.Receipt.HasUsageLimitDiagnostic
                };
        }
        hold = latest!;
        return latest is not null;
    }
}
