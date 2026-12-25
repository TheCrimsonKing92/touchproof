using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using static Mcg.AgentOrchestrator.App.Orchestration.MainFullVerificationAttemptCoordinator;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class MainFullVerificationCoordinator(
    MainFullVerificationStore store, ICollaborationItemStore items, int intervalSeconds,
    Func<string?> mainTip, Func<string, CancellationToken, MainFullVerificationRun?> reserve,
    Func<DateTimeOffset> clock, Action<string> progress,
    MainFullVerificationAttemptCoordinator? attemptCoordinator = null,
    Func<string, IReadOnlyList<MainVerificationShard>?>? planForCommit = null,
    MainVerificationRollingAdmission? rolling = null,
    GateEvidenceOutcomeRecorder? gateEvidence = null) : IDisposable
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
        return CreateForOwnedAttempts(store, CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory), interval,
            () => ReadMainTip(workspace), runner, clock, progress,
            new MainFullVerificationAttemptCoordinator(workspace, clock), events, planForCommit,
            new GateEvidenceOutcomeRecorder(workspace.PortfolioStorePath, workspace.OrchestratorDirectory,
                workspace.ExecutionDirectory, progress));
    }

    internal static MainFullVerificationCoordinator CreateForOwnedAttempts(
        MainFullVerificationStore store, ICollaborationItemStore items, int intervalSeconds,
        Func<string?> mainTip, MainFullVerificationRunner runner, Func<DateTimeOffset> clock, Action<string> progress,
        MainFullVerificationAttemptCoordinator attempts, SqliteRunEventStore events,
        Func<string, IReadOnlyList<MainVerificationShard>?>? planForCommit, GateEvidenceOutcomeRecorder? gateEvidence = null) =>
        CreateWithPlanSource(store, items, intervalSeconds, mainTip,
            (commit, token) => runner.TryReserveOwnedAdmission(commit, token, rollingShard: planForCommit is not null),
            clock, progress, attempts, events, planForCommit, gateEvidence);

    internal static MainFullVerificationCoordinator CreateWithPlanSource(
        MainFullVerificationStore store, ICollaborationItemStore items, int intervalSeconds,
        Func<string?> mainTip, Func<string, CancellationToken, MainFullVerificationRun?> reserve,
        Func<DateTimeOffset> clock, Action<string> progress, MainFullVerificationAttemptCoordinator attempts,
        SqliteRunEventStore events, Func<string, IReadOnlyList<MainVerificationShard>?>? planForCommit,
        GateEvidenceOutcomeRecorder? gateEvidence = null) =>
        new(store, items, intervalSeconds, mainTip, reserve, clock, progress, attempts, planForCommit,
            planForCommit is null ? null : new(events), gateEvidence);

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

    internal MainFullVerificationScheduler.Decision Service(int waitingGoalGates, Func<bool> capacityAdmitted,
        bool overduePriority = false)
    {
        lock (_sync)
        {
            using var admission = _attempts.TryAcquireAdmission();
            return admission is null ? MainFullVerificationScheduler.Decision.Deferred :
                ServiceCore(waitingGoalGates, capacityAdmitted, overduePriority);
        }
    }

    // Waiting goal gates defer a due run only within this grace; past it the run takes the next free slot.
    internal static readonly TimeSpan OverdueGrace = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan UnavailablePlanRetryDelay = TimeSpan.FromMinutes(1);
    // Set when a goal gate occupies acceptance after the last shard admission; overdue shards alternate with goal gates.
    private bool _goalGateSinceShard;
    private string? _overdueAnnounced;
    private (string Commit, DateTimeOffset RetryAt)? _unavailablePlan;

    // An overdue run keeps the tick's free slot: goal gate admission is suppressed so the run admits at tick end.
    internal static Func<bool> GoalAdmissionHold(MainFullVerificationCoordinator? coordinator, Func<bool> suppress,
        out bool overdue, bool goalGateLive = false)
    {
        coordinator?.ObserveGoalGateOccupancy(goalGateLive);
        overdue = coordinator is not null && !suppress() && coordinator.IsOverdue();
        return overdue ? () => true : suppress;
    }

    internal bool TryYield(Func<bool> goalGateAdmissible)
    {
        lock (_sync)
        {
            using var admission = _attempts.TryAcquireAdmission();
            if (admission is null || _active is not { AdmissionMode: MainFullVerificationRecord.Idle } active ||
                !goalGateAdmissible() || _attempts.Yield(active) is not { } completion)
                return false;

            Finish(active, completion);
            return true;
        }
    }

    internal void ObserveGoalGateOccupancy(bool goalGateLive)
    {
        lock (_sync)
            _goalGateSinceShard |= goalGateLive;
    }

    internal bool IsOverdue()
    {
        lock (_sync)
        {
            using var admission = _attempts.TryAcquireAdmission();
            if (admission is null) return false;
            PollCore();
            if (_active is not null) return false;
            var previous = store.Latest("admitted");
            var completed = previous is null ? null : store.Read(previous, "completed");
            if (previous is not null && completed is null) return false;

            var interval = rolling?.ReadInterval();
            // The service pass turns a retryable exhausted interval into a continuing one before it can be overdue.
            if (interval is { CanRetryUncovered: true }) return false;
            var continuing = interval is { IsComplete: false, HasNextShard: true };
            var yielded = completed?.Result?.Outcome == MainFullVerificationResult.Yielded;
            var baseline = continuing ? interval!.DueBaseline :
                interval?.StartedAt ?? (previous is null ? null : IntervalBaseline(previous, yielded));
            if (baseline is null) return false;
            // Each overdue shard hands the freed slot to goal gates until one of them has occupied acceptance.
            if (continuing && interval!.NextPosition > 0 && completed is not null && !_goalGateSinceShard)
                return false;

            var overdue = clock() - baseline.Value - TimeSpan.FromSeconds(intervalSeconds);
            if (overdue < OverdueGrace || (yielded && overdue == OverdueGrace) ||
                mainTip() is not { } commit || string.IsNullOrWhiteSpace(commit) ||
                (!continuing &&
                    (_unavailablePlan?.Commit == commit ||
                        (commit == previous?.Commit ? !yielded : store.Contains(commit, "admitted")))))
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

    private static DateTimeOffset IntervalBaseline(MainFullVerificationRecord previous, bool yielded) =>
        (yielded || previous.AdmissionMode == MainVerificationRollingAdmission.AdmissionMode
            ? previous.IntervalBaselineAt : null) ?? previous.AdmittedAt;

    private MainFullVerificationScheduler.Decision ServiceCore(int waitingGoalGates, Func<bool> capacityAdmitted,
        bool overduePriority)
    {
        PollCore();
        if (_active is not null) return MainFullVerificationScheduler.Decision.NotDue;

        var now = clock();
        var previous = store.Latest("admitted");
        var interval = TimeSpan.FromSeconds(intervalSeconds);
        var completed = previous is null ? null : store.Read(previous, "completed");
        var yielded = completed?.Result?.Outcome == MainFullVerificationResult.Yielded;
        DateTimeOffset? baseline = previous is null ? null : IntervalBaseline(previous, yielded);
        var outstanding = previous is not null && completed is null;
        if (outstanding) return MainFullVerificationScheduler.Decision.NotDue;
        if (rolling is not null)
            return ServiceRolling(rolling, previous, baseline, now, interval,
                overduePriority ? 0 : waitingGoalGates, capacityAdmitted);

        var retryDue = MainFullVerificationRetryPolicy.IsDue(completed, now);
        if (!retryDue && !MainFullVerificationScheduler.IntervalElapsed(baseline, now, interval))
            return MainFullVerificationScheduler.Decision.NotDue;

        var commit = mainTip();
        var retriesPrevious = commit is not null && (retryDue || yielded) && commit == previous?.Commit;
        var alreadyRequested = commit is not null && (commit == previous?.Commit || store.Contains(commit, "admitted"));
        var decision = MainFullVerificationScheduler.Decide(commit, alreadyRequested, baseline, now, interval,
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
            var lastPassed = PreviousPassingCommit();
            var mode = overduePriority ? MainFullVerificationRecord.OverduePriority : MainFullVerificationRecord.Idle;
            var latestDueBaseline = now - interval;
            var dueBaseline = baseline is { } prior && prior < latestDueBaseline ? prior : latestDueBaseline;
            var record = store.ReserveAdmission(commit!, retriesPrevious ? previous!.Attempt : 0, now, intervalSeconds,
                mode, dueBaseline);
            if (record is null) return MainFullVerificationScheduler.Decision.NotDue;
            var reserved = run;
            run = null;
            StartExecution(record, reserved, plan, lastPassed);
        }
        finally
        {
            run?.Lease?.Dispose();
        }

        return decision;
    }

    private MainFullVerificationScheduler.Decision ServiceRolling(MainVerificationRollingAdmission admission,
        MainFullVerificationRecord? previous, DateTimeOffset? priorBaseline, DateTimeOffset now, TimeSpan cadence,
        int waitingGoalGates, Func<bool> capacityAdmitted)
    {
        var interval = admission.ReadInterval();
        // Exhausted without full passing coverage: rerun the uncovered classes, then leave only through a new interval.
        if (interval is { CanRetryUncovered: true })
            interval = admission.RetryUncovered(interval, now, progress);
        if (interval is { IsExhausted: true } &&
            !MainFullVerificationScheduler.IntervalElapsed(interval.StartedAt, now, cadence))
        {
            admission.ReportIncomplete(interval, now, progress);
            return MainFullVerificationScheduler.Decision.NotDue;
        }

        var newInterval = interval is null || interval.IsComplete || interval.IsExhausted;
        var baseline = interval?.StartedAt ?? priorBaseline;
        if (newInterval && !MainFullVerificationScheduler.IntervalElapsed(baseline, now, cadence))
            return MainFullVerificationScheduler.Decision.NotDue;

        var commit = mainTip();
        var alreadyRequested = newInterval && commit is not null && store.Contains(commit, "admitted");
        var decision = MainVerificationRollingAdmission.Decide(newInterval ? null : interval, commit, alreadyRequested,
            baseline, now, cadence, waitingGoalGates);
        if (decision == MainFullVerificationScheduler.Decision.NotDue) return decision;

        var retryAt = newInterval && _unavailablePlan is { } unavailable && unavailable.Commit == commit
            ? unavailable.RetryAt : (DateTimeOffset?)null;
        if (retryAt is { } retry && now < retry) return MainFullVerificationScheduler.Decision.Deferred;

        var canAdmit = decision == MainFullVerificationScheduler.Decision.Admit && capacityAdmitted();
        // A previously unavailable plan can recover while goal gates continue to use the slots.
        if (!canAdmit && retryAt is null) return MainFullVerificationScheduler.Decision.Deferred;

        if (newInterval)
        {
            var latestDueBaseline = now - cadence;
            var dueBaseline = baseline is { } prior && prior < latestDueBaseline ? prior : latestDueBaseline;
            // A passing shard cannot establish the last passing whole-tree commit for attribution.
            var lastWholeTreePass = interval is null ? PreviousPassingCommit() : interval.LastWholeTreePass;
            interval = MainVerificationRollingAdmission.Interval.Create(planForCommit?.Invoke(commit!), now, dueBaseline,
                lastWholeTreePass);
            if (interval is null)
            {
                _unavailablePlan = (commit!, clock() + UnavailablePlanRetryDelay);
                progress($"{Event} result=deferred reason=shard-plan-unavailable commit={commit}");
                return MainFullVerificationScheduler.Decision.Deferred;
            }
            _unavailablePlan = null;
        }
        if (!canAdmit) return MainFullVerificationScheduler.Decision.Deferred;

        var current = interval ?? throw new InvalidOperationException("Main verification interval was not prepared.");

        var run = reserve(commit!, _stop.Token);
        if (run is null) return MainFullVerificationScheduler.Decision.Deferred;

        try
        {
            var attempt = NextAttempt(commit!, previous);
            // A crash before the attempt is written still consumes this position.
            var shard = admission.Consume(current, commit!, attempt, now);
            var record = store.ReserveAdmission(commit!, attempt - 1, now, intervalSeconds,
                MainVerificationRollingAdmission.AdmissionMode, current.StartedAt);
            if (record is null) return MainFullVerificationScheduler.Decision.NotDue;

            var reserved = run;
            run = null;
            StartExecution(record, reserved, [shard], current.LastWholeTreePass);
            return decision;
        }
        finally
        {
            run?.Lease?.Dispose();
        }
    }

    private int NextAttempt(string commit, MainFullVerificationRecord? previous)
    {
        if (previous is null) return 1;
        if (previous.Commit == commit) return previous.Attempt + 1;

        var attempt = 1;
        while (store.Read(new(commit, default, intervalSeconds, Attempt: attempt), "admitted") is not null)
            attempt++;
        return attempt;
    }

    private string? PreviousPassingCommit()
    {
        var passed = store.Latest("completed", "passed");
        var passedWithUnconfirmed = store.Latest("completed", MainFullVerificationResult.PassedWithUnconfirmed);
        return (passedWithUnconfirmed?.CompletedAt > passed?.CompletedAt
            ? passedWithUnconfirmed : passed ?? passedWithUnconfirmed)?.Commit;
    }

    private void StartExecution(MainFullVerificationRecord record, MainFullVerificationRun run,
        IReadOnlyList<MainVerificationShard>? plan, string? lastPassed)
    {
        try
        {
            var started = clock();
            _goalGateSinceShard = false;
            record = record with { StartedAt = started };
            store.Write("started", record, started);
            _active = record;
        }
        catch
        {
            run.Lease?.Dispose();
            throw;
        }

        _attempts.Start(record, lastPassed, run, plan, (shards, yielding) =>
        {
            // Yield holds the coordinator lock while waiting for local verification to finish.
            while (!_sync.TryEnter(TimeSpan.FromMilliseconds(50)))
                yielding.ThrowIfCancellationRequested();
            try
            {
                yielding.ThrowIfCancellationRequested();
                if (_active == record) ObserveShards(record, shards);
            }
            finally { _sync.Exit(); }
        });
        progress($"{Event} result=started commit={record.Commit} intervalSeconds={intervalSeconds}");
    }

    internal void Poll()
    {
        lock (_sync)
        {
            using var admission = _attempts.TryAcquireAdmission();
            if (admission is not null) PollCore();
        }

        try
        {
            gateEvidence?.RecordRoutineWindowsAsync(clock()).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            progress($"GATE_EVIDENCE_OUTCOME result=failed path=routine detail={OneLine(ex.Message)}");
        }
    }

    private void PollCore()
    {
        if (_active is null && store.Latest("admitted") is { } pending && store.Read(pending, "completed") is null)
            _active = store.Read(pending, "started") ?? pending;

        if (_active is { } active)
        {
            var completion = _attempts.Observe(active, out var shards);
            if (completion is not null) Finish(active, completion);
            else ObserveShards(active, shards);
        }

        if (store.Latest("completed") is { } latest)
            PublishHold(latest);
        if (store.Latest("completed", "incomplete") is { } incomplete)
            PublishAttention(incomplete, "incomplete-item-raised", "incomplete");
    }

    private void Finish(MainFullVerificationRecord active, MainFullVerificationAttemptResult completion)
    {
        ObserveShards(active, completion.Result.Shards);
        if (active.AdmissionMode == MainVerificationRollingAdmission.AdmissionMode &&
            store.Read(active, "completed") is null)
            rolling?.RecordOutcome(active, completion);
        if (Complete(active, completion.Result, completion.CompletedAt) &&
            completion.Result.Outcome == "passed" && gateEvidence is not null)
        {
            try
            {
                gateEvidence.RecordCompletionAsync(active, completion.CompletedAt).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                progress($"GATE_EVIDENCE_OUTCOME result=failed commit={active.Commit} detail={OneLine(ex.Message)}");
            }
        }
        _attempts.ReleaseExecution();
        _active = null;
        _observedShards = 0;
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
            {
                var classes = admission.AdmissionMode == MainVerificationRollingAdmission.AdmissionMode
                    ? rolling?.AdmittedClasses(admission) : null;
                WriteHold(record, failures, operation, classes);
            }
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

    private bool Complete(MainFullVerificationRecord active, MainFullVerificationResult result, DateTimeOffset now)
    {
        if (store.Read(active, "completed") is not null) return false;
        var duration = Math.Max(0, (now - (active.StartedAt ?? active.AdmittedAt)).TotalSeconds);
        var completed = active with { CompletedAt = now, DurationSeconds = duration, Result = result };
        store.Write("completed", completed, now);
        if (result.Outcome == MainFullVerificationResult.Yielded)
        {
            progress(FormattableString.Invariant($"{Event} result={result.Outcome} commit={active.Commit} elapsedSeconds={duration:0.###}"));
            return true;
        }
        var count = result.Failures?.Count ?? 0;
        var unconfirmed = result.Unconfirmed is { Count: > 0 } names
            ? $" unconfirmedTests={OneLine(string.Join(",", names))}" : "";
        progress(FormattableString.Invariant(
            $"{Event} result={result.Outcome} commit={active.Commit} durationSeconds={duration:0.###} failingTests={count} truncated={Math.Max(0, count - MaxHoldLines)} detail={OneLine(result.Detail ?? "none")}{unconfirmed}"));
        return true;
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
        string operation, IReadOnlyList<string>? classes = null)
    {
        string? tip;
        try { tip = mainTip(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { tip = null; }
        var reason = tip is not null && !string.Equals(tip, record.Commit, StringComparison.OrdinalIgnoreCase)
            ? "tip-moved" : "confirmed-by-rerun";
        var shard = classes is null ? "" : $" shardClasses={OneLine(string.Join(",", classes))}";
        foreach (var failure in failures.Take(MaxHoldLines))
            progress($"{HoldEvent} commit={record.Commit} test={OneLine(failure.Test)} landing={failure.Landing ?? "undetermined"} landingGoal={failure.Goal ?? "none"} revert=withheld reason={reason}{shard}");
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

internal static class IdleMainVerificationSoloProbe
{
    internal static bool HasAdmissibleGoal(IEnumerable<Goal> waiting, ConductorDriver driver,
        ConductorAutonomyPolicy policy, int tick, Dictionary<string, ParallelLandingOutcome> results,
        Action<string> progress, Func<bool> suppressGoalAdmission, Func<Goal, bool> waitsForCapacity,
        Func<Goal, bool> resolveBeforeAdmission, Func<Goal, bool> canUseFreedSlot)
    {
        foreach (var goal in waiting)
        {
            if (suppressGoalAdmission()) return false;
            if (!waitsForCapacity(goal)) continue;

            // Deadline expiry can make a deferred receipt replayable on this very tick.
            // Resolve it before preparing a new gate or giving up the occupied slot.
            try
            {
                if (resolveBeforeAdmission(goal)) continue;
            }
            catch (AcceptanceArtifactWriterLeaseBusyException ex)
            {
                var goalPrefix = goal.Id.Value[..8];
                var decision = VerifyingStagePolicy.Evaluate(new(
                    GoalLifecycleState.Verified, IsConductorTick: true, goal.Status,
                    ArtifactWriterBusy: true, ArtifactWriterMessage: ex.Message));
                var hold = new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, decision.Reason)
                    { Decision = decision.ToRecord() };
                results[goal.Id.Value] = new(new(goal.Id.Value, goalPrefix, policy.Name, hold), null);
                progress($"ADMISSION tick={tick} result=deferred reason=acceptance-artifact-writer-busy goal={goalPrefix} detail={ConductorDiagnosticText.SanitizeReason(ex.Message)}");
                continue;
            }
            catch (Exception ex)
            {
                var reason = ConductorDiagnosticText.BoundSingleLine($"parallel acceptance fault isolated before goal advance: {ex.GetType().Name}: {ex.Message}");
                var decision = ParallelLandingAcceptanceEscalationPolicy.Evaluate(
                    new(ParallelLandingAcceptanceEscalationCause.PreAdvanceIsolatedFault, null, FaultType: ex.GetType().Name), reason).ToRecord();
                results[goal.Id.Value] = new(ConductorBatchLoop.EscalateParallelAcceptanceSafely(driver, goal, policy, reason, decision), null);
                progress($"ADMISSION tick={tick} result=escalated reason=parallel-acceptance-fault goal={goal.Id.Value[..8]} detail={ConductorDiagnosticText.SanitizeReason(reason)}");
                continue;
            }

            if (!suppressGoalAdmission() && canUseFreedSlot(goal)) return true;
        }
        return false;
    }
}
