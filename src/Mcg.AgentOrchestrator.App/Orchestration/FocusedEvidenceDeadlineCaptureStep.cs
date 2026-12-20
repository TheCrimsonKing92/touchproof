using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class FocusedEvidenceDeadlineCaptureStep(
    Func<FocusedEvidenceDeadlineCaptureStep.Request, CancellationToken, FocusedEvidenceDeadlineCaptureStep.Values>? compute = null,
    Func<DateTimeOffset>? utcNow = null,
    Func<FocusedEvidenceDeadlineCaptureStep.Request, FocusedEvidenceDeadlineCaptureStep.Values>? declaredOnly = null)
{
    // A launch never waits on the background capture longer than this; past it the tick uses the
    // declared-check maximum, which never undercuts the selected checks' and costs no check planning.
    internal static readonly TimeSpan PendingBound = TimeSpan.FromSeconds(30);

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

    internal sealed record Request(RequestKey Key, AcceptanceGateEngineSettings? Settings);

    internal sealed record Values(double CheckTimeoutSeconds, double GraceSeconds, double CleanupMarginSeconds);

    private sealed record Pending(RequestKey Key, Guid EntryKey, CancellationTokenSource Cancellation, Task<Values> Capture);

    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
    private readonly Dictionary<GoalId, Pending> _pending = [];
    private readonly Dictionary<GoalId, DateTimeOffset> _firstPendingAt = [];

    internal Values? TryTake(Request request) => TryTake(request, out _);

    internal Values? TryTake(Request request, out Guid pendingRequestKey)
    {
        lock (_gate)
        {
            pendingRequestKey = default;
            var now = _utcNow();
            var goalId = request.Key.GoalId;
            if (_pending.TryGetValue(goalId, out var pending))
            {
                if (pending.Key.ComputeInputs == request.Key.ComputeInputs)
                {
                    if (pending.Capture.IsCompleted)
                    {
                        _pending.Remove(goalId);
                        _firstPendingAt.Remove(goalId);
                        pending.Cancellation.Dispose();
                        return pending.Capture.GetAwaiter().GetResult();
                    }
                    if (!PastBound(goalId, now))
                    {
                        pendingRequestKey = pending.EntryKey;
                        return null;
                    }
                }

                _pending.Remove(goalId);
                Cancel(pending);
            }

            if (PastBound(goalId, now))
            {
                _firstPendingAt.Remove(goalId);
                return (declaredOnly ?? ComputeDeclaredOnly)(request);
            }
            _firstPendingAt.TryAdd(goalId, now);

            var cancellation = new CancellationTokenSource();
            var token = cancellation.Token;
            var capture = Task.Run(() => (compute ?? Compute)(request, token), token);
            // A goal may stop requesting evidence before the tick can observe a fault.
            _ = capture.ContinueWith(static faulted => { _ = faulted.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            // Identify the actual capture shared by equivalent compute inputs, including across retries.
            pendingRequestKey = Guid.NewGuid();
            _pending.Add(goalId, new(request.Key, pendingRequestKey, cancellation, capture));
            return null;
        }
    }

    internal bool IsPendingWithinBound(GoalId goalId, Guid requestKey)
    {
        lock (_gate)
            return _pending.TryGetValue(goalId, out var pending) &&
                pending.EntryKey == requestKey && !pending.Capture.IsCompleted && !PastBound(goalId, _utcNow());
    }

    internal void Discard(GoalId goalId)
    {
        lock (_gate)
        {
            _firstPendingAt.Remove(goalId);
            if (!_pending.Remove(goalId, out var pending))
                return;

            Cancel(pending);
        }
    }

    private bool PastBound(GoalId goalId, DateTimeOffset now) =>
        _firstPendingAt.TryGetValue(goalId, out var since) && now - since >= PendingBound;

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
    ConductorHoldWakeCondition.LaunchDeadlineCaptureCompleted wakeCondition)
    : Exception($"{ReasonCode}: waiting for the focused-evidence launch deadline.")
{
    internal const string ReasonCode = "FOCUSED_EVIDENCE_LAUNCH_PENDING";
    internal ConductorHoldWakeCondition.LaunchDeadlineCaptureCompleted WakeCondition { get; } = wakeCondition;
}
