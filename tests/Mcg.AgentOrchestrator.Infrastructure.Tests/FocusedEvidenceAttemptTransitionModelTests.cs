using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Attempt = Mcg.AgentOrchestrator.App.Orchestration.ConductorParallelAcceptanceAttempt;
using Outcome = Mcg.AgentOrchestrator.App.Orchestration.ConductorParallelAcceptanceAttemptOutcome;
using static Mcg.AgentOrchestrator.App.Orchestration.FocusedEvidenceAttemptTransitions;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[LiveTreeStructural]
public sealed class FocusedEvidenceAttemptTransitionModelTests
{
    private const string Orchestration = "src/Mcg.AgentOrchestrator.App/Orchestration";
    private const string CaptureFile = "FocusedEvidenceDeadlineCaptureStep.cs";
    private const string CoordinatorFile = "ConductorParallelAcceptanceAttempts.cs";
    private const string RedLoopFile = "ConductorDriver.PreTesterDeferredEvidence.cs";
    private const string RedLoopRejection = "decision.Result == FocusedEvidenceAttemptTransitions.Result.Rejected";
    private const string RedLoopReplay = "decision.Result == FocusedEvidenceAttemptTransitions.Result.Replay";
    private static readonly DateTimeOffset Start = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly GoalId Goal = new("1234abcd");

    [Fact]
    public void DocumentStatesAndPendingBoundMatchModel()
    {
        var root = VerifiedRepositoryRoot.Find();
        var document = File.ReadAllText(Path.Combine(root, "docs", "gate-admission-state-machines.md"));
        var section = document.Split("## M7. Focused-evidence attempts", StringSplitOptions.None)[1]
            .Split("## M8.", StringSplitOptions.None)[0];
        var states = Regex.Match(section, @"\*\*States\.\*\* ([^.]+)\.").Groups[1].Value
            .Replace(" and ", " ", StringComparison.Ordinal).Split(',', StringSplitOptions.TrimEntries);
        Assert.Equal(Enum.GetNames<Stage>(), states);
        var rows = section.Split('\n').Where(line => line.StartsWith("| ", StringComparison.Ordinal) &&
            !line.StartsWith("| ---", StringComparison.Ordinal) && !line.StartsWith("| From |", StringComparison.Ordinal) &&
            !line.StartsWith("| Store or source |", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(rows);
        Assert.All(rows, row => Assert.Contains("FocusedEvidenceAttemptTransitions.Apply", row, StringComparison.Ordinal));
        var boundRow = Assert.Single(rows, row => row.Contains("`PendingBound`", StringComparison.Ordinal));
        Assert.Contains($"{PendingBound.TotalSeconds:0} seconds", boundRow, StringComparison.Ordinal);
        Assert.Contains("`ComputeDeclaredOnly`", boundRow, StringComparison.Ordinal);
        Assert.Contains("### M7 inventory", section, StringComparison.Ordinal);
        Assert.Contains("21. **M7", document, StringComparison.Ordinal);
    }

    [Fact]
    public void CaptureStartsOnOwningTickAndRestartRetainsExactPendingBound()
    {
        var first = Apply(new(), new ObserveCapture("first", InputsChanged: true, CanTake: false), Start);
        Assert.Equal((Result.Applied, Stage.CapturePending, Effect.StartCapture),
            (first.Result, first.State.Stage, first.Effect!.Value));
        var replay = Apply(first.State, new ObserveCapture("first", InputsChanged: false, CanTake: false), Start);
        Assert.Equal(Result.Replay, replay.Result);
        Assert.Same(first.State, replay.State);

        var within = Start + PendingBound - TimeSpan.FromTicks(1);
        var restarted = Apply(first.State, new ObserveCapture("second", InputsChanged: true, CanTake: false), within);
        Assert.Equal((Stage.CapturePending, Effect.StartCapture, 1),
            (restarted.State.Stage, restarted.Effect!.Value, restarted.State.Restarts));
        Assert.Equal(Start, restarted.State.PendingSince);
        Assert.Equal(Result.Rejected, Apply(restarted.State, new PendingBoundReached(), within).Result);
        var bound = Apply(restarted.State, new PendingBoundReached(), Start + PendingBound);
        Assert.Equal((Result.Applied, Stage.Running, Effect.ComputeDeclaredOnly),
            (bound.Result, bound.State.Stage, bound.Effect!.Value));
        var ready = Apply(restarted.State, new ObserveCapture("second", false, CanTake: true), Start + PendingBound);
        Assert.Equal(Effect.TakeCapture, ready.Effect);
        Assert.Equal(Stage.Running, ready.State.Stage);
        var unconsumed = Apply(restarted.State, new ObservePendingHold(CaptureCompleted: true), within);
        Assert.Contains("status=completed-not-taken restarts=1", unconsumed.Detail!, StringComparison.Ordinal);
    }

    [Fact]
    public void PendingHoldUsesStableFingerprintAndFallsBackAtOriginalBound()
    {
        var now = Start;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var declared = new FocusedEvidenceDeadlineCaptureStep.Values(480, 90, 12);
        var step = new FocusedEvidenceDeadlineCaptureStep((_, token) =>
        {
            release.Task.WaitAsync(token).GetAwaiter().GetResult();
            return new(11, 12, 13);
        }, () => now, _ => declared);
        var request = new FocusedEvidenceDeadlineCaptureStep.Request(
            new(Goal, new string('a', 40), 1, "suite:tests", null, null, null, "repo",
                @"C:\fixture\worktree-a", @"C:\fixture", @"C:\fixture\home"), null);
        try
        {
            Assert.Null(step.TryTake(request, out var firstKey, out var first));
            var fingerprint = Assert.IsType<string>(first!.State.Fingerprint);
            Assert.Matches("^[0-9a-f]{12}$", fingerprint);
            Assert.Contains($"capture={fingerprint} age=0s status=running restarts=0", first.Detail!, StringComparison.Ordinal);
            now = Start.AddSeconds(5);
            Assert.Null(step.TryTake(request, out var sameKey, out var same));
            Assert.Equal(firstKey, sameKey);
            Assert.Contains($"capture={fingerprint} age=5s status=running restarts=0", same!.Detail!, StringComparison.Ordinal);

            var replacement = request with { Key = request.Key with { Worktree = @"C:\fixture\worktree-b" } };
            Assert.Null(step.TryTake(replacement, out var replacementKey, out var restarted));
            Assert.NotEqual(firstKey, replacementKey);
            var replacementFingerprint = restarted!.State.Fingerprint;
            Assert.NotEqual(fingerprint, replacementFingerprint);
            Assert.Contains($"capture={replacementFingerprint} age=5s status=restarted restarts=1",
                restarted.Detail!, StringComparison.Ordinal);
            Assert.DoesNotContain(@"C:\fixture", restarted.Detail!, StringComparison.Ordinal);

            now = Start.AddSeconds(4);
            Assert.Null(step.TryTake(replacement, out _, out var later));
            Assert.Contains("age=5s", later!.Detail!, StringComparison.Ordinal);
            now = Start + PendingBound;
            Assert.False(step.IsPendingWithinBound(Goal, replacementKey));
            Assert.Equal(declared, step.TryTake(replacement, out _, out var fallbackHold));
            Assert.Null(fallbackHold);
        }
        finally
        {
            step.Discard(Goal);
            release.TrySetResult();
        }
    }

    [Fact]
    public void LaterHoldAfterDeclaredFallbackReportsAgeFromFirstHold()
    {
        var now = Start;
        var (step, request, declared) = BlockedCapture(() => now);
        try
        {
            Assert.Null(step.TryTake(request, out _, out var first));
            Assert.Contains("age=0s", first!.Detail!, StringComparison.Ordinal);
            now = Start + PendingBound;
            Assert.Equal(declared, step.TryTake(request));

            now = Start.AddSeconds(35);
            Assert.Null(step.TryTake(request, out _, out var later));
            Assert.Contains("age=35s status=running restarts=0", later!.Detail!, StringComparison.Ordinal);
            now = Start.AddSeconds(32);
            Assert.Null(step.TryTake(request, out _, out var rollback));
            Assert.Contains("age=35s", rollback!.Detail!, StringComparison.Ordinal);
        }
        finally
        {
            step.Discard(Goal);
        }
    }

    [Fact]
    public void DiscardResetsHoldAgeWhileFreshCaptureKeepsItsOwnBound()
    {
        var now = Start;
        var (step, request, declared) = BlockedCapture(() => now);
        try
        {
            Assert.Null(step.TryTake(request));
            now += PendingBound;
            Assert.Equal(declared, step.TryTake(request));
            now = Start.AddSeconds(35);
            Assert.Null(step.TryTake(request, out var key, out var fresh));
            Assert.Contains("age=35s", fresh!.Detail!, StringComparison.Ordinal);
            now += PendingBound - TimeSpan.FromSeconds(1);
            Assert.True(step.IsPendingWithinBound(Goal, key));
            Assert.Null(step.TryTake(request, out _, out var within));
            Assert.Contains("age=64s", within!.Detail!, StringComparison.Ordinal);
            now = now.AddSeconds(1);
            Assert.Equal(declared, step.TryTake(request));

            step.Discard(Goal);
            now = now.AddSeconds(5);
            Assert.Null(step.TryTake(request, out _, out var reset));
            Assert.Contains("age=0s", reset!.Detail!, StringComparison.Ordinal);
        }
        finally
        {
            step.Discard(Goal);
        }
    }

    private static (FocusedEvidenceDeadlineCaptureStep Step, FocusedEvidenceDeadlineCaptureStep.Request Request,
        FocusedEvidenceDeadlineCaptureStep.Values Declared) BlockedCapture(Func<DateTimeOffset> clock)
    {
        var declared = new FocusedEvidenceDeadlineCaptureStep.Values(480, 90, 12);
        var step = new FocusedEvidenceDeadlineCaptureStep((_, token) =>
        {
            Task.Delay(Timeout.Infinite, token).GetAwaiter().GetResult();
            return new(11, 12, 13);
        }, clock, _ => declared);
        var request = new FocusedEvidenceDeadlineCaptureStep.Request(
            new(Goal, new string('a', 40), 1, "suite:tests", null, null, null, "repo", null, null, null), null);
        return (step, request, declared);
    }

    [Fact]
    public void RestartPreservesRunningDeadlineAndCompletionWinsAtBoundary()
    {
        var attempt = RunningAttempt("attempt");
        var running = State.FromPersisted(attempt);
        var boundary = Start + FocusedEvidenceAttemptDeadline.BoundFor(attempt);
        var stillRunning = Apply(running, new DeadlineReached(), boundary);
        Assert.Equal(Result.Rejected, stillRunning.Result);
        Assert.Same(running, stillRunning.State);

        var overdue = Apply(running, new DeadlineReached(), boundary.AddTicks(1));
        Assert.Equal((Result.Applied, Stage.Completed, Verdict.Inconclusive),
            (overdue.Result, overdue.State.Stage, overdue.State.Verdict!.Value));
        Assert.Equal(Outcome.Cancelled, overdue.State.Attempt!.Outcome);
        Assert.Equal(boundary.AddTicks(1), overdue.State.Attempt.CompletedAt);

        var observed = new ResultObserved(Outcome.Passed, "published result");
        var completed = Apply(running, observed, boundary);
        Assert.Equal(Stage.Completed, completed.State.Stage);
        var restored = State.FromPersisted(completed.State.Attempt!);
        Assert.Equal(completed.State, restored);
        Assert.Equal(Result.Replay, Apply(restored, observed, boundary.AddTicks(1)).Result);
        Assert.Same(restored, Apply(restored, new DeadlineReached(), boundary.AddTicks(1)).State);
        Assert.Same(running, Apply(running, new PendingBoundReached(), boundary).State);
        Assert.Equal(Result.Rejected, Apply(running, new OwningTick(), boundary).Result);
    }

    [Theory]
    [InlineData("Passed", "Green")]
    [InlineData("Failed", "ActionableRed")]
    [InlineData("Cancelled", "Inconclusive")]
    [InlineData("LaunchFailed", "ApparatusFailure")]
    public void CompletedResultReconcilesOnceOnNextOwningTick(string outcome, string verdict)
    {
        var completed = Apply(State.FromPersisted(RunningAttempt("attempt")),
            new ResultObserved(Enum.Parse<Outcome>(outcome), "runner report"), Start.AddSeconds(1));
        var tick = Start.AddSeconds(2);
        var reconciled = Apply(completed.State, new OwningTick(), tick);
        Assert.Equal((Result.Applied, Stage.Reconciled), (reconciled.Result, reconciled.State.Stage));
        Assert.Equal(Enum.Parse<Verdict>(verdict), reconciled.State.Verdict);
        Assert.Equal(tick, reconciled.State.Attempt!.ReconciledAt);
        var replay = Apply(reconciled.State, new OwningTick(), tick.AddSeconds(1));
        Assert.Equal(Result.Replay, replay.Result);
        Assert.Same(reconciled.State, replay.State);
    }

    [Theory]
    [InlineData(FindingEvidenceOutcomeReason.CandidateInconclusive, "Inconclusive", false)]
    [InlineData(FindingEvidenceOutcomeReason.ApparatusFailure, "ApparatusFailure", false)]
    [InlineData(FindingEvidenceOutcomeReason.CandidateInconclusive, "Inconclusive", true)]
    [InlineData(FindingEvidenceOutcomeReason.ApparatusFailure, "ApparatusFailure", true)]
    public void CoordinatorPreservesTypedResultThroughCompletionAndReconciliation(
        FindingEvidenceOutcomeReason reason, string verdict, bool observeBeforeTerminalWrite)
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var goal = new AgentOrchestratorKernel().CreateGoal("Preserve the focused-evidence verdict");
            var candidate = ConductorParallelAcceptanceCandidate.Create(goal, 0, [], "candidate", "main");
            var directory = Path.Combine(root, goal.Id.Value);
            Directory.CreateDirectory(directory);
            const string request = "focused tests";
            var attempt = RunningAttempt(Path.Combine(directory, "attempt")) with
            {
                GoalId = goal.Id.Value,
                GoalPrefix = goal.Id.Value,
                FocusedEvidenceRequest = request
            };
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            File.WriteAllText(attempt.MetadataPath, JsonSerializer.Serialize(attempt, json));
            var now = Start.AddSeconds(1);
            var observer = new ConductorParallelAcceptanceAttemptCoordinator(root, TrunkBranchName.Default,
                utcNow: () => now, acquireStableSlotLease: (_, _) => null);
            ConductorParallelAcceptanceAttemptDecision? observed = null;
            var holder = new ConductorParallelAcceptanceAttemptCoordinator(root, TrunkBranchName.Default,
                utcNow: () => now, acquireStableSlotLease: (_, _) => null,
                resultPublishedForTests: published =>
                {
                    if (observeBeforeTerminalWrite)
                        observed = observer.ObserveExistingAttempt(published, candidate);
                });
            holder.RunAttemptForTests(attempt, candidate, ConductorAutonomyPolicy.Permissive,
                (current, _, _, _, _) => ConductorParallelAcceptanceRunResult.Focused(current,
                    new(request, true, false, "typed focused result", [], OutcomeReason: reason)));

            var expectedVerdict = Enum.Parse<Verdict>(verdict);
            var completed = Assert.IsType<Attempt>(observer.TryReadLatest(goal.Id.Value));
            if (observeBeforeTerminalWrite)
            {
                Assert.NotNull(observed);
                Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, observed.Kind);
                Assert.Equal(reason, observed.Attempt.FocusedEvidenceOutcomeReason);
            }
            Assert.Equal(now, completed.CompletedAt);
            Assert.Equal(reason, completed.FocusedEvidenceOutcomeReason);
            Assert.Equal(Stage.Completed, State.FromPersisted(completed).Stage);
            Assert.Equal(expectedVerdict, State.FromPersisted(completed).Verdict);

            now = now.AddSeconds(1);
            var replay = observer.ObserveExistingAttempt(completed, candidate);
            Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, replay.Kind);
            Assert.Equal(completed.LastHeartbeatAt, replay.Attempt.LastHeartbeatAt);
            observer.MarkReconciled(replay.Attempt);
            var reconciled = Assert.IsType<Attempt>(observer.TryReadLatest(goal.Id.Value));
            Assert.Equal(now, reconciled.ReconciledAt);
            Assert.Equal(reason, reconciled.FocusedEvidenceOutcomeReason);
            Assert.Equal(Stage.Reconciled, State.FromPersisted(reconciled).Stage);
            Assert.Equal(expectedVerdict, State.FromPersisted(reconciled).Verdict);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LateFocusedResultPreservesInvalidationAndRecordsHolderExit()
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var goal = new AgentOrchestratorKernel().CreateGoal("Retain the holder exit after evidence invalidation");
            var candidate = ConductorParallelAcceptanceCandidate.Create(goal, 0, [], "candidate", "main");
            const string request = "focused tests";
            const string reason = "operator retry invalidated the attempt";
            var holder = new ConductorParallelAcceptanceAttemptCoordinator(root, TrunkBranchName.Default,
                utcNow: () => Start, acquireStableSlotLease: (_, _) => null, heartbeatInterval: Timeout.InfiniteTimeSpan);
            var attempt = holder.CreateAttemptForTests(candidate, focusedEvidenceRequest: request);
            var invalidated = false;
            string? invalidatedMetadata = null;
            holder.RunAttemptForTests(attempt, candidate, ConductorAutonomyPolicy.Permissive,
                (current, _, _, _, _) =>
                {
                    invalidated = holder.InvalidateCurrent(goal.Id.Value, reason);
                    invalidatedMetadata = File.ReadAllText(attempt.MetadataPath);
                    return ConductorParallelAcceptanceRunResult.Focused(current,
                        new(request, true, true, "late focused result", []));
                });

            Assert.True(invalidated);
            Assert.False(File.Exists(attempt.ResultPath));
            Assert.Equal(invalidatedMetadata, File.ReadAllText(attempt.MetadataPath));
            var persisted = Assert.IsType<Attempt>(holder.TryReadLatest(goal.Id.Value));
            Assert.Equal(Outcome.StaleCandidate, persisted.Outcome);
            Assert.Equal(reason, persisted.Detail);
            Assert.Equal("0", File.ReadAllText(attempt.ExitCodePath));
            Assert.Contains("terminal outcome ignored because focused-evidence result publication was rejected",
                File.ReadAllText(attempt.StderrPath), StringComparison.Ordinal);
            Assert.Contains("completed outcome=Passed", File.ReadAllText(attempt.StdoutPath), StringComparison.Ordinal);
            using var heartbeat = JsonDocument.Parse(File.ReadAllText(attempt.HeartbeatPath));
            Assert.Equal("exiting", heartbeat.RootElement.GetProperty("state").GetString());
            Assert.True(heartbeat.RootElement.GetProperty("exitFileExists").GetBoolean());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LegacyCompletionCanRecoverReasonOnceFromMatchingResult()
    {
        const string detail = "published result";
        var completed = Apply(State.FromPersisted(RunningAttempt("attempt")),
            new ResultObserved(Outcome.Failed, detail), Start.AddSeconds(1)).State;
        var observed = new ResultObserved(Outcome.Failed, detail, FindingEvidenceOutcomeReason.CandidateInconclusive);
        var corrected = Apply(completed, observed, Start.AddSeconds(2));
        Assert.Equal(Result.Applied, corrected.Result);
        Assert.Equal(Verdict.Inconclusive, corrected.State.Verdict);
        Assert.Equal(completed.Attempt!.CompletedAt, corrected.State.Attempt!.CompletedAt);
        Assert.Equal(completed.Attempt.LastHeartbeatAt, corrected.State.Attempt.LastHeartbeatAt);
        Assert.Equal(Result.Replay, Apply(corrected.State, observed, Start.AddSeconds(3)).Result);
        var conflict = Apply(corrected.State, observed with { OutcomeReason = FindingEvidenceOutcomeReason.ApparatusFailure },
            Start.AddSeconds(3));
        Assert.Equal(Result.Rejected, conflict.Result);
        Assert.Same(corrected.State, conflict.State);
    }

    [Fact]
    public void OwningTickRejectsRunningAttemptAndReconcilesCancellation()
    {
        var running = State.FromPersisted(RunningAttempt("attempt"));
        var rejected = Apply(running, new OwningTick(), Start.AddSeconds(1));
        Assert.Equal(Result.Rejected, rejected.Result);
        Assert.Same(running, rejected.State);

        var completionTime = Start.AddSeconds(2);
        var cancelled = Apply(running, new ResultObserved(Outcome.Cancelled, "cancelled without evidence"), completionTime);
        Assert.Equal((Result.Applied, Stage.Completed), (cancelled.Result, cancelled.State.Stage));

        var tick = completionTime.AddSeconds(1);
        var reconciled = Apply(cancelled.State, new OwningTick(), tick);
        Assert.Equal((Result.Applied, Stage.Reconciled), (reconciled.Result, reconciled.State.Stage));
        Assert.Equal(Verdict.Inconclusive, reconciled.State.Verdict);
        Assert.Equal(Outcome.Cancelled, reconciled.State.Attempt!.Outcome);
        Assert.Equal(completionTime, reconciled.State.Attempt.CompletedAt);
        Assert.Equal(tick, reconciled.State.Attempt.ReconciledAt);
    }

    [Fact]
    public void CoordinatorPersistsReconciliationOnce()
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var directory = Path.Combine(root, Goal.Value);
            Directory.CreateDirectory(directory);
            var attempt = RunningAttempt(Path.Combine(directory, "attempt")) with
            {
                Outcome = Outcome.Passed,
                CompletedAt = Start
            };
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            File.WriteAllText(attempt.MetadataPath, JsonSerializer.Serialize(attempt, json));
            var now = Start.AddSeconds(1);
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(root, TrunkBranchName.Default, utcNow: () => now);
            coordinator.MarkReconciled(attempt);
            var persistedJson = File.ReadAllText(attempt.MetadataPath);
            Assert.Equal(now, JsonSerializer.Deserialize<Attempt>(persistedJson, json)!.ReconciledAt);
            now = now.AddSeconds(1);
            coordinator.MarkReconciled(attempt);
            Assert.Equal(persistedJson, File.ReadAllText(attempt.MetadataPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LateResultCannotReviveTerminalAttempt(bool superseded)
    {
        var running = State.FromPersisted(RunningAttempt("attempt"));
        Event withdrawal = superseded ? new Supersede("successor") :
            new Invalidate("candidate changed", ConductorEvidenceSupersessionCause.CandidateChanged);
        var closed = Apply(running, withdrawal, Start.AddSeconds(1));
        Assert.Equal(Result.Applied, closed.Result);
        var restored = State.FromPersisted(closed.State.Attempt!);
        Assert.Equal(superseded ? Stage.Superseded : Stage.Invalidated, restored.Stage);
        var late = Apply(restored, new ResultObserved(Outcome.Passed, "late"), Start.AddSeconds(2));
        Assert.Equal(Result.Rejected, late.Result);
        Assert.Same(restored, late.State);
        Assert.Null(late.State.Verdict);
        Assert.Equal(restored.Attempt!.ReconciledAt, late.State.Attempt!.ReconciledAt);
        var unreadable = Apply(restored, new ApparatusFailed(Outcome.CorruptArtifacts, "late artifact"),
            Start.AddSeconds(2));
        Assert.Equal(Result.Rejected, unreadable.Result);
        Assert.Same(restored, unreadable.State);
    }

    [Fact]
    public void ThreeRedRoundsShowAllShasAndIdentitiesBeforeSelectionsWithinFixtureBudget()
    {
        var rounds = new[] { 'a', 'b', 'c' }.Select((character, index) =>
        {
            string[] failures = index == 0 ? ["Ns.Case.Fails", "Ns.Case.Other"] : ["Ns.Case.Fails", "Ns.Case.Échec"];
            return new RedRound(new("actionable-red", new string(character, 40), $"receipt-{index}", ["Suite:Class"],
                [], null, failures), new(failures, new Dictionary<string, string>()), $"selections for round {index + 1}");
        }).ToArray();
        var prior = new State(Stage.Reconciled, Verdict: Verdict.ActionableRed);
        Assert.Equal(Result.Rejected, Apply(prior, new RedRounds(rounds[..2], []), Start).Result);
        var trip = Apply(prior, new RedRounds(rounds, []), Start);
        Assert.Equal(Result.Applied, trip.Result);
        var detail = trip.Detail!;
        Assert.StartsWith("PRE_TESTER_RED_LOOP: ", detail, StringComparison.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(detail);
        var prefix = Encoding.UTF8.GetString(bytes.AsSpan(0, Math.Min(bytes.Length, 400)));
        var cursor = 0;
        foreach (var round in rounds)
        {
            var entry = round.Entry.CandidateSha + ": " + string.Join(',', round.Entry.FailingTests);
            var index = prefix.IndexOf(entry, cursor, StringComparison.Ordinal);
            Assert.True(index >= cursor, $"Missing or out-of-order round in the first 400 bytes: {entry}");
            cursor = index + entry.Length;
        }
        Assert.True(detail.IndexOf("failing_sets=", StringComparison.Ordinal) >= cursor);
        Assert.True(detail.IndexOf(rounds[0].SelectionDetail, StringComparison.Ordinal) >= cursor);
        Assert.Equal(Result.Replay, Apply(prior, new RedRounds(rounds, [detail]), Start).Result);

        var largeIdentity = new string('é', 240);
        string[] largeFailures = [.. rounds[^1].Entry.FailingTests, largeIdentity];
        rounds[^1] = rounds[^1] with
        {
            Entry = rounds[^1].Entry with { FailingTests = largeFailures },
            Run = rounds[^1].Run with { FailingTests = largeFailures }
        };
        var oversized = Apply(prior, new RedRounds(rounds, []), Start).Detail!;
        Assert.Contains(largeIdentity + "; three consecutive", oversized, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(oversized[..oversized.IndexOf("failing_sets=", StringComparison.Ordinal)]) > 400);
    }

    [Fact]
    public void LiveDispositionPathsConsumeApplyEffects()
    {
        var root = VerifiedRepositoryRoot.Find();
        foreach (var file in new[] { CaptureFile, CoordinatorFile, RedLoopFile })
        {
            var source = File.ReadAllText(Path.Combine(root, Orchestration, file));
            Assert.Empty(OwnershipViolations(file, source));
        }
    }

    [Theory]
    [InlineData(CoordinatorFile, "WriteAttemptFile(decision.State.Attempt!);", "WriteAttemptFile(current with { ReconciledAt = _utcNow() });", "reconciliation writer")]
    [InlineData(CoordinatorFile, "ex.Decision.Detail!,", "ex.Message,", "launch hold")]
    [InlineData(CaptureFile, "case Transitions.Effect.ComputeDeclaredOnly:", "case Transitions.Effect.HoldCapture:", "declared fallback")]
    [InlineData(RedLoopFile, "Escalate(goal, goalPrefix, policy, fromState, decision.Detail!)", "Escalate(goal, goalPrefix, policy, fromState, \"PRE_TESTER_RED_LOOP: bypass\")", "red-loop escalation")]
    [InlineData(RedLoopFile, "if (" + RedLoopRejection + ")",
        "if (!PreTesterRedLoopRule.EvaluateRuns(FocusedEvidenceAttemptTransitions.ObserveRedRounds(goal).Rounds.Select(round => round.Run).ToArray()).Trip)",
        "red-loop escalation")]
    public void OwnershipGuardRejectsBypass(string file, string original, string bypass, string violation)
    {
        var root = VerifiedRepositoryRoot.Find();
        var source = File.ReadAllText(Path.Combine(root, Orchestration, file));
        Assert.Contains(original, source, StringComparison.Ordinal);
        Assert.Contains(violation, OwnershipViolations(file, source.Replace(original, bypass, StringComparison.Ordinal)));
    }

    private static IEnumerable<string> OwnershipViolations(string file, string source)
    {
        var syntax = CSharpSyntaxTree.ParseText(source).GetRoot();
        var methods = syntax.DescendantNodes().OfType<MethodDeclarationSyntax>().ToLookup(method => method.Identifier.ValueText);
        if (file == CoordinatorFile)
        {
            if (syntax.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(assignment =>
                    assignment.Left is IdentifierNameSyntax name && name.Identifier.ValueText is
                        "ReconciledAt" or "InvalidatedAt" or "SupersededBy"))
                yield return "direct disposition write";
            foreach (var (method, transition, persisted, violation) in new[]
            {
                ("MarkReconciled", "OwningTick", "decision.State.Attempt!", "reconciliation writer"),
                ("MarkStaleUnderLock", "Invalidate", "decision.State.Attempt!", "invalidation writer"),
                ("CompleteSupersession", "Supersede", "superseded", "supersession writer"),
                ("TryStopOverdueFocusedEvidence", "DeadlineReached", "current", "overdue writer"),
                ("PersistObservedApparatusFailure", "ApparatusFailed", "terminal", "apparatus writer")
            })
            {
                var writer = methods[method].Single();
                if (!HasApplyDecision(writer, "FocusedEvidenceAttemptTransitions", transition) ||
                    !WritesApplyState(writer, persisted))
                    yield return violation;
            }
            var hold = methods["EvaluatePreReviewLaunch"].Single().DescendantNodes().OfType<CatchClauseSyntax>()
                .Single(clause => clause.Declaration?.Type.ToString() == "FocusedEvidenceDeadlineCapturePendingException");
            var policy = hold.Block.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                .Single(creation => creation.Type.ToString() == "PolicyDecisionRecord");
            if (hold.Filter?.FilterExpression.ToString() != "ex.Decision.Effect == FocusedEvidenceAttemptTransitions.Effect.HoldCapture" ||
                policy.ArgumentList?.Arguments[4].Expression.ToString() != "ex.Decision.Detail!")
                yield return "launch hold";
        }
        if (file == CaptureFile)
        {
            var take = methods["TryTake"].Single(method => method.Body is not null);
            var fallbacks = take.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(call => call.Expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                    .Any(name => name.Identifier.ValueText is "declaredOnly" or "ComputeDeclaredOnly")).ToArray();
            if (!HasApplyDecision(take, "Transitions", "ObserveCapture") || fallbacks.Length != 1 ||
                fallbacks[0].FirstAncestorOrSelf<SwitchSectionSyntax>() is not { } section ||
                section.Labels.Single().ToString() != "case Transitions.Effect.ComputeDeclaredOnly:" ||
                section.Parent is not SwitchStatementSyntax { Expression: { } effect } || effect.ToString() != "decision.Effect")
                yield return "declared fallback";
        }
        if (file == RedLoopFile)
        {
            var escalate = methods["TryEscalatePreTesterRedLoop"].Single();
            var guards = escalate.Body!.Statements.OfType<IfStatementSyntax>().ToArray();
            var sinks = escalate.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(call => call.Expression.ToString() == "Escalate").ToArray();
            if (!HasApplyDecision(escalate, "FocusedEvidenceAttemptTransitions", "ObserveRedRounds") || sinks.Length != 1 ||
                guards.Length != 1 || !SyntaxFactory.AreEquivalent(guards[0].Condition, SyntaxFactory.ParseExpression(RedLoopRejection)) ||
                guards[0].Statement is not ReturnStatementSyntax { Expression: { } rejected } ||
                !rejected.IsKind(SyntaxKind.FalseLiteralExpression) ||
                guards[0].Else is not null || guards[0].Span.End > sinks[0].SpanStart ||
                sinks[0].Parent is not ConditionalExpressionSyntax replay || replay.WhenFalse.Span != sinks[0].Span ||
                !SyntaxFactory.AreEquivalent(replay.Condition, SyntaxFactory.ParseExpression(RedLoopReplay)) ||
                sinks[0].ArgumentList.Arguments[^1].Expression.ToString() != "decision.Detail!" ||
                escalate.DescendantNodes().OfType<LiteralExpressionSyntax>().Any(literal =>
                    literal.Token.ValueText.Contains("PRE_TESTER_RED_LOOP:", StringComparison.Ordinal)))
                yield return "red-loop escalation";
        }
    }

    private static bool HasApplyDecision(MethodDeclarationSyntax method, string owner, string transition) =>
        method.DescendantNodes().OfType<VariableDeclaratorSyntax>().Any(variable =>
            variable.Identifier.ValueText == "decision" &&
            variable.Initializer?.Value is InvocationExpressionSyntax call && call.Expression.ToString() == owner + ".Apply" &&
            (call.ArgumentList.Arguments[1].Expression switch
            {
                ObjectCreationExpressionSyntax creation => creation.Type.ToString() == owner + "." + transition,
                InvocationExpressionSyntax observation => observation.Expression.ToString() == owner + "." + transition,
                _ => false
            }));

    private static bool WritesApplyState(MethodDeclarationSyntax method, string persisted)
    {
        var writes = method.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(call => call.Expression.ToString() == "WriteAttemptFile").ToArray();
        if (writes.Length != 1 || writes[0].ArgumentList.Arguments[0].Expression.ToString() != persisted)
            return false;
        return persisted == "decision.State.Attempt!" ||
            method.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(assignment =>
                assignment.Left.ToString() == persisted && assignment.Right.ToString() == "decision.State.Attempt!");
    }

    private static Attempt RunningAttempt(string prefix) => new(
        Path.GetFileName(prefix), Goal.Value, Goal.Value, 0, "candidate", "main", Start, Start,
        Environment.ProcessId, Outcome.Running, prefix + ".out.log", prefix + ".err.log", prefix + ".exit.txt",
        prefix + ".heartbeat.json", prefix + ".result.json", prefix + ".attempt.json",
        Kind: ConductorParallelAcceptanceAttemptCoordinator.PreReviewEvidenceDispatchKind)
    {
        FocusedEvidenceDeadlineCheckTimeoutSeconds = 5,
        FocusedEvidenceDeadlineGraceSeconds = 2,
        FocusedEvidenceDeadlineCleanupMarginSeconds = 1
    };
}
