using System.Globalization;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceGatePhaseNames
{
    internal const string GatePlan = "gate-plan";
    internal const string PlanConstruction = "plan-construction";
    internal const string SharedPrebuild = "shared-prebuild";
    internal const string LaneExecution = "lane-execution";
    internal const string CheckExecution = "check-execution";
    internal const string PolicySynthesis = "policy-synthesis";
    internal const string StructuralCoverage = "structural-coverage";
    internal const string AdvisoryAndTamper = "advisory-and-tamper";
    internal const string Finalize = "finalize";
    internal const string ShadowObservation = "shadow-observation";
}

public sealed record AcceptanceGatePhaseDuration(string Name, TimeSpan Duration);

public sealed record AcceptanceGateDiagnosticSnapshot(string? Phase, string? Target);

public sealed class AcceptanceGateEngineException : Exception
{
    private const int BoundedMessageLength = 512;

    private AcceptanceGateEngineException(
        string message,
        string? faultType,
        string? faultStack,
        string? gatePhase,
        string? gateTarget,
        Exception? innerException)
        : base(message, innerException)
    {
        FaultType = faultType;
        FaultStack = faultStack;
        GatePhase = gatePhase;
        GateTarget = gateTarget;
    }

    public string? FaultType { get; }
    public string? FaultStack { get; }
    public string? GatePhase { get; }
    public string? GateTarget { get; }

    internal static AcceptanceGateEngineException Capture(
        Exception exception,
        AcceptanceGateDiagnosticSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(snapshot);
        var sqlite = SqliteFaultContext.Find(exception);
        var context = string.Join(
            "; ",
            new[]
            {
                string.IsNullOrWhiteSpace(snapshot.Phase) ? null : $"phase={snapshot.Phase}",
                string.IsNullOrWhiteSpace(snapshot.Target) ? null : $"target={snapshot.Target}",
                sqlite is null ? null : $"database={sqlite.Database}",
                sqlite is null ? null : $"operation={sqlite.Operation}"
            }.Where(value => value is not null));
        var message = $"Acceptance gate engine fault{(context.Length == 0 ? string.Empty : $" ({context})")}: " +
            $"{exception.GetType().Name}: {exception.Message}";
        return new AcceptanceGateEngineException(
            BoundSingleLine(message),
            exception.GetType().FullName,
            exception.ToString(),
            snapshot.Phase,
            snapshot.Target,
            exception);
    }

    internal static AcceptanceGateEngineException Rehydrate(
        string? message,
        string? faultType,
        string? faultStack,
        string? gatePhase,
        string? gateTarget) =>
        new(
            BoundSingleLine(message ?? "Acceptance gate engine fault."),
            faultType,
            faultStack,
            gatePhase,
            gateTarget,
            innerException: null);

    private static string BoundSingleLine(string value)
    {
        var singleLine = OneLineText.Flatten(value, new(CollapseCrLf: false)).Trim();
        return singleLine.Length <= BoundedMessageLength
            ? singleLine
            : singleLine[..BoundedMessageLength];
    }
}

public sealed record AcceptanceGatePhaseBreakdown(
    string Scope,
    string Outcome,
    TimeSpan TotalDuration,
    TimeSpan LaneExecutionDuration,
    TimeSpan AttributedPhaseDuration,
    TimeSpan UnattributedDuration,
    IReadOnlyList<AcceptanceGatePhaseDuration> Phases,
    int? EffectiveShardConcurrency = null,
    int? PeakShardConcurrency = null,
    TimeSpan? LongestLaneDuration = null,
    TimeSpan? SlotWaitDuration = null,
    int? ShardPermitBudget = null,
    TimeSpan? ShardPermitWaitDuration = null,
    TimeSpan? StructuralCoveragePreparationDuration = null,
    TimeSpan? StructuralCoveragePreparationWaitDuration = null,
    int? RemoteLaneCount = null,
    TimeSpan? LongestRemoteLaneDuration = null);

internal sealed class AcceptanceGatePhaseAccountant : IDisposable
{
    private static readonly AsyncLocal<AcceptanceGatePhaseAccountant?> CurrentAccountant = new();
    private readonly TimeProvider _timeProvider;
    private readonly Action<AcceptanceGateProgress> _emit;
    private readonly CancellationToken _cancellationToken;
    private readonly AcceptanceGatePhaseAccountant? _previous;
    private readonly string? _goalId;
    private readonly long _startedTimestamp;
    private readonly DateTimeOffset _startedAt;
    private readonly List<string> _phaseOrder = [];
    private readonly Dictionary<string, TimeSpan> _phaseDurations = new(StringComparer.Ordinal);
    private volatile string? _currentPhase;
    private readonly AsyncLocal<string?> _currentTarget = new();
    private string? _lastStartedTarget;
    private long _currentPhaseStartedTimestamp;
    private TimeSpan _recordedLaneDuration;
    private bool _hasRecordedLaneDuration;
    private int? _effectiveShardConcurrency;
    private int? _peakShardConcurrency;
    private long _longestLaneTicks;
    private int _remoteLaneCount;
    private long _longestRemoteLaneTicks;
    private long _localLaneTicksTotal;
    private long _remoteLaneTicksTotal;
    private TimeSpan? _slotWaitDuration;
    private int _shardPermitBudget;
    private long _shardPermitWaitTicks;
    private TimeSpan? _structuralCoveragePreparationDuration;
    private TimeSpan? _structuralCoveragePreparationWaitDuration;
    private string _outcome = "faulted";
    private string? _hostHealthLedgerPath;
    private bool _launchMeasurementEligible;
    private string? _gateLaneLedgerPath;
    private string? _gateAttemptId;
    private GateHostSampler? _hostSampler;
    private GateHostSampler.Registration? _hostSampleRegistration;
    private LaunchLockTelemetry.Capture? _hostSampleCapture;
    private bool _disposed;
    internal AcceptanceBalancedLanePlanWriter? BalancedPlan { get; set; }
    private AcceptanceHostTestSettings? _hostTestSettings;
    internal static AcceptanceHostTestSettings? CurrentHostTestSettings => CurrentAccountant.Value?._hostTestSettings;
    internal static void SetCurrentHostTestSettings(AcceptanceHostTestSettings settings)
    {
        if (CurrentAccountant.Value is { } accountant) accountant._hostTestSettings = settings;
    }
    internal static void RecordCurrentTestSettings(AcceptanceHostTestSettings.Binding? binding)
    {
        if (binding is not null) CurrentAccountant.Value?.BalancedPlan?.RecordTestSettings(binding);
    }
    internal static AcceptanceHostTestSettings.Binding? CurrentLocalTestSettingsFor(string lane) =>
        CurrentAccountant.Value?.BalancedPlan?.Snapshot.LaneTestSettings.LastOrDefault(binding =>
            binding.Lane == lane && binding.Host == AcceptanceHostTestSettings.LocalHost);

    internal static void RecordCurrentClassResults(GoalAcceptanceVerifier.AcceptanceManifestCheck check, AcceptanceCheckResult result) =>
        CurrentAccountant.Value?.BalancedPlan?.Record(check, result);

    internal static (AcceptanceCheckResult Result, bool Retried) RecordCurrentClassRun(
        GoalAcceptanceVerifier.AcceptanceManifestCheck check, (AcceptanceCheckResult Result, bool Retried) run)
    {
        RecordCurrentClassResults(check, run.Result);
        return run;
    }

    internal static void RecordCurrentLaneCommand(int characters, bool responseFile) =>
        CurrentAccountant.Value?.BalancedPlan?.RecordCommand(CurrentSnapshot.Target, characters, responseFile);

    private AcceptanceGatePhaseAccountant(
        TimeProvider timeProvider,
        string? goalId,
        Action<AcceptanceGateProgress> emit,
        CancellationToken cancellationToken)
    {
        _timeProvider = timeProvider;
        _goalId = goalId;
        _emit = emit;
        _cancellationToken = cancellationToken;
        _previous = CurrentAccountant.Value;
        _startedTimestamp = timeProvider.GetTimestamp();
        _startedAt = timeProvider.GetUtcNow();
        CurrentAccountant.Value = this;
    }

    internal static AcceptanceGatePhaseAccountant Start(
        TimeProvider timeProvider,
        string? goalId,
        Action<AcceptanceGateProgress> emit,
        CancellationToken cancellationToken = default) =>
        new(timeProvider, goalId, emit, cancellationToken);

    internal static void TransitionCurrent(string phase) => CurrentAccountant.Value?.TransitionTo(phase);

    internal static void RecordCurrentLaneExecution(TimeSpan duration) =>
        CurrentAccountant.Value?.RecordLaneExecution(duration);

    internal static void RecordCurrentLaneScheduling(int effectiveConcurrency, int peakConcurrency) =>
        CurrentAccountant.Value?.RecordLaneScheduling(effectiveConcurrency, peakConcurrency);

    internal static void RecordCurrentLaneSample(TimeSpan duration) =>
        CurrentAccountant.Value?.RecordLaneSample(duration);

    internal static void RecordCurrentRemoteLaneSample(TimeSpan duration) =>
        CurrentAccountant.Value?.RecordRemoteLaneSample(duration);

    internal static void RecordCurrentSlotWait(TimeSpan? duration) =>
        CurrentAccountant.Value?.RecordSlotWait(duration);

    internal static void RecordCurrentShardPermitBudget(int budget)
    {
        var accountant = CurrentAccountant.Value;
        if (accountant is not null)
            Interlocked.Exchange(ref accountant._shardPermitBudget, budget);
    }

    internal static void RecordCurrentShardPermitWait(TimeSpan duration)
    {
        var accountant = CurrentAccountant.Value;
        if (accountant is not null)
            Interlocked.Add(ref accountant._shardPermitWaitTicks, duration.Ticks);
    }

    internal static AcceptanceGateDiagnosticSnapshot CurrentSnapshot =>
        CurrentAccountant.Value?.Snapshot ?? new(null, null);

    internal static IDisposable BeginCurrentTarget(string target) =>
        CurrentAccountant.Value?.BeginTarget(target) ?? NoopDisposable.Instance;

    internal AcceptanceGateDiagnosticSnapshot Snapshot => new(_currentPhase, _currentTarget.Value);
    internal string? LastStartedTarget => Volatile.Read(ref _lastStartedTarget);
    internal string? SamplePhase => _currentPhase;
    internal bool SampleCancelled => _cancellationToken.IsCancellationRequested;

    internal void SetTarget(string? target)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _currentTarget.Value = string.IsNullOrWhiteSpace(target) ? null : target.Trim();
    }

    internal IDisposable BeginTarget(string target)
    {
        var previous = _currentTarget.Value;
        SetTarget(target);
        Volatile.Write(ref _lastStartedTarget, _currentTarget.Value);
        return new RestoreTargetScope(this, previous);
    }

    internal void TransitionTo(string phase)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(phase);
        if (string.Equals(_currentPhase, phase, StringComparison.Ordinal))
        {
            return;
        }

        var now = _timeProvider.GetTimestamp();
        CloseCurrentPhase(now);
        _currentPhase = phase;
        _currentPhaseStartedTimestamp = now;
        EnsurePhase(phase);
    }

    internal IDisposable BeginPhase(string phase)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var parent = _currentPhase;
        TransitionTo(phase);
        return new PhaseScope(this, phase, parent);
    }

    internal void Pause()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CloseCurrentPhase(_timeProvider.GetTimestamp());
        _currentPhase = null;
    }

    internal void RecordLaneExecution(TimeSpan duration)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _recordedLaneDuration += duration;
        _hasRecordedLaneDuration = true;
        if (string.Equals(_currentPhase, AcceptanceGatePhaseNames.LaneExecution, StringComparison.Ordinal))
        {
            _phaseDurations[AcceptanceGatePhaseNames.LaneExecution] += duration;
            _currentPhase = null;
        }
    }

    internal void RecordLaneScheduling(int effectiveConcurrency, int peakConcurrency)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _effectiveShardConcurrency = effectiveConcurrency;
        _peakShardConcurrency = peakConcurrency;
    }

    internal void RecordLaneSample(TimeSpan duration)
    {
        var candidate = duration.Ticks;
        Interlocked.Add(ref _localLaneTicksTotal, candidate);
        var observed = Volatile.Read(ref _longestLaneTicks);
        while (candidate > observed)
        {
            var prior = Interlocked.CompareExchange(ref _longestLaneTicks, candidate, observed);
            if (prior == observed)
                break;
            observed = prior;
        }
    }

    internal void RecordRemoteLaneSample(TimeSpan duration)
    {
        var candidate = duration.Ticks;
        Interlocked.Add(ref _remoteLaneTicksTotal, candidate);
        var observed = Volatile.Read(ref _longestRemoteLaneTicks);
        while (candidate > observed)
        {
            var prior = Interlocked.CompareExchange(ref _longestRemoteLaneTicks, candidate, observed);
            if (prior == observed)
                break;
            observed = prior;
        }
        Interlocked.Increment(ref _remoteLaneCount);
    }

    internal void RecordSlotWait(TimeSpan? duration)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _slotWaitDuration = duration;
    }

    internal void RecordStructuralCoveragePreparation(TimeSpan duration, TimeSpan wait)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _structuralCoveragePreparationDuration = duration;
        _structuralCoveragePreparationWaitDuration = wait;
    }

    internal void MarkCompleted(bool passed) => _outcome = passed ? "completed" : "failed";

    internal void BindHostHealthLedger(AcceptanceAttemptExecutionOwner? owner, string worktreePath) =>
        BindHostHealthLedger(worktreePath, owner?.Identity.AttemptId, owner?.LaunchMeasurementEligible == true);

    internal void BindHostHealthLedger(string worktreePath, string? gateAttemptId, bool launchMeasurementEligible = false)
    {
        _launchMeasurementEligible = launchMeasurementEligible;
        try
        {
            _hostHealthLedgerPath = GateHostHealthLedger.ResolveStorePath(worktreePath);
            _gateAttemptId = gateAttemptId ?? Guid.NewGuid().ToString("N");
            _gateLaneLedgerPath = GateLaneTimeLedger.ResolveStorePath(worktreePath);
        }
        catch { /* Host-health instrumentation cannot replace the gate verdict. */ }

        try
        {
            if (_hostSampleRegistration is null && _gateAttemptId is { } attemptId && GateHostSampler.Current is { } sampler)
            {
                var path = GateHostSampleLedger.ResolveStorePath(worktreePath);
                _hostSampleCapture = LaunchLockTelemetry.BeginCapture();
                _hostSampleRegistration = sampler.Register(path, attemptId, this, _hostSampleCapture);
                _hostSampler = sampler;
            }
        }
        catch
        {
            _hostSampleCapture?.Dispose();
            _hostSampleCapture = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            var completedTimestamp = _timeProvider.GetTimestamp();
            if (_cancellationToken.IsCancellationRequested)
            {
                _outcome = "cancelled";
            }

            try
            {
                if (_hostSampleRegistration is { } registration)
                    _hostSampler!.Complete(registration, _outcome);
            }
            catch { /* Sampler failures must not suppress the existing verdict or diagnostics. */ }
            finally { _hostSampleCapture?.Dispose(); }

            CloseCurrentPhase(completedTimestamp);
            _currentPhase = null;

            var breakdown = BuildBreakdown(completedTimestamp);
            BalancedPlan?.Complete(_outcome);
            var observedAt = _timeProvider.GetUtcNow();
            var hostHealth = GateHostHealthProbe.Capture(measureLaunch: _launchMeasurementEligible);
            if (hostHealth.LaunchMs.IsAvailable && _hostHealthLedgerPath is { } ledgerPath)
            {
                try
                {
                    GateHostHealthLedger.Append(ledgerPath, new HostHealthLedgerRecord(
                        observedAt, _gateAttemptId!, hostHealth.LaunchMs.Value!.Value,
                        hostHealth.PagedPoolMb.Value, FileCachePagedPoolMb: hostHealth.FileCachePagedPoolMb?.Value));
                }
                catch { /* Ledger failure must not suppress the breakdown or change the verdict. */ }
            }
            if (_gateLaneLedgerPath is { } laneLedgerPath)
            {
                try
                {
                    var arms = ExperimentArmStamp.Resolve(Path.GetDirectoryName(Path.GetDirectoryName(laneLedgerPath))!);
                    GateLaneTimeLedger.Append(laneLedgerPath, new GateLaneTimeLedgerRecord(
                        observedAt, _gateAttemptId!, _goalId, breakdown.Outcome, breakdown.TotalDuration.TotalMilliseconds,
                        TimeSpan.FromTicks(Interlocked.Read(ref _localLaneTicksTotal)).TotalMilliseconds,
                        TimeSpan.FromTicks(Interlocked.Read(ref _remoteLaneTicksTotal)).TotalMilliseconds,
                        Volatile.Read(ref _remoteLaneCount),
                        Version: arms is { Count: > 0 } ? 2 : 1, ExperimentArms: arms));
                }
                catch { /* Lane ledger failure must not suppress the breakdown or change the verdict. */ }
            }
            _emit(new AcceptanceGateProgress(
                _goalId,
                "gate-phase-breakdown",
                FormatCompact(breakdown) + ";" + hostHealth.FormatProgressTokens(),
                null,
                Environment.ProcessId,
                null,
                _startedAt,
                observedAt,
                observedAt,
                breakdown.TotalDuration,
                0,
                string.Empty,
                PhaseBreakdown: breakdown));
        }
        catch
        {
            // Instrumentation must not replace a gate verdict, fault, or cancellation.
        }
        finally
        {
            CurrentAccountant.Value = _previous;
        }
    }

    private void CloseCurrentPhase(long timestamp)
    {
        if (_currentPhase is null)
        {
            return;
        }

        var elapsed = _timeProvider.GetElapsedTime(_currentPhaseStartedTimestamp, timestamp);
        _phaseDurations[_currentPhase] += elapsed;
    }

    private void EnsurePhase(string phase)
    {
        if (_phaseDurations.TryAdd(phase, TimeSpan.Zero))
        {
            _phaseOrder.Add(phase);
        }
    }

    private AcceptanceGatePhaseBreakdown BuildBreakdown(long completedTimestamp)
    {
        var phases = _phaseOrder
            .Select(name => new AcceptanceGatePhaseDuration(name, _phaseDurations[name]))
            .ToArray();
        var laneDuration = _hasRecordedLaneDuration
            ? _recordedLaneDuration
            : phases.Where(phase => phase.Name == AcceptanceGatePhaseNames.LaneExecution)
                .Aggregate(TimeSpan.Zero, (total, phase) => total + phase.Duration);
        var attributedDuration = phases
            .Where(phase => phase.Name != AcceptanceGatePhaseNames.LaneExecution)
            .Aggregate(TimeSpan.Zero, (total, phase) => total + phase.Duration);
        var totalDuration = _timeProvider.GetElapsedTime(_startedTimestamp, completedTimestamp);
        var unattributedDuration = totalDuration - attributedDuration - laneDuration;
        var remoteLaneCount = Volatile.Read(ref _remoteLaneCount);
        return new AcceptanceGatePhaseBreakdown(
            "verifier-run",
            _outcome,
            totalDuration,
            laneDuration,
            attributedDuration,
            unattributedDuration,
            phases,
            _effectiveShardConcurrency,
            _peakShardConcurrency,
            _longestLaneTicks > 0 ? TimeSpan.FromTicks(_longestLaneTicks) : null,
            _slotWaitDuration,
            _shardPermitBudget > 0 ? _shardPermitBudget : null,
            _shardPermitBudget > 0 ? TimeSpan.FromTicks(Interlocked.Read(ref _shardPermitWaitTicks)) : null,
            _structuralCoveragePreparationDuration,
            _structuralCoveragePreparationWaitDuration,
            remoteLaneCount > 0 ? remoteLaneCount : null,
            remoteLaneCount > 0 ? TimeSpan.FromTicks(Interlocked.Read(ref _longestRemoteLaneTicks)) : null);
    }

    private static string FormatCompact(AcceptanceGatePhaseBreakdown breakdown)
    {
        static string Milliseconds(TimeSpan value) =>
            value.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture);

        var fields = new List<string>
        {
            $"scope={breakdown.Scope}",
            $"outcome={breakdown.Outcome}",
            $"total_ms={Milliseconds(breakdown.TotalDuration)}",
            $"lane_ms={Milliseconds(breakdown.LaneExecutionDuration)}",
            $"shard_concurrency_effective={breakdown.EffectiveShardConcurrency?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}",
            $"shard_concurrency_peak={breakdown.PeakShardConcurrency?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}",
            $"longest_lane_ms={(breakdown.LongestLaneDuration is { } longestLane ? Milliseconds(longestLane) : "unavailable")}",
            $"slot_wait_ms={(breakdown.SlotWaitDuration is { } slotWait ? Milliseconds(slotWait) : "unavailable")}",
            $"shard_permit_budget={breakdown.ShardPermitBudget?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}",
            $"shard_permit_wait_ms={(breakdown.ShardPermitWaitDuration is { } shardPermitWait ? Milliseconds(shardPermitWait) : "unavailable")}",
            $"attributed_ms={Milliseconds(breakdown.AttributedPhaseDuration)}",
            $"unattributed_ms={Milliseconds(breakdown.UnattributedDuration)}"
        };
        if (breakdown.RemoteLaneCount is { } remoteLaneCount)
        {
            fields.Add($"remote_lanes={remoteLaneCount.ToString(CultureInfo.InvariantCulture)}");
            fields.Add($"longest_remote_lane_ms={Milliseconds(breakdown.LongestRemoteLaneDuration ?? TimeSpan.Zero)}");
        }
        if (breakdown.StructuralCoveragePreparationDuration is { } preparation)
        {
            fields.Add($"structural_coverage_preparation_ms={Milliseconds(preparation)}");
            fields.Add($"structural_coverage_preparation_wait_ms={Milliseconds(breakdown.StructuralCoveragePreparationWaitDuration ?? TimeSpan.Zero)}");
        }
        fields.AddRange(breakdown.Phases.Select(
            phase => $"{phase.Name}_ms={Milliseconds(phase.Duration)}"));
        return string.Join(';', fields);
    }

    private sealed class PhaseScope(
        AcceptanceGatePhaseAccountant owner,
        string phase,
        string? parent) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            if (!string.Equals(owner._currentPhase, phase, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Cannot close phase '{phase}' while '{owner._currentPhase ?? "none"}' is active.");
            }

            if (parent is null)
            {
                owner.Pause();
            }
            else
            {
                owner.TransitionTo(parent);
            }

            _disposed = true;
        }
    }

    private sealed class RestoreTargetScope(
        AcceptanceGatePhaseAccountant owner,
        string? previous) : IDisposable
    {
        private AcceptanceGatePhaseAccountant? _owner = owner;

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _owner, null);
            if (current is not null && !current._disposed)
            {
                current.SetTarget(previous);
            }
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        internal static readonly NoopDisposable Instance = new();

        public void Dispose()
        {
        }
    }
}
