using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorDriver
{
    internal Func<Goal, IReadOnlyList<string>, IReadOnlyDictionary<string, IReadOnlyList<string>>>? PreTesterFailureHistory { get; set; }
    internal Func<string, string>? PreTesterMainRevision { get; set; }
    internal Func<string, string, string, IReadOnlyList<FindingEvidenceSelection>>? PreTesterDiffSelection { get; set; }
    internal PreTesterEvidenceRecorder? PreTesterRecorder { get; set; }
    internal PreTesterResolverObservationWindow? PreTesterResolverObservation { get; set; }
    internal PreTesterTestImpactPlanAttemptCoordinator? PreTesterPlanningAttempts { get; set; }
    internal TickTestImpactPlanMemo? CurrentTestImpactPlanMemo => _testImpactPlanMemo;
    private readonly PreTesterChangedFileGuardClasses _preTesterChangedFileGuards = new();
    private readonly DeveloperDeclarationResolutionCache _declaredResolutions = new(DeveloperDeferredTestSelections.CreateReusableResolver());
    private readonly DeferredTestSourceFacts _preTesterDiffSourceFacts = new();

    private void RecordPreTesterDeferredEvidenceDecline(Goal goal, TaskSpec developer,
        PreTesterDeferredEvidenceDeclineClause clause, string? candidateSha, string? detail = null)
    {
        if (PreTesterDeferredEvidenceDecline.Format(developer, clause, candidateSha, detail) is { } message)
            _recordTaskNote(goal.Id, developer.Id, message);
    }

    private void RecordPreTesterDeferredEvidenceExit(
        Goal goal, TaskSpec developer, string testsField, PreTesterDeferredEvidenceExit exit,
        string? priorOutcome, IReadOnlyList<string> notRun) =>
        _recordTaskNote(goal.Id, developer.Id,
            PreTesterDeferredEvidenceExitNote.FormatSkipped(testsField, exit, priorOutcome, notRun));

    private PreTesterOutOfDiffRerun OutOfDiffRerun(string worktree) => new(worktree, _executionDirectory,
        _getLandingFileScopes, PreTesterFailureHistory ?? ((goal, identities) => CrossGoalTestFailureHistory.Read(
            _cohortWorkspace, (_cohortKernel ?? _conductorTickKernel)?.Goals ?? [], goal, identities, _utcNow())),
        TryReconcileFocusedEvidenceAttempt, _recordFindingEvidenceRequest, _recordFindingEvidenceRun,
        CreateFindingEvidenceBatchId, CreateFindingEvidenceReceiptId);

    private bool TryRunPreTesterDeferredEvidence(
        Goal goal,
        TaskSpec developer,
        TaskSpec tester,
        string worktreePath,
        string? candidateSha,
        string goalPrefix,
        ConductorAutonomyPolicy policy,
        GoalLifecycleState fromState,
        out ConductorAdvanceResult result)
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
        testsField = PreTesterOptionalDeclaration(testsField);
        var priorEvidence = prior is { Outcome: "unusable" } ? _focusedEvidenceAttemptCoordinator.ReadFocusedReceiptEvidence(goal.Id, prior.ReceiptId, candidateSha!) : null;
        var apparatusUnusable = PreTesterApparatusReceiptClassifier.IsApparatusUnusable(priorEvidence);
        var refreshCount = PreTesterEvidenceRefreshRule.CountForCandidate(goal, tester.Id, candidateSha!);
        var superseded = PreTesterEvidenceRefreshRule.Decide(prior, apparatusUnusable, tester.PendingRetryCause, refreshCount) == PreTesterEvidenceRefreshDecision.Refresh ||
            PreTesterEvidenceRefreshRule.DecideBuildPhaseRefresh(prior, apparatusUnusable, PreTesterApparatusReceiptClassifier.IsBuildPhaseOnly(priorEvidence), refreshCount) == PreTesterEvidenceRefreshDecision.Refresh ? prior!.ReceiptId : null;
        if (superseded is not null) prior = null;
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
            RecordPreTesterDeferredEvidenceExit(goal, developer, testsField,
                PreTesterDeferredEvidenceExit.PriorOutcomeNotStarted, prior.Outcome,
                DeveloperDeferredTestClassNames.Parse(testsField));
            return false;
        }
        var observation = PreTesterAttemptObservation.ReadRunning(
            goal, prior, candidateSha!, policy, _focusedEvidenceAttemptCoordinator, TryReconcileFocusedEvidenceAttempt);
        if (observation is { Completed: false, Kind: ConductorParallelAcceptanceAttemptDecisionKind.Running })
        {
            result = MakeResult(goal.Id.Value, goalPrefix, policy, FocusedEvidencePendingHeld(fromState, observation.Decision, observation.Kind));
            return true;
        }
        IReadOnlyList<FindingEvidenceSelection> diff;
        try
        {
            var baseCommit = developer.LastDispatch!.BaseCommit!.Trim();
            diff = ConductorTickStepLedger.MeasureWithinWalk("walk-pretester-diff-classes",
                () => PreTesterDiffSelection is { } read ? read(worktreePath, baseCommit, candidateSha!) :
                    _cohortWorkspace is null ? [] :
                    PreTesterDiffTestClasses.Read(worktreePath, baseCommit, candidateSha!, _preTesterDiffSourceFacts));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            const PreTesterDeferredEvidenceDeclineClause unavailable = PreTesterDeferredEvidenceDeclineClause.CandidateDiffUnavailable;
            RecordPreTesterDeferredEvidenceDecline(goal, developer, unavailable, candidateSha, exception.Message);
            PreTesterStartedEvidence.TryAbandon(prior, unavailable.ToString(), (entry, line) => recorder.Run(goal.Id, tester.Id, entry, line));
            return false;
        }

        var declaration = ConductorTickStepLedger.MeasureWithinWalk("walk-pretester-declared-resolve",
            () => string.IsNullOrWhiteSpace(testsField) ? new DeveloperDeferredTestSelection([], []) :
                _declaredResolutions.Resolve(worktreePath, testsField, _cohortWorkspace?.ProjectHomeDirectoryOrNull, candidateSha));
        var settings = _getFindingEvidenceEngineSettings(goal);
        var normalizedDiff = DeveloperDeferredTestSelectionNormalization.Normalize(new(diff, []), settings);
        var normalizedDeclaration = DeveloperDeferredTestSelectionNormalization.Normalize(declaration, settings);
        var selected = normalizedDiff.Selections.Concat(normalizedDeclaration.Selections).ToList();
        var primaryNotRun = normalizedDiff.NotRun.Concat(normalizedDeclaration.NotRun).ToArray();
        if (selected.Count == 0)
        {
            var empty = diff.Count == 0 ? PreTesterDeferredEvidenceExit.NoTestClassChanged :
                PreTesterDeferredEvidenceExit.ChangedClassesNotRunnable;
            PreTesterStartedEvidence.TryAbandon(prior, empty.ToString(), (entry, line) => recorder.Run(goal.Id, tester.Id, entry, line));
            RecordPreTesterDeferredEvidenceExit(goal, developer, testsField, empty, prior?.Outcome, primaryNotRun);
            return false;
        }

        foreach (var selection in PreTesterNamedTestClasses.Select(goal, tester, worktreePath))
        {
            if (TryNormalizeFindingEvidenceRequest(
                    new FindingEvidenceRequest([selection]), settings,
                    (_, _) => [],
                    out var normalized, out _, out _, out _))
                selected.AddRange(normalized.Selections);
        }

        // Open requests follow diff, declaration, Brief and Planner selections.
        DeveloperDeferredTestSelectionNormalization.AddOpenFindingSelections(
            selected, goal, settings, (project, name) => _resolveFindingEvidenceSiblingClasses(goal, project, name));
        var resolverTick = PreTesterResolverObservation?.ActiveTick;
        var resolverBoundary = resolverTick is not null && !goal.Tasks.Any(task =>
            task.RequiredRole == AgentRole.Tester && (task.LastDispatch is not null || task.DispatchHistory.Count != 0))
            ? new PreTesterReverseDependencyObservation.Boundary(goal.Id.Value, tester.Id.Value, candidateSha!)
            : null;
        var guardRequest = TickTestImpactPlanMemo.CreateGuardRequestOrPending(PreTesterPlanningAttempts,
            _testImpactPlanMemo, PreTesterPlanningAttempts is null ? _cohortWorkspace?.IntegrationBranch : _integrationBranch,
            _preTesterChangedFileGuards, worktreePath,
            _getLandingFileScopes(goal), PreTesterMainRevision?.Invoke(worktreePath) ??
            PreTesterGuardSelections.ReadMainRevision(worktreePath, _cohortWorkspace), candidateSha!, new(selected, primaryNotRun),
            settings, prior, FormatFindingEvidenceSelection, (entry, line) => recorder.Run(goal.Id, tester.Id, entry, line),
            resolverTick, resolverBoundary, out var planningHold);
        if (guardRequest is not { } ready)
        {
            result = MakeResult(goal.Id.Value, goalPrefix, policy, new ConductorAdvanceOutcome.Held(fromState, planningHold!));
            return true;
        }
        var (guards, augmented, abandoned) = ready;
        if (abandoned) prior = null;
        needsReplacementStartedEntry |= abandoned;
        var distinct = augmented.Selections.ToArray();
        var notRun = augmented.NotRun.ToList();
        var request = string.Join("; ", distinct.Select(FormatFindingEvidenceSelection));
        var selectionNames = distinct.Select(FormatFindingEvidenceSelection).ToArray();
        var identity = FindingEvidenceExecutionClassifier.BuildRequestIdentity(new FindingEvidenceRequest(distinct));
        var refresh = PreTesterEvidenceRefreshRule.LatestForCandidate(goal, tester.Id, candidateSha!);
        var refreshId = CreateFindingEvidenceReceiptId(candidateSha!, "pre-tester-deferred-refresh", identity);
        var salt = superseded is not null || prior?.ReceiptId == refresh?.FreshReceiptId && prior?.ReceiptId == refreshId
            ? "pre-tester-deferred-refresh" : "pre-tester-deferred";
        var receiptId = CreateFindingEvidenceReceiptId(candidateSha!, salt, identity);
        if (superseded is not null)
        {
            refresh = new(candidateSha!, superseded, receiptId);
            _recordFindingEvidenceRequest(goal.Id, tester.Id, PreTesterEvidenceRefreshRule.FormatMarker(refresh));
        }
        var requestContext = new ConductorFocusedEvidenceRequestContext(
            "pre-tester-deferred",
            CreateFindingEvidenceBatchId(candidateSha!, salt, policy.Name, identity),
            [], ExecutionBasisIdentity: BuildFindingEvidenceExecutionBasisIdentity(settings), ReceiptId: receiptId);
        if (prior is null && needsReplacementStartedEntry)
            PreTesterStartedEvidence.RecordStarted(candidateSha!, receiptId, selectionNames, notRun, (entry, line) => recorder.Request(goal.Id, tester.Id, entry, line));
        observation ??= PreTesterAttemptObservation.Reconcile(
            goal, policy, request, candidateSha, requestContext, TryReconcileFocusedEvidenceAttempt);
        var (completed, evidence, attempt, decision, kind) = observation;
        if (observation.IsPending)
        {
            if (prior is null && !needsReplacementStartedEntry && kind == ConductorParallelAcceptanceAttemptDecisionKind.Started)
                PreTesterStartedEvidence.RecordStarted(candidateSha!, receiptId, selectionNames, notRun, (entry, line) => recorder.Request(goal.Id, tester.Id, entry, line));
            result = MakeResult(goal.Id.Value, goalPrefix, policy,
                FocusedEvidencePendingHeld(fromState, decision, kind));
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
            identity, request, new FindingEvidenceRequest(distinct), [], []);
        var (outcome, candidate, failingTests, unusable) = PreTesterApparatusReceiptClassifier.ClassifyOutcome(evidence, completed, candidateSha, distinct,
            failures => guards.EveryFailureIsInsideChanges(failures,
                otherFailures => EveryFailingTestIsInsideCandidateChanges(goal, attributionBatch, otherFailures, liveContext.FailureSourceRevisions)));
        if (attempt is not null)
            _focusedEvidenceAttemptCoordinator.RecordFocusedEvidenceRequestDispositions(attempt, requestContext.FindingRoundFingerprint, receiptId, []);
        var runEntry = new PreTesterEvidenceEntry(outcome, candidateSha!, receiptId, selectionNames, notRun, attempt?.ResultPath, failingTests);
        recorder.Run(goal.Id, tester.Id, runEntry, PreTesterUnusableReason.AppendTo(unusable, PreTesterFailureSignatureReader.AppendTo(
            PreTesterEvidenceIndexLines.FormatMarker(runEntry), outcome, failingTests, candidate?.TestResultPaths)));
        _recordTaskNote(goal.Id, developer.Id, PreTesterDeferredEvidenceExitNote.FormatSelected(
            normalizedDiff.Selections.Select(FormatFindingEvidenceSelection),
            normalizedDeclaration.Selections.Select(FormatFindingEvidenceSelection), receiptId));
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
            FormatActionableCandidateRedMessage(candidateSha!, receiptId, "pre-tester-deferred", failingTests),
            receiptId, failingTests, candidate?.TestResultPaths);
        RetryDeveloperWithAcceptedFeedback(
            goal.Id, developer.Id, feedback, RetryRoundKind.Mechanical, RetryCause.NewSourceFinding);
        var refreshed = GetCurrentGoal(goal);
        result = ExecuteDispatchAndStart(
            refreshed, goalPrefix, policy, GoalLifecycle.ResolveState(refreshed, GetFacts(refreshed)));
        return true;
    }

    private static string PreTesterOptionalDeclaration(string testsField)
    {
        if (string.IsNullOrWhiteSpace(testsField)) return testsField;
        var deferred = testsField.IndexOf("deferred", StringComparison.OrdinalIgnoreCase);
        var afterDeferred = deferred + "deferred".Length;
        if (deferred >= 0 &&
            (deferred == 0 || char.IsWhiteSpace(testsField[deferred - 1])) &&
            (afterDeferred == testsField.Length || !char.IsLetterOrDigit(testsField[afterDeferred])))
            return testsField;

        var separator = testsField.IndexOf(" - ", StringComparison.Ordinal);
        var names = separator < 0 ? testsField : testsField[(separator + 3)..];
        var declaration = $"deferred - {names}";
        return DeveloperDeferredTestClassNames.Parse(declaration).Count > 0 ? declaration : testsField;
    }

    private bool TryEscalatePreTesterRedLoop(
        Goal goal,
        string goalPrefix,
        ConductorAutonomyPolicy policy,
        GoalLifecycleState fromState,
        out ConductorAdvanceResult result)
    {
        result = default!;
        var tester = goal.Tasks.First(task => task.RequiredRole == AgentRole.Tester);
        var lastOperatorAnswer = PreTesterDeferredEvidenceReads.LastOperatorRedLoopAnswerIndex(goal);
        var redHistory = goal.Timeline
            .Where((evt, index) => index > lastOperatorAnswer)
            .Where(evt => evt.TaskId == tester.Id && evt.Kind == ProgressKind.FindingEvidenceRunRecorded &&
                          PreTesterEvidenceEntryReader.Read(evt)?.Outcome == "actionable-red")
            .ToArray();
        var lastTesterDispatch = goal.Timeline
            .Where(evt => evt.TaskId == tester.Id && evt.Kind == ProgressKind.TaskDispatchRecorded)
            .Select(evt => evt.OccurredAt).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        var window = redHistory.Where(evt => evt.OccurredAt > lastTesterDispatch).ToArray();
        var decision = PreTesterRedLoopRule.EvaluateRuns(
            window.Select(evt => PreTesterFailureSignature.ReadRun(evt)).ToArray());
        if (!decision.Trip) return false;
        result = Escalate(goal, goalPrefix, policy, fromState,
            "PRE_TESTER_RED_LOOP: three consecutive candidate RED runs without Tester dispatch; " +
            $"failing_sets={string.Join(" | ", window.Select(evt => evt.Message))}; " +
            $"failing_counts={string.Join(',', decision.FailingCounts)}; trip={decision.Kind}");
        return true;
    }

}
