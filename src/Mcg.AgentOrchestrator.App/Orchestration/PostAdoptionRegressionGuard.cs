using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using GoalDecision = Mcg.AgentOrchestrator.App.Orchestration.PostAdoptionRegressionEvaluator.GoalDecision;
using HandleStatus = Mcg.AgentOrchestrator.App.Orchestration.PostAdoptionRegressionReverter.HandleStatus;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal interface IPostAdoptionRegressionTickObserver
{
    void ObserveGoalResult(int tick, DateTimeOffset now, string goalId, PolicyDecisionRecord? decision,
        bool gateRunning, bool gateSlotFree, int verifiedGoalCount);
}

internal sealed class PostAdoptionRegressionGuard : IPostAdoptionRegressionTickObserver
{
    private static readonly ConditionalWeakTable<ConductorDriver, Lazy<IPostAdoptionRegressionTickObserver?>> Observers = new();

    private readonly object _sync = new();
    internal static readonly PostAdoptionRegressionEvaluator.Window AdoptionWindow = new(10, TimeSpan.FromMinutes(30));
    private readonly PostAdoptionRegressionEvaluator _evaluator = new(AdoptionWindow);
    private readonly PostAdoptionRegressionReverter _reverter;
    private readonly Action<string> _reportInactive;
    private readonly PostAdoptionRegressionRecovery? _recovery;
    private string? _landingCommit;
    private GoalDecision[]? _baseline;
    private DateTimeOffset _adoptedAt;
    private int _ticksSinceAdoption;
    private bool _inactiveReported;
    private PendingTick? _pending;

    private sealed record PendingTick(int Number, List<GoalDecision> Decisions,
        bool GateRunning, bool GateSlotFree, int VerifiedGoalCount);

    internal PostAdoptionRegressionGuard(string? landingCommit, IReadOnlyList<GoalDecision>? baseline,
        DateTimeOffset adoptedAt, PostAdoptionRegressionReverter reverter, Action<string> reportInactive,
        PostAdoptionRegressionRecovery? recovery = null)
    {
        _reverter = reverter;
        _reportInactive = reportInactive;
        _recovery = recovery;
        Adopt(landingCommit, baseline, adoptedAt);
    }

    // A new adoption replaces the observation window and preserves the incident claim.
    internal void Adopt(string? landingCommit, IReadOnlyList<GoalDecision>? baseline, DateTimeOffset adoptedAt)
    {
        lock (_sync)
        {
            _landingCommit = landingCommit;
            _baseline = baseline?.ToArray();
            _adoptedAt = adoptedAt;
            _ticksSinceAdoption = 0;
            _pending = null;
            _inactiveReported = false;
        }
    }

    internal HandleStatus? ObserveTick(IReadOnlyList<GoalDecision> decisions, bool gateRunning,
        bool gateSlotFree, int verifiedGoalCount, DateTimeOffset now, int tick = 0, string? goalId = null)
    {
        lock (_sync)
            return EvaluateTick(decisions, gateRunning, gateSlotFree, verifiedGoalCount, now, tick, goalId);
    }

    public void ObserveGoalResult(int tick, DateTimeOffset now, string goalId, PolicyDecisionRecord? decision,
        bool gateRunning, bool gateSlotFree, int verifiedGoalCount)
    {
        lock (_sync)
        {
            if (!IsActive()) return;

            var pending = _pending;
            if (pending is not null && tick < pending.Number)
                throw new InvalidOperationException($"Post-adoption guard received tick {tick} after tick {pending.Number}.");

            // The landing stage reports individual goals. The next observed tick closes the prior
            // batch. A trailing batch stays buffered if the landing stage is never visited again.
            if (pending is not null && tick > pending.Number)
            {
                _pending = null;
                var skippedTicks = tick - pending.Number - 1;
                if (skippedTicks == 0)
                {
                    // A gate may have started since the buffered results were recorded.
                    EvaluateTick(pending.Decisions, pending.GateRunning || gateRunning, pending.GateSlotFree,
                        pending.VerifiedGoalCount, now, pending.Number, goalId);
                }
                else
                {
                    // A gap leaves no current evidence that the buffered blocker still applies.
                    _ticksSinceAdoption += skippedTicks + 1;
                }
                pending = null;
            }

            var decisions = pending?.Decisions ?? [];
            decisions.Add(new(goalId, EligibleBeforeAdoption: false, decision));
            _pending = new(tick, decisions, gateRunning, gateSlotFree, verifiedGoalCount);
        }
    }

    private HandleStatus? EvaluateTick(IReadOnlyList<GoalDecision> decisions, bool gateRunning,
        bool gateSlotFree, int verifiedGoalCount, DateTimeOffset now, int tick, string? goalId)
    {
        if (!IsActive()) return null;

        var observation = new PostAdoptionRegressionEvaluator.Observation(_landingCommit!, _baseline!,
            decisions, ++_ticksSinceAdoption, now - _adoptedAt, gateRunning, gateSlotFree, verifiedGoalCount);
        var (status, incident) = _reverter.Handle(_evaluator.Evaluate(observation));
        _recovery?.Recover(status, incident, tick, goalId, gateRunning);
        return status;
    }

    private bool IsActive()
    {
        var reason = InactiveReason(_landingCommit, _baseline);
        if (reason is null) return true;
        if (!_inactiveReported)
        {
            _reportInactive(InactiveDetail(_landingCommit, reason));
            _inactiveReported = true;
        }
        return false;
    }

    internal static void Attach(ConductorDriver driver, IPostAdoptionRegressionTickObserver observer) =>
        Observers.Add(driver, new(() => observer));

    internal static ConductorAdvanceResult ObserveLandingResult(ConductorDriver driver, Goal goal,
        ConductorAdvanceResult landing, bool isConductorTick, int tick, Func<DateTimeOffset> utcNow,
        ConductorParallelAcceptanceAttemptCoordinator coordinator)
    {
        if (!isConductorTick) return landing;
        try
        {
            if (For(driver) is { } observer)
            {
                var reserved = coordinator.GetAllCapacityReservingAttempts();
                var activeCohorts = driver.GetActiveAcceptanceCohortCapacity().ActiveRootCount;
                observer.ObserveGoalResult(tick, utcNow(), goal.Id.Value,
                    (landing.Outcome as ConductorAdvanceOutcome.Held)?.Decision,
                    gateRunning: reserved.Count > 0 || activeCohorts > 0,
                    gateSlotFree: reserved.Count + activeCohorts < driver.GetAcceptanceSlotCount(goal),
                    verifiedGoalCount: (driver._cohortKernel ?? driver._conductorTickKernel)?.Goals.Count(g => g.Status == GoalStatus.Verified) ?? 0);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine($"POST_ADOPTION_GUARD_OBSERVATION_FAILED tick={tick} {ex.Message}");
        }
        return landing;
    }

    private static IPostAdoptionRegressionTickObserver? For(ConductorDriver driver)
    {
        if (Observers.TryGetValue(driver, out var registered)) return registered.Value;
        return driver._cohortWorkspace is { } workspace
            ? Observers.GetValue(driver, _ => new(() => Register(workspace))).Value
            : null;
    }

    internal static IPostAdoptionRegressionTickObserver? Register(OrchestratorWorkspace workspace,
        Func<string?, string?, string?, ActivationFailedMainRevert.Result>? revert = null,
        HomeBuildAdoptionDetector? detector = null, Func<ConductorSelfRelaunchRequest, bool>? requestRelaunch = null)
    {
        var tail = new ConductEventsLogTail();
        RunningBuild? lastKnown = null;
        RunningBuild? Refresh(DateTimeOffset now)
        {
            var build = ReadRunningBuild(tail, workspace.ConductEventsLogPath, now, lastKnown);
            if (build is not null) lastKnown = build;
            return build;
        }
        var initial = Refresh(DateTimeOffset.UtcNow);
        var log = new ConductEventLogWriter(workspace.ConductEventsLogPath);
        void Append(string detail) => log.Append("post-adoption-regression", null, detail);

        var directory = workspace.OrchestratorDirectory;
        var root = workspace.ExecutionDirectory;
        var branch = workspace.IntegrationBranch;
        var reverter = new PostAdoptionRegressionReverter(root, branch, Append, revert);
        var recovery = detector is not null && requestRelaunch is not null
            ? new PostAdoptionRegressionRecovery(root, branch, directory, Append, detector, requestRelaunch)
            : null;
        var guard = new PostAdoptionRegressionGuard(null, null, default, reverter, Append, recovery);
        void Activate(RunningBuild? build)
        {
            // The running build may have published a newer baseline since registration.
            var snapshot = build?.AdoptedAt is null ? null : PostAdoptionBaselineSnapshot.Read(directory);
            var commit = build?.Commit;
            var baseline = build?.AdoptedAt is not null && snapshot is { Goals.Length: > 0 } &&
                !string.Equals(snapshot.BuildCommit, commit, StringComparison.OrdinalIgnoreCase)
                ? snapshot.Goals : null;
            guard.Adopt(commit, baseline, build?.AdoptedAt ?? default);
            if (commit is null)
                Console.Error.WriteLine(InactiveDetail(null, InactiveReason(null, null)!));
            else
                guard.IsActive(); // Share the once-per-adoption diagnostic with subsequent observations.
        }

        Activate(initial);
        return new PostAdoptionBaselineSnapshot.Collector(directory, initial, Refresh, Activate, guard);
    }

    // Null suspends both evaluation and publication until the supervisor identifies the build.
    internal sealed record RunningBuild(string Commit, DateTimeOffset? AdoptedAt);

    private static RunningBuild? ReadRunningBuild(ConductEventsLogTail tail, string path, DateTimeOffset now,
        RunningBuild? lastKnown)
    {
        var state = ConductorRelaunchObservation.Empty;
        DateTimeOffset? adoptedAt = null;
        string? adoptedCommit = null;
        try
        {
            var paths = ConductEventLogGenerations.OldestFirst(path, DateTimeOffset.MinValue)
                .Where(File.Exists).ToArray();
            foreach (var row in tail.Rows(paths))
            {
                var previous = state;
                state = ConductorRelaunchLogFold.Apply(state, row.At, row.Detail);
                // A cold start can stamp a different build without an adoption. The fold
                // leaves the state untouched for malformed build rows.
                if (row.Detail.StartsWith("SUPERVISOR_BUILD ", StringComparison.Ordinal) &&
                    !ReferenceEquals(previous, state) &&
                    !string.Equals(state.RunningBuildCommit?.Trim(), adoptedCommit, StringComparison.OrdinalIgnoreCase))
                {
                    adoptedCommit = null;
                    adoptedAt = null;
                }
                if (row.Detail.StartsWith("ACTIVATION_ADOPTED ", StringComparison.Ordinal))
                {
                    const string prefix = "adoptedCommit=";
                    adoptedCommit = row.Detail.Split(' ').FirstOrDefault(
                        token => token.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
                    adoptedAt = adoptedCommit is null ? null : row.At;
                }
            }
            // Retention can remove the supervisor stamp long before the next handoff.
            // Keep evaluating newer adoption and schedule rows even without that stamp.
            if (state.RunningBuildCommit is null && adoptedCommit is null)
                adoptedAt = lastKnown?.AdoptedAt;
            var commit = state.RunningBuildCommit?.Trim() ?? lastKnown?.Commit;
            if (commit is null || !HomeBuildAdoptionDetector.IsCommit(commit)) return default;
            // Adoption clears the scheduled relaunch before the supervisor stamps the successor build.
            if (state is { ScheduledAt: { } scheduled, FailureOutcomeAt: null })
            {
                // A held relaunch can leave the incumbent running without a terminal outcome.
                var latest = scheduled;
                if (state.HandoffAt > latest) latest = state.HandoffAt.Value;
                if (state.LastLiveGateAt > latest) latest = state.LastLiveGateAt.Value;
                if (now - latest <= AdoptionWindow.MaxElapsed)
                    return null;
            }
            if (adoptedCommit is not null && !string.Equals(commit, adoptedCommit, StringComparison.OrdinalIgnoreCase))
            {
                // A failed handoff can leave the old build running indefinitely.
                if (now - adoptedAt > AdoptionWindow.MaxElapsed)
                    return new(commit, null);
                return null;
            }
            return new(commit, adoptedAt);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return lastKnown;
        }
    }

    private static string? InactiveReason(string? landingCommit, IReadOnlyList<GoalDecision>? baseline) =>
        string.IsNullOrWhiteSpace(landingCommit) ? "no-landing-commit" :
        baseline is not { Count: > 0 } ? "no-adoption-baseline" : null;

    private static string InactiveDetail(string? landingCommit, string reason) =>
        $"POST_ADOPTION_GUARD_INACTIVE reason={reason} landing={landingCommit ?? "unknown"}";
}
