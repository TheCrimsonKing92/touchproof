using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class MainFullVerificationCoordinator(
    MainFullVerificationStore store, ICollaborationItemStore items, int intervalSeconds,
    Func<string?> mainTip, Func<string, CancellationToken, MainFullVerificationRun?> reserve,
    Func<DateTimeOffset> clock, Action<string> progress) : IDisposable
{
    internal const string HoldEvent = "MAIN_FULL_VERIFICATION_HOLD";
    internal const string Event = "MAIN_FULL_VERIFICATION";
    private const int MaxHoldLines = 10;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _sync = new();
    private MainFullVerificationRecord? _active;
    private Task<(MainFullVerificationResult Result, DateTimeOffset CompletedAt)>? _execution;
    private List<MainFullVerificationResult>? _activeShards;
    private readonly Dictionary<string, HashSet<string>> _shardCoverage = new(StringComparer.OrdinalIgnoreCase);
    private bool _initialized;

    internal string? ActiveRunId => _active is { } active ? MainFullVerificationRunner.RunId(active.Commit) : null;
    internal Task? ActiveExecution => _execution;

    internal static MainFullVerificationCoordinator? Create(OrchestratorWorkspace? workspace, ConductorDriver driver,
        Func<DateTimeOffset> clock, Action<string> progress,
        Func<string, IReadOnlyList<MainVerificationShard>?>? planForCommit = null)
    {
        if (workspace is null || driver._cohortWorkspace is null || driver._cohortAcceptanceVerifier is not { } verifier)
            return null;

        var store = new MainFullVerificationStore(workspace.RunEventStorePath);
        var events = new SqliteRunEventStore(workspace.RunEventStorePath, ensureSchema: false);
        var runner = new MainFullVerificationRunner(workspace, verifier, driver.ParallelAcceptanceAttemptCoordinator,
            new SelectedExecutionBackstopStore(events), new EscapedFailureLedger(events),
            readTrainSources: tree => driver._groupedGateAttempts is { } grouped && driver.MergeTrainReceiptStore is { } trains
                ? MainFullVerificationRunner.ReadTrainReuseSources(tree, grouped.ReadAll(), trains.TryReadReceipt) : []);
        var interval = MainFullVerificationSettings.ReadIntervalSeconds(
            Path.Combine(workspace.OrchestratorDirectory, "conductor-policy.json"), progress);
        progress($"{Event} result=configured intervalSeconds={interval}");
        return new(store, CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory), interval,
            () => ReadMainTip(workspace), (commit, token) => runner.TryReserve(commit, token, planForCommit?.Invoke(commit)),
            clock, progress);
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
            return ServiceCore(waitingGoalGates, capacityAdmitted);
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
        if (!capacityAdmitted() || reserve(commit!, _stop.Token) is not { } run)
            return MainFullVerificationScheduler.Decision.Deferred;

        try
        {
            var passed = store.Latest("completed", "passed");
            var passedWithUnconfirmed = store.Latest("completed", MainFullVerificationResult.PassedWithUnconfirmed);
            var lastPassed = (passedWithUnconfirmed?.CompletedAt > passed?.CompletedAt
                ? passedWithUnconfirmed : passed ?? passedWithUnconfirmed)?.Commit;
            var record = store.ReserveAdmission(commit!, retriesPrevious ? previous!.Attempt : 0, now, intervalSeconds);
            if (record is null)
            {
                run.Lease?.Dispose();
                return MainFullVerificationScheduler.Decision.NotDue;
            }
            var started = clock();
            record = record with { StartedAt = started };
            store.Write("started", record, started);
            var token = _stop.Token;
            var shards = run.ShardExecutions is { Count: > 0 } ? new List<MainFullVerificationResult>() : null;
            _execution = Task.Run(() => (Execute(record, run, lastPassed, token, shards), clock()));
            _active = record;
            _activeShards = shards;
        }
        catch
        {
            run.Lease?.Dispose();
            _initialized = false;
            throw;
        }

        progress($"{Event} result=started commit={commit} intervalSeconds={intervalSeconds}");
        return decision;
    }

    internal void Poll()
    {
        lock (_sync)
            PollCore();
    }

    private void PollCore()
    {
        if (!_initialized)
        {
            if (store.Latest("admitted") is { } pending && store.Read(pending, "completed") is null)
                Complete(store.Read(pending, "started") ?? pending,
                    new("interrupted", "conductor-generation-ended"), clock());
            _initialized = true;
        }

        if (_execution is { IsCompleted: true } execution && _active is { } active)
        {
            var (result, completedAt) = execution.GetAwaiter().GetResult();
            Complete(active, result, completedAt);
            _execution = null;
            _active = null;
            _activeShards = null;
        }

        if (store.Latest("completed") is { } latest)
            PublishHold(latest);
        if (store.Latest("completed", "incomplete") is { } incomplete)
            PublishAttention(incomplete, "incomplete-item-raised", "incomplete");
    }

    private MainFullVerificationResult Execute(MainFullVerificationRecord admission, MainFullVerificationRun run,
        string? lastPassed, CancellationToken token, List<MainFullVerificationResult>? shards)
    {
        try
        {
            using var lease = run.Lease;
            token.ThrowIfCancellationRequested();
            if (shards is not null)
                return ExecuteShards(admission, run.ShardExecutions!, lastPassed, token, shards);

            var result = run.Execute(lastPassed, token);
            return token.IsCancellationRequested ? new("interrupted", "conductor-stopped") : result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new("interrupted", "conductor-stopped", Shards: shards?.ToArray());
        }
        catch (Exception ex)
        {
            return new("incomplete", $"{ex.GetType().Name}: {ex.Message}", FromRunException: true, Shards: shards?.ToArray());
        }
    }

    private MainFullVerificationResult ExecuteShards(MainFullVerificationRecord admission,
        IReadOnlyList<Func<string?, CancellationToken, MainFullVerificationResult>> execute,
        string? lastPassed, CancellationToken token, List<MainFullVerificationResult> shards)
    {
        for (var index = 0; index < execute.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var result = execute[index](lastPassed, token) with { ShardOrdinal = index + 1, ShardCount = execute.Count };
            lock (_sync)
            {
                token.ThrowIfCancellationRequested();
                shards.Add(result);
                PublishShardResult(admission, result);
            }

            switch (result.Outcome)
            {
                case "incomplete":
                case "interrupted":
                    return new(result.Outcome, result.Detail, FromRunException: result.FromRunException,
                        Unconfirmed: result.Unconfirmed, Shards: shards.ToArray());
                case "passed":
                case MainFullVerificationResult.PassedWithUnconfirmed:
                case "failed" when ConfirmedFailures(result) is not null:
                    break;
                default:
                    throw new InvalidOperationException($"Invalid main verification shard outcome '{result.Outcome}'.");
            }
        }

        var failures = shards.SelectMany(result => result.Failures ?? []).Distinct().ToArray();
        var unconfirmed = shards.SelectMany(result => result.Unconfirmed ?? []).Distinct(StringComparer.Ordinal).ToArray();
        if (failures.Length > 0)
            return new("failed", Failures: failures, Unconfirmed: unconfirmed, Shards: shards.ToArray());
        if (shards.Any(result => result.Outcome == MainFullVerificationResult.PassedWithUnconfirmed))
            return new(MainFullVerificationResult.PassedWithUnconfirmed, Unconfirmed: unconfirmed, Shards: shards.ToArray());
        return new("passed", Shards: shards.ToArray());
    }

    private void PublishShardResult(MainFullVerificationRecord admission, MainFullVerificationResult result)
    {
        if (ConfirmedFailures(result) is { } failures)
        {
            var record = admission with { Result = result, CompletedAt = clock() };
            WriteHold(record, failures, $"shard-hold-{result.ShardOrdinal}");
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
            WriteHold(record, failures, "hold-published");
            PublishAttention(record, "item-raised", "failure");
        }
        else if (record.Result?.Shards?.FirstOrDefault(shard => ConfirmedFailures(shard) is not null) is { } red)
            PublishAttention(record with { Result = red }, "item-raised", "failure");
    }

    // Confirmation fills Unconfirmed even when all reruns fail. Older records lack that evidence.
    private static IReadOnlyList<MainFullVerificationFailure>? ConfirmedFailures(MainFullVerificationResult? result) =>
        result is { Outcome: "failed", Unconfirmed: not null, Failures: { Count: > 0 } failures } ? failures : null;

    private void WriteHold(MainFullVerificationRecord record, IReadOnlyList<MainFullVerificationFailure> failures,
        string operation)
    {
        if (store.Contains(record.Commit, operation)) return;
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
            DisposeCore();
    }

    private void DisposeCore()
    {
        try
        {
            if (_active is not null)
            {
                PollCore();
                if (_active is { } active)
                {
                    _stop.Cancel();
                    Complete(active, new("interrupted", "conductor-stopped", Shards: _activeShards?.ToArray()), clock());
                }
            }
        }
        finally
        {
            _stop.Cancel();
            _stop.Dispose();
        }
    }
}
