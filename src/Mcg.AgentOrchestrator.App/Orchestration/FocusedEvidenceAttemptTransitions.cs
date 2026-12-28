using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Attempt = Mcg.AgentOrchestrator.App.Orchestration.ConductorParallelAcceptanceAttempt;
using Outcome = Mcg.AgentOrchestrator.App.Orchestration.ConductorParallelAcceptanceAttemptOutcome;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class FocusedEvidenceAttemptTransitions
{
    internal static readonly TimeSpan PendingBound = TimeSpan.FromSeconds(30);
    private const string RedLoopPrefix = "PRE_TESTER_RED_LOOP:";

    internal enum Stage { Requested, CapturePending, Running, Completed, Reconciled, Superseded, Invalidated }
    internal enum Verdict { Green, ActionableRed, Inconclusive, ApparatusFailure }
    internal enum Result { Applied, Replay, Rejected }
    internal enum Effect { StartCapture, HoldCapture, TakeCapture, ComputeDeclaredOnly }
    internal enum CaptureStatus { Running, Restarted, CompletedNotTaken }

    internal readonly record struct HoldTiming(DateTimeOffset Since, TimeSpan Age);

    internal sealed record State(
        Stage Stage = Stage.Requested,
        Attempt? Attempt = null,
        Verdict? Verdict = null,
        DateTimeOffset? PendingSince = null,
        string? Fingerprint = null,
        TimeSpan PendingAge = default,
        int Restarts = 0,
        CaptureStatus? Status = null,
        HoldTiming? Hold = null)
    {
        internal static State FromPersisted(Attempt attempt)
        {
            var stage = attempt switch
            {
                { SupersededBy: not null } => Stage.Superseded,
                { InvalidatedAt: not null } or { Outcome: Outcome.StaleCandidate } => Stage.Invalidated,
                { ReconciledAt: not null } or { Outcome: Outcome.Reconciled } => Stage.Reconciled,
                { Outcome: Outcome.Running } => Stage.Running,
                _ => Stage.Completed
            };
            return new(stage, attempt, stage is Stage.Completed or Stage.Reconciled ? VerdictFor(attempt) : null);
        }
    }

    internal abstract record Event;
    internal sealed record ObserveCapture(string Fingerprint, bool InputsChanged, bool CanTake) : Event;
    internal sealed record ObservePendingHold(bool CaptureCompleted) : Event;
    internal sealed record PendingBoundReached : Event;
    internal sealed record DeadlineReached : Event;
    internal sealed record ResultObserved(Outcome Outcome, string? Detail,
        FindingEvidenceOutcomeReason? OutcomeReason = null) : Event;
    internal sealed record ApparatusFailed(Outcome Outcome, string Detail) : Event;
    internal sealed record OwningTick : Event;
    internal sealed record Invalidate(string Detail, ConductorEvidenceSupersessionCause Cause) : Event;
    internal sealed record Supersede(string SuccessorId) : Event;
    internal sealed record RedRound(PreTesterEvidenceEntry Entry, PreTesterRedRun Run, string SelectionDetail);
    internal sealed record RedRounds(IReadOnlyList<RedRound> Rounds,
        IReadOnlyList<string> RecordedEscalations) : Event;

    internal sealed record Decision(Result Result, State State, Effect? Effect = null, string? Detail = null);

    internal static Decision Apply(State state, Event observation, DateTimeOffset now) => observation switch
    {
        ObserveCapture capture when state.Stage is Stage.Requested or Stage.CapturePending =>
            ApplyCapture(state, capture, now),
        ObservePendingHold hold when state.Stage == Stage.CapturePending => PendingHold(state, hold, now),
        PendingBoundReached when state.Stage == Stage.CapturePending && PendingAge(state, now) >= PendingBound =>
            new(Result.Applied, state with { Stage = Stage.Running }, Effect.ComputeDeclaredOnly),
        DeadlineReached when state is { Stage: Stage.Running, Attempt: { } running } &&
            FocusedEvidenceAttemptDeadline.IsOverdue(running, now, out var elapsed, out var bound) =>
            Complete(state, Outcome.Cancelled, FormattableString.Invariant(
                $"{FocusedEvidenceAttemptDeadline.OverdueDetailPrefix} elapsed={FormatElapsed(elapsed)} bound={FormatElapsed(bound)} started={running.StartedAt:O}"), now),
        ResultObserved result when state.Stage == Stage.Running && state.Attempt is not null &&
            result.Outcome is not (Outcome.Running or Outcome.StaleCandidate or Outcome.Reconciled) =>
            Complete(state, result.Outcome, result.Detail, now, outcomeReason: result.OutcomeReason),
        // Gate-only stop requests historically allow the holder to record its actual exit.
        ResultObserved result when state.Attempt is { Outcome: Outcome.Running } gate &&
            gate.Kind != ConductorParallelAcceptanceAttemptCoordinator.PreReviewEvidenceDispatchKind =>
            Complete(state, result.Outcome, result.Detail, now),
        ResultObserved result when state is { Stage: Stage.Completed, Attempt: { } completed } &&
            result.Outcome == completed.Outcome && result.Detail == completed.Detail =>
            ReplayCompletion(state, completed, result),
        ApparatusFailed failure when state.Attempt is not null &&
            (failure.Outcome == Outcome.CorruptArtifacts && (state.Stage is Stage.Running or Stage.Completed) ||
                failure.Outcome == Outcome.ProcessDied && state.Stage == Stage.Running) =>
            Complete(state, failure.Outcome, failure.Detail, now, replaceCompletionTime: true),
        OwningTick when state.Attempt is { ReconciledAt: not null } => new(Result.Replay, state),
        OwningTick when state.Attempt is { } attempt &&
            (state.Stage is Stage.Completed or Stage.Reconciled or Stage.Superseded or Stage.Invalidated ||
                attempt.Kind != ConductorParallelAcceptanceAttemptCoordinator.PreReviewEvidenceDispatchKind) =>
            new(Result.Applied, State.FromPersisted(attempt with { ReconciledAt = now, LastHeartbeatAt = now })),
        Invalidate invalidation => ApplyInvalidation(state, invalidation, now),
        Supersede supersession => ApplySupersession(state, supersession, now),
        RedRounds rounds => ApplyRedRounds(state, rounds),
        _ => new(Result.Rejected, state)
    };

    private static Decision ApplyCapture(State state, ObserveCapture capture, DateTimeOffset now)
    {
        if (capture.CanTake)
            return new(Result.Applied, state with { Stage = Stage.Running }, Effect.TakeCapture);
        var bound = Apply(state, new PendingBoundReached(), now);
        if (bound.Result == Result.Applied)
            return bound;
        if (state.Stage == Stage.CapturePending && !capture.InputsChanged)
            return new(Result.Replay, state, Effect.HoldCapture);
        return new(Result.Applied, state with
        {
            Stage = Stage.CapturePending,
            PendingSince = state.PendingSince ?? now,
            Fingerprint = capture.Fingerprint,
            PendingAge = PendingAge(state, now),
            Restarts = state.Restarts + (state.Stage == Stage.CapturePending ? 1 : 0)
        }, Effect.StartCapture);
    }

    private static Decision PendingHold(State state, ObservePendingHold hold, DateTimeOffset now)
    {
        var age = PendingAge(state, now);
        var timing = state.Hold ?? new HoldTiming(now, TimeSpan.Zero);
        var elapsed = now - timing.Since;
        if (elapsed > timing.Age)
            timing = timing with { Age = elapsed };
        var status = hold.CaptureCompleted ? CaptureStatus.CompletedNotTaken :
            state.Restarts == 0 ? CaptureStatus.Running : CaptureStatus.Restarted;
        var statusText = status switch
        {
            CaptureStatus.Running => "running",
            CaptureStatus.Restarted => "restarted",
            CaptureStatus.CompletedNotTaken => "completed-not-taken",
            _ => throw new InvalidOperationException($"Unknown capture status: {status}")
        };
        var detail = FormattableString.Invariant(
            $"{FocusedEvidenceDeadlineCapturePendingException.ReasonCode}: waiting for the focused-evidence launch deadline. capture={state.Fingerprint} age={(long)timing.Age.TotalSeconds}s status={statusText} restarts={state.Restarts}");
        return age == state.PendingAge && status == state.Status && timing == state.Hold
            ? new(Result.Replay, state, Effect.HoldCapture, detail)
            : new(Result.Applied, state with { PendingAge = age, Status = status, Hold = timing }, Effect.HoldCapture, detail);
    }

    private static TimeSpan PendingAge(State state, DateTimeOffset now) =>
        state.PendingSince is { } since && now - since > state.PendingAge ? now - since : state.PendingAge;

    private static Decision Complete(State state, Outcome outcome, string? detail, DateTimeOffset now,
        bool replaceCompletionTime = false, FindingEvidenceOutcomeReason? outcomeReason = null)
    {
        var attempt = state.Attempt!;
        return new(Result.Applied, State.FromPersisted(attempt with
        {
            Outcome = outcome,
            FocusedEvidenceOutcomeReason = outcomeReason,
            CompletedAt = replaceCompletionTime ? now : attempt.CompletedAt ?? now,
            LastHeartbeatAt = now,
            Detail = detail
        }));
    }

    private static Decision ReplayCompletion(State state, Attempt completed, ResultObserved result)
    {
        if (completed.FocusedEvidenceOutcomeReason == result.OutcomeReason)
            return new(Result.Replay, state);
        // An older holder may have persisted only the coarse outcome before the current owner read its artifact.
        if (completed.FocusedEvidenceOutcomeReason is null)
            return new(Result.Applied, State.FromPersisted(completed with { FocusedEvidenceOutcomeReason = result.OutcomeReason }));
        return new(Result.Rejected, state);
    }

    private static Decision ApplyInvalidation(State state, Invalidate invalidation, DateTimeOffset now) => state switch
    {
        { Stage: Stage.Superseded or Stage.Reconciled } => new(Result.Rejected, state),
        { Stage: Stage.Invalidated, Attempt.ReconciledAt: not null } => new(Result.Replay, state),
        { Attempt: { } attempt } => new(Result.Applied, State.FromPersisted(attempt with
        {
            Outcome = Outcome.StaleCandidate,
            InvalidatedAt = attempt.InvalidatedAt ?? now,
            CompletedAt = now,
            ReconciledAt = now,
            LastHeartbeatAt = now,
            Detail = invalidation.Detail,
            SupersessionCause = invalidation.Cause
        })),
        { Stage: Stage.Requested or Stage.CapturePending } => new(Result.Applied, state with { Stage = Stage.Invalidated }),
        _ => new(Result.Rejected, state)
    };

    private static Decision ApplySupersession(State state, Supersede supersession, DateTimeOffset now) => state switch
    {
        { Attempt: { SupersededBy: { } successor } } =>
            new(successor == supersession.SuccessorId ? Result.Replay : Result.Rejected, state),
        { Attempt: { } attempt } => new(Result.Applied, State.FromPersisted(attempt with
        {
            SupersededBy = supersession.SuccessorId,
            SupersessionCause = attempt.SupersessionCause ?? ConductorEvidenceSupersessionCause.CoordinatorReplacement,
            CompletedAt = attempt.CompletedAt ?? now,
            LastHeartbeatAt = now
        })),
        { Stage: Stage.Requested or Stage.CapturePending } => new(Result.Applied, state with { Stage = Stage.Superseded }),
        _ => new(Result.Rejected, state)
    };

    internal static RedRounds ObserveRedRounds(Goal goal)
    {
        var tester = goal.Tasks.First(task => task.RequiredRole == AgentRole.Tester);
        var lastOperatorAnswer = PreTesterDeferredEvidenceReads.LastOperatorRedLoopAnswerIndex(goal);
        var lastTesterDispatch = goal.Timeline
            .Where(evt => evt.TaskId == tester.Id && evt.Kind == ProgressKind.TaskDispatchRecorded)
            .Select(evt => evt.OccurredAt).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        var window = goal.Timeline.Skip(lastOperatorAnswer + 1)
            .Where(evt => evt.TaskId == tester.Id && evt.Kind == ProgressKind.FindingEvidenceRunRecorded &&
                evt.OccurredAt > lastTesterDispatch)
            .Select(evt => (Event: evt, Entry: PreTesterEvidenceEntryReader.Read(evt)))
            .Where(round => round.Entry?.Outcome == "actionable-red").ToArray();
        string[] recorded = window.Length == 0 ? [] : goal.Timeline.Skip(lastOperatorAnswer + 1)
            .Where(evt => evt.TaskId is null && evt.Kind == ProgressKind.GoalPolicyDecision &&
                evt.OccurredAt >= window[^1].Event.OccurredAt)
            .Select(evt => evt.Message).ToArray();
        return new(window.Select(round => new RedRound(round.Entry!,
            PreTesterFailureSignature.ReadRun(round.Event), round.Event.Message)).ToArray(), recorded);
    }

    private static Decision ApplyRedRounds(State state, RedRounds red)
    {
        var evaluation = PreTesterRedLoopRule.EvaluateRuns(red.Rounds.Select(round => round.Run).ToArray());
        if (!evaluation.Trip)
            return new(Result.Rejected, state);
        var rounds = string.Join(" | ", red.Rounds.Select(round =>
            $"{round.Entry.CandidateSha}: {string.Join(',', round.Entry.FailingTests)}"));
        var selections = string.Join(" | ", red.Rounds.Select(round => round.SelectionDetail));
        var detail = $"{RedLoopPrefix} {rounds}; three consecutive candidate RED runs without Tester dispatch; " +
            $"failing_sets={selections}; failing_counts={string.Join(',', evaluation.FailingCounts)}; trip={evaluation.Kind}";
        return new(red.RecordedEscalations.Any(message => message.EndsWith(detail, StringComparison.Ordinal))
                ? Result.Replay : Result.Applied,
            state, Detail: detail);
    }

    private static Verdict VerdictFor(Attempt attempt) => (attempt.FocusedEvidenceOutcomeReason, attempt.Outcome) switch
    {
        (FindingEvidenceOutcomeReason.ApparatusFailure, _) => Verdict.ApparatusFailure,
        (FindingEvidenceOutcomeReason.CandidateInconclusive or FindingEvidenceOutcomeReason.BaselineInconclusive or
            FindingEvidenceOutcomeReason.VacuousEvidence, _) => Verdict.Inconclusive,
        (FindingEvidenceOutcomeReason.CandidateRed, _) => Verdict.ActionableRed,
        (_, Outcome.Passed) => Verdict.Green,
        (_, Outcome.Failed) => Verdict.ActionableRed,
        (_, Outcome.Cancelled or Outcome.BlockedBuildSlot or Outcome.BlockedBuildLock or
            Outcome.InfrastructureDeferred or Outcome.StructuralCoveragePermitUnavailable) => Verdict.Inconclusive,
        _ => Verdict.ApparatusFailure
    };

    internal static string Fingerprint((GoalId Goal, string Request, string? Repository, string? Worktree,
        string? ExecutionDirectory, string? ProjectHome) inputs)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        foreach (var value in new[] { inputs.Goal.Value, inputs.Request, inputs.Repository, inputs.Worktree,
                     inputs.ExecutionDirectory, inputs.ProjectHome })
        {
            writer.Write(value is not null);
            if (value is not null)
                writer.Write(value);
        }
        writer.Flush();
        return Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)))[..12];
    }

    internal static string FormatElapsed(TimeSpan elapsed)
    {
        var wholeSeconds = Math.Max(0, (long)elapsed.TotalSeconds);
        var hours = wholeSeconds / 3600;
        var minutes = wholeSeconds % 3600 / 60;
        var seconds = wholeSeconds % 60;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}h{minutes}m{seconds}s")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes}m{seconds}s");
    }
}
