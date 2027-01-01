using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorDriver
{
    internal Func<Goal, IReadOnlyList<string>, IReadOnlyDictionary<string, IReadOnlyList<string>>>? PreTesterFailureHistory { get; set; }
    internal Func<string, string>? PreTesterMainRevision { get; set; }
    internal Func<string, string, string, IReadOnlyList<FindingEvidenceSelection>>? PreTesterDiffSelection { get; set; }
    internal Action<string>? PreTesterSelectionStepProbe { get; set; }
    internal Action<string, string>? PreTesterLaunchRequestProbe { get; set; }
    internal Func<string, AcceptanceGateEngineSettings, PreTesterSerialEvidenceCostGuard.Inputs>? PreTesterSerialCostInputs { get; set; }
    internal PreTesterEvidenceRecorder? PreTesterRecorder { get; set; }
    internal PreTesterResolverObservationWindow? PreTesterResolverObservation { get; set; }
    internal PreTesterTestImpactPlanAttemptCoordinator? PreTesterPlanningAttempts { get; set; }
    internal TickTestImpactPlanMemo? CurrentTestImpactPlanMemo => _testImpactPlanMemo;
    internal PreTesterSelectionMemo PreTesterSelections { get; } = new();
    private readonly PreTesterChangedFileGuardClasses _preTesterChangedFileGuards = new();
    private readonly DeveloperDeclarationResolutionCache _declaredResolutions = new(DeveloperDeferredTestSelections.CreateReusableResolver());

    private void RecordPreTesterDeferredEvidenceDecline(Goal goal, TaskSpec developer,
        PreTesterDeferredEvidenceDeclineClause clause, string? candidateSha, string? detail = null)
    {
        if (PreTesterDeferredEvidenceDecline.Format(developer, clause, candidateSha, detail) is { } message)
            _recordTaskNote(goal.Id, developer.Id, message);
    }

    private PreTesterOutOfDiffRerun OutOfDiffRerun(string worktree) => new(worktree, _executionDirectory,
        _getLandingFileScopes, PreTesterFailureHistory ?? ((goal, identities) => CrossGoalTestFailureHistory.Read(
            _cohortWorkspace, (_cohortKernel ?? _conductorTickKernel)?.Goals ?? [], goal, identities, _utcNow())),
        TryReconcileFocusedEvidenceAttempt, _recordFindingEvidenceRequest, _recordFindingEvidenceRun,
        CreateFindingEvidenceBatchId, CreateFindingEvidenceReceiptId);

    private bool TryRunPreTesterDeferredEvidence(
        Goal goal, TaskSpec developer, TaskSpec tester, string worktreePath, string? candidateSha,
        string goalPrefix, ConductorAutonomyPolicy policy, GoalLifecycleState fromState, out ConductorAdvanceResult result)
    {
        result = default!;
        var recorder = PreTesterRecorder ?? PreTesterEvidenceRecorder.FromLegacy(_recordFindingEvidenceRequest, _recordFindingEvidenceRun);
        var (prior, needsReplacementStartedEntry) = PreTesterStoredEntryRecovery.ReadAndHeal(goal, tester.Id, candidateSha, (entry, line) => recorder.Run(goal.Id, tester.Id, entry, line));
        var decline = PreTesterDeferredEvidenceDecline.Evaluate(
            _focusedEvidenceRunnerConfigured, developer, candidateSha, out var testsField);
        if (decline != PreTesterDeferredEvidenceDeclineClause.None)
        {
            RecordPreTesterDeferredEvidenceDecline(goal, developer, decline, candidateSha);
            PreTesterStartedEvidence.TryAbandon(prior, decline.ToString(), (entry, line) => recorder.Run(goal.Id, tester.Id, entry, line));
            return false;
        }
        var rawTestsField = testsField;
        testsField = PreTesterSelectionInputs.NormalizeDeclaration(testsField);
        var priorEvidence = prior is { Outcome: "unusable" } ? _focusedEvidenceAttemptCoordinator.ReadFocusedReceiptEvidence(goal.Id, prior.ReceiptId, candidateSha!) : null;
        var apparatusUnusable = PreTesterApparatusReceiptClassifier.IsApparatusUnusable(priorEvidence);
        var refreshCount = PreTesterEvidenceRefreshRule.CountForCandidate(goal, tester.Id, candidateSha!);
        var refresh = PreTesterEvidenceRefreshRule.LatestForCandidate(goal, tester.Id, candidateSha!);
        var resume = prior is null || prior.ReceiptId == refresh?.SupersededReceiptId ? refresh : null;
        var superseded = PreTesterEvidenceRefreshRule.Decide(prior, apparatusUnusable, tester.PendingRetryCause, refreshCount) == PreTesterEvidenceRefreshDecision.Refresh ||
            PreTesterEvidenceRefreshRule.DecideBuildPhaseRefresh(prior, apparatusUnusable, PreTesterApparatusReceiptClassifier.IsBuildPhaseOnly(priorEvidence), refreshCount) == PreTesterEvidenceRefreshDecision.Refresh ? prior!.ReceiptId : null;
        if (superseded is not null || resume is not null) prior = null;
        if (prior is not null && prior.Outcome != "started")
        {
            if (prior.Outcome == "actionable-red")
            {
                if (TryEscalatePreTesterRedLoop(goal, goalPrefix, policy, fromState, out result)) return true;
                throw new InvalidDataException("Actionable pre-Tester RED has no Developer retry or escalation.");
            }
            if (prior.Outcome == "red" && OutOfDiffRerun(worktreePath).TryRun(goal, tester, prior, policy, out var priorHold, out var priorHoldKind))
            {
                result = MakeResult(goal.Id.Value, goalPrefix, policy, FocusedEvidencePendingHeld(fromState, priorHold, priorHoldKind));
                return true;
            }
            _recordTaskNote(goal.Id, developer.Id, PreTesterDeferredEvidenceExitNote.FormatSkipped(testsField,
                PreTesterDeferredEvidenceExit.PriorOutcomeNotStarted, prior.Outcome, DeveloperDeferredTestClassNames.Parse(testsField)));
            return false;
        }
        ConductorAdvanceOutcome.Held Pending(PreTesterAttemptObservation pending, string id)
        {
            var held = FocusedEvidencePendingHeld(fromState, pending.Decision, pending.Kind);
            return refresh?.FreshReceiptId == id
                ? held with { Reason = $"PRE_TESTER_REFRESH_PENDING: candidate_sha={candidateSha}; receipt_id={id}; {held.Reason}" }
                : held;
        }
        var observation = PreTesterAttemptObservation.ReadRunning(
            goal, prior, candidateSha!, policy, _focusedEvidenceAttemptCoordinator, TryReconcileFocusedEvidenceAttempt);
        if (observation is { Completed: false, Kind: ConductorParallelAcceptanceAttemptDecisionKind.Running })
        {
            result = MakeResult(goal.Id.Value, goalPrefix, policy, Pending(observation, prior!.ReceiptId));
            return true;
        }
        var settings = _getFindingEvidenceEngineSettings(goal);
        var executionBasis = BuildFindingEvidenceExecutionBasisIdentity(settings);
        // The branch tip can advance while the candidate's guard merge base stays fixed.
        var integrationTip = GitRefFileResolver.TryResolve(worktreePath, $"refs/heads/{_integrationBranch}", out var tip)
            ? tip : null;
        var baseCommit = developer.LastDispatch!.BaseCommit!.Trim();
        var key = new PreTesterSelectionMemo.Key(goal.Id, tester.Id, candidateSha!, integrationTip,
            PreTesterSelectionMemo.Fingerprint(goal, tester, rawTestsField, baseCommit, worktreePath,
                executionBasis, prior, superseded ?? resume?.SupersededReceiptId, refresh?.FreshReceiptId));
        var selection = PreTesterSelections.TryGet(key);
        if (selection is null)
        {
            IReadOnlyList<FindingEvidenceSelection> diff;
            try
            {
                diff = ConductorTickStepLedger.MeasureWithinWalk("walk-pretester-diff-classes",
                    () => PreTesterDiffSelection is { } read ? read(worktreePath, baseCommit, candidateSha!) :
                        _cohortWorkspace is null ? [] :
                        PreTesterDiffTestClasses.Read(worktreePath, baseCommit, candidateSha!, settings));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                const PreTesterDeferredEvidenceDeclineClause unavailable = PreTesterDeferredEvidenceDeclineClause.CandidateDiffUnavailable;
                RecordPreTesterDeferredEvidenceDecline(goal, developer, unavailable, candidateSha, exception.Message);
                PreTesterStartedEvidence.TryAbandon(prior, unavailable.ToString(), (entry, line) => recorder.Run(goal.Id, tester.Id, entry, line));
                return false;
            }

            var declaration = ConductorTickStepLedger.MeasureWithinWalk("walk-pretester-declared-resolve",
                () =>
                {
                    if (string.IsNullOrWhiteSpace(testsField)) return new DeveloperDeferredTestSelection([], []);
                    PreTesterSelectionStepProbe?.Invoke("declared-resolve");
                    return _declaredResolutions.Resolve(worktreePath, testsField, _cohortWorkspace?.ProjectHomeDirectoryOrNull, candidateSha);
                });
            var normalizedDiff = DeveloperDeferredTestSelectionNormalization.Normalize(new(diff, []), settings, preserveDiffOwner: true);
            var normalizedDeclaration = DeveloperDeferredTestSelectionNormalization.NormalizePreTesterDeclaration(
                declaration, settings, worktreePath);
            var selected = normalizedDiff.Selections.Concat(normalizedDeclaration.Selections).ToList();
            var primaryNotRun = normalizedDiff.NotRun.Concat(normalizedDeclaration.NotRun).ToArray();
            if (selected.Count == 0)
            {
                var empty = diff.Count == 0 ? PreTesterDeferredEvidenceExit.NoTestClassChanged :
                    PreTesterDeferredEvidenceExit.ChangedClassesNotRunnable;
                PreTesterStartedEvidence.TryAbandon(prior, empty.ToString(), (entry, line) => recorder.Run(goal.Id, tester.Id, entry, line));
                _recordTaskNote(goal.Id, developer.Id,
                    PreTesterDeferredEvidenceExitNote.FormatSkipped(testsField, empty, prior?.Outcome, primaryNotRun));
                return false;
            }
            PreTesterSelectionInputs.AddNamedAndOpenFindingSelections(selected, goal, tester, worktreePath,
                settings, (project, name) => _resolveFindingEvidenceSiblingClasses(goal, project, name));
            var resolverTick = PreTesterResolverObservation?.ActiveTick;
            var resolverBoundary = resolverTick is not null && !goal.Tasks.Any(task =>
                task.RequiredRole == AgentRole.Tester && (task.LastDispatch is not null || task.DispatchHistory.Count != 0))
                ? new PreTesterReverseDependencyObservation.Boundary(goal.Id.Value, tester.Id.Value, candidateSha!)
                : null;
            PreTesterSelectionStepProbe?.Invoke("guard-request");
            var guardRequest = TickTestImpactPlanMemo.CreateGuardRequestOrPending(PreTesterPlanningAttempts,
                _testImpactPlanMemo, PreTesterPlanningAttempts is null ? _cohortWorkspace?.IntegrationBranch : _integrationBranch,
                _preTesterChangedFileGuards, worktreePath, _getLandingFileScopes(goal),
                PreTesterMainRevision?.Invoke(worktreePath) ?? PreTesterGuardSelections.ReadMainRevision(worktreePath, _cohortWorkspace),
                candidateSha!, new(selected, primaryNotRun), settings, prior, FormatFindingEvidenceSelection,
                (entry, line) => recorder.Run(goal.Id, tester.Id, entry, line), resolverTick, resolverBoundary,
                out var planningHold, out var planningContext);
            if (guardRequest is not { } ready)
            {
                var wake = PreTesterPlanningHoldWakeProbe.Capture(goal.Id, candidateSha!, planningContext,
                    PreTesterPlanningAttempts!, worktreePath, _integrationBranch, _utcNow());
                result = MakeResult(goal.Id.Value, goalPrefix, policy, new ConductorAdvanceOutcome.Held(fromState, planningHold!) { WakeCondition = wake });
                return true;
            }
            var (guards, augmented, abandoned) = ready;
            if (abandoned) prior = null;
            needsReplacementStartedEntry |= abandoned;
            selection = PreTesterSelectionMemo.Entry.CreateWithinBound(key, guards, augmented, selected, normalizedDiff,
                normalizedDeclaration, prior, superseded ?? resume?.SupersededReceiptId, refresh?.FreshReceiptId,
                goal, worktreePath, settings, PreTesterSerialCostInputs);
            if (!abandoned && integrationTip is not null)
                PreTesterSelections.Store(selection);
        }

        if (resume is not null) selection = selection with { ReceiptId = resume.FreshReceiptId };
        var receiptId = selection.ReceiptId;
        if (superseded is not null)
        {
            refresh = new(candidateSha!, superseded, receiptId);
            _recordFindingEvidenceRequest(goal.Id, tester.Id, PreTesterEvidenceRefreshRule.FormatMarker(refresh));
        }
        var requestContext = new ConductorFocusedEvidenceRequestContext(
            "pre-tester-deferred",
            CreateFindingEvidenceBatchId(candidateSha!, selection.Salt, policy.Name, selection.Identity),
            [], ExecutionBasisIdentity: executionBasis, ReceiptId: receiptId);
        var started = PreTesterStartedEvidence.CreateRequest(candidateSha!, receiptId, selection.Distinct, selection.NotRun,
            prior, selection.NormalizedDiff, selection.NormalizedDeclaration, selection.Guards);
        void RecordStarted() => PreTesterStartedEvidence.RecordStarted(started,
            (entry, line) => recorder.Request(goal.Id, tester.Id, entry, line));
        if (prior is null && needsReplacementStartedEntry)
            RecordStarted();
        if (observation is null)
        {
            observation = new PreTesterSerialEvidenceLaunch(_focusedEvidenceAttemptCoordinator, TryReconcileFocusedEvidenceAttempt,
                recorder, note => _recordTaskNote(goal.Id, developer.Id, note)).TryReconcile(
                goal, tester.Id, worktreePath, policy, requestContext, selection, prior, started, needsReplacementStartedEntry,
                testsField, settings, PreTesterSerialCostInputs, PreTesterLaunchRequestProbe);
            if (observation is null) return false;
        }
        var (completed, evidence, attempt, decision, kind) = observation;
        if (observation.IsPending)
        {
            if (prior is null && !needsReplacementStartedEntry &&
                (kind == ConductorParallelAcceptanceAttemptDecisionKind.Started || refresh?.FreshReceiptId == receiptId))
                RecordStarted();
            result = MakeResult(goal.Id.Value, goalPrefix, policy, Pending(observation, receiptId));
            return true;
        }
        var liveContext = _getPreReviewEvidenceContext(goal);
        if (PreTesterDeferredEvidenceReads.IsSupersededPreTesterCandidate(worktreePath, candidateSha, liveContext.CandidateSha?.Trim()))
        {
            decision = FailedGoalFindingObservation.Observed(
                FailedGoalFindingObservationKind.FindingEvidencePending,
                $"Pre-Tester focused evidence for candidate {FormatShortSha(candidateSha)} " +
                $"superseded by live head {FormatShortSha(liveContext.CandidateSha?.Trim())}; re-running at the live head.");
            result = MakeResult(goal.Id.Value, goalPrefix, policy,
                FocusedEvidencePendingHeld(fromState, decision, kind));
            return true;
        }

        var attributionBatch = new FindingEvidenceBatch(
            selection.Identity, selection.Request, new FindingEvidenceRequest(selection.Distinct), [], []);
        var (outcome, candidate, failingTests, unusable) = PreTesterApparatusReceiptClassifier.ClassifyOutcome(
            evidence, completed, candidateSha, selection.Distinct,
            failures => selection.Guards.EveryFailureIsInsideChanges(failures,
                otherFailures => EveryFailingTestIsInsideCandidateChanges(goal, attributionBatch, otherFailures, liveContext.FailureSourceRevisions)));
        if (attempt is not null)
            _focusedEvidenceAttemptCoordinator.RecordFocusedEvidenceRequestDispositions(attempt, requestContext.FindingRoundFingerprint, receiptId, []);
        var runEntry = started with { Outcome = outcome, ResultPath = attempt?.ResultPath, FailingTests = failingTests };
        recorder.Run(goal.Id, tester.Id, runEntry, PreTesterUnusableReason.AppendTo(unusable, PreTesterFailureSignatureReader.AppendTo(
            PreTesterEvidenceIndexLines.FormatMarker(runEntry), outcome, failingTests, candidate?.TestResultPaths)));
        _recordTaskNote(goal.Id, developer.Id, PreTesterDeferredEvidenceExitNote.FormatSelected(runEntry));
        if (PreTesterEvidenceRefreshRule.DecideAfterRun(refresh, receiptId, outcome) == PreTesterEvidenceRefreshDecision.ContinueAfterUnusableRefresh)
        {
            _recordTaskNote(goal.Id, developer.Id,
                PreTesterDeferredEvidenceExitNote.FormatContinuation(candidateSha!, refresh!.SupersededReceiptId, receiptId));
            return false;
        }
        if (outcome == "unusable" && PreTesterApparatusReceiptClassifier.IsBuildPhaseOnly(evidence) &&
            PreTesterEvidenceRefreshRule.CountForCandidate(goal, tester.Id, candidateSha!) == 0)
        {
            result = MakeResult(goal.Id.Value, goalPrefix, policy, new ConductorAdvanceOutcome.Held(fromState,
                $"PRE_TESTER_BUILD_PHASE_REFRESH: candidate_sha={candidateSha}; receipt_id={receiptId}"));
            return true;
        }
        if (outcome == "red" && OutOfDiffRerun(worktreePath).TryRun(GetCurrentGoal(goal), tester, runEntry, policy, out var hold, out var holdKind))
        {
            result = MakeResult(goal.Id.Value, goalPrefix, policy, FocusedEvidencePendingHeld(fromState, hold, holdKind));
            return true;
        }
        if (outcome != "actionable-red") return false;
        if (TryEscalatePreTesterRedLoop(GetCurrentGoal(goal), goalPrefix, policy, fromState, out result))
            return true;

        var feedback = AppendActionableCandidateRedFailureDetail(
            FindingEvidenceCandidateAttribution.FormatActionableCandidateRedMessage(
                candidateSha!, receiptId, "pre-tester-deferred", failingTests),
            receiptId, failingTests, candidate?.TestResultPaths);
        RetryDeveloperWithAcceptedFeedback(
            goal.Id, developer.Id, feedback, RetryRoundKind.Mechanical, RetryCause.NewSourceFinding);
        var refreshed = GetCurrentGoal(goal);
        result = ExecuteDispatchAndStart(
            refreshed, goalPrefix, policy, GoalLifecycle.ResolveState(refreshed, GetFacts(refreshed)));
        return true;
    }

    private bool TryEscalatePreTesterRedLoop(
        Goal goal, string goalPrefix, ConductorAutonomyPolicy policy, GoalLifecycleState fromState,
        out ConductorAdvanceResult result)
    {
        result = default!;
        var decision = FocusedEvidenceAttemptTransitions.Apply(new(),
            FocusedEvidenceAttemptTransitions.ObserveRedRounds(goal), default);
        if (decision.Result == FocusedEvidenceAttemptTransitions.Result.Rejected)
            return false;
        result = decision.Result == FocusedEvidenceAttemptTransitions.Result.Replay
            ? MakeResult(goal.Id.Value, goalPrefix, policy, new ConductorAdvanceOutcome.Escalated(fromState, decision.Detail!))
            : Escalate(goal, goalPrefix, policy, fromState, decision.Detail!);
        return true;
    }
}
