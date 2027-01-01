using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal interface ISoloBaselineRepairIntake
{
    GoalCreationOperatorIntentPayload PrepareRepair(string requestKey, string objective, string epicId);
    void ApplyReservedRepair(AgentOrchestratorKernel kernel, GoalCreationOperatorIntentPayload payload);
}

internal sealed class SoloBaselineRepairCoordinator(
    OrchestratorWorkspace workspace,
    AgentOrchestratorKernel kernel,
    IGoalAcceptanceVerifier verifier,
    Func<Goal, GateReadyCandidateRevisionPair?> readCurrentRevisions,
    Func<Goal, SoloAcceptanceConsumptionContext?> readContext,
    Func<SoloAcceptanceFailureHandler> failureHandler,
    Func<Goal, GoalLifecycleFacts> getFacts,
    Func<Goal, GoalLifecycleState, string, string, LandingEscalationWriteResult> writeEscalation,
    Func<string, CancellationToken, DotnetBuildEnvironmentLease> acquireStableSlot,
    Func<Goal, string, ConductorAutonomyPolicy, ConductorAdvanceResult?>? prepareAttribution = null,
    ISoloBaselineRepairIntake? repairIntake = null,
    SoloRepairCheckAttemptCoordinator? checkAttempts = null,
    Func<Goal, string, string, SoloRepairRecheckScope>? readRecheckScope = null,
    Func<Goal, string, SoloRepairTestSourceScan>? readTestSources = null,
    TimeProvider? clock = null,
    SoloRepairCandidateCleanlinessMemo? candidateCleanliness = null,
    Func<string, string, string, bool?>? checkMainMergeBase = null,
    SoloRepairRecheckBaseDiffMemo? recheckBaseDiff = null,
    Func<string, string, IReadOnlyList<string>?>? readMainDiff = null,
    Func<SoloRepairFinding, IReadOnlyList<SoloRepairSuspectLanding>>? readSuspectLandings = null)
{
    internal const string RecheckScopeLogFileName = "solo-repair-recheck-scope.jsonl";
    private const string CurrentRevisionsRequired = "Current candidate and integration revisions are required.";
    private static readonly object RecheckScopeLogLock = new();
    private readonly SoloBaselineRepairStore _store = new(
        Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
    private readonly SoloRepairRecheckScopeMemo _recheckScopes = new();
    private readonly SoloRepairRecheckBaseDiffMemo _recheckBaseDiff = recheckBaseDiff ?? new();
    private readonly SoloRepairCandidateCleanlinessMemo _candidateCleanliness = candidateCleanliness ?? new();
    private readonly SoloRepairMainMergeBaseMemo _mainMergeBase = new();
    private readonly SoloRepairTestSourceScanMemo _testSourceScans = new();
    private readonly object _mainDiffLock = new();
    private readonly Dictionary<string, IReadOnlyList<string>> _mainDiffs = new(StringComparer.Ordinal);
    private string? _mainDiffDestination;
    private SoloRepairBypassSeniority? _bypassSeniority;

    private PendingRepairWaits PendingWaits { get; } = new(clock ?? TimeProvider.System);

    private sealed class PendingRepairWaits(TimeProvider time)
    {
        private readonly Dictionary<GoalId, (GateReadyCandidateRevisionPair Pair, DateTimeOffset Deadline)> _waits = [];

        internal DateTimeOffset Deadline(GoalId goal, GateReadyCandidateRevisionPair? revisions)
        {
            var pair = revisions ?? new(null, null);
            lock (_waits)
            {
                // Learning a missing head refines the episode. Only conflicting observations replace it.
                if (_waits.TryGetValue(goal, out var prior) &&
                    !Changed(prior.Pair.BranchRevision, pair.BranchRevision) &&
                    !Changed(prior.Pair.MainRevision, pair.MainRevision))
                {
                    _waits[goal] = (new(pair.BranchRevision ?? prior.Pair.BranchRevision,
                        pair.MainRevision ?? prior.Pair.MainRevision), prior.Deadline);
                    return prior.Deadline;
                }

                var deadline = time.GetUtcNow() + SoloBaselineRepairTransitions.AttributionBudget;
                _waits[goal] = (pair, deadline);
                return deadline;
            }

            static bool Changed(string? previous, string? observed) =>
                previous is not null && observed is not null && previous != observed;
        }

        internal ConductorAdvanceResult? Observe(GoalId goal, ConductorAdvanceResult? result)
        {
            // A sibling check can still produce the pending hold later in this walk.
            if (result is not null && result.Outcome is not ConductorAdvanceOutcome.Held
                { Decision.DiscriminatingEvidence: SoloHoldReasons.RepairPending })
            {
                Resolve(goal);
            }
            return result;
        }

        internal void Resolve(GoalId goal)
        {
            lock (_waits) _waits.Remove(goal);
        }
    }
    private ISoloBaselineRepairIntake RepairIntake => repairIntake
        ?? throw new InvalidOperationException("This conductor host cannot create a baseline repair goal.");

    internal void UseBypassSeniority(SoloRepairBypassSeniority seniority) => _bypassSeniority = seniority;

    private Guid _observedPass;
    private readonly List<Goal> _dueChecks = [];
    private readonly HashSet<string> _observedRevisions = [];
    private readonly Dictionary<SoloRepairAttributionPair, SoloRepairAttributionTransitionOutcome> _observedAttributions = [];
    private readonly Dictionary<GoalId, ConductorHoldOwner> _queuedChecks = [];
    private bool _checksConsidered;

    // BeginTick owns the snapshot even on drain and census failure. Admission can later
    // supply capacity for this same snapshot without observing any new waits.
    internal IReadOnlyDictionary<GoalId, ConductorHoldOwner> ObserveDue(Guid pass, ConductorAutonomyPolicy? policy = null,
        bool acceptanceWidthFull = false, Func<Goal, GateReadyCandidateRevisionPair?>? readWaitRevisions = null,
        Func<Goal, ConductorAutonomyPolicy, GoalLifecycleState, bool>? canPrepare = null,
        IReadOnlySet<GoalId>? eligibleGoalIds = null)
    {
        if (pass == Guid.Empty) throw new ArgumentOutOfRangeException(nameof(pass));
        lock (_dueChecks)
        {
            if (_observedPass != pass)
            {
                _dueChecks.Clear();
                _observedRevisions.Clear();
                _observedAttributions.Clear();
                _queuedChecks.Clear();
                _checksConsidered = false;
                var revisions = SoloBaselineRepairTransitions.OpenRevisionGoals(_store);
                var attributions = SoloBaselineRepairTransitions.OpenAttributions(_store);
                _observedPass = pass;
                foreach (var id in revisions)
                    ObserveSafely(id, () => ObserveRevision(id, pass, readWaitRevisions ?? readCurrentRevisions));
                foreach (var wait in attributions)
                    ObserveSafely(wait.Pair.Goal, () => ObserveStoredAttribution(wait, pass));
            }

            if (policy is null || !acceptanceWidthFull || _checksConsidered) return _queuedChecks;
            _checksConsidered = true;
            foreach (var goal in _dueChecks.DistinctBy(item => item.Id))
            {
                if (eligibleGoalIds?.Contains(goal.Id) == false) continue;
                ObserveSafely(goal.Id.Value, () =>
                {
                    if (goal.Status is not (GoalStatus.AcceptanceFailed or GoalStatus.Verified or GoalStatus.Verifying))
                        return;
                    var state = GoalLifecycle.ResolveState(goal, getFacts(goal));
                    if (!SoloRepairTickObservation.IsSoloRepairState(state) ||
                        canPrepare?.Invoke(goal, policy, state) == false || HasLiveRechecks(goal))
                        return;
                    if (CountLiveCheckAttempts() >= policy.MaxConcurrentSoloRepairChecks)
                        _queuedChecks[goal.Id] = ConductorHoldOwner.AcceptanceQueue;
                    else
                        TryAdvanceOnPass(goal, goal.Id.Value[..8], policy, pass, readCurrentRevisions);
                });
            }
            return _queuedChecks;
        }
    }

    private static void ObserveSafely(string goal, Action observe)
    {
        try { observe(); }
        catch (Exception error) when (error is not (OperationCanceledException or ProviderCliTestHostLaunchException))
        {
            ConductorBatchLoop.EmitProgress($"Solo repair observation for {goal} deferred until next tick: {error.Message}");
        }
    }

    private void ObserveRevision(string id, Guid pass, Func<Goal, GateReadyCandidateRevisionPair?> readRevisions)
    {
        var goal = FindRepairGoal(new GoalId(id));
        if (goal is null) return;
        if (goal.Status is GoalStatus.Completed or GoalStatus.Cancelled or GoalStatus.Superseded)
        {
            SoloBaselineRepairTransitions.Apply(_store, new SoloRepairRevisionWaitEvent.Withdrawn(
                id, pass, goal.Status.ToString(), (clock ?? TimeProvider.System).GetUtcNow().UtcTicks));
            return;
        }

        var current = readRevisions(goal);
        var missing = SoloRepairMissingRevisions.None;
        if (current?.BranchRevision is null) missing |= SoloRepairMissingRevisions.Candidate;
        if (current?.MainRevision is null) missing |= SoloRepairMissingRevisions.Integration;
        if (missing == SoloRepairMissingRevisions.None)
        {
            SoloBaselineRepairTransitions.Apply(_store, new SoloRepairRevisionWaitEvent.Resolved(id, pass));
            _dueChecks.Add(goal);
        }
        else
        {
            // Without a complete pair every focused retirement needs rechecking.
            var (active, focusedRetired) = _store.ReadRepairCandidates(id);
            if (active.Count == 0 && focusedRetired.Count == 0 &&
                !CurrentIntroduced(_store, goal, _store.ReadFindings(id, introduced: true),
                    current?.BranchRevision, current?.MainRevision).Any(finding => finding.Reason is not null))
                return;
            SoloBaselineRepairTransitions.Apply(_store, new SoloRepairRevisionWaitEvent.MissingObserved(id, pass, missing));
        }
        _observedRevisions.Add(id);
    }

    private void ObserveStoredAttribution(SoloBaselineRepairTransitions.OpenAttribution wait, Guid pass)
    {
        var pair = wait.Pair;
        var goal = FindRepairGoal(new GoalId(pair.Goal));
        if (goal is null) return;
        var time = clock ?? TimeProvider.System;
        if (goal.Status is GoalStatus.Completed or GoalStatus.Cancelled or GoalStatus.Superseded)
        {
            SoloBaselineRepairTransitions.Apply(_store,
                new SoloRepairAttributionEvent.Withdrawn(pair, pass, goal.Status.ToString()), time);
            return;
        }

        var active = _store.ReadFindings(pair.Goal).Concat(_store.ReadFindings(pair.Goal, introduced: true)).ToArray();
        var finding = active.FirstOrDefault(item => SoloBaselineRepairStore.AttributionFindingKey(item) == pair.FindingKey);
        SoloRepairAttributionRequest? request = null;
        if (finding?.Request is not null && wait.RequestKey is not null)
        {
            foreach (var (key, allowPass) in SoloBaselineRepairStore.AttributionRequests(
                pair.Goal, finding, pair.Candidate, pair.Main))
            {
                if (wait.RequestKey != key) continue;
                request = new(key, SoloBaselineRepairStore.FocusedProofIdentity(key, finding, pair.Candidate,
                    pair.Main, true, allowPass), finding.Candidate != pair.Candidate || finding.Main != pair.Main ||
                    finding.OperatorAttributionPair is not null);
                break;
            }
        }

        var (detail, proof) = wait.ReadEvidence();
        SoloRepairAttributionEvent observation = wait.Unresolved
            ? new SoloRepairAttributionEvent.Unresolved(pair, pass, detail, request, proof)
            : new SoloRepairAttributionEvent.WaitObserved(pair, pass, detail, request);
        var result = SoloBaselineRepairTransitions.Apply(_store, observation, time,
            deferUnmovedPass: request is { MovedPair: false });
        if (request is { MovedPair: false } && result.Reconciled is { Outcome: "passed" } receipt)
        {
            var scope = ReadRecheckScope(goal, pair.Candidate, pair.Main);
            if (SoloRepairRecheckScopeReader.IsPendingReason(scope.Reason) ||
                active.Any(other => IsSameAttemptSibling(finding!, other)))
            {
                _observedAttributions[pair] = result;
                _dueChecks.Add(goal);
                return;
            }
            var eligibility = new SoloRepairFindingRecheckEligibility(scope);
            result = TryRetireUnmovedPasses(goal, [(finding!, new(pair, pass, request, receipt))], eligibility, readCurrentRevisions)
                ? SoloBaselineRepairTransitions.ReadAttribution(_store, pair)
                : SoloBaselineRepairTransitions.Apply(_store,
                    new SoloRepairAttributionEvent.UnmovedPairPassed(pair, pass, request, receipt), time);
            SoloRepairCheckRunner.PublishTiming(workspace, _store, request.Key, pair.Goal, receipt.Timing);
        }
        _observedAttributions[pair] = result;
        if (result.State == SoloRepairAttributionState.AttributionWaiting && result.Reconciled is null &&
            finding?.Request is not null && !finding.HasConflictingProofs)
            _dueChecks.Add(goal);
    }

    internal ConductorAdvanceResult? TryAdvanceOnPass(
        Goal goal, string prefix, ConductorAutonomyPolicy policy, Guid? pass,
        Func<Goal, GateReadyCandidateRevisionPair?>? revisionReader, AcceptanceVerificationSummary? completion = null) =>
        TryAdvance(goal, prefix, policy, completion, pass,
            revisionReader ?? ReadCurrentRevisionObservation);

    internal ConductorAdvanceResult? TryAdvance(Goal goal, string prefix, ConductorAutonomyPolicy policy,
        AcceptanceVerificationSummary? completion = null, Guid? pass = null,
        Func<Goal, GateReadyCandidateRevisionPair?>? readRevisionObservation = null) =>
        PendingWaits.Observe(goal.Id, TryAdvanceCore(goal, prefix, policy, completion, pass, readRevisionObservation));

    private ConductorAdvanceResult? TryAdvanceCore(Goal goal, string prefix, ConductorAutonomyPolicy policy,
        AcceptanceVerificationSummary? completion = null, Guid? pass = null,
        Func<Goal, GateReadyCandidateRevisionPair?>? readRevisionObservation = null)
    {
        // Reconciliation and its movement guards compare fresh observations from the same reader.
        var observeRevisions = readRevisionObservation ?? readCurrentRevisions;
        RetainSoloRepairPartition(_store, goal, () => readContext(goal), () => observeRevisions(goal), completion);
        var (retained, focusedRetired) = _store.ReadRepairCandidates(goal.Id.Value);
        if (pass is { } owningTick && owningTick != Guid.Empty &&
            retained.FirstOrDefault(finding => AcceptanceSyntheticFixtureRowClassifier.IsSyntheticIdentity(finding.Identity)) is { } synthetic)
        {
            var findingKey = SoloBaselineRepairStore.AttributionFindingKey(synthetic);
            var detail = $"Synthetic finding {findingKey}, check {synthetic.Check}, test {synthetic.Identity}, " +
                $"escalated immediately on detection under the {SoloBaselineRepairTransitions.AttributionBudgetMinutes}-minute " +
                "maximum wait for attribution.";
            return SoloRepairHold(goal, prefix, policy, SoloHoldReasons.RepairEvidenceRequired, detail,
                findingKey: findingKey);
        }
        if (SoloBaselineRepairTransitions.ReadEscalatedRevisionWait(_store, goal.Id.Value) is { } escalatedMissing)
            return HoldForEscalatedRevisionWait(goal, prefix, policy, escalatedMissing);

        var introducedFindings = _store.ReadFindings(goal.Id.Value, introduced: true);
        var hasFindings = retained.Count > 0 || focusedRetired.Count > 0 || introducedFindings.Count > 0;
        if (!hasFindings && !SoloBaselineRepairTransitions.HasEscalatedAttribution(_store, goal.Id.Value)) return null;
        var current = observeRevisions(goal);
        if (!hasFindings)
            return ResolveEscalatedAttribution(goal, prefix, policy, current?.BranchRevision, current?.MainRevision);
        (retained, current) = RetireSuperseded(goal, retained, current, observeRevisions);
        if (current is { BranchRevision: { } branch, MainRevision: { } main } &&
            goal.LatestAcceptanceFailure?.SoloFailureReceipt is { } receipt &&
            receipt.CandidateSha == branch && receipt.MainSha == main &&
            SoloCandidateRerunRouteDecision.Decide(goal, readContext(goal),
                AcceptanceFailingTestIndex.PathForOrchestratorDirectory(workspace.OrchestratorDirectory),
                (clock ?? TimeProvider.System).GetUtcNow()) is { Failure: { } reproduced } &&
            AttributedFailureDeveloperRoute.Decide(goal, reproduced, branch, main) is { IsRoute: true } rerunRoute &&
            observeRevisions(goal) == current)
            return ResolveEscalatedAttribution(goal, prefix, policy, branch, main) ??
                failureHandler().RouteIntroduced(goal, prefix, policy, reproduced, rerunRoute);

        var scope = new Lazy<SoloRepairRecheckScope?>(() => current is { BranchRevision: { } candidate, MainRevision: { } main }
            ? ReadRecheckScope(goal, candidate, main) : null);
        var eligibility = new Lazy<SoloRepairFindingRecheckEligibility?>(() => scope.Value is { } value ? new(value) : null);
        var affected = AffectedFocusedRetirements(focusedRetired, eligibility).ToArray();
        if (scope.IsValueCreated && scope.Value is { } pendingScope && SoloRepairRecheckScopeReader.IsPendingReason(pendingScope.Reason))
            return HoldForPendingScope(goal, prefix, policy, current, pendingScope.Reason);
        if (affected.Length > 0 && current is { BranchRevision: not null, MainRevision: not null })
        {
            foreach (var retirement in affected)
            {
                var observed = observeRevisions(goal);
                if (observed != current)
                    return SoloRepairHold(goal, prefix, policy, SoloHoldReasons.RepairPending,
                        "Rechecking a changed revision pair.", revisions: observed ?? current);
                _store.ReactivateFocusedRetirement(goal.Id.Value, retirement);
            }
            retained = _store.ReadFindings(goal.Id.Value);
        }
        else if (affected.Length > 0)
        {
            retained = retained.Concat(affected.Select(retirement => retirement.Finding)).ToArray();
        }
        var rechecks = new List<SoloRepairFinding>();
        var settledRechecks = new HashSet<SoloRepairAttributionPair>();
        if (current is { BranchRevision: { } observedCandidate, MainRevision: { } observedMain })
        {
            var mainDiffs = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.Ordinal);
            // Reuse a transient failure within this pass and let the next pass retry it.
            var integrationOnly = new Dictionary<string, bool>(StringComparer.Ordinal);
            var carried = false;
            foreach (var finding in retained.Concat(introducedFindings))
            {
                var source = RecheckSource(goal, finding);
                var automatic = finding.OperatorAttributionPair is null;
                if (automatic)
                {
                    if (finding.Reason is not null || source.Main == observedMain ||
                        !SoloBaselineRepairTransitions.HasAutomaticAcceptance(_store, source)) continue;
                    if (!integrationOnly.TryGetValue(source.Candidate, out var proven))
                        integrationOnly[source.Candidate] = proven = SoloRepairOperatorResolutionCarryForward.IsIntegrationOnly(
                            workspace.ExecutionDirectory, source.Candidate, observedCandidate, observedMain);
                    if (!proven || CheckRetainedProof(_store, goal, finding).Reason is not null) continue;
                }
                else if (!SoloRepairOperatorResolutionCarryForward.IsMainMove(finding, observedCandidate, observedMain))
                {
                    continue;
                }
                var sources = scope.Value!;
                if (SoloRepairRecheckScopeReader.IsPendingReason(sources.Reason))
                    return HoldForPendingScope(goal, prefix, policy, current, sources.Reason);
                if (!mainDiffs.TryGetValue(source.Main, out var diff))
                    mainDiffs[source.Main] = diff = ReadMainDiff(source.Main, observedMain);

                var decision = automatic
                    ? SoloRepairOperatorResolutionCarryForward.DecideMainMove(finding, sources.TestSources, diff)
                    : SoloRepairOperatorResolutionCarryForward.Decide(finding, observedCandidate, observedMain, sources.TestSources, diff);
                var observed = observeRevisions(goal);
                if (observed != current)
                    return SoloRepairHold(goal, prefix, policy, SoloHoldReasons.RepairPending,
                        "Rechecking a changed revision pair.", revisions: observed ?? current);

                if (decision == SoloRepairOperatorResolutionCarryForward.Decision.Carry &&
                    (automatic
                        ? _store.CarryAutomaticAttribution(finding, source, observedCandidate, observedMain, clock ?? TimeProvider.System)
                        : _store.CarryOperatorResolution(finding, source, observedMain)))
                {
                    carried = true;
                    continue;
                }

                var destination = AttributionPair(goal, finding, observedCandidate, observedMain);
                if (SoloBaselineRepairTransitions.ReadAttribution(_store, destination).State == SoloRepairAttributionState.AttributionAccepted)
                    settledRechecks.Add(source);
                else
                    rechecks.Add(finding);
            }
            if (carried)
            {
                retained = _store.ReadFindings(goal.Id.Value);
                introducedFindings = _store.ReadFindings(goal.Id.Value, introduced: true);
            }
        }
        var currentIntroduced = CurrentIntroduced(_store, goal, introducedFindings, current?.BranchRevision, current?.MainRevision);
        foreach (var classified in currentIntroduced.Where(finding => finding.Reason is null))
            ObserveClassifiedAttribution(goal, classified, pass);
        var recheckPairs = rechecks.Select(finding => RecheckSource(goal, finding)).ToHashSet();
        settledRechecks.UnionWith(recheckPairs);
        var findings = retained.Where(finding => settledRechecks.Count == 0 || !settledRechecks.Contains(RecheckSource(goal, finding)))
            .Select(finding => CheckRetainedProof(_store, goal, finding))
            .Concat(currentIntroduced.Where(finding => finding.Reason is not null)).Concat(rechecks).ToArray();
        var introduced = SoloAcceptanceFailureReceiptReader.RestoreIntroduced(currentIntroduced);
        var repair = ReconcileSoloRepairs(goal, prefix, policy, findings, current, eligibility, scope,
            observeRevisions, recheckPairs, allowFreshGate: introduced is null, pass, out var attributionHandled);
        if (attributionHandled) return repair;

        introduced = ReadIntroduced(goal, current);
        if (introduced is not null && current is not null && observeRevisions(goal) == current &&
            AttributedFailureDeveloperRoute.Decide(goal, introduced, current.BranchRevision, current.MainRevision) is { IsRoute: true } route)
            return ResolveEscalatedAttribution(goal, prefix, policy, current.BranchRevision, current.MainRevision) ??
                failureHandler().RouteIntroduced(goal, prefix, policy, introduced, route);
        return repair;
    }

    private ConductorAdvanceResult HoldForPendingScope(Goal goal, string prefix, ConductorAutonomyPolicy policy,
        GateReadyCandidateRevisionPair? current, string? reason) =>
        SoloRepairHold(goal, prefix, policy, SoloHoldReasons.RepairPending,
            reason == SoloRepairRecheckScopeReader.CleanlinessPendingReason
                ? "Waiting for the candidate cleanliness check." : "Waiting for the candidate scope read.", reason, revisions: current);

    private IReadOnlyList<string>? ReadMainDiff(string from, string to)
    {
        lock (_mainDiffLock)
        {
            if (_mainDiffDestination != to)
            {
                _mainDiffs.Clear();
                _mainDiffDestination = to;
            }
            if (_mainDiffs.TryGetValue(from, out var cached)) return cached;
        }

        var diff = (readMainDiff ?? ReadMainDiffWithGit)(from, to);
        lock (_mainDiffLock)
            if (diff is not null && _mainDiffDestination == to)
                _mainDiffs[from] = diff;
        return diff;
    }

    private IReadOnlyList<string>? ReadMainDiffWithGit(string from, string to)
    {
        if (!GitRevisionReader.IsBranchObjectId(from) || !GitRevisionReader.IsBranchObjectId(to)) return null;
        try
        {
            var diff = GitCli.RunWithRawUtf8Output(workspace.ExecutionDirectory,
                "diff", "--no-ext-diff", "--no-renames", "--name-only", "-z", from, to, "--");
            if (!diff.Succeeded || diff.DrainTimedOut) return null;
            if (diff.Output.Length == 0) return [];
            if (!diff.Output.EndsWith('\0') || diff.Output.Contains("\0\0", StringComparison.Ordinal) ||
                diff.Output[0] == '\0' || diff.Output.Contains('\uFFFD')) return null;
            return diff.Output[..^1].Split('\0');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private (IReadOnlyList<SoloRepairFinding> Findings, GateReadyCandidateRevisionPair? Pair) RetireSuperseded(
        Goal goal, IReadOnlyList<SoloRepairFinding> retained, GateReadyCandidateRevisionPair? current,
        Func<Goal, GateReadyCandidateRevisionPair?> observeRevisions)
    {
        if (current is not { BranchRevision: { } candidate, MainRevision: not null } ||
            !retained.Any(finding => SoloRepairFindingRetirementPolicy.IsOlderFinding(finding, candidate)))
            return (retained, current);

        var receiptRetirements = SoloRepairReceiptRetirementPolicy.Decide(
            goal.Tasks.SelectMany(task => task.VerificationHistory), candidate, retained);
        if (receiptRetirements.Count > 0)
        {
            var result = ApplyRetirements(goal, retained, current, observeRevisions, receiptRetirements);
            if (result.Pair != current ||
                !result.Findings.Any(finding => SoloRepairFindingRetirementPolicy.IsOlderFinding(finding, candidate)))
                return result;
            retained = result.Findings;
        }

        GoalOperationJournalSummary journal;
        try
        {
            journal = GoalOperationJournal.ReadStrict(workspace.ExecutionDirectory, goal.Id);
        }
        catch (Exception error) when (error is FormatException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return (retained, current);
        }

        return ApplyRetirements(goal, retained, current, observeRevisions,
            SoloRepairFindingRetirementPolicy.Decide(journal, current, retained));
    }

    private (IReadOnlyList<SoloRepairFinding> Findings, GateReadyCandidateRevisionPair? Pair) ApplyRetirements(
        Goal goal, IReadOnlyList<SoloRepairFinding> retained, GateReadyCandidateRevisionPair current,
        Func<Goal, GateReadyCandidateRevisionPair?> observeRevisions, IReadOnlyList<SoloRepairFindingRetirement> retirements)
    {
        if (retirements.Count == 0) return (retained, current);
        foreach (var retirement in retirements)
        {
            var observed = observeRevisions(goal);
            if (observed != current)
                return (_store.ReadFindings(goal.Id.Value), observed);

            _store.Retire(goal.Id.Value, retirement.Finding, retirement.SupersedingAttempt, active =>
                !SoloRepairFindingRetirementPolicy.IsExactReplacement(retirement.Finding, active, current));
        }
        return (_store.ReadFindings(goal.Id.Value), current);
    }

    private AttributedFailure? ReadIntroduced(Goal goal, GateReadyCandidateRevisionPair? current) =>
        SoloAcceptanceFailureReceiptReader.RestoreIntroduced(CurrentIntroduced(_store, goal,
            _store.ReadFindings(goal.Id.Value, introduced: true), current?.BranchRevision, current?.MainRevision));

    private AttributedFailure? ReadStandingIntroduced(Goal goal, string candidate)
    {
        if (goal.LatestAcceptanceFailure?.AttemptId is not { } attempt) return null;

        var findings = _store.ReadFindings(goal.Id.Value, introduced: true)
            .Where(finding => finding.Attempt == attempt && finding.Candidate == candidate && finding.OperatorAttributionPair is null)
            .Select(finding => CheckRetainedProof(_store, goal, finding));
        return SoloAcceptanceFailureReceiptReader.RestoreIntroduced(findings);
    }

    private static SoloRepairFinding[] CurrentIntroduced(SoloBaselineRepairStore store, Goal goal, IReadOnlyList<SoloRepairFinding> findings,
        string? candidate, string? main) => findings.Where(finding => finding.ClassifiedCandidate == candidate && finding.ClassifiedMain == main)
        .Select(finding => CheckRetainedProof(store, goal, finding)).ToArray();

    internal void RetainUnresolvedCompletion(Goal goal, AcceptanceVerificationSummary completion)
    {
        var findings = SoloAcceptanceFailureReceiptReader.ReadUnresolvedCompletion(completion);
        RetainFindings(_store, goal, findings);
    }

    internal static void RetainSoloRepairPartition(SoloBaselineRepairStore store, Goal goal,
        Func<SoloAcceptanceConsumptionContext?> readContext, Func<GateReadyCandidateRevisionPair?> readCurrentRevisions,
        AcceptanceVerificationSummary? completion = null)
    {
        var receipt = goal.LatestAcceptanceFailure?.SoloFailureReceipt;
        if (receipt is null && completion?.RequiresSoloFailureReceipt != true) return;
        var current = receipt is null ? null : readContext();
        var partition = SoloAcceptanceFailureReceiptReader.ReadRepairPartition(goal, current, completion);
        if (current is not null && partition?.Findings.Any(finding => finding.Reason is null) == true &&
            readCurrentRevisions() != new GateReadyCandidateRevisionPair(current.CandidateSha, current.MainSha))
            partition = SoloAcceptanceFailureReceiptReader.ReadRepairPartition(goal, null, completion);
        if (partition is not null) RetainFindings(store, goal, partition.Findings);
    }

    private static void RetainFindings(SoloBaselineRepairStore store, Goal goal, IReadOnlyList<SoloRepairFinding> findings)
    {
        var observed = findings.Where(finding => finding.Identity.Length > 0 || finding.LaneEnvironmentVerified).ToArray();
        if (observed.Length > 0)
            store.Retain(goal.Id.Value, observed, proof => CheckRetainedProof(store, goal, proof).Reason is null);
    }

    private static SoloRepairFinding CheckRetainedProof(SoloBaselineRepairStore store, Goal goal, SoloRepairFinding finding)
    {
        if (finding.Reason is not null) return finding;
        try
        {
            // Operator classifications carry their own evidence. The original verifier receipt remains provenance for its original pair.
            if (finding.OperatorAttributionPair is { } pair)
            {
                var resolution = pair.Goal == goal.Id.Value && pair.FindingKey == SoloBaselineRepairStore.AttributionFindingKey(finding)
                    ? SoloBaselineRepairTransitions.ReadOperatorResolution(store, pair) : null;
                var expected = finding.Inherited ? AttributionResolutionOperatorIntentPayload.Inherited
                    : AttributionResolutionOperatorIntentPayload.Introduced;
                if (resolution?.Resolution != expected ||
                    AttributionResolutionOperatorIntentPayload.RejectionReason(resolution.Resolution, resolution.Explanation, resolution.Evidence) is not null)
                    throw new InvalidDataException("operator-attribution-resolution-missing");
                return finding;
            }
            if (!finding.LaneEnvironmentVerified)
                throw new InvalidDataException(SoloAcceptanceFailureReceiptReader.LaneEvidenceUnavailable);
            var proof = finding.Proof ?? throw new InvalidDataException(SoloHoldReasons.ProofIdentityMismatch);
            var (request, allowCandidatePass) = SoloBaselineRepairStore
                .AttributionRequests(goal.Id.Value, finding, finding.Candidate, finding.Main)
                .FirstOrDefault(item => proof.Path == Path.Combine(store.ResultDirectory(item.Key), "focused-result.json"));
            if (request is not null)
            {
                var identity = SoloBaselineRepairStore.FocusedProofIdentity(request, finding, finding.Candidate, finding.Main,
                    runBaseline: true, allowCandidatePass: allowCandidatePass);
                var verified = SoloBaselineRepairStore.ReadVerifierResult(proof.Path,
                    store.ResultDirectory(request), identity, proof.Sha256);
                if (verified.Outcome != (finding.Inherited ? "inherited" : "introduced") ||
                    !verified.Artifacts.SequenceEqual(finding.BaselineArtifacts) ||
                    !(verified.CandidateArtifacts ?? []).SequenceEqual(finding.CandidateArtifacts) ||
                    (!finding.Inherited && verified.Feedback != finding.Feedback))
                    throw new InvalidDataException(SoloHoldReasons.ProofIdentityMismatch);
            }
            else
                SoloAcceptanceFailureReceiptReader.VerifyRetainedRepairProof(goal.Id.Value, finding);
            return finding;
        }
        catch (Exception ex) when (SoloAcceptanceFailureReceiptReader.IsRepairEvidenceError(ex))
        {
            return finding with { Inherited = false, Feedback = null, Reason = ex.Message };
        }
    }

    internal static IReadOnlyList<SoloRepairFinding> SoloRepairFindings(
        SoloBaselineRepairStore store, Goal goal, string? candidate, string? main,
        Func<Goal, string, string, SoloRepairRecheckScope>? readScope = null, bool reuseEvaluation = true,
        bool includePendingOperatorMoves = true)
    {
        IReadOnlyList<SoloRepairFinding> Read(SoloRepairHoldEvaluationMemo.Evaluation evaluation)
        {
            var scope = evaluation.FocusedRetired.Count > 0 && candidate is not null && main is not null
                ? readScope?.Invoke(goal, candidate, main) : null;
            return evaluation.ReadFindings(scope, candidate, main, finding => CheckRetainedProof(store, goal, finding),
                reuseEvaluation, includePendingOperatorMoves);
        }

        return reuseEvaluation && includePendingOperatorMoves ? SoloRepairHoldEvaluationMemo.For(store).Read(goal.Id, candidate, main, Read)
            : Read(new(store, goal.Id));
    }

    private ConductorAdvanceResult? ReconcileSoloRepairs(Goal goal, string prefix, ConductorAutonomyPolicy policy,
        IReadOnlyList<SoloRepairFinding> findings, GateReadyCandidateRevisionPair? current,
        Lazy<SoloRepairFindingRecheckEligibility?> eligibility, Lazy<SoloRepairRecheckScope?> scope,
        Func<Goal, GateReadyCandidateRevisionPair?> observeRevisions,
        IReadOnlySet<SoloRepairAttributionPair> recheckPairs, bool allowFreshGate, Guid? pass, out bool attributionHandled)
    {
        var pending = new Dictionary<string, SoloRepairCheckRequest>(StringComparer.Ordinal);
        var result = ReconcileSoloRepairFindings(goal, prefix, policy, findings, current, eligibility, scope, observeRevisions,
            recheckPairs, allowFreshGate, pending, pass, out attributionHandled);
        if (checkAttempts is null || pending.Count == 0) return result;

        var batches = SoloRepairCheckBatch.Plan(goal.Id.Value, pending.Values.Where(request => request.LinkedBaseline is null),
            checkout => SoloRepairCheckBatch.ReadSettings(workspace, checkout)).ToArray();
        foreach (var batch in batches)
        {
            checkAttempts.StartOrObserve(_store, batch, policy.MaxConcurrentSoloRepairChecks, _bypassSeniority);
            foreach (var member in batch.Members) pending.Remove(member.Request.Key);
        }
        foreach (var request in pending.Values)
            checkAttempts.StartOrObserve(_store, request, policy.MaxConcurrentSoloRepairChecks, goal.Id, _bypassSeniority);
        return result;
    }

    private ConductorAdvanceResult? ReconcileSoloRepairFindings(Goal goal, string prefix, ConductorAutonomyPolicy policy,
        IReadOnlyList<SoloRepairFinding> findings, GateReadyCandidateRevisionPair? current,
        Lazy<SoloRepairFindingRecheckEligibility?> eligibility, Lazy<SoloRepairRecheckScope?> scope,
        Func<Goal, GateReadyCandidateRevisionPair?> observeRevisions, IReadOnlySet<SoloRepairAttributionPair> recheckPairs, bool allowFreshGate,
        Dictionary<string, SoloRepairCheckRequest> pending, Guid? pass, out bool attributionHandled)
    {
        string? ScopeReason() => scope.IsValueCreated ? scope.Value?.Reason : null;
        ConductorAdvanceResult Hold(string reason, string detail) =>
            SoloRepairHold(goal, prefix, policy, reason, detail, ScopeReason(), revisions: current);

        attributionHandled = false;
        if (pass is { } tick && (tick != _observedPass || !_observedRevisions.Contains(goal.Id.Value)))
        {
            var missingRevisions = SoloRepairMissingRevisions.None;
            if (current?.BranchRevision is null) missingRevisions |= SoloRepairMissingRevisions.Candidate;
            if (current?.MainRevision is null) missingRevisions |= SoloRepairMissingRevisions.Integration;
            if (findings.Count == 0 && missingRevisions != SoloRepairMissingRevisions.None) return null;

            SoloRepairRevisionWaitEvent observation = missingRevisions == SoloRepairMissingRevisions.None
                ? new SoloRepairRevisionWaitEvent.Resolved(goal.Id.Value, tick)
                : new SoloRepairRevisionWaitEvent.MissingObserved(goal.Id.Value, tick, missingRevisions);
            var wait = SoloBaselineRepairTransitions.Apply(_store, observation);
            if (wait.State == SoloRepairRevisionWaitState.RevisionWaitEscalated)
            {
                attributionHandled = true;
                return HoldForEscalatedRevisionWait(goal, prefix, policy, wait.Missing);
            }
        }

        if (findings.Count == 0)
            return ResolveEscalatedAttribution(goal, prefix, policy, current?.BranchRevision, current?.MainRevision);
        if (current?.BranchRevision is not { } candidate || current.MainRevision is not { } main)
            return Hold(SoloHoldReasons.RepairEvidenceRequired, CurrentRevisionsRequired);

        string? waiting = null;
        SoloRepairAttributionPair? waitingPair = null;
        string? missing = null;
        string? repairOwnerAction = null;
        string? bindingDisposition = null;
        string? unrecordedAttributionDisposition = null;
        var needsPreparation = false;
        var mainIsMergeBase = new Lazy<bool>(() => _mainMergeBase.Read(goal.Id, candidate, main,
            () => (checkMainMergeBase ?? SoloRepairMainMergeBaseMemo.CheckWithGit)(workspace.ExecutionDirectory, candidate, main)));
        var testAbsence = new SoloRepairTestIdentityAbsence(candidate, main,
            revision => ReadTestSourceScan(goal, revision));
        static bool Escalated(SoloRepairAttributionTransitionOutcome outcome) =>
            outcome.State == SoloRepairAttributionState.AttributionEscalated;

        // Finish synchronous attribution before reserving a brief. An unresolved check
        // retains its own hold, but only a pending check can still supply a result this pass.
        var inherited = new List<(SoloRepairFinding Original, SoloRepairFinding Finding)>();
        var pendingAttribution = new List<(SoloRepairFinding Finding, SoloRepairAttributionPair Pair)>();
        var departed = new HashSet<SoloRepairFinding>();
        var unmoved = new Dictionary<SoloRepairFinding, SoloRepairAttributionEvent.UnmovedPairPassed>();
        foreach (var original in findings)
        {
            var recheckingAttribution = recheckPairs.Count > 0 && recheckPairs.Contains(RecheckSource(goal, original));
            var finding = original;
            if (!finding.Inherited || recheckingAttribution)
            {
                SoloRepairAttributionTransitionOutcome Observe(SoloRepairAttributionEvent observation) =>
                    ObserveAttribution(observation, recheckingAttribution);

                var pair = AttributionPair(goal, finding, candidate, main);
                var attributionTick = pass.GetValueOrDefault();
                // A later proof for the same row supersedes an earlier check-only placeholder.
                if (SoloBaselineRepairStore.HasExactReplacement(finding, findings, candidate, main))
                {
                    Observe(new SoloRepairAttributionEvent.Accepted(pair, attributionTick,
                        SoloRepairAttributionAcceptance.ExactReplacement));
                    departed.Add(original);
                    continue;
                }
                if (!recheckingAttribution && pass is { } owningTick && owningTick != Guid.Empty &&
                    testAbsence.Decide(finding.Identity, finding.Project) == SoloRepairTestIdentityPresence.Absent &&
                    observeRevisions(goal) == current &&
                    _store.Retire(goal.Id.Value, original, $"test-absent:{finding.Identity}@{candidate}/{main}"))
                {
                    departed.Add(original);
                    continue;
                }

                var movedPair = recheckingAttribution || finding.Candidate != candidate || finding.Main != main;
                if (finding.HasConflictingProofs && !movedPair)
                {
                    var detail = $"Resolve conflicting verifier proofs for check {finding.Check}, test {finding.Identity}, at {candidate} / {main}.";
                    if (!Escalated(Observe(new SoloRepairAttributionEvent.Unresolved(pair, attributionTick, detail, Proof: finding.Proof))))
                        missing ??= detail;
                    continue;
                }
                if (finding.Request is null)
                {
                    var detail = $"Check {finding.Check}, test {finding.Identity}, needs exact verifier evidence " +
                        $"({finding.Reason}, {finding.Proof?.Path ?? "receipt missing"}).";
                    if (!Escalated(Observe(new SoloRepairAttributionEvent.Unresolved(pair, attributionTick, detail, Proof: finding.Proof))))
                        missing ??= detail;
                    continue;
                }

                // Attribution requires an executed candidate and its merge base at the observed main.
                // Prepare the candidate before charging an attempt for the resulting pair.
                if (!mainIsMergeBase.Value)
                {
                    if (!Escalated(Observe(new SoloRepairAttributionEvent.WaitObserved(pair, attributionTick,
                        $"Preparation for focused attribution did not complete for check {finding.Check}, test {finding.Identity}, on current main."))))
                        needsPreparation = true;
                    continue;
                }
                var (requestKey, allowCandidatePass) = _store.ResolveAttributionRequest(goal.Id.Value, finding, candidate, main);
                var request = new SoloRepairAttributionRequest(requestKey,
                    SoloBaselineRepairStore.FocusedProofIdentity(requestKey, finding, candidate, main, true, allowCandidatePass), movedPair);
                var observation = Observe(new SoloRepairAttributionEvent.WaitObserved(pair, attributionTick,
                    $"Waiting for focused attribution of check {finding.Check}, test {finding.Identity}, request {requestKey}.", request));
                if (Escalated(observation) && observation.Reconciled is null) continue;

                var result = observation.Reconciled ?? RunSoloRepairCheck(goal.Id.Value, requestKey, finding, candidate, main,
                    pending, runBaseline: true, allowCandidatePass: allowCandidatePass, gateGoal: goal);
                if (result.Outcome == "pending")
                {
                    pendingAttribution.Add((finding, pair));
                    if (waiting is null)
                    {
                        waiting = finding.Request;
                        waitingPair = pair;
                    }
                    continue;
                }
                if (result.Outcome == "passed")
                {
                    if (!movedPair)
                    {
                        if (scope.Value is { } pendingScope && SoloRepairRecheckScopeReader.IsPendingReason(pendingScope.Reason))
                            return HoldForPendingScope(goal, prefix, policy, current, pendingScope.Reason);
                        unmoved[original] = new(pair, attributionTick, request, result);
                        continue;
                    }

                    Observe(new SoloRepairAttributionEvent.Accepted(pair, attributionTick,
                        SoloRepairAttributionAcceptance.MovedPairPass, request, result));
                    if (eligibility.Value?.IsAffected(finding) == false && observeRevisions(goal) == current)
                        _store.Retire(goal.Id.Value, original, requestKey, active =>
                            !SoloRepairFindingRetirementPolicy.IsExactReplacement(original, active, current), focusedCheck: true);
                    else if (!recheckingAttribution && finding.Main != main &&
                        ProvesBaselinePassAtMain(result, finding) &&
                        SoloRepairOperatorResolutionCarryForward.IsIntegrationOnly(
                            workspace.ExecutionDirectory, finding.Candidate, candidate, main) &&
                        observeRevisions(goal) == current)
                    {
                        // A resolved main failure must not reactivate when the affected scope changes.
                        _store.Retire(goal.Id.Value, original, $"main-caused-resolved:{finding.Identity}@{candidate}/{main}:{requestKey}",
                            active => !SoloRepairFindingRetirementPolicy.IsExactReplacement(original, active, current));
                    }
                    continue;
                }
                if (result.Outcome is not ("inherited" or "introduced"))
                {
                    var detail = $"{finding.Check}, {finding.Identity}, attribution {requestKey}: {result.Detail}";
                    if (!Escalated(Observe(new SoloRepairAttributionEvent.Unresolved(pair, attributionTick, detail, request, result.Proof))))
                        missing ??= detail;
                    continue;
                }
                if (observeRevisions(goal) != current)
                {
                    const string detail = "The revision pair moved during attribution.";
                    pendingAttribution.Add((finding, pair));
                    waiting ??= detail;
                    Observe(new SoloRepairAttributionEvent.WaitObserved(pair, attributionTick,
                        $"{detail} Check {finding.Check}, test {finding.Identity}."));
                    continue;
                }
                finding = finding with
                {
                    Candidate = candidate, Main = main, Baseline = main,
                    OperatorAttributionPair = recheckingAttribution ? null : finding.OperatorAttributionPair,
                    CarriedAttributionPair = null,
                    Inherited = result.Outcome == "inherited",
                    BaselineCheck = finding.BaselineCheck ?? (result.Outcome == "inherited" ? result.Detail : null),
                    CandidateArtifacts = result.CandidateArtifacts!, BaselineArtifacts = result.Artifacts,
                    Reason = null, Feedback = result.Outcome == "introduced" ? result.Feedback : null,
                    FailureSignature = SoloAcceptanceFailureReceiptReader.ReadFocusedFailureSignature(
                        result, finding.Identity, _store.ResultDirectory(requestKey)),
                    Proof = result.Proof ?? finding.Proof,
                    LaneEnvironmentVerified = result.LaneEnvironmentVerified
                };
                RetainFindings(_store, goal, [finding]);
                if (_store.HasConflictingProofs(goal.Id.Value, finding))
                {
                    var detail = $"Resolve conflicting verifier proofs for check {finding.Check}, test {finding.Identity}, at {candidate} / {main}.";
                    // The wait retains the request key. The disputed result cannot settle this observation.
                    if (!Escalated(Observe(new SoloRepairAttributionEvent.Unresolved(pair, attributionTick, detail, Proof: finding.Proof))))
                        missing ??= detail;
                    continue;
                }
                Observe(new SoloRepairAttributionEvent.Accepted(pair, attributionTick,
                    SoloRepairAttributionAcceptance.Classified, request, result));
                if (!finding.Inherited) continue;
            }
            else if (finding.MatchesAttributionPair(candidate, main))
                ObserveClassifiedAttribution(goal, finding, pass);

            inherited.Add((original, finding));
        }

        foreach (var attempt in findings.Where(row => !departed.Contains(row)).GroupBy(AttemptKey))
        {
            var passes = attempt.Where(unmoved.ContainsKey)
                .Select(row => (Finding: row, Evidence: unmoved[row])).ToArray();
            if (passes.Length == 0 || pendingAttribution.Any(row => AttemptKey(row.Finding) == attempt.Key))
                continue;

            if (passes.Length == attempt.Count() &&
                TryRetireUnmovedPasses(goal, passes, eligibility.Value, observeRevisions))
                continue;

            foreach (var (_, evidence) in passes)
            {
                if (!Escalated(ObserveAttribution(evidence)))
                    unrecordedAttributionDisposition ??= $"AttributionEscalated (FocusedPassedOnUnmovedPair), attribution {evidence.Request.Key}: {evidence.Receipt.Detail}";
            }
        }

        foreach (var (original, finding) in inherited)
        {
            var groups = _store.ReadTestGroups(finding, out var groupKeys, out var reservationKey);
            var abandonedGroups = groups.Where(group =>
                group is { State: SoloRepairGroupState.Retired, RepairGoal: { } repairGoal } &&
                repairGoal != goal.Id.Value &&
                SoloBaselineRepairTransitions.HasAbandonedRepairWithdrawal(_store, group.Key, repairGoal, goal.Id.Value))
                .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            if (abandonedGroups.Count > 0)
            {
                groups = groups.Where(group => !abandonedGroups.Contains(group.Key)).ToArray();
                groupKeys.ExceptWith(abandonedGroups);
            }
            var group = groups.FirstOrDefault(group => group.RepairGoal == goal.Id.Value) ??
                SoloBaselineRepairStore.PreferredGroup(groups);
            var validation = _store.ReadRepairValidation(finding, main, out var validationKey);
            SoloRepairCheckRunner.PublishTiming(workspace, _store, validationKey, goal.Id.Value, validation?.Timing);
            var refreshBaseline = main != finding.Baseline;
            bool SameAttempt(SoloRepairFinding sibling) => IsSameAttemptSibling(finding, sibling);

            var coFailures = inherited.Select(row => row.Finding).Where(SameAttempt)
                .Where(row => row.Reason is null).Select(row => row.Identity);
            var repair = EnsureSoloRepair(goal, finding, group, reservationKey, pass, coFailures, () =>
            {
                foreach (var (sibling, pair) in pendingAttribution)
                {
                    // The gate row keys the attribution, but the result belongs to the pair being checked.
                    if (!SameAttempt(sibling with { Candidate = pair.Candidate, Main = pair.Main })) continue;
                    var state = SoloBaselineRepairTransitions.ReadAttribution(_store, pair).State;
                    if (state is not (SoloRepairAttributionState.AttributionAccepted or SoloRepairAttributionState.AttributionEscalated))
                        return (true, $"Waiting for attribution of {sibling.Identity} in {sibling.Check}.");
                }

                // Automatic attribution already ran on the baseline. An operator ruling did not run the test.
                if (validation is null && (refreshBaseline || finding.OperatorAttributionPair is not null))
                    validation = RunSoloRepairCheck(goal.Id.Value, validationKey, finding, main, main, pending, runBaseline: false);

                return validation switch
                {
                    null => null,
                    { Outcome: "passed" } => (false, ""),
                    { Outcome: "pending" } => (true, finding.Request ?? validation.Detail),
                    { Outcome: "failed" } when !SoloRepairCheckRunner.IsMappedCheckFailure(validation) =>
                        observeRevisions(goal) == current ? null : (true, "Rechecking a changed revision pair."),
                    _ => (false, $"Refreshed baseline {main}, check {finding.Check}, test {finding.Identity}: {validation.Detail}")
                };
            });
            if (repair.Group is { State: SoloRepairGroupState.Retired } replay && abandonedGroups.Contains(replay.Key))
            {
                // Intake can replay the original reservation key while the finding still needs repair.
                repair = (null, null, false, $"Resolve the retained failure for check {finding.Check}, test {finding.Identity}.", null);
            }
            var candidates = groups.Where(other => other.Key != repair.Group?.Key).ToList();
            if (repair.Group is { } selected) candidates.Insert(0, selected);

            var links = _store.ReadDependencies(goal.Id.Value);
            var now = TimeProvider.System.GetUtcNow().UtcTicks;
            var landings = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var candidateGroup in candidates)
                if (candidateGroup.SuppliesLandingEvidence && candidateGroup.RepairGoal is { } id &&
                    (pass.HasValue || candidateGroup.CanUseStoredValidation(now)) &&
                    ResolveSoloRepairLanding(workspace, new GoalId(id), main) is not null)
                    landings.Add(candidateGroup.Key, id);

            List<SoloRepairGroup> unvalidatedBindings = [];
            string? escalatedLink = null;
            string? selectedGroupDisposition = null;
            var observations = candidates.Select(candidateGroup => (candidateGroup.Key, Group: (SoloRepairGroup?)candidateGroup))
                .Concat(links.Keys.Where(key => groupKeys.Contains(key) && candidates.All(candidateGroup => candidateGroup.Key != key))
                    .Select(key => (key, Group: (SoloRepairGroup?)null)));
            foreach (var (key, candidateGroup) in observations)
            {
                var observedGroup = candidateGroup;
                var link = links.GetValueOrDefault(key);
                var linkState = link.State;
                var groupState = observedGroup?.State ?? SoloRepairGroupState.Absent;
                if (pass is { } bindingTick)
                {
                    if (observedGroup is { SuppliesLandingEvidence: true, RepairGoal: { } id } && !landings.ContainsKey(key))
                    {
                        var fault = repair.Group?.Key == key
                            ? repair.Fault
                            : RepairGoalFault(FindRepairGoal(new GoalId(id)));
                        if (fault is { } invalid)
                        {
                            var retired = ApplyBinding(new SoloRepairBindingEvent.RepairGoalInvalid(
                                key, id, observedGroup.IntakeIdentity, invalid));
                            observedGroup = observedGroup with { State = retired.Group };
                            if (invalid == SoloRepairGoalFault.Abandoned &&
                                retired.Kind == SoloRepairCheckTransitionKind.Applied)
                                link = link with { LinkedGeneration = null };
                        }
                    }
                    var outcome = ObserveBinding(observedGroup, key, bindingTick, goal.Id.Value, link.LinkedGeneration,
                        validated: validation?.Outcome == "passed" &&
                            (landings.ContainsKey(key) || landings.Count == 0 && observedGroup is { SuppliesLandingEvidence: true }));
                    groupState = outcome.Group;
                    linkState = outcome.Link;
                    if (outcome.Kind == SoloRepairCheckTransitionKind.Rejected)
                        waiting ??= "Rechecking a changed repair binding.";
                    if (outcome.Kind == SoloRepairCheckTransitionKind.Rejected || groupState != SoloRepairGroupState.Bound)
                        landings.Remove(key);
                    else if (validation is null && observedGroup is { SuppliesLandingEvidence: true })
                        unvalidatedBindings.Add(observedGroup);
                }
                if (linkState == SoloRepairLinkState.Escalated)
                    escalatedLink ??= key;
                else if (!pass.HasValue && link.BlocksStoredValidation(now))
                    waiting ??= $"Waiting for owning reconciliation of the repair link for group {key}.";
                if (repair.Group is { } selectedGroup && key == selectedGroup.Key)
                    selectedGroupDisposition = BindingHold(groupState, key, selectedGroup.RepairGoal);
            }
            var missingBaseline = repair.Group is null && string.IsNullOrWhiteSpace(finding.Baseline);
            if (escalatedLink is not null)
            {
                if (!missingBaseline && pass.HasValue && refreshBaseline)
                {
                    validation ??= RunSoloRepairCheck(goal.Id.Value, validationKey, finding, main, main, pending, runBaseline: false);
                    if (validation.Outcome == "passed" && observeRevisions(goal) == current &&
                        _store.RetireEscalatedLinkFixedOnMain(goal.Id.Value, finding, main, validationKey))
                        continue;
                }
                bindingDisposition ??= LinkEscalationHold(escalatedLink);
                continue;
            }
            if (missingBaseline)
            {
                missing ??= repair.Detail;
                continue;
            }
            if (landings.Count == 0 && selectedGroupDisposition is not null)
            {
                bindingDisposition ??= selectedGroupDisposition;
                continue;
            }
            if (repair.Goal?.Id == goal.Id)
            {
                repairOwnerAction ??= repair.Detail;
                continue;
            }
            var landed = landings.Values.FirstOrDefault();
            // The original attribution already established failure at the finding's baseline.
            if (validation is null && (landed is not null || refreshBaseline))
            {
                validation = RunSoloRepairCheck(goal.Id.Value, validationKey, finding, main, main, pending, runBaseline: false);
                if (validation.Outcome == "passed" && pass is { } validationTick)
                {
                    foreach (var validated in unvalidatedBindings.Where(binding => landed is null || landings.ContainsKey(binding.Key)))
                    {
                        var outcome = ObserveBinding(validated, validated.Key, validationTick, goal.Id.Value,
                            links.GetValueOrDefault(validated.Key).LinkedGeneration, validated: true);
                        bindingDisposition ??= BindingHold(outcome.Group, validated.Key, validated.RepairGoal);
                        if (outcome.Link == SoloRepairLinkState.Escalated)
                            bindingDisposition ??= LinkEscalationHold(validated.Key);
                        if (outcome.Kind == SoloRepairCheckTransitionKind.Rejected)
                            waiting ??= "Rechecking a changed repair binding.";
                    }
                }
            }
            if (validation?.Outcome == "passed")
            {
                if (pass.HasValue && candidates.Count == 0 && abandonedGroups.Count > 0 &&
                    main != finding.Baseline && observeRevisions(goal) == current)
                {
                    var abandonedGroup = abandonedGroups.Order(StringComparer.Ordinal).First();
                    _store.Retire(goal.Id.Value, original, $"abandoned-repair-fixed-on-main:{abandonedGroup}:{main}:{validationKey}");
                }
                if (!pass.HasValue && !SoloBaselineRepairStore.AllowsStoredRepairBinding(candidates, now))
                    waiting ??= $"Waiting for owning reconciliation of the repair binding for {finding.Identity}.";
                continue;
            }

            if (landed is null)
            {
                if (repair.Goal is null)
                {
                    if (repair.Pending) waiting ??= repair.Detail;
                    else missing ??= repair.Detail;
                }
                else if (repair.Goal.IsTerminal)
                    missing ??= $"Confirm reachable landing evidence for repair {repair.Goal.Id.Value}, or designate a replacement.";
                else
                    waiting ??= $"Waiting for repair {repair.Goal.Id.Value} to land for {finding.Identity}.";
                continue;
            }

            if (validation is null) throw new InvalidOperationException($"Missing validation for landed repair {landed}.");
            if (validation.Outcome == "pending") waiting ??= finding.Request;
            else if (validation.Outcome == "failed")
                missing ??= SoloRepairCheckRunner.IsMappedCheckFailure(validation)
                    ? $"Refreshed baseline {main}, check {finding.Check}, test {finding.Identity}: {validation.Detail}"
                    : $"The original test {finding.Identity} executed and still fails on refreshed baseline {main} " +
                        $"in {validation.Detail}. Decide whether to reopen repair {landed} or designate a follow-up repair.";
            else
                missing ??= $"Refreshed baseline {main}, check {finding.Check}, test {finding.Identity}: {validation.Detail}";
        }
        if (repairOwnerAction is not null)
            return Hold(SoloHoldReasons.RepairOwnerActionRequired, repairOwnerAction);
        if (bindingDisposition is not null)
            return Hold(SoloHoldReasons.RepairEvidenceRequired, bindingDisposition);
        if (ResolveEscalatedAttribution(goal, prefix, policy, candidate, main, ScopeReason(), findings, observeRevisions) is { } attribution)
        {
            attributionHandled = true;
            return attribution;
        }
        if (unrecordedAttributionDisposition is not null)
        {
            // Only the owning tick can record the disposition and publish its operator escalation.
            var hold = CreateSoloRepairHold(GoalLifecycle.ResolveState(goal, getFacts(goal)),
                SoloHoldReasons.RepairEvidenceRequired, unrecordedAttributionDisposition, ScopeReason(),
                identity: AttributionEscalationIdentity(goal.Id.Value));
            return new(goal.Id.Value, prefix, policy.Name, hold);
        }
        if (missing is not null)
            return Hold(SoloHoldReasons.RepairEvidenceRequired, missing);
        if (needsPreparation)
            return prepareAttribution?.Invoke(goal, prefix, policy) ??
                Hold(SoloHoldReasons.RepairPending, "Preparing the candidate for focused attribution on current main.");
        if (waiting is not null)
        {
            if (waitingPair is not null &&
                SoloBaselineRepairTransitions.ReadAttribution(_store, waitingPair).FirstWaitAt is long firstWait)
            {
                var deadline = new DateTimeOffset(firstWait, TimeSpan.Zero) + SoloBaselineRepairTransitions.AttributionBudget;
                return SoloRepairHold(goal, prefix, policy, SoloHoldReasons.RepairPending, waiting, ScopeReason(),
                    attributionDeadline: deadline);
            }
            return Hold(SoloHoldReasons.RepairPending, waiting);
        }
        var latest = observeRevisions(goal);
        if (latest != current)
            return SoloRepairHold(goal, prefix, policy, SoloHoldReasons.RepairPending,
                "Rechecking a changed revision pair.", revisions: latest ?? current);
        if (!allowFreshGate || ReadIntroduced(goal, current) is not null) return null;
        if (goal.Status != GoalStatus.AcceptanceFailed) return null;
        if (ReadStandingIntroduced(goal, candidate) is { } standing)
        {
            // Advancing main can validate an inherited repair without replacing the failed candidate.
            var route = AttributedFailureDeveloperRoute.Decide(goal, standing, candidate);
            return route.IsRoute
                ? failureHandler().RouteIntroduced(goal, prefix, policy, standing, route)
                : failureHandler().Hold(goal, prefix, policy, route.DeclineReason!);
        }
        return SoloFreshGateAdmission.TryAdmit(kernel, goal, prefix, policy, new(candidate, main, "", ""), SoloHoldReasons.RepairValidated)
            ?? Hold(SoloHoldReasons.RepairPending, "Waiting for readiness to run normal acceptance.");
    }

    private static (string Check, string? Project, string Candidate, string Main, string Attempt) AttemptKey(
        SoloRepairFinding finding) => (finding.Check, finding.Project, finding.Candidate, finding.Main, finding.Attempt);

    private static bool IsSameAttemptSibling(SoloRepairFinding finding, SoloRepairFinding sibling) =>
        AttemptKey(finding) == AttemptKey(sibling) && sibling.Identity != finding.Identity;

    private bool TryRetireUnmovedPasses(Goal goal,
        IReadOnlyList<(SoloRepairFinding Finding, SoloRepairAttributionEvent.UnmovedPairPassed Evidence)> passes,
        SoloRepairFindingRecheckEligibility? eligibility, Func<Goal, GateReadyCandidateRevisionPair?> observeRevisions)
    {
        var pair = passes[0].Evidence.Pair;
        var current = new GateReadyCandidateRevisionPair(pair.Candidate, pair.Main);
        return passes.All(row => !row.Evidence.Request.MovedPair && !row.Finding.HasConflictingProofs &&
                eligibility?.IsAffected(row.Finding) == false) &&
            observeRevisions(goal) == current &&
            _store.RetireUnmovedPassGroup(pair.Goal, passes, active => passes.All(row =>
                !SoloRepairFindingRetirementPolicy.IsExactReplacement(row.Finding, active, current)),
                (clock ?? TimeProvider.System).GetUtcNow().UtcTicks);
    }

    private static SoloRepairAttributionPair AttributionPair(Goal goal, SoloRepairFinding finding, string candidate, string main) =>
        new(goal.Id.Value, SoloBaselineRepairStore.AttributionFindingKey(finding), candidate, main);

    private static SoloRepairAttributionPair RecheckSource(Goal goal, SoloRepairFinding finding) =>
        finding.OperatorAttributionPair ?? finding.AutomaticAttributionPair(goal.Id.Value);

    private SoloRepairAttributionTransitionOutcome ObserveAttribution(SoloRepairAttributionEvent observation,
        bool usePairWait = false)
    {
        if (observation.Tick == Guid.Empty)
            return SoloBaselineRepairTransitions.ReadAttribution(_store, observation.Pair);

        if (observation.Tick == _observedPass && observation is SoloRepairAttributionEvent.WaitObserved &&
            _observedAttributions.TryGetValue(observation.Pair, out var observed))
            return observed;

        var outcome = SoloBaselineRepairTransitions.Apply(_store,
            new SoloRepairAttributionEvent.CurrentPairObserved(observation), clock ?? TimeProvider.System,
            usePairWait, deferUnmovedPass: observation is SoloRepairAttributionEvent.WaitObserved { Request.MovedPair: false });
        var request = observation switch
        {
            SoloRepairAttributionEvent.WaitObserved waiting => waiting.Request,
            SoloRepairAttributionEvent.Unresolved unresolved => unresolved.Request,
            _ => null
        };
        if (request is not null)
        {
            var receipt = outcome.Reconciled;
            // A recovered pass can settle attribution before publishing timing. The next tick can read its terminal receipt.
            if (receipt is null && outcome.State is SoloRepairAttributionState.AttributionAccepted or SoloRepairAttributionState.AttributionEscalated)
                receipt = _store.ReadVerifiedCheck(request.Key, request.ProofIdentity);
            SoloRepairCheckRunner.PublishTiming(workspace, _store, request.Key, observation.Pair.Goal, receipt?.Timing);
        }
        return outcome;
    }

    private void ObserveClassifiedAttribution(Goal goal, SoloRepairFinding finding, Guid? pass)
    {
        if (pass is not { } tick || finding.Reason is not null || finding.Proof is null || finding.OperatorAttributionPair is not null) return;
        var evidence = new SoloRepairCheckReceipt(finding.Inherited ? "inherited" : "introduced", finding.Attempt,
            finding.BaselineArtifacts, finding.CandidateArtifacts, Proof: finding.Proof);
        ObserveAttribution(new SoloRepairAttributionEvent.Accepted(
            AttributionPair(goal, finding, finding.ClassifiedCandidate, finding.ClassifiedMain), tick, SoloRepairAttributionAcceptance.Classified,
            Receipt: evidence));
    }

    private ConductorAdvanceResult? ResolveEscalatedAttribution(Goal goal, string prefix, ConductorAutonomyPolicy policy,
        string? candidate, string? main, string? scopeReason = null,
        IReadOnlyList<SoloRepairFinding>? active = null, Func<Goal, GateReadyCandidateRevisionPair?>? observeRevisions = null)
    {
        var findings = SoloBaselineRepairTransitions.ReadEscalatedAttributionFindings(_store, goal.Id.Value, candidate, main);
        if (findings.Count == 0) return null;

        var decision = active is not null && candidate is not null && main is not null
            ? SoloUnresolvedCandidateRoute.Decide(goal, _store, active, findings, candidate, main)
            : null;
        if (decision is { IsRoute: true, Failure: { } failure })
        {
            if (observeRevisions?.Invoke(goal) == new GateReadyCandidateRevisionPair(candidate, main))
                return failureHandler().RouteIntroduced(goal, prefix, policy, failure, decision);
            decision = AttributedFailureRouteDecision.Decline(SoloHoldReasons.CandidateMismatch);
        }

        var identity = AttributionEscalationIdentity(goal.Id.Value);
        var list = string.Join(Environment.NewLine, findings.Select(finding => $"- [{finding.FindingKey}] {finding.Detail}"));
        var detail = $"{AttributionEscalationHeading}{Environment.NewLine}{list}{Environment.NewLine}";
        if (decision?.DeclineReason is { } decline)
            detail += $"Developer route declined: {decline}.{Environment.NewLine}";
        var hold = CreateSoloRepairHold(GoalLifecycle.ResolveState(goal, getFacts(goal)),
            SoloHoldReasons.RepairEvidenceRequired, detail, scopeReason, escalatedAttribution: true, identity: identity);
        PublishSoloRepairEscalation(goal, hold.State, hold.Reason, identity,
            attributionFindingKeys: findings.Select(finding => finding.FindingKey).ToArray());
        return new(goal.Id.Value, prefix, policy.Name, hold);
    }

    private static string AttributionEscalationIdentity(string goalId) =>
        SoloBaselineRepairStore.Key(SoloHoldReasons.RepairEvidenceRequired, "attribution", goalId);

    private const string AttributionEscalationHeading = "Open escalated attribution findings:";

    private static string FindingEscalationIdentity(string findingKey) =>
        SoloBaselineRepairStore.Key(SoloHoldReasons.RepairEvidenceRequired, "finding", findingKey);

    private SoloRepairBindingTransitionOutcome ApplyBinding(SoloRepairBindingEvent bindingEvent) =>
        SoloBaselineRepairTransitions.Apply(_store, bindingEvent, TimeProvider.System);

    private SoloRepairBindingTransitionOutcome ObserveBinding(SoloRepairGroup? group, string key, Guid tick,
        string? dependent, long? linkGeneration, bool validated = false) =>
        ApplyBinding(new SoloRepairBindingEvent.DeadlineObserved(key, tick, TimeProvider.System.GetUtcNow().UtcTicks,
            group?.State ?? SoloRepairGroupState.Absent, group?.IntakeIdentity, dependent, linkGeneration, validated));

    private static string? BindingHold(SoloRepairGroupState state, string key, string? repairGoal) => state switch
    {
        SoloRepairGroupState.IntakeEscalated =>
            $"IntakeEscalated for repair group {key}. Resolve intake or epic membership and designate a validated successor under a new intake identity.",
        SoloRepairGroupState.Retired =>
            $"Retired repair {repairGoal} for group {key}. Rebind to a validated successor under a new intake identity.",
        SoloRepairGroupState.RepairEscalated =>
            $"RepairEscalated for repair {repairGoal} in group {key}. Review the retained evidence and designate a validated successor under a new intake identity.",
        _ => null
    };

    private static string LinkEscalationHold(string key) =>
        $"Escalated repair link for group {key}. Restore a usable repair group or obtain a recovery decision for the dependent.";

    private SoloRepairTestSourceScan ReadTestSourceScan(Goal goal, string revision) =>
        _testSourceScans.Read(revision,
            () => readTestSources?.Invoke(goal, revision) ?? SoloRepairTestIdentityAbsence.ReadScan(workspace, revision));

    private (Goal? Goal, SoloRepairGroup? Group, bool Pending, string Detail, SoloRepairGoalFault? Fault) EnsureSoloRepair(
        Goal dependent, SoloRepairFinding finding, SoloRepairGroup? group, string reservationKey, Guid? pass,
        IEnumerable<string> coFailures,
        Func<(bool Pending, string Detail)?> validateNewRepair)
    {
        const string requestPrefix = "solo-baseline-repair-";
        if (group is null)
        {
            if (string.IsNullOrWhiteSpace(finding.Baseline))
                return (null, null, false, $"Record the missing baseline revision for {finding.Check}, {finding.Identity}.", null);
            var owners = new PortfolioStore(workspace.PortfolioStorePath).ListEpicsAsync().GetAwaiter().GetResult()
                .Where(epic => epic.Title.Replace(' ', '-').Equals("baseline-maintenance", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (owners.Length != 1)
                return (null, null, false, $"Designate one baseline-maintenance epic for {finding.Check}, {finding.Identity} on {finding.Baseline}.", null);
            if (validateNewRepair() is { } validationHold)
                return (null, null, validationHold.Pending, validationHold.Detail, null);
            var coFailingIdentities = coFailures.ToArray();
            SoloRepairTestSourceScan scan;
            try
            {
                scan = ReadTestSourceScan(dependent, finding.Baseline);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                scan = SoloRepairTestSourceScan.Unknown("baseline-scan-unavailable");
            }
            var objective = SoloBaselineRepairBrief.Build(finding.Identity, finding.Check, finding.Baseline, finding.Request,
                finding.Attempt, finding.BaselineArtifacts, coFailingIdentities,
                readSuspectLandings is null
                    ? SoloRepairSuspectLandings.Read(workspace.ExecutionDirectory, finding.Project, finding.Baseline)
                    : readSuspectLandings(finding),
                SoloRepairFailingTestFiles.Resolve(scan, finding.Identity, coFailingIdentities));
            var payload = RepairIntake.PrepareRepair(requestPrefix + reservationKey, objective, owners[0].Id);
            group = _store.ReserveGroup(reservationKey, JsonSerializer.Serialize(payload, OperatorIntentJson.Options), pass);
        }

        if (group.State == SoloRepairGroupState.Reserved && pass is { } tick)
        {
            var observed = ObserveBinding(group, group.Key, tick, dependent: null, linkGeneration: null);
            if (observed.Group != SoloRepairGroupState.Reserved || observed.Kind == SoloRepairCheckTransitionKind.Rejected)
                group = _store.ReadGroup(group.Key) ?? group;
        }
        if (BindingHold(group.State, group.Key, group.RepairGoal) is { } hold)
            return (null, group, false, hold, null);

        var requestKey = requestPrefix + group.Key;
        var intake = new GoalIntakeRequestStore(workspace.SqliteStatePath);
        try
        {
            if (group.RepairGoal is null)
            {
                var payload = JsonSerializer.Deserialize<GoalCreationOperatorIntentPayload>(group.IntakePayload, OperatorIntentJson.Options)
                    ?? throw new InvalidOperationException("Canonical repair intake payload is missing.");
                _ = intake.Reserve(requestKey, payload.Fingerprint);
                RepairIntake.ApplyReservedRepair(kernel, payload);
                var created = intake.Get(requestKey)?.GoalId ?? throw new InvalidOperationException("Keyed repair intake returned no goal ID.");
                // CLI intake retries epic assignment during replay. Confirm it before acknowledging
                // the group because the CLI can return after recording an assignment failure.
                var membership = new PortfolioStore(workspace.PortfolioStorePath).GetGoalMembershipAsync(created).GetAwaiter().GetResult();
                if (membership is null)
                    return (null, group, false, $"Assign canonical repair {created} to baseline-maintenance epic {payload.RequestedEpicId}.", null);
                _store.AcknowledgeRepair(group.Key, created, pass);
                group = _store.ReadGroup(group.Key)!;
            }
            if (!group.SuppliesLandingEvidence || group.RepairGoal is not { } repairId)
                return (null, group, true, $"Rechecking repair intake {requestKey}.", null);
            var id = new GoalId(repairId);
            if (id == dependent.Id)
            {
                _store.RemoveSelfDependency(group.Key, id.Value);
                return (dependent, group, false, $"The canonical repair {id.Value} still reproduces {finding.Identity}.",
                    RepairGoalFault(dependent));
            }
            var repair = FindRepairGoal(id);
            return repair is null
                ? (null, group, false, $"Restore canonical repair {id.Value} for group {group.Key}.", SoloRepairGoalFault.Missing)
                : (repair, group, false, "", RepairGoalFault(repair));
        }
        catch (GoalCreationIntentDeferredException)
        {
            return (null, group, true, $"Waiting to reconcile repair intake {requestKey}.", null);
        }
        catch (InvalidOperationException ex)
        {
            return (null, group, false, $"Resolve repair intake {requestKey}: {ex.Message}", null);
        }
    }

    private Goal? FindRepairGoal(GoalId id)
    {
        if (kernel.Goals.FirstOrDefault(goal => goal.Id == id) is { } repair) return repair;
        var snapshot = SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath)
            .LoadGoalAsync(id).GetAwaiter().GetResult();
        return snapshot is null ? null : Goal.FromSnapshot(snapshot);
    }

    private static SoloRepairGoalFault? RepairGoalFault(Goal? goal) => goal switch
    {
        null => SoloRepairGoalFault.Missing,
        { Status: GoalStatus.Failed or GoalStatus.Cancelled or GoalStatus.Superseded } => SoloRepairGoalFault.Abandoned,
        _ => null
    };

    internal static string? ResolveSoloRepairLanding(OrchestratorWorkspace workspace, GoalId repair, string main)
    {
        var root = workspace.ExecutionDirectory;
        bool IsReachable(string revision) =>
            GitCli.Run(root, "merge-base", "--is-ancestor", revision, main) is { Succeeded: true, DrainTimedOut: false };

        var repository = SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath);
        var promotion = repository.ReadPromotionFactAsync(repair).GetAwaiter().GetResult();
        if (promotion is not null && IsReachable(promotion.PromotedMainRevision))
            return promotion.PromotedMainRevision;

        var journal = GoalOperationJournal.Read(root, repair);
        foreach (var intent in GoalOperationJournal.ReadLandingIntents(journal, repair, GoalWorktreeLayout.BranchName(repair)))
        {
            if (LandingExecutor.HasAdmittedGoalLandedEvent(workspace, repair, intent.MergeCommitSha) && IsReachable(intent.MergeCommitSha))
                return intent.MergeCommitSha;
        }

        var resolver = GoalIntegrationEvidenceResolver.Build(root, workspace.IntegrationBranch, main);
        return resolver.TryResolve(repair, out var evidence) ? evidence!.IntegrateSha : null;
    }

    private static bool ProvesBaselinePassAtMain(SoloRepairCheckReceipt result, SoloRepairFinding finding)
    {
        // An absent baseline selector can leave the candidate artifacts in both arms.
        if (result.CandidateArtifacts is not { Count: > 0 } candidate || result.Artifacts.Count == 0 ||
            result.Artifacts.Intersect(candidate).Any()) return false;

        var matches = 0;
        foreach (var artifact in result.Artifacts)
        {
            var run = AcceptanceTrxFailureReader.ReadClassOutcomes(artifact.Path);
            if (run.Status != AcceptanceTrxReadStatus.Readable) return false;
            foreach (var row in run.Rows)
            {
                if (row.Outcome != "Passed") return false;
                if (row.TestName == finding.Identity) matches++;
            }
        }
        return matches == 1;
    }

    private SoloRepairCheckReceipt RunSoloRepairCheck(string goalId, string key, SoloRepairFinding finding, string checkoutSha,
        string baselineSha, Dictionary<string, SoloRepairCheckRequest> pending, bool runBaseline, bool allowCandidatePass = false,
        Goal? gateGoal = null)
    {
        var proofIdentity = SoloBaselineRepairStore.FocusedProofIdentity(key, finding, checkoutSha, baselineSha,
            runBaseline, allowCandidatePass);
        if (SoloRepairCheckRunner.ReadCompletedCheck(workspace, _store, key, proofIdentity, goalId) is { } prior) return prior;
        if (finding.Request is null)
            return new("unresolved", "An exact focused verifier execution is required.", []);
        var request = new SoloRepairCheckRequest(key, finding, checkoutSha, baselineSha, runBaseline,
            allowCandidatePass, proofIdentity, GoalId: goalId)
        {
            LinkedBaseline = runBaseline && gateGoal is not null
                ? SoloAcceptanceFailureReceiptReader.FindLinkedGateBaseline(gateGoal, finding, checkoutSha, baselineSha, allowCandidatePass)
                : null
        };
        if (checkAttempts is null)
            return SoloRepairCheckRunner.Run(workspace, _store, verifier, acquireStableSlot, request);

        var deadline = SoloBaselineRepairTransitions.Apply(_store, new SoloRepairCheckEvent.Deadline(key), TimeProvider.System);
        if (deadline.IsTerminal)
            return SoloRepairCheckRunner.ReadCompletedCheck(workspace, _store, key, proofIdentity, goalId)
                ?? throw new InvalidOperationException($"Missing terminal Solo repair check {key}.");

        pending.TryAdd(key, request);
        return new("pending", key, []);
    }

    internal int CountLiveCheckAttempts() => checkAttempts?.CountLiveAttempts() ?? 0;

    internal bool HasLiveRechecks(Goal goal)
    {
        if (checkAttempts is null || readCurrentRevisions(goal) is not
            { BranchRevision: { } candidate, MainRevision: { } main }) return false;

        var findings = SoloRepairFindings(_store, goal, candidate, main, readRecheckScope ?? ReadRecheckScope,
            reuseEvaluation: false);
        var requests = new HashSet<(string Key, string ProofIdentity)>();
        foreach (var finding in findings)
        {
            if (finding.Request is null) continue;
            var runBaseline = !finding.Inherited;
            if (runBaseline && (finding.OperatorAttributionPair is not null &&
                    !SoloRepairOperatorResolutionCarryForward.IsMainMove(finding, candidate, main) ||
                SoloBaselineRepairStore.HasExactReplacement(finding, findings, candidate, main))) continue;
            if (!runBaseline && _store.ReadRepairValidation(finding, main) is not null) continue;

            var (key, allowCandidatePass) = runBaseline
                ? _store.ResolveAttributionRequest(goal.Id.Value, finding, candidate, main)
                : (SoloBaselineRepairStore.ValidationKey(finding, main), false);
            var checkout = runBaseline ? candidate : main;
            requests.Add((key, SoloBaselineRepairStore.FocusedProofIdentity(key, finding, checkout, main, runBaseline, allowCandidatePass)));
        }

        return requests.Count > 0 && checkAttempts.HasLiveAttemptFor(goal.Id, request =>
            requests.Contains((request.Key, request.ProofIdentity)) && _store.ReadVerifiedCheck(request.Key, request.ProofIdentity) is null);
    }

    internal SoloRepairRecheckScope ReadRecheckScope(Goal goal, string candidate, string main)
    {
        return _recheckScopes.Read(goal.Id, candidate, main, () =>
        {
            SoloRepairRecheckScope scope;
            SoloRepairRecheckBaseDiffMemo.SelectionResult? selection = null;
            if (readRecheckScope is null)
            {
                var cleanliness = _candidateCleanliness.ForRevisionPair(goal.Id, candidate, main);
                var baseDiff = _recheckBaseDiff.ForRevisionPair(goal.Id, candidate, main);
                scope = SoloRepairRecheckScopeReader.Read(workspace, goal, candidate, main,
                    readCleanliness: cleanliness.Read, readCandidateHead: cleanliness.ReadHead, readBaseDiff: baseDiff.Read,
                    readSelection: read =>
                    {
                        selection = baseDiff.ReadSelection(() =>
                        {
                            var selectedScope = read();
                            return new(selectedScope, PrepareRecheckScopeRecord(goal.Id, candidate, main, selectedScope,
                                narrowClosureHits: true));
                        });
                        return selection?.Scope;
                    });
            }
            else
            {
                scope = readRecheckScope(goal, candidate, main);
            }
            if (!SoloRepairRecheckScopeReader.IsPendingReason(scope.Reason))
            {
                var batch = selection is null
                    ? PrepareRecheckScopeRecord(goal.Id, candidate, main, scope, narrowClosureHits: readRecheckScope is not null)
                    : selection.RecordBatch;
                AppendRecheckScopeRecord(goal.Id, candidate, main, batch);
            }
            return scope;
        });
    }

    private string? PrepareRecheckScopeRecord(GoalId goal, string candidate, string main, SoloRepairRecheckScope scope,
        bool narrowClosureHits)
    {
        try
        {
            var (active, focusedRetired) = _store.ReadRepairCandidates(goal.Value);
            var eligibility = new SoloRepairFindingRecheckEligibility(scope);
            var selections = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
            var checkout = new Lazy<string?>(() => GoalWorktreeLayout.TryResolve(workspace.ExecutionDirectory, goal));
            var decisions = active.Concat(focusedRetired.Select(item => item.Finding))
                .Select(finding => (Finding: finding, Decision: eligibility.Decide(finding,
                    narrowClosureHits ? SelectClasses : null))).ToArray();
            var pairLine = JsonSerializer.Serialize(new
            {
                record = "pair",
                goalId = goal.Value,
                candidate,
                mainRevision = main,
                reason = scope.Reason,
                changedPathCount = scope.ChangedPaths.Count,
                findingCount = decisions.Length,
                affectedFindingCount = decisions.Count(item => item.Decision.Affected)
            });
            var findingLines = decisions.Select(item => JsonSerializer.Serialize(new
            {
                record = "finding",
                goalId = goal.Value,
                findingKey = item.Finding.Key,
                findingIdentity = item.Finding.Identity,
                candidate,
                mainRevision = main,
                outcome = item.Decision.Affected ? "affected" : "suppressed",
                reason = item.Decision.Reason,
                changedPath = item.Decision.ChangedPath,
                changedPaths = item.Decision.ChangedPaths,
                detail = item.Decision.Detail
            }));
            return string.Join(Environment.NewLine, findingLines.Prepend(pairLine)) + Environment.NewLine;

            IReadOnlySet<string> SelectClasses(IReadOnlyList<string> paths)
            {
                var key = string.Join('\0', paths);
                if (!selections.TryGetValue(key, out var classes))
                    selections[key] = classes = ReadClosureAttributionClasses(checkout.Value, paths, main);
                return classes;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or JsonException)
        {
            Console.Error.WriteLine($"Could not record solo repair re-check scope for {goal.Value} ({candidate} / {main}): {ex.Message}");
            return null;
        }
    }

    private void AppendRecheckScopeRecord(GoalId goal, string candidate, string main, string? batch)
    {
        if (batch is null) return;
        try
        {
            lock (RecheckScopeLogLock)
                File.AppendAllText(Path.Combine(workspace.OrchestratorDirectory, RecheckScopeLogFileName), batch);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not record solo repair re-check scope for {goal.Value} ({candidate} / {main}): {ex.Message}");
        }
    }

    private static IReadOnlySet<string> ReadClosureAttributionClasses(string? checkout, IReadOnlyList<string> paths, string main)
    {
        var classes = new HashSet<string>(StringComparer.Ordinal);
        if (checkout is null) return classes;

        // Attribution only. The already resolved whole-diff selection remains the eligibility decision.
        try
        {
            if (paths.All(path => !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            {
                // The C# selector needs a source seed. File-to-test mappings can still explain the hit.
                var settings = AcceptanceGateEngineSettings.Load(checkout);
                var roots = LaneTestSourceRootResolver.Resolve(checkout);
                var routing = new ImpactReplayChangedSourceRouting(checkout);
                var sources = new ImpactReplayTestSourceIndex(LaneTestSourceRootResolver.SourceFiles(checkout, roots),
                    routing.TestProjects, checkout);
                var mapping = ChangedFileTestClassPathMapper.Read(paths, sources, AcceptanceTestClassSourceScanner.Scan(checkout),
                    ChangedFileTestClassPathMapper.TestProjectDirectories(settings));
                if (mapping.Outcome == ReverseDependencySelectionOutcome.Resolved)
                    classes.UnionWith(mapping.TestClassNames);
                return classes;
            }

            var impact = AcceptanceImpactSelectionReader.ReadLive(checkout, paths, integrationBranch: main);
            if (impact.Selection.Outcome == ReverseDependencySelectionOutcome.Resolved &&
                impact.SupportSelections?.Any(item => item.FullRunTriggered) != true)
            {
                classes.UnionWith(impact.Selection.TestClassNames);
                classes.UnionWith(impact.SupportProjectClasses?.Values.SelectMany(names => names) ?? []);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException)
        {
            // The re-check log still records the scope's proven hit and its input paths.
        }
        return classes;
    }

    private static IEnumerable<SoloRepairFindingRetirement> AffectedFocusedRetirements(
        IReadOnlyList<SoloRepairFindingRetirement> retirements, Lazy<SoloRepairFindingRecheckEligibility?> eligibility) =>
        retirements.Where(retirement => eligibility.Value?.IsAffected(retirement.Finding) != false);

    internal bool HasObligations(Goal goal) => HasObligations(goal, readCurrentRevisions(goal));

    internal bool HasObligations(Goal goal, GateReadyCandidateRevisionPair? current) =>
        SoloRepairHoldEvaluationMemo.For(_store).Read(goal.Id, current?.BranchRevision, current?.MainRevision, evaluation =>
        {
            if (evaluation.Active.Count > 0) return true;
            if (SoloBaselineRepairTransitions.ReadEscalatedRevisionWait(_store, goal.Id.Value) is not null) return true;
            if (evaluation.FocusedRetired.Count == 0 &&
                !SoloBaselineRepairTransitions.HasEscalatedAttribution(_store, goal.Id.Value)) return false;
            if (SoloBaselineRepairTransitions.ReadEscalatedAttribution(_store, goal.Id.Value,
                current?.BranchRevision, current?.MainRevision) is not null) return true;
            if (evaluation.FocusedRetired.Count == 0) return false;
            var scope = current is { BranchRevision: { } candidate, MainRevision: { } main }
                ? ReadRecheckScope(goal, candidate, main) : null;
            return evaluation.AffectedRetirements(scope).Count > 0;
        });

    internal bool HasOperatorOwnedAdmissionHold(Goal goal, string? candidate, string? main) =>
        SoloBaselineRepairTransitions.ReadEscalatedRevisionWait(_store, goal.Id.Value) is not null ||
        SoloBaselineRepairTransitions.ReadEscalatedAttribution(_store, goal.Id.Value, candidate, main) is not null;

    internal bool TryDeclineAdmission(Goal goal, string? candidate, string? main, out string? reason)
    {
        if (HasOperatorOwnedAdmissionHold(goal, candidate, main))
        {
            reason = SoloHoldReasons.RepairEvidenceRequired;
            return true;
        }

        var requested = new GateReadyCandidateRevisionPair(candidate, main);
        RetireSuperseded(goal, _store.ReadRepairCandidates(goal.Id.Value).Active, requested, readCurrentRevisions);
        var ready = _store.IsEvidenceCurrent(goal.Id.Value,
            SoloRepairFindings(_store, goal, candidate, main, ReadRecheckScope,
                includePendingOperatorMoves: readCurrentRevisions(goal) == requested), candidate, main);
        reason = ready ? null : SoloHoldReasons.RepairPending;
        return !ready;
    }

    internal GateReadyCandidateRevisionPair? ReadCurrentPassedRetainedFindingPair(Goal goal, Func<Goal, string?> readAdmissionMain)
    {
        var (retained, focusedRetired) = _store.ReadRepairCandidates(goal.Id.Value);
        if (retained.Count == 0 && focusedRetired.Count == 0) return null;

        if (readCurrentRevisions(goal)?.BranchRevision is not { } candidate || readAdmissionMain(goal) is not { } main) return null;
        var findings = SoloRepairFindings(_store, goal, candidate, main, ReadRecheckScope);
        return findings.Count > 0 && _store.IsEvidenceCurrent(goal.Id.Value, findings, candidate, main) &&
            SoloBaselineRepairTransitions.ReadEscalatedRevisionWait(_store, goal.Id.Value) is null
            ? new(candidate, main) : null;
    }

    private (IReadOnlyList<SoloRepairFinding> Findings, string? ScopeReason) ReadFindingsWithScopeReason(
        Goal goal, string? candidate, string? main)
    {
        SoloRepairRecheckScope? scope = null;
        var findings = SoloRepairFindings(_store, goal, candidate, main,
            (owner, branch, integration) => scope = ReadRecheckScope(owner, branch, integration));
        return (findings, scope?.Reason);
    }

    internal ConductorAdvanceResult? HoldIfUnprepared(Goal goal, string prefix, ConductorAutonomyPolicy policy) =>
        PendingWaits.Observe(goal.Id, HoldIfUnpreparedCore(goal, prefix, policy));

    private ConductorAdvanceResult? HoldIfUnpreparedCore(Goal goal, string prefix, ConductorAutonomyPolicy policy)
    {
        var current = readCurrentRevisions(goal);
        if (SoloBaselineRepairTransitions.ReadEscalatedRevisionWait(_store, goal.Id.Value) is { } escalatedMissing)
            return HoldForEscalatedRevisionWait(goal, prefix, policy, escalatedMissing);

        if (!HasObligations(goal, current) && _store.ReadFindings(goal.Id.Value, introduced: true).Count == 0) return null;
        if (ResolveEscalatedAttribution(goal, prefix, policy, current?.BranchRevision, current?.MainRevision) is { } attributionHold)
            return attributionHold;
        var (findings, scopeReason) = ReadFindingsWithScopeReason(goal, current?.BranchRevision, current?.MainRevision);
        return _store.IsEvidenceCurrent(goal.Id.Value, findings, current?.BranchRevision, current?.MainRevision)
            ? null
            : SoloRepairHold(goal, prefix, policy, SoloHoldReasons.RepairPending,
                "Revalidating the prepared candidate's baseline.", scopeReason, revisions: current);
    }

    internal ConductorAdvanceResult? ObserveAcceptedPair(Goal goal, string prefix, ConductorAutonomyPolicy policy,
        AcceptanceVerificationSummary acceptance) =>
        PendingWaits.Observe(goal.Id, ObserveAcceptedPairCore(goal, prefix, policy, acceptance));

    private ConductorAdvanceResult? ObserveAcceptedPairCore(Goal goal, string prefix, ConductorAutonomyPolicy policy,
        AcceptanceVerificationSummary acceptance)
    {
        if (!acceptance.Passed || acceptance.RequiredUnmetCriteria.Count > 0) return null;
        if (SoloBaselineRepairTransitions.ReadEscalatedRevisionWait(_store, goal.Id.Value) is { } escalatedMissing)
            return HoldForEscalatedRevisionWait(goal, prefix, policy, escalatedMissing);
        if (ResolveEscalatedAttribution(goal, prefix, policy, acceptance.BranchHeadSha, acceptance.MainHeadSha) is { } attributionHold)
            return attributionHold;

        var (findings, scopeReason) = ReadFindingsWithScopeReason(goal, acceptance.BranchHeadSha, acceptance.MainHeadSha);
        if (findings.Count == 0)
        {
            PendingWaits.Resolve(goal.Id);
            return null;
        }
        var current = acceptance.BranchHeadSha is not null && acceptance.MainHeadSha is not null
            ? readCurrentRevisions(goal) : null;
        if (acceptance.BranchHeadSha is not { } candidate || acceptance.MainHeadSha is not { } main ||
            current is null || current.BranchRevision != candidate ||
            current.MainRevision != main || !_store.IsEvidenceCurrent(goal.Id.Value, findings, candidate, main))
            return SoloRepairHold(goal, prefix, policy, SoloHoldReasons.RepairPending,
                "The completed acceptance does not cover the current candidate and validated baseline pair.", revisions: current);
        var acknowledgment = SoloBaselineRepairTransitions.Apply(_store, new SoloRepairCheckEvent.AcknowledgeEffect(
            SoloBaselineRepairStore.NormalGateKey(goal.Id.Value, candidate, main), acceptance.AttemptId ?? "inline-gate"),
            TimeProvider.System);
        if (acknowledgment.Kind == SoloRepairCheckTransitionKind.Rejected)
            return SoloRepairHold(goal, prefix, policy, SoloHoldReasons.RepairPending,
                $"Normal acceptance acknowledgment rejected: {acknowledgment.Rejection}.", scopeReason, revisions: current);

        PendingWaits.Resolve(goal.Id);
        return null;
    }

    internal static (bool Acknowledged, string? RecoverableAttempt, string? Blocker) ReadNormalGate(
        string root, SoloBaselineRepairStore store, Goal goal, GateReadyCandidateRevisionPair pair)
    {
        if (pair is not { BranchRevision: { } candidate, MainRevision: { } main }) return default;
        if (!GitRevisionReader.IsBranchObjectId(candidate) || !GitRevisionReader.IsBranchObjectId(main)) return default;

        GoalOperationJournalSummary journal;
        try
        {
            journal = GoalOperationJournal.ReadStrict(root, goal.Id);
        }
        catch (Exception error) when (error is FormatException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return (false, null, $"Cannot read normal acceptance evidence for goal {goal.Id.Value}. {error.Message} " +
                "Restore a readable goal operation journal before retrying acceptance");
        }

        // The strict reader keeps entries in chronological order, with file order breaking ties.
        var latest = journal.Entries.LastOrDefault(entry =>
            (!string.IsNullOrWhiteSpace(entry.AcceptanceOutcome) ||
             (entry.Status != GoalOperationStatus.Begin &&
              (IsCliAcceptance(entry) || IsConductorAcceptance(entry)))) &&
            entry.CouldMatchCandidate(candidate, main));
        if (latest is null) return default;
        if (!latest.HasCandidatePair)
            return (false, null, $"Normal acceptance outcome '{latest.IdempotencyKey}' has an incomplete revision pair " +
                $"in '{journal.Path}'. Restore its recorded candidate and integration revisions before retrying acceptance");
        if (latest.Status != GoalOperationStatus.Completed || latest.GoalId != goal.Id ||
            !latest.HasCandidate(candidate, main)) return default;

        if (!IsPassingNormalAcceptance(latest)) return default;

        var acknowledged = store.ReadCheck(SoloBaselineRepairStore.NormalGateKey(goal.Id.Value, candidate, main))?.Outcome == "passed";
        return (acknowledged, IsCliAcceptance(latest) ? latest.IdempotencyKey : null, null);
    }

    internal static bool IsPassingNormalAcceptance(GoalOperationJournalEntry entry) =>
        entry.Status == GoalOperationStatus.Completed && (IsCliAcceptance(entry)
            ? entry.RequiredChecksValidated && GoalOperationJournalGatePassedOutcome.Matches(entry)
            : IsConductorAcceptance(entry) && entry.AcceptanceOutcome == "passed");

    internal static bool IsNormalAcceptance(GoalOperationJournalEntry entry) =>
        IsCliAcceptance(entry) || IsConductorAcceptance(entry);

    private static bool IsCliAcceptance(GoalOperationJournalEntry entry) =>
        string.Equals(entry.Operation, "acceptance", StringComparison.OrdinalIgnoreCase);

    private static bool IsConductorAcceptance(GoalOperationJournalEntry entry) =>
        string.Equals(entry.Operation, "conductor:acceptance", StringComparison.OrdinalIgnoreCase);

    private ConductorAdvanceResult HoldForEscalatedRevisionWait(Goal goal, string prefix, ConductorAutonomyPolicy policy,
        SoloRepairMissingRevisions missing)
    {
        var revisions = missing switch
        {
            SoloRepairMissingRevisions.Candidate => "candidate revision",
            SoloRepairMissingRevisions.Integration => "integration revision",
            SoloRepairMissingRevisions.Candidate | SoloRepairMissingRevisions.Integration => "candidate and integration revisions",
            _ => throw new InvalidOperationException($"Unexpected missing revisions on an escalated wait: {missing}.")
        };
        var state = GoalLifecycle.ResolveState(goal, getFacts(goal));
        PublishSoloRepairEscalation(goal, state,
            $"Solo baseline repair revision wait escalated after {SoloBaselineRepairTransitions.RevisionWaitTickLimit} owning ticks. " +
            $"Required revision evidence still missing at escalation ({revisions}).",
            SoloBaselineRepairStore.Key("revision-wait", goal.Id.Value));
        var hold = CreateSoloRepairHold(state, SoloHoldReasons.RepairEvidenceRequired, CurrentRevisionsRequired);
        return new(goal.Id.Value, prefix, policy.Name, hold);
    }

    private ConductorAdvanceResult SoloRepairHold(Goal goal, string prefix, ConductorAutonomyPolicy policy, string reason,
        string detail, string? scopeReason = null, string? findingKey = null, DateTimeOffset? attributionDeadline = null,
        GateReadyCandidateRevisionPair? revisions = null)
    {
        var hold = CreateSoloRepairHold(GoalLifecycle.ResolveState(goal, getFacts(goal)), reason, detail, scopeReason,
            identity: findingKey is null ? null : FindingEscalationIdentity(findingKey), attributionDeadline: attributionDeadline,
            pendingDeadline: reason == SoloHoldReasons.RepairPending && attributionDeadline is null
                ? PendingWaits.Deadline(goal.Id, revisions) : null);
        if (hold.Owner == ConductorHoldOwner.Operator)
            PublishSoloRepairEscalation(goal, hold.State, hold.Reason, hold.StableIdentity!, findingKey);
        return new(goal.Id.Value, prefix, policy.Name, hold);
    }

    // Drivers without a coordinator and callers with only a stable identity use the process lifetime.
    private static readonly PendingRepairWaits StandaloneWaits = new(TimeProvider.System);

    internal static ConductorAdvanceOutcome.Held MissingReceiptHold(GoalId goal, GateReadyCandidateRevisionPair revisions,
        SoloBaselineRepairCoordinator? coordinator) =>
        CreateSoloRepairHold(GoalLifecycleState.Verified, SoloHoldReasons.RepairPending,
            "The required solo evidence receipt is missing. Focused attribution is pending.",
            pendingDeadline: (coordinator?.PendingWaits ?? StandaloneWaits).Deadline(goal, revisions));

    internal static bool IsFocusedAttributionWait(ConductorAdvanceOutcome.Held hold) =>
        hold.Decision?.Facts.Contains(new PolicyDecisionFact("attributionWait", "focused")) == true;

    internal static ConductorAdvanceOutcome.Held CreateSoloRepairHold(GoalLifecycleState state, string reason, string detail,
        string? scopeReason = null, bool escalatedAttribution = false, string? identity = null,
        DateTimeOffset? attributionDeadline = null, DateTimeOffset? pendingDeadline = null)
    {
        var next = SoloHoldNextAction.For(reason, escalatedAttribution, focusedAttribution: attributionDeadline.HasValue);
        var message = $"{reason}. {detail} {next.NextAction}";
        identity ??= SoloBaselineRepairStore.Key(reason, detail);
        var facts = new List<PolicyDecisionFact>
        {
            new("holdIdentity", identity), new("owner", next.Owner), new("nextAction", next.NextAction)
        };
        if (scopeReason is not null)
            facts.Add(new("recheckScope", scopeReason));
        if (attributionDeadline.HasValue)
            facts.Add(new("attributionWait", "focused"));
        if (reason == SoloHoldReasons.RepairPending && attributionDeadline is null)
            pendingDeadline ??= StandaloneWaits.Deadline(new GoalId(identity), null);
        if ((attributionDeadline ?? pendingDeadline) is { } deadline)
            facts.Add(new("deadline", deadline.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
        return new ConductorAdvanceOutcome.Held(state, message, StableIdentity: identity)
        {
            Owner = reason switch
            {
                SoloHoldReasons.RepairEvidenceRequired => ConductorHoldOwner.Operator,
                SoloHoldReasons.RepairPending => ConductorHoldOwner.BackgroundAttempt,
                _ => ConductorHoldOwner.None
            },
            Decision = new("solo-baseline-repair", "Hold", 1, reason, detail, facts)
        };
    }

    private void PublishSoloRepairEscalation(Goal goal, GoalLifecycleState state, string message, string identity,
        string? findingKey = null, string[]? attributionFindingKeys = null)
    {
        var key = SoloBaselineRepairStore.Key("escalation", goal.Id.Value, identity);
        if (attributionFindingKeys is null && _store.ReadCheck(key) is not null) return;
        using var ownership = new Mutex(false, "mcg-solo-repair-" + SoloBaselineRepairStore.Key(workspace.SqliteStatePath, key));
        try
        {
            if (!ownership.WaitOne(0)) return;
        }
        catch (AbandonedMutexException) { }
        try
        {
            if (attributionFindingKeys is not null)
            {
                PublishAttributionEscalation(goal, state, message, key, attributionFindingKeys);
                return;
            }
            if (_store.ReadCheck(key) is not null) return;
            var legacyAcknowledgment = findingKey is null ? null : ReadLegacyEscalationAcknowledgment(goal.Id.Value, findingKey)?.Receipt;
            if (legacyAcknowledgment is null && !writeEscalation(goal, state, message, key).Delivered) return;

            var acknowledgment = SoloBaselineRepairTransitions.Apply(_store,
                new SoloRepairCheckEvent.AcknowledgeEffect(key, legacyAcknowledgment?.Detail ?? message), TimeProvider.System);
            if (acknowledgment.Kind == SoloRepairCheckTransitionKind.Rejected)
                throw new InvalidOperationException($"Solo repair escalation {key} acknowledgment rejected: {acknowledgment.Rejection}.");
        }
        finally { ownership.ReleaseMutex(); }
    }

    private void PublishAttributionEscalation(Goal goal, GoalLifecycleState state, string message, string deliveryKey,
        string[] findingKeys)
    {
        var findingSet = SoloBaselineRepairStore.Key(findingKeys);
        var checkpoint = SoloBaselineRepairTransitions.ReadAttributionEscalationCheckpoint(_store, deliveryKey);
        var messageKey = SoloBaselineRepairStore.Key(message);
        if (checkpoint is not null && checkpoint.FindingSet == findingSet)
        {
            if (checkpoint.MessageKey != messageKey && OperatorInbox.RefreshLandingEscalationReason(workspace, goal.Id,
                $"{SoloHoldReasons.RepairEvidenceRequired}. {AttributionEscalationHeading}", message))
                SoloBaselineRepairTransitions.RecordAttributionEscalationDelivery(_store, deliveryKey, message,
                    checkpoint with { MessageKey = messageKey });
            return;
        }

        var legacyAcknowledgment = checkpoint is null && _store.ReadCheck(deliveryKey) is null
            ? ReadPreviousAttributionDeliveries(goal.Id.Value, findingKeys) : null;
        // Use the historical delivery ID when refreshing a record that was already escalated before aggregation.
        var previousDeliveryKey = legacyAcknowledgment?.Key ?? checkpoint?.PreviousDeliveryKey;
        if (legacyAcknowledgment is null &&
            !writeEscalation(goal, state, message, previousDeliveryKey ?? deliveryKey).Delivered) return;

        SoloBaselineRepairTransitions.RecordAttributionEscalationDelivery(_store, deliveryKey,
            legacyAcknowledgment?.Receipt.Detail ?? message, new(findingSet, previousDeliveryKey, messageKey));
    }

    private (string Key, SoloRepairCheckReceipt Receipt)? ReadPreviousAttributionDeliveries(string goalId, string[] findingKeys)
    {
        (string Key, SoloRepairCheckReceipt Receipt)? first = null;
        foreach (var findingKey in findingKeys)
        {
            var previousKey = SoloBaselineRepairStore.Key("escalation", goalId, FindingEscalationIdentity(findingKey));
            var acknowledgment = _store.ReadCheck(previousKey) is { Outcome: "passed", Proof: null } previous
                ? (previousKey, previous) : ReadLegacyEscalationAcknowledgment(goalId, findingKey);
            if (acknowledgment is null) return null;
            first ??= acknowledgment;
        }
        return first;
    }

    private (string Key, SoloRepairCheckReceipt Receipt)? ReadLegacyEscalationAcknowledgment(string goalId, string findingKey)
    {
        // Earlier versions keyed delivery by disposition text. Reuse the receipt when that text identifies this finding.
        foreach (var detail in SoloBaselineRepairTransitions.ReadUnsharedAttributionEscalationDetails(_store, goalId, findingKey))
        {
            var identity = SoloBaselineRepairStore.Key(SoloHoldReasons.RepairEvidenceRequired, detail);
            var key = SoloBaselineRepairStore.Key("escalation", goalId, identity);
            if (_store.ReadCheck(key) is { Outcome: "passed", Proof: null } acknowledgment) return (key, acknowledgment);
        }
        return null;
    }

    internal GateReadyCandidateRevisionPair? ReadCurrentRevisionObservation(Goal goal)
    {
        // The revision wait records which refs could be read, even when it cannot proceed.
        var (branch, main) = SoloRepairInProcessRevisionReader.ReadGoalRevisions(
            workspace.ExecutionDirectory, workspace.IntegrationBranch, goal.Id);
        return branch is null && main is null ? null : new(branch, main);
    }

    internal SoloRepairOwningPass OwningPass { get; } = new();
}

internal static class SoloRepairTickObservation
{
    internal static bool IsSoloRepairState(GoalLifecycleState state) =>
        state is GoalLifecycleState.AcceptanceFailed or GoalLifecycleState.Verified or GoalLifecycleState.Verifying;

    internal static ConductorAdvanceResult? EnvironmentEntryHold(this ConductorDriver driver, Goal goal,
        ConductorAutonomyPolicy policy, GoalLifecycleState state) =>
        goal.CurrentHold?.State == EnvironmentHold.State
            ? driver.EnvironmentGate?.Check(goal, policy, state, state is GoalLifecycleState.Verifying or GoalLifecycleState.Verified)
            : null;

    internal static ConductorAdvanceResult? PlannerEntryHold(this ConductorDriver driver, Goal goal, GoalLifecycleState state, ConductorAutonomyPolicy policy)
    {
        var hold = driver.PlannerReadiness.GetHold(goal, state);
        if (hold is null) return null;
        var reason = hold.AmendmentRevisionPending is not null
            ? PlannerBriefAmendmentRevisionPendingHold.State
            : PlannerOperatorEvidenceConsistencyHold.State;
        return new(goal.Id.Value, goal.Id.Value[..8], policy.Name, hold with
        {
            Decision = hold.Decision ?? new("planner-readiness", "Hold", 1, reason, hold.Reason,
                [new PolicyDecisionFact("identity", hold.StableIdentity ?? goal.Id.Value)])
        });
    }

    private static bool CanPrepareDueRepair(this ConductorDriver driver, Goal goal, ConductorAutonomyPolicy policy,
        GoalLifecycleState state) =>
        driver.DispatchEntryHold(goal, state, policy) is null &&
        driver.PlannerEntryHold(goal, state, policy) is null && driver.EnvironmentEntryHold(goal, policy, state) is null;

    internal static IReadOnlyDictionary<GoalId, ConductorHoldOwner> ObserveDueSoloRepairWaits(
        this ConductorDriver driver, ConductorAutonomyPolicy? policy = null,
        bool acceptanceWidthFull = false, IReadOnlySet<GoalId>? eligibleGoalIds = null)
    {
        if (driver._soloBaselineRepair is { } repair && repair.OwningPass.ForTick(true, driver._conductorTick) is { } pass)
        {
            try
            {
                // A complete-pair lookup loses the surviving ref when only one revision is missing.
                return repair.ObserveDue(pass, policy, acceptanceWidthFull,
                    driver.CohortAttributionRevisionReader ?? repair.ReadCurrentRevisionObservation, driver.CanPrepareDueRepair,
                    eligibleGoalIds);
            }
            catch (Exception error) when (error is IOException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
            {
                ConductorBatchLoop.EmitProgress($"Solo repair wait enumeration failed: {error.Message}");
            }
        }
        return new Dictionary<GoalId, ConductorHoldOwner>();
    }
}

internal sealed class SoloRepairOwningPass
{
    private readonly object _sync = new();
    private (int Tick, Guid Identity)? _current;

    internal Guid? ForTick(bool inConductorTick, int tick)
    {
        if (!inConductorTick) return null;
        lock (_sync)
        {
            // Acceptance reconciliation and the goal walk both begin the same tick.
            if (_current is { } current && current.Tick == tick) return current.Identity;

            var identity = Guid.NewGuid();
            _current = (tick, identity);
            return identity;
        }
    }
}

internal static class SoloRepairGateAcknowledgment
{
    internal static bool TryRecord(SoloBaselineRepairStore store, string key, string detail, TextWriter errors)
    {
        var acknowledgment = SoloBaselineRepairTransitions.Apply(store,
            new SoloRepairCheckEvent.AcknowledgeEffect(key, detail), TimeProvider.System);
        if (acknowledgment.Kind != SoloRepairCheckTransitionKind.Rejected) return true;

        errors.WriteLine($"Normal acceptance acknowledgment rejected: {acknowledgment.Rejection}.");
        return false;
    }
}
