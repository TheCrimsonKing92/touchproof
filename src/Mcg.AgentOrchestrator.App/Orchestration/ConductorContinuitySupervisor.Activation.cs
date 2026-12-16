using System.Globalization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using FirstTickLimit = Mcg.AgentOrchestrator.App.Orchestration.ConductorFirstTickProgressDeadline.Limit;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum ConductorActivationRevertReason
{
    SuccessorExited,
    ReadinessNeverReported,
    TickStall,
    AdmissionCensusFailing,
    AdmissionStalled,
    ProbeNotAdmitted,
    ProbeNotCompleted,
    AdmissionOwnerIdle
}

internal sealed record ConductorActivationBuild(
    string CommitSha,
    string StagedBuildId,
    IReadOnlyList<string>? CommandPrefix,
    IDisposable? Lease)
{
    internal static ConductorActivationBuild FromSuccessor(
        ConductorPreparedSuccessor successor,
        string dotnetPath) =>
        new(successor.RepositoryHead, successor.RunDirectory, [dotnetPath, successor.AppDllPath],
            successor.RunDirectoryLease);
}

internal sealed partial class ConductorContinuitySupervisor
{
    private FleetBuildAdoptionSummary? _fleetBuildAdoptionSummary;
    private FleetBuildRollingRestartTrigger? _fleetRollingRestartTrigger;
    private CostGoalOutcomeSweep? _costGoalOutcomeSweep;
    internal Func<FleetBuildRollingRestartTrigger>? FleetRollingRestartTriggerFactory { get; init; }
    internal Func<FleetBuildAdoptionSummary>? FleetAdoptionSummaryFactory { get; init; }
    internal Func<OrchestratorWorkspace>? ActivationRevertWorkspaceFactory { get; init; }
    internal Func<string, string, string, ActivationFailedMainRevert.Result>? RevertFailedActivation { get; init; }
    internal Func<string, string, string, bool>? PushActivationRevert { get; init; }

    internal const string ActivationHealthyTicksEnvironmentVariable = "MCG_ORCHESTRATOR_ACTIVATION_HEALTHY_TICKS";
    internal const int DefaultActivationHealthyTicks = 3;
    internal const string ActivationStallTimeoutEnvironmentVariable = "MCG_ORCHESTRATOR_ACTIVATION_STALL_MINUTES";
    // The successor's first tick after a relaunch is its heaviest (sweeps, dispatch and evidence starts for
    // every goal). On 2026-10-16 a full board took over 2 minutes, and both the new and restored builds were
    // reverted as stalled. Measured tick spacing that day: p90 128 s, p99 191 s.
    internal static readonly TimeSpan DefaultActivationStallTimeout = TimeSpan.FromMinutes(10);

    internal static TimeSpan ResolveActivationStallTimeout(string? configuredValue) =>
        double.TryParse(configuredValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) &&
        minutes > 0 && minutes <= 24 * 60
            ? TimeSpan.FromMinutes(minutes)
            : DefaultActivationStallTimeout;

    internal static int ResolveActivationHealthyTicks(string? configuredValue) =>
        int.TryParse(configuredValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            ? Math.Max(1, count)
            : DefaultActivationHealthyTicks;

    private sealed class ActivationMonitor
    {
        private readonly Func<DateTimeOffset> _utcNow;
        private readonly object _gate = new();
        private readonly ActivationAdmissionHealthTracker _admissionHealth = new();
        private readonly ActivationAdmissionProbeTracker? _probe;
        private readonly (ConductorActivationSilenceWindow Silence, TimeSpan Ceiling)? _firstTickLimits;
        private ConductorFirstTickProgressDeadline? _firstTick;
        private bool _admissionHealthyAtLastTick = true;
        private bool _started;
        private int _ticks;
        private int? _lastTick;
        private DateTimeOffset? _lastTickEndAt;
        private DateTimeOffset? _lastDrainAt;
        private DateTimeOffset? _lastLiveGateDrainAt;
        private DateTimeOffset _lastLineAt;
        private DateTimeOffset? _loopReadyAt;
        private readonly DateTimeOffset _launchedAt;
        private DateTimeOffset? _lastStartupProgressAt;
        private TaskCompletionSource _changed = NewSignal();

        internal ActivationMonitor(Func<DateTimeOffset> utcNow, ActivationAdmissionProbeTracker? probe = null,
            (ConductorActivationSilenceWindow Silence, TimeSpan Ceiling)? firstTickLimits = null)
        {
            _utcNow = utcNow;
            _probe = probe;
            _firstTickLimits = firstTickLimits;
            _launchedAt = _lastLineAt = utcNow();
        }

        internal ConductorActivationSilenceWindow? SilenceWindow => _firstTickLimits?.Silence;

        internal void OnLine(string? line)
        {
            if (line is null) return;
            lock (_gate)
            {
                var nonBlank = !string.IsNullOrWhiteSpace(line);
                if (nonBlank) _lastLineAt = _utcNow();
                var isDrain = _started && line.StartsWith("LOOP_RELAUNCH_DRAIN ", StringComparison.Ordinal);
                // Drain messages describe the handoff hold and cannot renew the first-tick deadline.
                var firstTick = nonBlank && !isDrain ? _firstTick : null;
                if (firstTick is not null)
                {
                    firstTick.Observe(_lastLineAt);
                    if (firstTick.Expired != FirstTickLimit.None)
                    {
                        SignalChanged();
                        return;
                    }
                }
                var startupProgress = !_started && line.StartsWith("STARTUP_PROGRESS phase=", StringComparison.Ordinal);
                if (startupProgress) _lastStartupProgressAt = _lastLineAt;
                var probeChanged = false;
                if (_started && _probe is not null)
                {
                    var before = _probe.Evaluate(_utcNow());
                    var after = _probe.Observe(line, _utcNow());
                    probeChanged = before != after || ActivationAdmissionProbeLine.TryParse(line, out _);
                }
                if (!_started && _loopReadyAt is null &&
                    line.StartsWith(LoopReadyLinePrefix, StringComparison.Ordinal))
                {
                    _loopReadyAt = _lastLineAt;
                }
                if (line.StartsWith("LOOP_START ", StringComparison.Ordinal) && !_started)
                {
                    _started = true;
                    if (_firstTickLimits is { } limits)
                        _firstTick = new(_lastLineAt, limits.Silence.Window, limits.Ceiling);
                }
                else if (line.StartsWith("TICK_END ", StringComparison.Ordinal) &&
                    line.Contains(" activation=true", StringComparison.Ordinal) && _started)
                {
                    _firstTick = null;
                    _ticks++;
                    var tickStart = line.IndexOf("tick=", StringComparison.Ordinal);
                    var tickText = tickStart < 0 ? string.Empty : line[(tickStart + 5)..].Split(' ')[0];
                    _lastTick = int.TryParse(tickText, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var tick) ? tick : null;
                    _lastTickEndAt = _utcNow();
                    _admissionHealthyAtLastTick = _admissionHealth.Verdict.State == ActivationAdmissionHealthState.Healthy;
                }
                else if (isDrain)
                {
                    _lastDrainAt = _utcNow();
                    if (ConductorInvariantLogProgress.TryGetProgress(line))
                    {
                        _lastLiveGateDrainAt = _lastDrainAt;
                    }
                    return;
                }
                else if (_started && ActivationAdmissionSample.TryParse(line, out var sample))
                {
                    var wasTripped = _admissionHealth.Verdict.State == ActivationAdmissionHealthState.Tripped;
                    var verdict = _admissionHealth.Observe(sample, _utcNow());
                    if ((wasTripped || verdict.State != ActivationAdmissionHealthState.Tripped) &&
                        !probeChanged && firstTick is null) return;
                }
                else if ((_started || _loopReadyAt is null || !nonBlank) && !probeChanged && !startupProgress &&
                    firstTick is null)
                {
                    return;
                }

                SignalChanged();
            }
        }

        private void SignalChanged()
        {
            var changed = _changed;
            _changed = NewSignal();
            changed.TrySetResult();
        }

        internal (bool Started, int Ticks, Task Changed, ActivationAdmissionHealthVerdict AdmissionHealth,
            bool AdmissionHealthyAtLastTick, ActivationAdmissionProbeVerdict? Probe, DateTimeOffset? ProbeDeadline,
            ConductorFirstTickProgressDeadline.Result? FirstTick, bool FirstTickPrecedesProbe) Snapshot()
        {
            lock (_gate)
            {
                var now = _utcNow();
                var probe = _probe?.Evaluate(now);
                var probeDeadline = _probe?.NextDeadline;
                var firstTick = _firstTick?.Evaluate(now);
                // The probe retains precedence on a tie, as when it caps the wait below.
                var firstTickPrecedesProbe = firstTick is { Expired: not FirstTickLimit.None } expired &&
                    probeDeadline is { } due && expired.Remaining < due - now;
                return (_started, _ticks, _changed.Task, _admissionHealth.Verdict, _admissionHealthyAtLastTick,
                    probe, probeDeadline, firstTick, firstTickPrecedesProbe);
            }
        }

        internal (int? Tick, DateTimeOffset? EndedAt) LastTickEnd()
        {
            lock (_gate)
            {
                return (_lastTick, _lastTickEndAt);
            }
        }

        internal DateTimeOffset? LastDrainAt()
        {
            lock (_gate)
            {
                return _lastDrainAt;
            }
        }

        internal DateTimeOffset? LastLiveGateDrainAt()
        {
            lock (_gate)
            {
                return _lastLiveGateDrainAt;
            }
        }

        internal DateTimeOffset LastLineAt()
        {
            lock (_gate)
            {
                return _lastLineAt;
            }
        }

        internal (DateTimeOffset? Anchor, DateTimeOffset LastProgress, Task Changed) StartupProgress()
        {
            lock (_gate)
            {
                if (_lastStartupProgressAt is { } progress)
                    return (_launchedAt, _loopReadyAt is null ? progress : _lastLineAt, _changed.Task);
                return (_loopReadyAt, _lastLineAt, _changed.Task);
            }
        }

        private static TaskCompletionSource NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record ActivationWindowResult(
        bool Adopted,
        ConductorActivationRevertReason? Reason,
        string Detail,
        ConductorSupervisorProcessResult? ProcessResult,
        bool TerminationConfirmed,
        bool DeliberateStop = false,
        string? ProbeSkippedReason = null);

    private static bool HasDeliberateStopArtifact(string artifactPath)
    {
        var artifact = ConductorContinuityExitArtifact.TryRead(artifactPath);
        return artifact?.StopReason is
            "stop-file" or "stop-file-during-sleep" or "stop-while-idle" or
            "stop-after-operator-intent" or "max-duration" or "max-iter" or
            "self-relaunch-handoff" or "blocked-recheck-exhausted" or
            "no-progress-no-watch" or "all-terminal" or "no-recheckable-work";
    }

    private async Task<ActivationWindowResult> ObserveActivationAsync(
        Task<ConductorSupervisorProcessResult> runTask,
        ActivationMonitor monitor,
        string artifactPath,
        CancellationTokenSource processCts,
        TimeSpan tickGapTimeout,
        bool checkAdmissionHealth,
        CancellationToken cancellationToken)
    {
        TimeSpan? drainWait = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = monitor.Snapshot();
            string Detail(string detail) => DescribeFirstTick(detail, monitor.SilenceWindow,
                started: snapshot.Started, completed: snapshot.Ticks > 0 && snapshot.FirstTick is null);
            var health = snapshot.AdmissionHealth;
            if (checkAdmissionHealth && health.State == ActivationAdmissionHealthState.Tripped)
            {
                processCts.Cancel();
                var admissionStopped = await ObserveStoppedSuccessor(runTask).ConfigureAwait(false);
                return new(false, health.Reason, Detail(health.Detail), admissionStopped, admissionStopped?.TerminationConfirmed == true);
            }
            if (snapshot.Probe is { State: ActivationAdmissionProbeState.Tripped } probe && !snapshot.FirstTickPrecedesProbe)
            {
                processCts.Cancel();
                var probeStopped = await ObserveStoppedSuccessor(runTask).ConfigureAwait(false);
                return new(false, probe.Reason, Detail(probe.Detail), probeStopped, probeStopped?.TerminationConfirmed == true);
            }
            if (snapshot.FirstTick is { Expired: not FirstTickLimit.None } expired)
                return await StopForFirstTickStallAsync(expired.Expired).ConfigureAwait(false);

            if (snapshot.Ticks >= _activationHealthyTicks &&
                (snapshot.Probe is null || snapshot.Probe.State is ActivationAdmissionProbeState.Satisfied or ActivationAdmissionProbeState.Skipped) &&
                (!checkAdmissionHealth || (health.State == ActivationAdmissionHealthState.Healthy &&
                    snapshot.AdmissionHealthyAtLastTick)))
            {
                return new(true, null, Detail($"healthyTicks={snapshot.Ticks}"), null, true,
                    ProbeSkippedReason: snapshot.Probe?.SkipReason);
            }

            if (runTask.IsCompleted)
            {
                var ended = await ObserveStoppedSuccessor(runTask).ConfigureAwait(false);
                if (ended is not null && HasDeliberateStopArtifact(artifactPath))
                {
                    return new(false, null, Detail("deliberate-stop"), ended,
                        ended?.TerminationConfirmed == true, DeliberateStop: true);
                }

                return new(false, ConductorActivationRevertReason.SuccessorExited,
                    Detail($"exit={ended?.ExitCode.ToString(CultureInfo.InvariantCulture) ?? "unknown"}"),
                    ended, ended?.TerminationConfirmed == true);
            }

            var timeout = !snapshot.Started ? _readinessTimeout :
                snapshot.FirstTick?.Delay ?? drainWait ?? tickGapTimeout;
            var startupProgress = monitor.StartupProgress();
            var startupAnchor = !snapshot.Started ? startupProgress.Anchor : null;
            var ceilingReached = false;
            if (startupAnchor is { } anchor)
            {
                var startup = ConductorStartupProgressDeadline.Compute(
                    anchor, startupProgress.LastProgress, _timeProvider.GetUtcNow(), _readinessTimeout);
                timeout = startup.Delay;
                ceilingReached = startup.CeilingReached;
            }

            if (!ceilingReached)
            {
                var probeDeadlineCapped = false;
                // Probe lines can wake the monitor between ticks. Keep the original tick deadline.
                if (snapshot.Probe is not null && drainWait is null && snapshot.Ticks > 0 && monitor.LastTickEnd().EndedAt is { } endedAt)
                    timeout = TimeSpan.FromTicks(Math.Max(0,
                        (endedAt + timeout - _timeProvider.GetUtcNow()).Ticks));
                if (snapshot.ProbeDeadline is { } probeDeadline)
                {
                    var remaining = probeDeadline - _timeProvider.GetUtcNow();
                    if (remaining <= timeout)
                    {
                        timeout = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
                        probeDeadlineCapped = true;
                    }
                }
                using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var deadline = _activationDelay(timeout, deadlineCts.Token);
                var completed = await Task.WhenAny(runTask, snapshot.Changed, deadline).ConfigureAwait(false);
                deadlineCts.Cancel();
                if (completed == snapshot.Changed || completed == runTask)
                {
                    drainWait = null;
                    continue;
                }
                if (probeDeadlineCapped) continue;
            }

            var current = monitor.Snapshot();
            if (runTask.IsCompleted || current.Started != snapshot.Started ||
                (!ceilingReached && current.Changed != snapshot.Changed))
            {
                drainWait = null;
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot.FirstTick is { } firstTick)
                return await StopForFirstTickStallAsync(firstTick.Armed).ConfigureAwait(false);

            if (startupAnchor is { } deadlineAnchor)
            {
                ceilingReached = ConductorStartupProgressDeadline.Compute(
                    deadlineAnchor, monitor.StartupProgress().LastProgress, _timeProvider.GetUtcNow(), _readinessTimeout)
                    .CeilingReached;
            }
            if (snapshot.Started && snapshot.Ticks > 0)
            {
                drainWait = ActivationDrainStallDecision.Evaluate(_timeProvider.GetUtcNow(),
                    monitor.LastTickEnd().EndedAt, monitor.LastDrainAt(), tickGapTimeout, _tickStallBudget);
                if (drainWait is not null)
                {
                    continue;
                }
            }
            processCts.Cancel();
            var stopped = await ObserveStoppedSuccessor(runTask).ConfigureAwait(false);
            return new(false,
                snapshot.Started ? ConductorActivationRevertReason.TickStall :
                    ConductorActivationRevertReason.ReadinessNeverReported,
                Detail(snapshot.Started ? $"lastHealthyTick={snapshot.Ticks}" : ceilingReached
                    ? $"LOOP_START missing ceiling={(int)ConductorStartupProgressDeadline.Ceiling.TotalSeconds}"
                    : "LOOP_START missing"),
                stopped, stopped?.TerminationConfirmed == true);
        }

        async Task<ActivationWindowResult> StopForFirstTickStallAsync(FirstTickLimit expired)
        {
            processCts.Cancel();
            var stopped = await ObserveStoppedSuccessor(runTask).ConfigureAwait(false);
            return new(false, ConductorActivationRevertReason.TickStall,
                DescribeFirstTick("lastHealthyTick=0", monitor.SilenceWindow, started: true, expired: expired),
                stopped, stopped?.TerminationConfirmed == true);
        }
    }

    private string DescribeFirstTick(string detail, ConductorActivationSilenceWindow? silenceWindow,
        bool started = false, bool completed = false, FirstTickLimit expired = FirstTickLimit.None)
    {
        var result = expired != FirstTickLimit.None ? "expired" : completed ? "tick-completed" :
            started ? "interrupted" : "not-started";
        // The startup progress ceiling has its own diagnostic before LOOP_START.
        var ceilingField = started ? "ceiling" : "first-tick-hard-limit";
        var silence = silenceWindow?.Window ?? _activationStallTimeout;
        return FormattableString.Invariant(
            $"{detail} silence={silence.TotalSeconds}s {ceilingField}={_tickStallBudget.TotalSeconds}s first-tick result={result} expired-limit={expired.ToString().ToLowerInvariant()}");
    }

    private async Task<Task> WaitForSuccessorReadinessAsync(Task runTask, Task readiness, ActivationMonitor monitor,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var progress = monitor.StartupProgress();
            var deadline = progress.Anchor is { } anchor
                ? ConductorStartupProgressDeadline.Compute(anchor, progress.LastProgress,
                    _timeProvider.GetUtcNow(), _readinessTimeout)
                : new ConductorStartupProgressDeadline.Result(_readinessTimeout, CeilingReached: false);
            if (runTask.IsCompleted) return runTask;
            if (readiness.IsCompleted) return readiness;
            if (deadline.CeilingReached) return Task.CompletedTask;
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var timeout = _delay(deadline.Delay, timer.Token);
            var winner = await Task.WhenAny(runTask, readiness, timeout, progress.Changed).ConfigureAwait(false);
            timer.Cancel();
            if (winner != progress.Changed && (winner != timeout || !progress.Changed.IsCompleted)) return winner;
        }
    }

    internal void RecordActivation(
        string status,
        int attempt,
        ConductorActivationBuild primaryBuild,
        ConductorActivationBuild? secondaryBuild,
        ConductorActivationRevertReason? reason,
        string detail,
        ConductorActivationSilenceWindow? silenceWindow = null)
    {
        var (primaryRole, secondaryRole) = ActivationBuildRoles(status);
        var derivation = silenceWindow is null ? "" : silenceWindow.Describe() + " ";
        var line = $"ACTIVATION_{status.ToUpperInvariant().Replace('-', '_')} " +
            $"{primaryRole}Commit={primaryBuild.CommitSha} {primaryRole}Build={primaryBuild.StagedBuildId} " +
            $"{secondaryRole}Commit={secondaryBuild?.CommitSha ?? "none"} {secondaryRole}Build={secondaryBuild?.StagedBuildId ?? "none"} " +
            $"{derivation}reason={reason?.ToString() ?? "none"} detail={Sanitize(detail)}";
        TryAppendConductEvent(line);
        var now = _timeProvider.GetUtcNow();
        eventStore.AppendAsync(new RunEventAppend(
                RunEventTypes.ConductorSupervision,
                null,
                "activation",
                status,
                line,
                SerializeActivationPayload(status, primaryBuild, secondaryBuild, reason, detail, attempt, now),
                now))
            .GetAwaiter().GetResult();
        if (status == "reverted")
            CompensateFailedActivation(primaryBuild.CommitSha);
        try { homeBuildPublisher?.Record(status, primaryBuild); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            TryAppendConductEvent($"HOME_BUILD_ADOPTION_PUBLISH_FAILED status={status} reason={Sanitize(ex.Message)}");
        }
        if (status == "adopted" && homeBuildPublisher is not null)
        {
            try
            {
                (_fleetBuildAdoptionSummary ??= FleetAdoptionSummaryFactory?.Invoke() ?? new FleetBuildAdoptionSummary(
                    OrchestratorProjectRegistry.CreateDefault(), AppendAdoptedBuildEvent, _timeProvider,
                    homeRoot: OrchestratorHome.ResolveForProcess().SourceRootDirectory,
                    onFinalized: AdoptedBuildPushTrigger.CreateDefault(AppendAdoptedBuildEvent, SweepCostGoalOutcomes).OnFinalized))
                    .OnHomeAdopted(primaryBuild.CommitSha, now);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
            {
                TryAppendConductEvent($"FLEET_BUILD_ADOPTION_SUMMARY_FAILED commit={primaryBuild.CommitSha} reason={Sanitize(ex.Message)}");
            }
            try
            {
                (_fleetRollingRestartTrigger ??= FleetRollingRestartTriggerFactory?.Invoke()
                    ?? FleetBuildRollingRestartTrigger.CreateDefault(TryAppendConductEvent))
                    .OnHomeAdopted(primaryBuild.CommitSha, primaryBuild.CommandPrefix);
            }
            catch (Exception ex)
            {
                TryAppendConductEvent($"FLEET_ROLLING_RESTART_FAILED commit={primaryBuild.CommitSha} reason={Sanitize(ex.Message)}");
            }
        }
    }

    private void CompensateFailedActivation(string failedCommit)
    {
        OrchestratorWorkspace workspace;
        try
        {
            workspace = ActivationRevertWorkspaceFactory?.Invoke()
                ?? AdoptedBuildPushTrigger.ResolveHomeWorkspace(OrchestratorProjectRegistry.CreateDefault());
        }
        catch (Exception)
        {
            return; // Without a resolved home workspace there is no compensation target.
        }

        var root = workspace.ExecutionDirectory;
        var branch = workspace.IntegrationBranch;
        ActivationFailedMainRevert.Result result;
        try
        {
            result = (RevertFailedActivation ?? ActivationFailedMainRevert.Revert)(root, branch, failedCommit);
        }
        catch (Exception ex)
        {
            result = new(ActivationFailedMainRevert.Outcome.Held, Reason: $"compensation failed ({ex.GetType().Name})");
        }

        var outcome = result.Status switch
        {
            ActivationFailedMainRevert.Outcome.Reverted =>
                $"ACTIVATION_MAIN_REVERTED failedCommit={failedCommit} revertCommit={result.RevertCommit}",
            ActivationFailedMainRevert.Outcome.Held =>
                $"ACTIVATION_MAIN_REVERT_HELD failedCommit={failedCommit} reason={result.Reason}",
            _ => null
        };
        if (outcome is not null)
            AdoptedBuildPublicationReporting.Try(() => TryAppendConductEvent(Sanitize(outcome)), "activation-main-revert-event");

        if (result.Status != ActivationFailedMainRevert.Outcome.Reverted || result.RevertCommit is not { } revert)
            return;

        AdoptedBuildPublicationReporting.Try(() =>
        {
            var pushResult = RevertPushPolicyGate.Push(workspace.OrchestratorDirectory, root, revert, branch,
                TryAppendConductEvent, PushActivationRevert);
            if (pushResult.Status == RevertPushPolicyGate.Outcome.Held)
                TryAppendConductEvent(Sanitize($"REVERT_PUSH_HELD source=activation failedCommit={failedCommit} " +
                    $"commit={revert} branch={branch} reason={pushResult.Reason}"));
        }, "activation-main-revert-push");
    }

    private void AppendAdoptedBuildEvent(string detail)
    {
        if (appendConductEvent is null)
            throw new InvalidOperationException("Adopted build publication requires a conduct event sink.");
        appendConductEvent("loop-handoff", null, detail);
    }

    private void SweepCostGoalOutcomes() =>
        LazyInitializer.EnsureInitialized(ref _costGoalOutcomeSweep, () => CostGoalOutcomeSweep.CreateDefault(
            AdoptedBuildPushTrigger.ResolveHomeWorkspace(OrchestratorProjectRegistry.CreateDefault()),
            AppendAdoptedBuildEvent)).Run(_timeProvider.GetUtcNow);

    private void RaiseFailedBothAttention(
        string workingDirectory,
        ConductorActivationBuild failed,
        ConductorActivationBuild restored,
        string detail)
    {
        var body = $"Failed successor: {failed.CommitSha} ({failed.StagedBuildId}). " +
            $"Failed restoration: {restored.CommitSha} ({restored.StagedBuildId}). " +
            $"Reason: {Sanitize(detail)}. No conductor remains running.";
        if (_raiseActivationAttention is not null)
        {
            _raiseActivationAttention(body);
            return;
        }

        CollaborationItemStore.ForDirectory(Path.Combine(workingDirectory, ".orchestrator"))
            .RaiseAsync(CollaborationItemType.Decision, null,
                "Conductor activation failed for both builds", body,
                $"conductor-activation-failed-both:{failed.CommitSha}:{restored.CommitSha}")
            .GetAwaiter().GetResult();
    }
}
