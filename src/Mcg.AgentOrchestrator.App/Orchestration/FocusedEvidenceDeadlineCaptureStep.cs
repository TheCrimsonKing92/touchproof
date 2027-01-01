using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Transitions = Mcg.AgentOrchestrator.App.Orchestration.FocusedEvidenceAttemptTransitions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class FocusedEvidenceDeadlineCaptureStep(
    Func<FocusedEvidenceDeadlineCaptureStep.Request, CancellationToken, FocusedEvidenceDeadlineCaptureStep.Values>? compute = null,
    Func<DateTimeOffset>? utcNow = null,
    Func<FocusedEvidenceDeadlineCaptureStep.Request, FocusedEvidenceDeadlineCaptureStep.Values>? declaredOnly = null)
{
    // A launch never waits on the background capture longer than this; past it the tick uses the
    // declared-check maximum, which never undercuts the selected checks' and costs no check planning.
    internal static readonly TimeSpan PendingBound = Transitions.PendingBound;

    internal sealed record RequestKey(
        GoalId GoalId,
        string CandidateKey,
        int BriefVersion,
        string FocusedRequest,
        string? FindingRound,
        string? BatchId,
        string? SupersededAttemptId,
        string? Repository,
        string? Worktree,
        string? ExecutionDirectory,
        string? ProjectHomeDirectory)
    {
        // Compute reads only these inputs; batch, round, supersession and brief version must not restart a capture.
        internal (GoalId, string, string?, string?, string?, string?) ComputeInputs =>
            (GoalId, FocusedRequest, Repository, Worktree, ExecutionDirectory, ProjectHomeDirectory);
    }

    internal sealed record Request(RequestKey Key, AcceptanceGateEngineSettings? Settings, TimeSpan? PriorHoldAge = null);

    internal sealed record Values(double CheckTimeoutSeconds, double GraceSeconds, double CleanupMarginSeconds);

    private sealed record Pending(RequestKey Key, Guid EntryKey, CancellationTokenSource Cancellation,
        Task<Values> Capture, Transitions.State State);

    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _now = utcNow ?? CreateElapsedClock();
    private readonly Dictionary<GoalId, Pending> _pending = [];
    // A goal can hold again after fallback or take removes its capture.
    private readonly Dictionary<GoalId, Transitions.HoldTiming> _holds = [];
    internal Values? TryTake(Request request) => TryTake(request, out _, out _);

    internal Values? TryTake(Request request, out Guid pendingRequestKey) => TryTake(request, out pendingRequestKey, out _);

    internal Values? TryTake(Request request, out Guid pendingRequestKey, out Transitions.Decision? hold)
    {
        lock (_gate)
        {
            pendingRequestKey = default;
            hold = null;
            var now = _now();
            var goalId = request.Key.GoalId;
            _pending.TryGetValue(goalId, out var pending);
            var sameInputs = pending is not null && pending.Key.ComputeInputs == request.Key.ComputeInputs;
            var fingerprint = sameInputs ? pending!.State.Fingerprint! : Transitions.Fingerprint(request.Key.ComputeInputs);
            Transitions.HoldTiming? timing = _holds.TryGetValue(goalId, out var existing) ? existing : null;
            if (timing is null && request.PriorHoldAge is { } prior)
            {
                var age = prior < TimeSpan.Zero ? TimeSpan.Zero : prior;
                timing = new Transitions.HoldTiming(now - age, age);
            }
            var state = pending?.State ?? new Transitions.State(Hold: timing);
            var decision = Transitions.Apply(state,
                new Transitions.ObserveCapture(fingerprint, !sameInputs, sameInputs && pending!.Capture.IsCompleted), now);
            switch (decision.Effect)
            {
                case Transitions.Effect.TakeCapture:
                    _pending.Remove(goalId);
                    pending!.Cancellation.Dispose();
                    return pending.Capture.GetAwaiter().GetResult();
                case Transitions.Effect.ComputeDeclaredOnly:
                    _pending.Remove(goalId);
                    Cancel(pending!);
                    return (declaredOnly ?? ComputeDeclaredOnly)(request);
                case Transitions.Effect.StartCapture:
                    if (pending is not null)
                    {
                        _pending.Remove(goalId);
                        Cancel(pending);
                    }
                    pending = StartCapture(request, decision.State);
                    break;
                case Transitions.Effect.HoldCapture:
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected capture effect: {decision.Effect}");
            }

            if (pending is null)
                throw new InvalidOperationException("Launch hold has no capture.");
            hold = Transitions.Apply(decision.State, new Transitions.ObservePendingHold(pending.Capture.IsCompleted), now);
            pendingRequestKey = pending.EntryKey;
            if (decision.Result == Transitions.Result.Applied || hold.Result == Transitions.Result.Applied)
            {
                _pending[goalId] = pending with { State = hold.State };
                _holds[goalId] = hold.State.Hold!.Value;
            }
            return null;
        }
    }

    private Pending StartCapture(Request request, Transitions.State state)
    {
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var capture = Task.Run(() => (compute ?? Compute)(request, token), token);
        // A goal may stop requesting evidence before the tick can observe a fault.
        _ = capture.ContinueWith(static faulted => { _ = faulted.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return new(request.Key, Guid.NewGuid(), cancellation, capture, state);
    }

    private static Func<DateTimeOffset> CreateElapsedClock()
    {
        var origin = Stopwatch.GetTimestamp();
        return () => DateTimeOffset.UnixEpoch + Stopwatch.GetElapsedTime(origin);
    }

    internal bool IsPendingWithinBound(GoalId goalId, Guid requestKey)
    {
        lock (_gate)
            return _pending.TryGetValue(goalId, out var pending) &&
                pending.EntryKey == requestKey && !pending.Capture.IsCompleted &&
                Transitions.Apply(pending.State, new Transitions.PendingBoundReached(), _now()).Result != Transitions.Result.Applied;
    }

    internal void Discard(GoalId goalId)
    {
        lock (_gate)
        {
            _holds.Remove(goalId);
            if (!_pending.Remove(goalId, out var pending))
                return;

            Cancel(pending);
        }
    }

    private static void Cancel(Pending pending)
    {
        pending.Cancellation.Cancel();
        _ = pending.Capture.ContinueWith(_ => pending.Cancellation.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal Task<Values> CaptureForTests(GoalId goalId)
    {
        lock (_gate)
            return _pending[goalId].Capture;
    }

    internal static Values ComputeDeclaredOnly(Request capture) => Compute(capture, CancellationToken.None, selectChecks: false);

    internal static Values Compute(Request capture, CancellationToken cancellationToken) =>
        Compute(capture, cancellationToken, selectChecks: true);

    private static Values Compute(Request capture, CancellationToken cancellationToken, bool selectChecks)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = capture.Key;
        var worktree = key.Worktree ?? (key.ExecutionDirectory is { } executionDirectory
            ? GoalWorktrees.TryResolve(executionDirectory, key.GoalId) ?? executionDirectory
            : null);
        var settings = capture.Settings;
        TimeSpan? selectedTimeout = null;
        var grace = FocusedEvidenceAttemptDeadline.DefaultGraceSeconds;
        if (worktree is not null)
        {
            grace = RemoteLaneExecutorConfiguration.LoadForFocusedEvidence(
                RemoteLaneExecutorConfiguration.ResolveStorePath(worktree)).FocusedEvidence.GraceSeconds;
            try
            {
                settings ??= AcceptanceGateEngineSettings.Load(worktree, key.ProjectHomeDirectory);
                cancellationToken.ThrowIfCancellationRequested();
                if (selectChecks && GoalAcceptanceVerifier.TryBuildFocusedEvidenceChecks(
                        key.FocusedRequest, settings, worktree, out var checks, out _, out _) && checks.Count > 0)
                    selectedTimeout = checks.Max(check => settings.ResolveCheckTimeout(check.TimeoutMinutes));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                JsonException or InvalidDataException or InvalidOperationException or ArgumentException)
            {
                // Selection planning can be unavailable at launch. The holder owns execution
                // diagnostics, while the configured timeout bounds its custody.
            }
        }

        var checkTimeout = selectedTimeout ?? (settings is null
            ? AcceptanceCheckTimeouts.DefaultTimeout
            : settings.DeclaredDotnetTestChecks.Select(check => check.TimeoutMinutes)
                .Concat([settings.DeclaredGoTestCheck?.TimeoutMinutes, settings.DeclaredCrosswalkTestCheck?.TimeoutMinutes,
                    settings.DeclaredRustNextestCheck?.TimeoutMinutes, null])
                .Distinct().Max(settings.ResolveCheckTimeout));
        return new(checkTimeout.TotalSeconds, grace, RemoteFirstFocusedEvidence.PhaseCleanupMargin.TotalSeconds);
    }
}

internal sealed class FocusedEvidenceDeadlineCapturePendingException(
    ConductorHoldWakeCondition.LaunchDeadlineCaptureCompleted wakeCondition,
    Transitions.Decision decision)
    : Exception(decision.Detail ?? throw new InvalidOperationException("Launch hold has no transition detail."))
{
    internal const string ReasonCode = "FOCUSED_EVIDENCE_LAUNCH_PENDING";
    internal ConductorHoldWakeCondition.LaunchDeadlineCaptureCompleted WakeCondition { get; } = wakeCondition;
    internal Transitions.Decision Decision { get; } = decision;
}
