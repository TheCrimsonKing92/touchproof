using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using static Mcg.AgentOrchestrator.App.Orchestration.MainFullVerificationAttemptCoordinator;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class MainFullVerificationCoordinator(
    MainFullVerificationStore store, ICollaborationItemStore items, int intervalSeconds,
    Func<string?> mainTip, Func<string, CancellationToken, MainFullVerificationRun?> reserve,
    Func<DateTimeOffset> clock, Action<string> progress,
    MainFullVerificationAttemptCoordinator? attemptCoordinator = null,
    Func<string, IReadOnlyList<MainVerificationShard>?>? planForCommit = null) : IDisposable
{
    internal const string HoldEvent = "MAIN_FULL_VERIFICATION_HOLD";
    internal const string Event = "MAIN_FULL_VERIFICATION";
    private const int MaxHoldLines = 10;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _sync = new();
    private readonly MainFullVerificationAttemptCoordinator _attempts =
        attemptCoordinator ?? MainFullVerificationAttemptCoordinator.InProcess(clock);
    private MainFullVerificationRecord? _active;
    private int _observedShards;
    private readonly Dictionary<string, HashSet<string>> _shardCoverage = new(StringComparer.OrdinalIgnoreCase);

    internal string? ActiveRunId => _active is { } active ? MainFullVerificationRunner.RunId(active.Commit) : null;
    internal Task? ActiveExecution => _attempts.ActiveExecution;

    internal static MainFullVerificationCoordinator? Create(OrchestratorWorkspace? workspace, ConductorDriver driver,
        Func<DateTimeOffset> clock, Action<string> progress,
        Func<string, IReadOnlyList<MainVerificationShard>?>? planForCommit = null)
    {
        if (workspace is null || driver._cohortWorkspace is null || driver._cohortAcceptanceVerifier is not { } verifier)
            return null;

        var store = new MainFullVerificationStore(workspace.RunEventStorePath);
        var events = new SqliteRunEventStore(workspace.RunEventStorePath, ensureSchema: false);
        var runner = new MainFullVerificationRunner(workspace, verifier, driver.ParallelAcceptanceAttemptCoordinator,
            new SelectedExecutionBackstopStore(events), new EscapedFailureLedger(events));
        var interval = MainFullVerificationSettings.ReadIntervalSeconds(
            Path.Combine(workspace.OrchestratorDirectory, "conductor-policy.json"), progress);
        progress($"{Event} result=configured intervalSeconds={interval}");
        return new(store, CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory), interval,
            () => ReadMainTip(workspace), (commit, token) => runner.TryReserve(commit, token), clock, progress,
            new MainFullVerificationAttemptCoordinator(workspace, clock), planForCommit);
    }

    internal IReadOnlyList<string> CoveredClasses(string commit)
    {
        lock (_sync)
            return _shardCoverage.TryGetValue(commit, out var classes) ? classes.Order(StringComparer.Ordinal).ToArray() : [];
    }

    private static string? ReadMainTip(OrchestratorWorkspace workspace)
    {
        var result = GitCli.Run(workspace.ExecutionDirectory, "rev-parse", "--verify", $"refs/heads/{workspace.IntegrationBranch}");
        return result.Succeeded && !result.DrainTimedOut ? result.Output.Trim() : null;
    }

    internal MainFullVerificationScheduler.Decision Service(int waitingGoalGates, Func<bool> capacityAdmitted)
    {
        lock (_sync)
        {
            using var admission = _attempts.TryAcquireAdmission();
            return admission is null ? MainFullVerificationScheduler.Decision.Deferred :
                ServiceCore(waitingGoalGates, capacityAdmitted);
        }
    }

    // Waiting goal gates defer a due run only within this grace; past it the run takes the next free slot.
    internal static readonly TimeSpan OverdueGrace = TimeSpan.FromMinutes(30);
    private string? _overdueAnnounced;

    // An overdue run keeps the tick's free slot: goal gate admission is suppressed so the run admits at tick end.
    internal static Func<bool> GoalAdmissionHold(MainFullVerificationCoordinator? coordinator, Func<bool> suppress,
        out bool overdue)
    {
        overdue = coordinator is not null && !suppress() && coordinator.IsOverdue();
        return overdue ? () => true : suppress;
    }

    internal bool IsOverdue()
    {
        lock (_sync)
        {
            using var admission = _attempts.TryAcquireAdmission();
            if (admission is null) return false;
            PollCore();
            if (_active is not null || store.Latest("admitted") is not { } previous ||
                store.Read(previous, "completed") is null)
                return false;
            var overdue = clock() - previous.AdmittedAt - TimeSpan.FromSeconds(intervalSeconds);
            if (overdue < OverdueGrace || mainTip() is not { } commit ||
                commit == previous.Commit || store.Contains(commit, "admitted"))
                return false;
            if (_overdueAnnounced != commit)
            {
                _overdueAnnounced = commit;
                progress($"{Event} result=overdue-priority commit={commit} overdueSeconds={(long)overdue.TotalSeconds} " +
                    $"graceSeconds={(long)OverdueGrace.TotalSeconds}");
            }
            return true;
        }
    }

    private MainFullVerificationScheduler.Decision ServiceCore(int waitingGoalGates, Func<bool> capacityAdmitted)
    {
        PollCore();
        if (_active is not null) return MainFullVerificationScheduler.Decision.NotDue;

        var now = clock();
        var previous = store.Latest("admitted");
        var interval = TimeSpan.FromSeconds(intervalSeconds);
        var completed = previous is null ? null : store.Read(previous, "completed");
        var retryDue = MainFullVerificationRetryPolicy.IsDue(completed, now);
        var outstanding = previous is not null && completed is null;
        if (outstanding || (!retryDue && !MainFullVerificationScheduler.IntervalElapsed(previous?.AdmittedAt, now, interval)))
            return MainFullVerificationScheduler.Decision.NotDue;

        var commit = mainTip();
        var retriesPrevious = commit is not null && retryDue && commit == previous?.Commit;
        var alreadyRequested = commit is not null && (commit == previous?.Commit || store.Contains(commit, "admitted"));
        var decision = MainFullVerificationScheduler.Decide(commit, alreadyRequested, previous?.AdmittedAt, now, interval,
            outstanding, waitingGoalGates, capacityAdmitted: true, shortRetryDue: retriesPrevious);
        if (decision != MainFullVerificationScheduler.Decision.Admit) return decision;
        if (!capacityAdmitted())
            return MainFullVerificationScheduler.Decision.Deferred;
        var plan = planForCommit?.Invoke(commit!)
            ?.Select(shard => shard with { Classes = shard.Classes.ToArray() }).ToArray();
        var run = reserve(commit!, _stop.Token);
        if (run is null)
            return MainFullVerificationScheduler.Decision.Deferred;

        try
        {
            var passed = store.Latest("completed", "passed");
            var passedWithUnconfirmed = store.Latest("completed", MainFullVerificationResult.PassedWithUnconfirmed);
            var lastPassed = (passedWithUnconfirmed?.CompletedAt > passed?.CompletedAt
                ? passedWithUnconfirmed : passed ?? passedWithUnconfirmed)?.Commit;
            var record = store.ReserveAdmission(commit!, retriesPrevious ? previous!.Attempt : 0, now, intervalSeconds);
            if (record is null) return MainFullVerificationScheduler.Decision.NotDue;
            var started = clock();
            record = record with { StartedAt = started };
            store.Write("started", record, started);
            _active = record;
            var reserved = run;
            run = null;
            _attempts.Start(record, lastPassed, reserved, plan, shards =>
            {
                lock (_sync)
                    if (_active == record) ObserveShards(record, shards);
            });
        }
        finally
        {
            run?.Lease?.Dispose();
        }

        progress($"{Event} result=started commit={commit} intervalSeconds={intervalSeconds}");
        return decision;
    }

    internal void Poll()
    {
        lock (_sync)
        {
            using var admission = _attempts.TryAcquireAdmission();
            if (admission is not null) PollCore();
        }
    }

    private void PollCore()
    {
        if (_active is null && store.Latest("admitted") is { } pending && store.Read(pending, "completed") is null)
            _active = store.Read(pending, "started") ?? pending;

        if (_active is { } active)
        {
            var completion = _attempts.Observe(active, out var shards);
            ObserveShards(active, completion?.Result.Shards ?? shards);
            if (completion is not null)
            {
                Complete(active, completion.Result, completion.CompletedAt);
                _attempts.ReleaseExecution();
                _active = null;
                _observedShards = 0;
            }
        }

        if (store.Latest("completed") is { } latest)
            PublishHold(latest);
        if (store.Latest("completed", "incomplete") is { } incomplete)
            PublishAttention(incomplete, "incomplete-item-raised", "incomplete");
    }

    private void ObserveShards(MainFullVerificationRecord admission, IReadOnlyList<MainFullVerificationResult>? shards)
    {
        if (shards is null) return;
        for (; _observedShards < shards.Count; _observedShards++)
            PublishShardResult(admission, shards[_observedShards]);
    }

    private void PublishShardResult(MainFullVerificationRecord admission, MainFullVerificationResult result)
    {
        if (ConfirmedFailures(result) is { } failures)
        {
            var record = admission with { Result = result, CompletedAt = clock() };
            var operation = ShardHoldOperation(result);
            if (store.Read(admission, operation) is null)
                WriteHold(record, failures, operation);
            if (!store.Contains(record.Commit, "hold-published"))
                store.Write("hold-published", record, clock());
        }
        else if (result is { Outcome: "passed", ExecutedClasses: { } executed })
        {
            if (!_shardCoverage.TryGetValue(admission.Commit, out var covered))
                _shardCoverage.Add(admission.Commit, covered = new(StringComparer.Ordinal));
            covered.UnionWith(executed);
        }
    }

    private void Complete(MainFullVerificationRecord active, MainFullVerificationResult result, DateTimeOffset now)
    {
        if (store.Read(active, "completed") is not null) return;
        var duration = Math.Max(0, (now - (active.StartedAt ?? active.AdmittedAt)).TotalSeconds);
        var completed = active with { CompletedAt = now, DurationSeconds = duration, Result = result };
        store.Write("completed", completed, now);
        var count = result.Failures?.Count ?? 0;
        var unconfirmed = result.Unconfirmed is { Count: > 0 } names
            ? $" unconfirmedTests={OneLine(string.Join(",", names))}" : "";
        progress(FormattableString.Invariant(
            $"{Event} result={result.Outcome} commit={active.Commit} durationSeconds={duration:0.###} failingTests={count} truncated={Math.Max(0, count - MaxHoldLines)} detail={OneLine(result.Detail ?? "none")}{unconfirmed}"));
    }

    private void PublishHold(MainFullVerificationRecord record)
    {
        if (ConfirmedFailures(record.Result) is { } failures)
        {
            if (!store.Contains(record.Commit, "hold-published"))
                WriteHold(record, failures, "hold-published");
            PublishAttention(record, "item-raised", "failure");
        }
        else if (record.Result?.Shards?.FirstOrDefault(shard => ConfirmedFailures(shard) is not null) is { } red)
            PublishAttention(record with { Result = red }, "item-raised", "failure");
    }

    private void WriteHold(MainFullVerificationRecord record, IReadOnlyList<MainFullVerificationFailure> failures,
        string operation)
    {
        string? tip;
        try { tip = mainTip(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { tip = null; }
        var reason = tip is not null && !string.Equals(tip, record.Commit, StringComparison.OrdinalIgnoreCase)
            ? "tip-moved" : "confirmed-by-rerun";
        foreach (var failure in failures.Take(MaxHoldLines))
            progress($"{HoldEvent} commit={record.Commit} test={OneLine(failure.Test)} landing={failure.Landing ?? "undetermined"} landingGoal={failure.Goal ?? "none"} revert=withheld reason={reason}");
        store.Write(operation, record, clock());
    }

    private void PublishAttention(MainFullVerificationRecord record, string operation, string category)
    {
        if (store.Contains(record.Commit, operation)) return;
        var correlation = $"main-full-verification-{category}:{record.Commit}";
        try
        {
            if (!items.ListAsync().GetAwaiter().GetResult().Any(item => item.CorrelationKey == correlation))
            {
                var result = record.Result!;
                var body = result.Outcome == "incomplete"
                    ? $"attempt={record.Attempt}/{MainFullVerificationRetryPolicy.MaxAttempts} detail={OneLine(result.Detail ?? "none")}"
                    : JsonSerializer.Serialize(record);
                items.RaiseAsync(CollaborationItemType.Verify, null,
                    $"Main full verification {result.Outcome} at {record.Commit}", body, correlation)
                    .GetAwaiter().GetResult();
            }
            store.Write(operation, record, clock());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or InvalidOperationException)
        {
            progress($"{Event} result=item-pending commit={record.Commit} detail={OneLine(ex.Message)}");
        }
    }

    private static string OneLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ');

    public void Dispose()
    {
        lock (_sync)
        {
            _stop.Cancel();
            _stop.Dispose();
            _attempts.ReleaseExecution();
            _active = null;
        }
    }
}
