using System.Diagnostics;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.MergeTrainUnattributedFailureSuppression;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorDriver
{
    private const int MergeTrainStableSlotRoundCount = 3;

    internal MergeTrainPrefixBisection.Runner? MergeTrainBisectionRunner { get; set; }
    internal MergeTrainFocusedRecheckRunner.Runner? MergeTrainRecheckRunner { get; set; }
    internal MergeTrainMemberRecheckRunner.Runner? MergeTrainMemberRunner { get; set; }
    internal MergeTrainFocusedRecheckDecision.DependencySelector MergeTrainRecheckDependencySelector { get; set; } = RepositoryRecheckTestSelection.Read;
    internal Action? BeforeMergeTrainBranchRevalidationForTests { get; set; }

    internal MergeTrainPrefixBisection.Runner CreateMergeTrainBisectionRunner(GoalId goalId) =>
        MergeTrainPrefixRunner.Create(_cohortWorkspace!, _cohortAcceptanceVerifier!, _cohortCleanupHooks, goalId,
            (identity, treeReference, token) => CohortPartitionStableSlotLeaseSource is { } source ? source(identity, token) :
                _parallelAcceptanceAttemptCoordinator.AcquireCohortStableSlotLease(identity, token, treeReference: treeReference));

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ConductorAcceptanceCohortGateFault>
        _trainGateFaults = new(StringComparer.Ordinal);

    internal void SetCohortGateBackgroundStartForTests(Action<Action> start)
    {
        ArgumentNullException.ThrowIfNull(start);
        _startCohortGateBackground = start;
    }

    internal bool MergeTrainsFeatureEnabled { get; init; } = true;

    internal bool MergeTrainsEnabled =>
        MergeTrainsFeatureEnabled &&
        GroupedAcceptanceAdmission.IsEnabled(_cohortWorkspace, _runMergeTrainOverride is not null,
            _cohortKernel is not null && _cohortWorkspace is not null &&
            _cohortAcceptanceVerifier is not null && _mergeTrainAcceptanceStore is not null);

    internal IReadOnlySet<GoalId> ReconcileAttributedTrainFailures(ConductorAutonomyPolicy policy, ISet<GoalId>? checkpointGoalIds = null) =>
        MergeTrainAttributedFailureReconciliation.Reconcile(_cohortWorkspace, _cohortKernel, _mergeTrainAcceptanceStore,
            goal => ProjectGateReadyCandidate(goal, policy), _recordAcceptanceFailure, checkpointGoalIds);

    internal ConductorMergeTrainRunResult RunMergeTrain(
        ConductorMergeTrainSelection selection,
        IReadOnlyList<Goal> orderedGoals,
        ConductorAutonomyPolicy policy,
        CancellationToken cancellationToken = default,
        Action? onGateAdmitted = null,
        bool runGateInBackground = false,
        bool gateOnly = false,
        bool landFromReceiptOnly = false,
        string? expectedGateIdentity = null,
        string? outerAttemptId = null,
        Func<string, IDisposable?>? enterToolPreflight = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(orderedGoals);
        if (EnvironmentGate?.CheckMany(orderedGoals.Where(goal => selection.Members.Any(member => member.GoalId == goal.Id)), policy) is { } environmentHolds)
            return new(null, environmentHolds, [], "Environment hold prevents merge train gate start.");
        if (_runMergeTrainOverride is not null)
            return _runMergeTrainOverride(selection, orderedGoals, policy);
        if (_cohortKernel is null || _cohortWorkspace is null ||
            _cohortAcceptanceVerifier is null || _mergeTrainAcceptanceStore is null)
            throw new InvalidOperationException("Production merge train dependencies are unavailable.");
        var goalsById = orderedGoals.ToDictionary(goal => goal.Id);
        foreach (var member in selection.Members)
            if (!goalsById.ContainsKey(member.GoalId))
                throw new InvalidOperationException($"Selected merge train goal {member.GoalId.Value} is not in the current Ready batch.");
        var originalBindings = selection.BindMembers(id => goalsById[id].AuthoritativeBrief.Version);
        var gateStarted = false;
        var attemptId = $"merge-train-attempt-{Guid.NewGuid():N}";
        var allEjections = new List<MergeTrainEjection>();
        MergeTrainReceipt? lastRecordedReceipt = null;
        var selectedGoalIds = selection.Members.Select(member => member.GoalId.Value).ToHashSet(StringComparer.Ordinal);
        var trainKey = TrainGateRunIdentity(selectedGoalIds);
        if (runGateInBackground)
        {
            if (_groupedGateAttempts is null &&
                TryGetActiveCohortGateRun(selectedGoalIds, out var activeRun))
            {
                // The overlapping run may be a pair gate. This train has yet to be materialized.
                return InFlight(activeRun!, "");
            }
            SweepCompletedCohortGateRuns();
            if (_trainGateFaults.TryRemove(trainKey, out var fault))
            {
                return new ConductorMergeTrainRunResult(
                    null,
                    new Dictionary<string, ConductorAdvanceResult>(StringComparer.Ordinal),
                    [],
                    $"gate infrastructure failure: {fault.FaultType}: {GroupedGateDetail.Bound(fault.Message)}");
            }
        }
        IReadOnlyList<MergeTrainMemberBinding> composition = originalBindings;
        var admitted = false;
        MergeTrainMemberBinding? redDropped = null;
        MergeTrainReceipt? redReceipt = null;
        IReadOnlyList<string> redSubjects = [];
        var redAttributionSource = "ownership";
        Action? completeAttributedFailure = null;
        MergeTrainFocusedRecheckDecision? pendingRecheck = null;
        for (var attempt = 0; attempt <= 1; attempt++)
        {
            MergeTrainWorkspace workspace;
            try
            {
                workspace = GoalWorktrees.CreateMergeTrainWorkspace(
                    _cohortWorkspace.ExecutionDirectory,
                    selection.Members[0].MainRevision,
                    composition, _integrationBranch,
                    _cohortCleanupHooks);
            }
            catch (InvalidOperationException ex)
            {
                var reason = ex.Message.Contains("stale", StringComparison.OrdinalIgnoreCase)
                    ? MergeTrainEjectionReason.StaleBinding
                    : MergeTrainEjectionReason.MaterializationFailure;
                var ejections = composition.Select(member => new MergeTrainEjection(
                    member.GoalId,
                    reason,
                    [],
                    GroupedGateDetail.Bound(ex.Message))).ToArray();
                allEjections.AddRange(ejections);
                _mergeTrainAcceptanceStore.RecordEjections(attemptId, ejections);
                return Fallback($"materialization fallback: {reason}: {GroupedGateDetail.Bound(ex.Message)}");
            }

            using var workspaceScope = workspace;
            allEjections.AddRange(workspace.Ejections);
            _mergeTrainAcceptanceStore.RecordEjections(attemptId, workspace.Ejections);
            if (workspace.Members.Count < ConductorMergeTrainSelector.MinimumCompositionMembers)
            {
                return Fallback("materialization left fewer than two compatible members");
            }

            var members = workspace.Members;
            var composed = selection.Members.Where(member => members.Any(bound => bound.GoalId == member.GoalId)).ToArray();
            var changedFiles = members.SelectMany(member => member.LandingPaths)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            string manifest;
            try
            {
                manifest = _cohortAcceptanceVerifier.ComputeEffectivePlanIdentity(workspace.Path, changedFiles);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException || MergeTrainPlanValidationContainment.IsDeterministic(ex))
            {
                return Fallback(MergeTrainPlanValidationContainment.IsDeterministic(ex) ? MergeTrainPlanValidationContainment.Contain(ex, workspace.Path, members, id => GetCurrentGoal(goalsById[id]), selection.Members[0].MainRevision, _recordAcceptanceFailure, _cohortKernel.RouteRecordedAcceptanceFailure) : $"manifest fallback: {ex.GetType().Name}: {GroupedGateDetail.Bound(ex.Message)}");
            }
            var identity = MergeTrainIdentity.Create(
                members,
                selection.Members[0].MainRevision,
                workspace.TreeRevision,
                manifest);
            if (gateOnly && attempt == 0 && expectedGateIdentity is not null &&
                identity.Value != expectedGateIdentity)
                throw new InvalidOperationException("Grouped train gate identity changed before child execution.");
            var receipt = _mergeTrainAcceptanceStore.TryReadReceipt(identity.Value);
            if (runGateInBackground && _groupedGateAttempts is not null)
            {
                var recovered = RecoverGroupedGateAttempt("train", composed,
                    selection.Members[0].MainRevision, workspace.TreeRevision,
                    trainKey, receipt is not null || _mergeTrainAcceptanceStore.TryReadInvalidation(identity.Value) is not null);
                if (recovered.Running is not null)
                {
                    var inFlight = Started(InFlight(recovered.Running, identity.Value));
                    return receipt is null ? inFlight : inFlight with { Receipt = receipt, MemberResults =
                        new Dictionary<string, ConductorAdvanceResult>(StringComparer.Ordinal), RecordedReceipt = receipt };
                }
                if (recovered.DeadWithoutReceipt)
                    receipt = SaveInfrastructureReceipt(_mergeTrainAcceptanceStore, identity, _utcNow(), 0, "infrastructure:grouped-gate-owner-dead", null);
            }
            if (receipt is null && landFromReceiptOnly)
            {
                return Fallback("outcome=replay-miss receipt=none");
            }
            receipt ??= RunMergeTrainSourceSizePreflight(workspace.Path, identity, _mergeTrainAcceptanceStore);
            using var toolResolution = new GroupedGateToolResolutionScope(enterToolPreflight);
            if (receipt is null)
            {
                if (runGateInBackground)
                {
                    if (_groupedGateAttempts is not null)
                    {
                        if (ConductorRefusedGroupedIdentityGuard.IsRefused(_groupedGateAttempts.ReadAll(), "train",
                            composed, selection.Members[0].MainRevision, workspace.TreeRevision, identity.Value))
                            return Fallback($"outcome=identity-refused identity={identity.Value}");
                        var ownedRun = StartGroupedGateAttempt("train", composed,
                            selection.Members[0].MainRevision, workspace.TreeRevision,
                            manifest, identity.Value, trainKey, policy);
                        onGateAdmitted?.Invoke();
                        return Started(InFlight(ownedRun, identity.Value));
                    }
                    var run = new CohortGateRun(
                        _utcNow(), selectedGoalIds, $"train:{identity.Value}",
                        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                    if (!TryRegisterCohortGateRun(trainKey, run, out var blockingRun))
                        return InFlight(blockingRun!, identity.Value);

                    _startCohortGateBackground(() =>
                    {
                        try
                        {
                            // The gate-only replay owns its workspace and writes receipts, including the
                            // bounded RED bisection. A later tick replays those receipts and lands.
                            _ = RunMergeTrain(selection, orderedGoals, policy, cancellationToken,
                                onGateAdmitted, gateOnly: true, outerAttemptId: outerAttemptId);
                            run.Completion.SetResult();
                        }
                        catch (Exception ex)
                        {
                            run.Completion.SetException(ex);
                        }
                    });
                    return Started(InFlight(run, identity.Value));
                }
                var clock = Stopwatch.StartNew();
                DotnetBuildEnvironmentLease? stableSlotLease = null;
                try
                {
                    toolResolution.Enter(workspace.Path);
                    stableSlotLease = _parallelAcceptanceAttemptCoordinator.AcquireCohortStableSlotLeaseInRounds(
                        identity.Value, $"merge-train:{trainKey}", MergeTrainStableSlotRoundCount, cancellationToken, treeReference: workspace.CommitRevision);
                    if (stableSlotLease is null)
                    {
                        var detail = $"outcome={CohortStableSlotAcquisitionRounds.DeferredVerdict} train={identity.Value}";
                        var decision = MergeTrainHoldPolicy.Evaluate(new(
                            MergeTrainHoldPolicy.StableSlotLeaseUnavailable, identity.Value, detail)).ToRecord();
                        return new ConductorMergeTrainRunResult(null,
                            Hold(selection.Members.Select(member => goalsById[member.GoalId]).ToArray(), detail, decision),
                            allEjections, detail) { RecordedReceipt = lastRecordedReceipt, GateStarted = gateStarted };
                    }
                    if (!admitted)
                    {
                        gateStarted = admitted = true;
                        onGateAdmitted?.Invoke();
                    }
                    receipt = pendingRecheck?.Execute(workspace.Path, identity, _mergeTrainAcceptanceStore,
                        MergeTrainRecheckRunner ?? MergeTrainFocusedRecheckRunner.CreateLiveRunner(_cohortAcceptanceVerifier, _cohortWorkspace),
                        stableSlotLease, _utcNow(), cancellationToken, detail => TryAppendGateProgressEvent(
                            new ConductEventLogWriter(_cohortWorkspace.ConductEventsLogPath), pendingRecheck.Culprit.GoalId.Value,
                            detail, eventKind: "train-focused-recheck"))
                        ?? MergeTrainGateReceiptExecution.Run(_cohortAcceptanceVerifier, workspace.Path, identity, changedFiles,
                            _mergeTrainAcceptanceStore, stableSlotLease, policy, clock, _utcNow, cancellationToken, attemptId, _cohortCleanupHooks.BuildStorageRoot,
                            MergeTrainRegateEvidenceBinding.Apply(_mergeTrainAcceptanceStore, identity, CreateMergeTrainGateExecutionOptions(identity, members, trainKey, goalsById, outerAttemptId ?? attemptId)),
                            MergeTrainFlakeLandingContext.CreateForConductor(_apparatusRedGate?.Index, goalsById[members[0].GoalId], () => RecurringUnrelatedHandler));
                }
                catch (AcceptanceInfrastructureDeferredException ex)
                    when (ex.ReasonCode == GateToolResolutionPreflight.MissingToolsReasonCode)
                {
                    var failedCheck = $"infrastructure:{ex.ReasonCode}:{ex.OutputTail}";
                    var infrastructureReceipt = SaveInfrastructureReceipt(
                        _mergeTrainAcceptanceStore, identity, _utcNow(), clock.ElapsedMilliseconds, failedCheck, ex.ExitCode);
                    if (!MergeTrainBisectRedRetention.KeepsFailedReceipt(lastRecordedReceipt))
                        lastRecordedReceipt = infrastructureReceipt;
                    return Fallback($"outcome=infrastructure-failure receipt={infrastructureReceipt.ReceiptId} {failedCheck}",
                        new(composed, infrastructureReceipt));
                }
                catch (Exception ex) when (ex is AcceptanceInfrastructureDeferredException or
                    DotnetBuildSlotsBusyException or BuildLockBlockedException or OperationCanceledException or
                    IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
                    NotSupportedException)
                {
                    if (gateOnly && !MergeTrainBisectRedRetention.KeepsFailedReceipt(lastRecordedReceipt)) throw;
                    return Fallback($"gate infrastructure failure: {ex.GetType().Name}: {GroupedGateDetail.Bound(ex.Message)}");
                }
                finally
                {
                    stableSlotLease?.Dispose();
                }
            }

            gateStarted = true;
            lastRecordedReceipt = receipt;
            completeAttributedFailure?.Invoke();
            if (receipt.Outcome == MergeTrainGateOutcome.Passed)
            {
                if (redDropped is not null && redReceipt is not null)
                    MergeTrainSurvivorDifferentialFailure.OnSurvivorsPassed(redReceipt, receipt, redDropped, allEjections, GetCurrentGoal(goalsById[redDropped.GoalId]), goal => ProjectGateReadyCandidate(goal, policy), _recordAcceptanceFailure, _cohortKernel.RouteRecordedAcceptanceFailure, () => RecordTrainImplicatedMember(redDropped, redReceipt, redSubjects, redAttributionSource));
                if (gateOnly)
                    return Started(new(receipt, new Dictionary<string, ConductorAdvanceResult>(StringComparer.Ordinal),
                        allEjections, MergeTrainChildOutcome.GateDetail(receipt)));
                var goals = members.Select(member => goalsById[member.GoalId]).ToArray();
                if (MergeTrainPostGateProjection.InvalidateIfChanged(_mergeTrainAcceptanceStore, identity.Value,
                    selection.Members, goals, goal => ProjectGateReadyCandidate(goal, policy), receipt) is { } invalidated)
                {
                    var decision = MergeTrainHoldPolicy.Evaluate(new(
                        MergeTrainHoldPolicy.PostGateReceiptInvalidated, identity.Value, invalidated.Detail)).ToRecord();
                    return Started(new(invalidated.Receipt,
                        Hold(goals, invalidated.Detail, decision), allEjections, invalidated.Detail));
                }
                BeforeMergeTrainBranchRevalidationForTests?.Invoke();
                try
                {
                    workspace.AssertGoalBranchesUnchanged();
                }
                catch (InvalidOperationException ex)
                {
                    var detail = $"post-gate goal branch changed; fresh Ready projection required; detail={GroupedGateDetail.Bound(ex.Message)}";
                    var decision = MergeTrainHoldPolicy.Evaluate(new(
                        MergeTrainHoldPolicy.PostGateBranchChanged, identity.Value, detail)).ToRecord();
                    return Started(new(receipt, Hold(goals, detail, decision), allEjections, detail));
                }
                var landing = LandingExecutor.ExecuteMergeTrain(
                    _cohortKernel,
                    goals,
                    _cohortWorkspace,
                    receipt,
                    _mergeTrainAcceptanceStore.ReadPreparedCommitForReplay(receipt) ?? workspace.CommitRevision,
                    _mergeTrainAcceptanceStore,
                    policy,
                    _cohortEventWriter,
                    LandingMutationBlocker);
                if (!landing.MainAdvanced)
                {
                    if (MergeTrainLandingEvidenceGapRetry.TryCreate(landing, members) is { } retry)
                    {
                        if (retry.Survivors.Count < 2 || attempt == 1)
                            return Fallback($"landing evidence gap fallback=ordinary: {GroupedGateDetail.Bound(landing.Message)}",
                                new(composed, receipt));

                        retry.RecordEjections(receipt, _mergeTrainAcceptanceStore, allEjections, (evidenceAttemptId, ejection) =>
                            AppendTrainEjectionObservation(outerAttemptId ?? evidenceAttemptId,
                                receipt.Identity, ejection.GoalId, ejection.Reason, "landing-evidence-gap"));
                        composition = originalBindings.Where(member => retry.Survivors.Contains(member.GoalId)).ToArray();
                        redDropped = null;
                        pendingRecheck = null;
                        continue;
                    }
                    var decision = MergeTrainHoldPolicy.Evaluate(new(MergeTrainHoldPolicy.LandingDidNotAdvanceMain,
                        identity.Value, landing.Message, landing.Outcome.ToString(), landing.Message)).ToRecord();
                    return Started(new(receipt, Hold(goals, landing.Message, decision), allEjections,
                        landing.Message, landing.Outcome));
                }
                if (!MergeTrainFlakeLandingPolicy.TryRecordLanded(receipt, _apparatusRedGate?.Index, _utcNow, out var exemption))
                {
                    _mergeTrainCensusRecoveryPending = true;
                    var hold = AcceptanceFlakeLandingPolicy.HoldForCensusRecovery(GoalLifecycleState.Verified);
                    return Started(new(receipt, Hold(goals, hold.Reason, hold.Decision!), allEjections,
                        MergeTrainChildOutcome.Describe(hold.Reason, exemption), landing.Outcome));
                }
                var completed = MergeTrainLandingCompletion.Complete(receipt, landing, goals, changedFiles, _mergeTrainAcceptanceStore,
                    policy, attempt, allEjections, item => SuccessfulLandingSink?.Invoke(item), _afterSuccessfulLanding);
                return Started(completed with { Detail = MergeTrainChildOutcome.Describe(completed.Detail, exemption) });
            }

            var attributed = MergeTrainRedAttribution.TryAttribute(receipt, workspace.Path, members, out var subjects);
            var attributionSource = "ownership";
            if (MergeTrainRedAttribution.IsGenuineTrainRed(receipt))
                attributed = MergeTrainFallbackAttribution.TryAttribute(receipt.GateTestResultPaths, workspace.Path, members, attempt, out subjects, out attributionSource, receipt, attributed, subjects, _cohortWorkspace.ProjectHomeDirectoryOrNull);
            attributed = MergeTrainPriorFailureReattribution.Apply(receipt, attributed, members, _mergeTrainAcceptanceStore.ReadReceiptsSince,
                id => GetCurrentGoal(goalsById[id]).LatestAcceptanceFailure, ref subjects, ref attributionSource);
            var messageSubjectFailure = MergeTrainRedAttribution.ReadFatalFailures(receipt.GateTestResultPaths)
                .Any(MergeTrainRedAttribution.IsMessageSubjectGuard);
            var bisection = attributed is null && !messageSubjectFailure && MergeTrainRedAttribution.IsGenuineTrainRed(receipt)
                ? MergeTrainBisectionAttempts.Run(receipt, members, _cohortWorkspace, _cohortKernel.Goals.ToArray(),
                    MergeTrainBisectionRunner ?? CreateMergeTrainBisectionRunner(members[0].GoalId), _utcNow(), cancellationToken) : null;
            if (bisection?.OrdinaryFallback == true)
                return Fallback(OrdinaryFallbackDetail(receipt, attempt), new(composed, receipt, attributed));
            if (MergeTrainPrefixBisection.ResolveCulprit(bisection, receipt, workspace.Path, members) is { Member: var culprit } attribution)
            {
                RecordTrainImplicatedMember(culprit, receipt, attribution.Failures.Select(failure => failure.TestName!).ToArray(), attribution.Source);
                completeAttributedFailure = () => MergeTrainAttributedFailure.Apply(receipt, culprit,
                    GetCurrentGoal(goalsById[culprit.GoalId]), attribution.Source, members.Count, allEjections,
                    ejection => _mergeTrainAcceptanceStore.RecordEjections(attemptId, [ejection]),
                    _recordAcceptanceFailure, _cohortKernel.RouteRecordedAcceptanceFailure, attribution.Failures);
                allEjections.Add(attribution.Ejection);
                _mergeTrainAcceptanceStore.RecordEjections(attemptId, [attribution.Ejection]);
                AppendTrainEjectionObservation(outerAttemptId ?? attemptId, receipt.Identity, culprit.GoalId, attribution.Ejection.Reason, attribution.Source);
                composition = members.Where(member => member.GoalId != culprit.GoalId).ToArray();
                redDropped = null;
                if (composition.Count < 2 || attempt == 1)
                {
                    completeAttributedFailure();
                    return Fallback(OrdinaryFallbackDetail(receipt, attempt), new(composed, receipt, culprit));
                }
                pendingRecheck = MergeTrainFocusedRecheckDecision.Plan(receipt, workspace.Path,
                    culprit, attribution.RecheckSource, MergeTrainRecheckDependencySelector);
                continue;
            }
            if (attributed is null && !messageSubjectFailure && receipt.Outcome == MergeTrainGateOutcome.Failed && members.Count > 2 && attempt == 0 &&
                (attributed = MergeTrainClassReachAttribution.TryAttribute(receipt, workspace.Path, members, out subjects)) is not null)
                attributionSource = "reach";
            // Record positively attributed RED before the bisect can lose its build slot;
            // the existing sink keeps repeat implication records idempotent.
            if (attributed is not null && (messageSubjectFailure || MergeTrainBisectRedRetention.RecordsBeforeBisect(receipt, members.Count, attempt, attributed)))
                RecordTrainImplicatedMember(attributed, receipt, subjects, attributionSource);
            if (attempt == 0 && !messageSubjectFailure && attributed is not null && MergeTrainRedAttribution.IsGenuineTrainRed(receipt))
                completeAttributedFailure = MergeTrainAttributedFailure.Prepare(receipt, attributed, GetCurrentGoal(goalsById[attributed.GoalId]), attributionSource, members.Count,
                    allEjections, ejection => _mergeTrainAcceptanceStore.RecordEjections(attemptId, [ejection]), _recordAcceptanceFailure, _cohortKernel.RouteRecordedAcceptanceFailure);
            if (receipt.Outcome != MergeTrainGateOutcome.Failed || members.Count == 2 || attempt == 1)
            {
                if (!messageSubjectFailure && attributed is not null)
                    RecordTrainImplicatedMember(attributed, receipt, subjects, attributionSource);
                RecordTrainRedPair(selection, members, receipt, attributed);
                MergeTrainMemberRecheckSkip.RecordEarlyReturn(receipt, attributed, messageSubjectFailure, attempt,
                    new MergeTrainMemberRecheckOutcomeCache(Path.Combine(_cohortWorkspace.OrchestratorDirectory, "merge-train-acceptance.db")),
                    (kind, detail) => TryAppendGateProgressEvent(new ConductEventLogWriter(_cohortWorkspace.ConductEventsLogPath), members[0].GoalId.Value, detail, eventKind: kind));
                return Fallback(OrdinaryFallbackDetail(receipt, attempt), new(composed, receipt, attributed));
            }
            var memberRecheck = MergeTrainMemberRecheck.Run(receipt, attributed, messageSubjectFailure, attempt,
                MergeTrainMemberRunner ?? MergeTrainMemberRecheckRunner.Create(_cohortAcceptanceVerifier, _cohortWorkspace,
                    _cohortCleanupHooks, (runId, treeReference, token) => CohortPartitionStableSlotLeaseSource is { } source
                        ? source(runId, token) : _parallelAcceptanceAttemptCoordinator.AcquireCohortStableSlotLease(runId, token, treeReference: treeReference)),
                new MergeTrainMemberRecheckOutcomeCache(Path.Combine(_cohortWorkspace.OrchestratorDirectory, "merge-train-acceptance.db")),
                (member, source) => RecordTrainImplicatedMember(member, receipt, [], source),
                memberEjection =>
                {
                    allEjections.Add(memberEjection);
                    _mergeTrainAcceptanceStore.RecordEjections(attemptId, [memberEjection]);
                    AppendTrainEjectionObservation(outerAttemptId ?? attemptId, receipt.Identity, memberEjection.GoalId, memberEjection.Reason, "member-recheck", receipt);
                },
                (kind, detail) => TryAppendGateProgressEvent(new ConductEventLogWriter(_cohortWorkspace.ConductEventsLogPath),
                    members[0].GoalId.Value, detail, eventKind: kind), cancellationToken, recordSkips: true);
            if (memberRecheck is { FallbackReason: null })
            {
                var memberSurvivors = memberRecheck.Remaining(receipt).Select(member => member.GoalId).ToHashSet();
                composition = originalBindings.Where(member => memberSurvivors.Contains(member.GoalId)).ToArray();
                redDropped = null;
                pendingRecheck = null;
                if (composition.Count < 2)
                    return Fallback(OrdinaryFallbackDetail(receipt, attempt),
                        new(composed, receipt, attributed ?? memberRecheck.Implicated(receipt).FirstOrDefault()));
                continue;
            }
            if (attributed is null)
            {
                MergeTrainInconclusiveReachImplication.Record(_cohortWorkspace, _mergeTrainAcceptanceStore,
                    outerAttemptId ?? attemptId, receipt, workspace.Path, members, memberRecheck?.FallbackReason);
                return Fallback(OrdinaryFallbackDetail(receipt, attempt) + " reason=inconclusive", new(composed, receipt, attributed));
            }
            if (!messageSubjectFailure)
                pendingRecheck = MergeTrainFocusedRecheckDecision.Plan(receipt, workspace.Path,
                    attributed, attributionSource, MergeTrainRecheckDependencySelector);
            redDropped = messageSubjectFailure ? null : attributed;
            redReceipt = receipt;
            redSubjects = subjects;
            redAttributionSource = attributionSource;
            var ejection = new MergeTrainEjection(attributed.GoalId, MergeTrainEjectionReason.RedAttributedMember, [],
                $"Dropped after RED receipt {receipt.ReceiptId}.");
            allEjections.Add(ejection);
            _mergeTrainAcceptanceStore.RecordEjections(attemptId, [ejection]);
            AppendTrainEjectionObservation(outerAttemptId ?? attemptId, receipt.Identity, attributed.GoalId, ejection.Reason, attributionSource, receipt);
            var remainingIds = members.Where(member => member.GoalId != attributed.GoalId)
                .Select(member => member.GoalId).ToHashSet();
            composition = originalBindings.Where(member => remainingIds.Contains(member.GoalId)).ToArray();
        }

        throw new InvalidOperationException("Merge train bounded bisection exhausted without a disposition.");

        static ConductorMergeTrainRunResult Started(ConductorMergeTrainRunResult result) => result with { GateStarted = true };

        ConductorMergeTrainRunResult Fallback(string detail, GateEvidence? evidence = null) =>
            CompleteFallback(_mergeTrainAcceptanceStore, allEjections, lastRecordedReceipt, detail, evidence) with { GateStarted = gateStarted };

        Dictionary<string, ConductorAdvanceResult> Hold(
            IReadOnlyList<Goal> goals, string detail, PolicyDecisionRecord decision) =>
            MergeTrainLandingCompletion.Hold(goals, policy, detail, decision);

        ConductorMergeTrainRunResult InFlight(CohortGateRun run, string trainId)
        {
            var detail = FormatCohortGateInFlightDetail(run, _utcNow());
            var decision = MergeTrainHoldPolicy.Evaluate(new(MergeTrainHoldPolicy.CohortGateInFlight, trainId, detail)).ToRecord();
            return new ConductorMergeTrainRunResult(null,
                Hold(selection.Members.Select(member => goalsById[member.GoalId]).ToArray(), detail, decision),
                allEjections, detail) { RecordedReceipt = lastRecordedReceipt, GateStarted = gateStarted };
        }
    }

    internal IReadOnlyList<(ConductorMergeTrainSelection Selection, MergeTrainReceipt Receipt)>
        FindLandablePassedMergeTrainSelections(
            IReadOnlyList<ConductorSpeculativeAcceptanceCandidate> candidates,
            IReadOnlySet<string> ineligibleGoalIds,
            Action<MergeTrainReceipt, string> onStale,
            Action<MergeTrainReceipt, PassedMergeTrainReceiptHolds.Observation>? onBlocked = null,
            IReadOnlyList<Goal>? observationGoals = null, IReadOnlySet<GoalId>? receiptObservationGoalIds = null,
            Func<Goal, (string? BranchHeadSha, string? MainHeadSha)>? resolveReceiptHeads = null,
            Action<MergeTrainReceipt, PassedMergeTrainReceiptSelector.Decline>? onDeclined = null)
    {
        if (_runMergeTrainOverride is not null || _mergeTrainAcceptanceStore is null ||
            _cohortWorkspace is null || _cohortAcceptanceVerifier is null)
        {
            return [];
        }

        return PassedMergeTrainReceiptSelector.Find(
            candidates, ineligibleGoalIds, onStale, onBlocked, observationGoals,
            receiptObservationGoalIds, resolveReceiptHeads ?? _resolveAcceptanceHeads,
            (_cohortKernel ?? _conductorTickKernel)?.Goals,
            _mergeTrainAcceptanceStore.ReadReplayCandidatesForGoal, ReadSuppressedGroupedPairs,
            HasCurrentPassedMergeTrainIdentity, _integrationBranch, onDeclined);
    }

    private bool HasCurrentPassedMergeTrainIdentity(
        ConductorMergeTrainSelection selection,
        MergeTrainReceipt receipt) =>
        GroupedGateIdentityInspector.HasCurrentPassedMergeTrainIdentity(selection, receipt,
            _cohortKernel, _cohortWorkspace, _cohortAcceptanceVerifier, _integrationBranch, _cohortCleanupHooks);

    private void RecoverMergeTrainLandingEffects(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        IGoalLifecycleEventWriter eventWriter,
        MergeTrainAcceptanceStore store) =>
        _mergeTrainCensusRecoveryPending = MergeTrainLandingRecovery.Recover(kernel, workspace, eventWriter, store, _integrationBranch,
            _tryAcquireEvidenceMutationLease, _pendingRecoveredMergeTrainLandingReceipts,
            _afterSuccessfulLanding, _apparatusRedGate?.Index, _utcNow, SuccessfulLandingSink);

}
