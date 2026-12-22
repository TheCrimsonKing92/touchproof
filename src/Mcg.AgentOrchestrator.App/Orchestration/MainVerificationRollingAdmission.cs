using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Callers read and advance the interval under the verification admission writer lease.
internal sealed class MainVerificationRollingAdmission(SqliteRunEventStore events)
{
    internal const string AdmissionMode = "rolling-shard";
    // An exhausted interval reruns its uncovered classes this many times before only a new interval can cover them.
    internal const int MaxCoverageRetryRounds = 1;
    private const string EventType = "conductor.main-verification-interval";
    private long _sequence;
    private Interval? _current;

    internal sealed record Interval(
        Guid Id, DateTimeOffset StartedAt, DateTimeOffset DueBaseline, IReadOnlyList<MainVerificationShard> Plan,
        int NextPosition, IReadOnlyList<string> CoveredClasses, string? Commit = null, int Attempt = 0,
        bool IncompleteReported = false, string? LastWholeTreePass = null, int RetryRounds = 0)
    {
        private IEnumerable<string> Inventory => Plan.SelectMany(shard => shard.Classes);
        internal bool IsComplete => Inventory.All(CoveredClasses.ToHashSet(StringComparer.Ordinal).Contains);
        internal bool HasNextShard => NextPosition < Plan.Count;
        internal bool IsExhausted => !IsComplete && !HasNextShard;
        internal bool CanRetryUncovered => IsExhausted && RetryRounds < MaxCoverageRetryRounds;

        internal static Interval? Create(IReadOnlyList<MainVerificationShard>? plan, DateTimeOffset now,
            DateTimeOffset dueBaseline, string? lastWholeTreePass)
        {
            if (plan is not { Count: > 0 } || plan.Any(shard => shard?.Classes is not { Count: > 0 } ||
                    shard.Classes.Any(string.IsNullOrWhiteSpace)))
                return null;

            return new(Guid.NewGuid(), now, dueBaseline,
                plan.Select(shard => shard with { Classes = shard.Classes.ToArray() }).ToArray(), 0, [],
                LastWholeTreePass: lastWholeTreePass);
        }

        internal IReadOnlyList<string> IncludeExecutedClasses(IEnumerable<string> classes) =>
            CoveredClasses.Union(classes.Intersect(Inventory, StringComparer.Ordinal), StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
    }

    internal Interval? ReadInterval()
    {
        var latest = events.ReadLatestAsync(EventType, afterSequence: _sequence).GetAwaiter().GetResult();
        if (latest is not null)
        {
            _current = (latest.PayloadJson is { } payload ? JsonSerializer.Deserialize<Interval>(payload) : null)
                ?? throw new InvalidDataException("Main verification interval is unreadable.");
            _sequence = latest.Sequence;
        }
        return _current;
    }

    internal static MainFullVerificationScheduler.Decision Decide(Interval? interval, string? commit, bool alreadyRequested,
        DateTimeOffset? baseline, DateTimeOffset now, TimeSpan cadence, int waitingGoalGates)
    {
        if (interval is not { IsComplete: false })
            return MainFullVerificationScheduler.Decide(commit, alreadyRequested, baseline, now, cadence,
                outstanding: false, waitingGoalGates, capacityAdmitted: true, shortRetryDue: false);

        var overdue = now - interval.DueBaseline - cadence >= MainFullVerificationCoordinator.OverdueGrace;
        return MainFullVerificationScheduler.Decide(commit, alreadyRequested: false, lastAdmission: null, now, cadence,
            outstanding: !interval.HasNextShard, overdue ? 0 : waitingGoalGates, capacityAdmitted: true, shortRetryDue: false);
    }

    internal MainVerificationShard Consume(Interval interval, string commit, int attempt, DateTimeOffset now)
    {
        if (!interval.HasNextShard || interval.IsComplete)
            throw new InvalidOperationException("Main verification interval has no shard to consume.");

        var position = interval.NextPosition;
        Save(interval with { NextPosition = position + 1, Commit = commit, Attempt = attempt }, "consumed", now);
        return interval.Plan[position];
    }

    internal IReadOnlyList<string> AdmittedClasses(MainFullVerificationRecord admission)
    {
        var interval = ReadInterval();
        if (interval is null || interval.NextPosition == 0 ||
            interval.Commit != admission.Commit || interval.Attempt != admission.Attempt)
            throw new InvalidOperationException("Main verification admission does not match the consumed shard.");

        return interval.Plan[interval.NextPosition - 1].Classes;
    }

    internal void RecordOutcome(MainFullVerificationRecord admission, MainFullVerificationAttemptResult completion)
    {
        var credit = completion.Result switch
        {
            { Outcome: "passed", Shards: [{ Outcome: "passed", ExecutedClasses: { } executed }] } => executed,
            { Outcome: "incomplete", Shards: [{ Outcome: "incomplete", FullyPassingClasses: { Count: > 0 } passing }] }
                => passing,
            { Outcome: MainFullVerificationResult.PassedWithUnconfirmed, Shards: [{
                Outcome: MainFullVerificationResult.PassedWithUnconfirmed,
                ExecutedClasses: { } executed, Unconfirmed: var unconfirmed }] }
                => MainVerificationUnconfirmedClassCredit.CreditableClasses(executed, unconfirmed),
            _ => null
        };
        if (credit is null)
            return;

        var interval = ReadInterval();
        if (interval is null || interval.Commit != admission.Commit || interval.Attempt != admission.Attempt)
            throw new InvalidOperationException("Main verification outcome does not match the consumed shard.");

        var covered = interval.IncludeExecutedClasses(credit);
        if (covered.Count > interval.CoveredClasses.Count)
            Save(interval with { CoveredClasses = covered }, "covered", completion.CompletedAt);
    }

    // Appends one shard per original shard that still has uncovered classes, keeping each shard's grouping.
    internal Interval RetryUncovered(Interval interval, DateTimeOffset now, Action<string> progress)
    {
        if (!interval.CanRetryUncovered)
            throw new InvalidOperationException("Main verification interval has no uncovered classes to retry.");

        var covered = interval.CoveredClasses.ToHashSet(StringComparer.Ordinal);
        var queued = new HashSet<string>(StringComparer.Ordinal);
        var retry = interval.Plan
            .Select(shard => (Shard: shard, Classes: shard.Classes.Where(name => !covered.Contains(name) && queued.Add(name)).ToArray()))
            .Where(candidate => candidate.Classes.Length > 0)
            .Select(candidate => new MainVerificationShard(candidate.Classes,
                candidate.Shard.EstimatedSeconds * candidate.Classes.Length / candidate.Shard.Classes.Count))
            .ToArray();
        var next = interval with
        {
            Plan = interval.Plan.Concat(retry).ToArray(),
            RetryRounds = interval.RetryRounds + 1,
            IncompleteReported = false,
        };
        progress($"{MainFullVerificationCoordinator.Event} result=interval-retry interval={interval.Id:N} " +
            $"round={next.RetryRounds} retryShards={retry.Length} uncoveredClasses={queued.Count}");
        Save(next, "retry-" + next.RetryRounds.ToString(System.Globalization.CultureInfo.InvariantCulture), now);
        return next;
    }

    internal void ReportIncomplete(Interval interval, DateTimeOffset now, Action<string> progress)
    {
        if (interval.HasNextShard || interval.IsComplete || interval.IncompleteReported) return;

        progress($"{MainFullVerificationCoordinator.Event} result=interval-incomplete interval={interval.Id:N} " +
            $"consumedShards={interval.NextPosition} coveredClasses={interval.CoveredClasses.Count}");
        Save(interval with { IncompleteReported = true }, "incomplete", now);
    }

    private void Save(Interval interval, string operation, DateTimeOffset now)
    {
        var eventId = FormattableString.Invariant($"main-verification-interval:{interval.Id:N}:{interval.NextPosition}:{operation}");
        var record = events.AppendAsync(new(EventType, null, operation, null, null, JsonSerializer.Serialize(interval),
            now, eventId)).GetAwaiter().GetResult();
        _current = interval;
        _sequence = record.Sequence;
    }
}
