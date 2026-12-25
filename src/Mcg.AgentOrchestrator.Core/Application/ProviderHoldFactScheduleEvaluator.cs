namespace Mcg.AgentOrchestrator.Core;

using static ProviderBudgetHoldSchedules;
using ProviderBindingKey = SubscriptionLimitEvidence.ProviderBindingKey;

/// <summary>Evaluate an existing hold against an ordered scope of persisted evidence.</summary>
internal static class ProviderHoldFactScheduleEvaluator
{
    private sealed record Attempt(string GoalId, int Index, ProviderHoldDispatchFact Dispatch);
    private sealed record Observation(Attempt Attempt, ProviderHoldObservationFact Fact)
    {
        internal DateTimeOffset At => Fact.CompletedAt;
        internal ProviderFailureKind Kind => Fact.Kind;
        internal ProviderBindingKey Identity => (Attempt.Dispatch.Binding with { Model = Fact.ScopedModel }).ScopedKey;
    }

    private sealed record Note(string GoalId, ProviderHoldNoteFact Fact)
    {
        internal DateTimeOffset At => Fact.OccurredAt;
    }

    internal static ProviderBudgetHoldSchedule Evaluate(IEnumerable<ProviderHoldFacts> scope, ProviderBudgetExhaustionHold hold)
    {
        var identity = hold.BindingIdentity;
        var dispatches = new List<Attempt>();
        var observations = new List<Observation>();
        var successes = new List<(Attempt Attempt, ProviderHoldSupersessionFact Fact)>();
        var recoveries = new List<DateTimeOffset>();
        var notes = new List<Note>();
        foreach (var row in scope)
        {
            var facts = row.Schedule;
            var attempts = facts.Dispatches.Select((dispatch, index) => new Attempt(row.GoalId, index, dispatch)).ToArray();
            bool Matches(Attempt item) => item.Dispatch.Binding.ScopedKey == identity ||
                item.Dispatch.Model is { } model && (item.Dispatch.Binding with { Model = model }).ScopedKey == identity;
            dispatches.AddRange(attempts.Where(Matches));
            foreach (var item in facts.Observations)
                observations.Add(new(attempts[item.DispatchIndex], item));
            foreach (var item in facts.Supersessions)
                if (Matches(attempts[item.DispatchIndex]))
                    successes.Add((attempts[item.DispatchIndex], item));
            foreach (var item in facts.Recoveries)
                if (Matches(attempts[item.DispatchIndex])) recoveries.Add(item.At);
            foreach (var note in facts.Notes)
                if (note.BindingKey.Equals(hold.BindingKey, StringComparison.OrdinalIgnoreCase))
                    notes.Add(new(row.GoalId, note));
        }

        var confirmations = observations.Where(item => item.Kind is ProviderFailureKind.BudgetExhausted or
            ProviderFailureKind.AuthenticationRequired).ToArray();
        var candidates = confirmations.Where(item => item.Identity.RenderedKey.Equals(hold.BindingKey, StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Identity).Distinct().Take(2).ToArray();
        bool OnBinding(Note note)
        {
            if (note.Fact.Scope is { } scopeName)
                return ProviderHoldBinding.Identity(note.Fact.BindingKey, scopeName, note.Fact.Model) == identity;

            // Legacy text can name both a credential and a model. Prefer the source task.
            var local = confirmations.Where(item => item.Attempt.GoalId == note.GoalId &&
                item.Attempt.Dispatch.TaskId == note.Fact.TaskId && item.At <= note.At &&
                item.Identity.RenderedKey.Equals(note.Fact.BindingKey, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Identity).Distinct().Take(2).ToArray();
            var matches = local.Length == 0 ? candidates : local;
            return matches.Length == 1 && matches[0] == identity;
        }

        var bindingNotes = notes.Where(OnBinding).ToArray();
        var probes = bindingNotes.Where(note => note.Fact.Probe is not null).OrderBy(note => note.At).ToArray();
        var resets = bindingNotes.Where(note => note.Fact.Reset is not null).ToArray();
        ResetGeneration? LatestReset(DateTimeOffset? asOf = null, Note? before = null) =>
            resets.Where(note => (asOf is null || note.At <= asOf) &&
                    (before is null || before.GoalId != note.GoalId || note.Fact.Index < before.Fact.Index))
                .GroupBy(note => note.Fact.Reset!.IntentId, StringComparer.Ordinal)
                .Select(group => group.MinBy(note => note.At)!)
                .OrderBy(note => note.Fact.Reset!.IssuedAt ?? note.At).ThenBy(note => note.At)
                .Select(note => new ResetGeneration(note.Fact.Reset!, note.At)).LastOrDefault();

        var attemptsInScope = dispatches.ToHashSet();
        var matched = observations.Where(item => attemptsInScope.Contains(item.Attempt)).ToArray();
        var markers = dispatches.Distinct().ToDictionary(attempt => attempt, attempt =>
            probes.LastOrDefault(note => note.Fact.TaskId == attempt.Dispatch.TaskId && note.At <= attempt.Dispatch.DispatchedAt));
        bool MatchesReset(Attempt attempt, DateTimeOffset at)
        {
            var note = markers[attempt];
            return MatchesGeneration(LatestReset(at), note?.Fact.Probe, note?.At, attempt.Dispatch.DispatchedAt);
        }

        // Equal-time placements see only earlier groups. A quota probe competes only with quotas.
        var placements = new List<Observation>();
        var quotas = new HashSet<DateTimeOffset>();
        foreach (var group in confirmations.Where(item => item.Identity == identity).GroupBy(item => item.At).OrderBy(group => group.Key))
        {
            var accepted = group.Where(item => MatchesReset(item.Attempt, item.At) &&
                (markers[item.Attempt]?.Fact.Probe?.HoldPlacedAt is not { } original ||
                 !placements.Any(prior => prior.At > original &&
                    (!quotas.Contains(original) || prior.Kind == ProviderFailureKind.BudgetExhausted)))).ToArray();
            placements.AddRange(accepted);
            if (accepted.Any(item => item.Kind == ProviderFailureKind.BudgetExhausted)) quotas.Add(group.Key);
        }

        bool Current(Attempt attempt, DateTimeOffset at) => MatchesReset(attempt, at) &&
            (markers[attempt]?.Fact.Probe?.HoldPlacedAt is not { } placed ||
             !placements.Any(other => other.At <= at && other.At > placed && other.Attempt != attempt &&
                (!quotas.Contains(placed) || other.Kind == ProviderFailureKind.BudgetExhausted)));

        var visible = matched.Where(item => markers[item.Attempt] is null || Current(item.Attempt, item.At)).ToArray();
        var held = visible.Where(item => item.Identity == identity &&
            item.Kind is ProviderFailureKind.BudgetExhausted or ProviderFailureKind.AuthenticationRequired).ToArray();
        var source = held.FirstOrDefault(item => item.Attempt.GoalId == hold.SourceGoalId.Value &&
            item.Attempt.Dispatch.TaskId == hold.SourceTaskId.Value && item.At == hold.PlacedAt)
            ?? throw new InvalidOperationException("A provider hold requires a confirmed verification on its binding.");
        var origins = held.Select(item => (item.Attempt.Dispatch.TaskId, item.At)).ToHashSet();
        var receipts = bindingNotes.Where(note => note.Fact.Result is { } result &&
                note.Fact.TaskId is { } taskId && origins.Contains((taskId, result.PlacedAt)) &&
                IsApplicable(result, LatestReset(note.At, note)))
            .OrderBy(note => note.At).ToArray();
        var recovery = recoveries.Concat(receipts.Where(note => note.Fact.Result!.Outcome == "available").Select(note => note.At))
            .Where(at => at <= hold.PlacedAt).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        var available = successes.Where(item => item.Fact.CompletedAt <= hold.PlacedAt &&
            Current(item.Attempt, item.Fact.CompletedAt)).ToArray();
        var current = held.Where(item => item == source || item.At >= recovery &&
            !available.Any(success => success.Fact.DispatchedAt >= item.At ||
                success.Attempt == item.Attempt && success.Fact.CompletedAt > item.At)).ToArray();
        var first = current.Min(item => item.At);
        var reset = LatestReset();
        if (reset?.AppliedAt < first) reset = null;

        var byAttempt = visible.ToLookup(item => item.Attempt);
        var results = probes.Select(probe => dispatches.FirstOrDefault(attempt => attempt.GoalId == probe.GoalId &&
                attempt.Dispatch.TaskId == probe.Fact.TaskId && attempt.Dispatch.DispatchedAt >= probe.At))
            .OfType<Attempt>().Select(attempt => byAttempt[attempt].FirstOrDefault()).OfType<Observation>().Distinct().ToArray();
        bool InGeneration(Observation item) => Current(item.Attempt, item.At) &&
            (reset is null || LatestReset(item.At)?.Marker.IntentId == reset.Marker.IntentId);
        var counted = held.Where(item => hold.Reason != ProviderFailureKind.BudgetExhausted ||
            item.Kind == ProviderFailureKind.BudgetExhausted).ToHashSet();
        var completed = results.Where(item => InGeneration(item) && !counted.Contains(item) && item.At >= first)
            .Select(item => item.At).ToArray();
        var count = current.Count(item => counted.Contains(item) && (reset is null ||
            item.Attempt.Dispatch.DispatchedAt >= reset.AppliedAt && item.Attempt.Dispatch.DispatchedAt >= reset.Marker.ResetAt &&
            InGeneration(item)));
        var latest = probes.LastOrDefault();
        var started = dispatches.Where(item => item.Dispatch.DispatchedAt >= latest?.At).ToArray();
        var observed = matched.Select(item => item.Attempt).ToHashSet();
        var running = started.Any(item => !observed.Contains(item));
        (GoalId?, TaskId?) Reservation(DateTimeOffset next) =>
            latest?.Fact is { CanReserve: true, TaskId: { } id, Probe: { } marker } && marker.Due == next &&
            marker.ResetIntentId == reset?.Marker.IntentId && started.Length == 0
                ? (new GoalId(latest.GoalId), new TaskId(id)) : (null, null);

        return FinishSchedule(hold, reset, count, completed,
            receipts.Where(note => note.Fact.Result!.PlacedAt >= first).Select(note => (note.At, note.Fact.Result!)).ToArray(),
            results.Select(item => (item.At, item.Kind)), held.Select(item => (item.At, item.Kind)), running, Reservation);
    }
}
