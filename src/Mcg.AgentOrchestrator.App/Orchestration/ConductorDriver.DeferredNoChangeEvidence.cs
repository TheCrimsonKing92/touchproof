using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorDriver
{
    private bool TryRunDeferredNoChangeEvidence(
        Goal goal,
        string goalPrefix,
        ConductorAutonomyPolicy policy,
        GoalLifecycleState fromState,
        out ConductorAdvanceResult result)
    {
        result = default!;
        if (fromState is not (GoalLifecycleState.WorkspaceReady or GoalLifecycleState.Dispatched or
            GoalLifecycleState.Verifying or GoalLifecycleState.Verified)) return false;

        var developer = goal.Tasks.LastOrDefault(task =>
            task.RequiredRole == AgentRole.Developer && task.Status == WorkTaskStatus.Completed &&
            string.Equals(task.LastVerification?.CompletionVerdictRule,
                "deferred-no-change-round", StringComparison.Ordinal));
        if (developer?.LastVerification is null) return false;
        if (!DeferredNoChangeOutcome.TryParse(developer.LastVerification.StandardError, out var outcome))
            throw new InvalidDataException("Deferred no-change completion lost its candidate-bound outcome.");

        var prior = DeferredNoChangeEvidenceIndexLines.Latest(goal, developer.Id, outcome.CandidateSha, outcome.TestClasses);
        if (prior is { Outcome: "green" }) return false;
        if (prior is { Outcome: "red" or "unusable" })
        {
            result = Escalate(goal, goalPrefix, policy, fromState,
                $"DEFERRED_NO_CHANGE_REPEAT_RED task={developer.Id.Value} candidate_sha={outcome.CandidateSha}; " +
                "the single candidate evidence run has already completed without green evidence");
            return true;
        }

        var currentSha = _getPreReviewEvidenceContext(goal).CandidateSha?.Trim();
        if (!_focusedEvidenceRunnerConfigured || _executionDirectory is null ||
            !string.Equals(currentSha, outcome.CandidateSha, StringComparison.OrdinalIgnoreCase))
        {
            result = Escalate(goal, goalPrefix, policy, fromState,
                $"DEFERRED_NO_CHANGE_EVIDENCE_UNAVAILABLE task={developer.Id.Value} " +
                $"candidate_sha={outcome.CandidateSha}; current_sha={currentSha ?? "none"}; " +
                $"focused_runner_configured={_focusedEvidenceRunnerConfigured}; " +
                $"execution_directory_present={_executionDirectory is not null}");
            return true;
        }

        if (DeferredNoChangeEvidenceOwner.Resolve(goal, developer.Id, outcome.CandidateSha, out var owner) is { } ownerAbsent)
        { result = Escalate(goal, goalPrefix, policy, fromState, ownerAbsent); return true; }
        var worktreePath = GoalWorktrees.WorktreePath(_executionDirectory, goal.Id);
        var declaration = DeveloperDeferredTestSelections.Resolve(
            worktreePath, "deferred - " + string.Join(", ", outcome.TestClasses),
            _cohortWorkspace?.ProjectHomeDirectoryOrNull);
        var settings = _getFindingEvidenceEngineSettings(goal);
        var normalizedDeclaration = DeveloperDeferredTestSelectionNormalization.Normalize(declaration, settings);
        var selected = new List<FindingEvidenceSelection>(normalizedDeclaration.Selections);
        var notRun = new List<string>(normalizedDeclaration.NotRun);
        var distinct = selected.DistinctBy(FormatFindingEvidenceSelection).ToArray();
        var selectionNames = distinct.Select(FormatFindingEvidenceSelection).ToArray();
        if (prior is { Outcome: "started" } &&
            (!prior.Selections.SequenceEqual(selectionNames, StringComparer.OrdinalIgnoreCase) ||
             !prior.NotRun.SequenceEqual(notRun, StringComparer.OrdinalIgnoreCase)))
        {
            result = Escalate(goal, goalPrefix, policy, fromState,
                $"DEFERRED_NO_CHANGE_SELECTION_CHANGED task={developer.Id.Value} candidate_sha={outcome.CandidateSha}; " +
                "Deferred no-change selection changed during its candidate evidence run.");
            return true;
        }

        var identity = FindingEvidenceExecutionClassifier.BuildRequestIdentity(
            new FindingEvidenceRequest(distinct));
        var receiptId = CreateFindingEvidenceReceiptId(outcome.CandidateSha, "deferred-no-change", identity);
        if (distinct.Length == 0 || notRun.Count > 0)
        {
            RecordDeferredNoChangeEvidence("unusable", [], null);
            return RetryDeveloperForDeferredNoChange(
                goal, developer, outcome, receiptId, notRun, [], null,
                goalPrefix, policy, fromState, out result);
        }

        if (prior is null)
            _recordFindingEvidenceRequest(goal.Id, owner.Id,
                DeferredNoChangeEvidenceIndexLines.FormatMarker(new DeferredNoChangeEvidenceEntry(
                    "started", developer.Id, outcome.CandidateSha, receiptId,
                    selectionNames, notRun, null, [], Declared: outcome.TestClasses)));

        var requestContext = new ConductorFocusedEvidenceRequestContext(
            "deferred-no-change",
            CreateFindingEvidenceBatchId(outcome.CandidateSha, "deferred-no-change", policy.Name, identity),
            []);
        if (prior is { Outcome: "interrupted" })
        {
            var priorAttempt = _focusedEvidenceAttemptCoordinator.ReadLatestFocusedEvidenceAttempt(
                ConductorParallelAcceptanceCandidate.Create(goal, 0, [], outcome.CandidateSha.Trim(), null), requestContext.BatchId);
            result = Escalate(goal, goalPrefix, policy, fromState, FocusedEvidenceInterruption.ExhaustedReason(developer.Id, outcome.CandidateSha, priorAttempt?.AttemptId));
            return true;
        }
        var completed = TryReconcileFocusedEvidenceAttempt(
            goal, policy, string.Join("; ", selectionNames), outcome.CandidateSha,
            "deferred-no-change", requestContext,
            out var evidence, out var attempt, out var decision, out var kind);
        var interruption = FocusedEvidenceInterruption.Classify(attempt, File.Exists);
        if (interruption == FocusedEvidenceInterruptionKind.RerunExhausted)
        {
            RecordDeferredNoChangeEvidence("interrupted", [], null);
            result = Escalate(goal, goalPrefix, policy, fromState, FocusedEvidenceInterruption.ExhaustedReason(developer.Id, outcome.CandidateSha, attempt!.AttemptId));
            return true;
        }
        var transient = interruption == FocusedEvidenceInterruptionKind.Interrupted || attempt?.Outcome is
            ConductorParallelAcceptanceAttemptOutcome.BlockedBuildSlot or
            ConductorParallelAcceptanceAttemptOutcome.BlockedBuildLock or
            ConductorParallelAcceptanceAttemptOutcome.Cancelled or
            ConductorParallelAcceptanceAttemptOutcome.InfrastructureDeferred or
            ConductorParallelAcceptanceAttemptOutcome.StructuralCoveragePermitUnavailable or
            ConductorParallelAcceptanceAttemptOutcome.StaleCandidate;
        if (!completed &&
            (kind is not (ConductorParallelAcceptanceAttemptDecisionKind.Completed or
                          ConductorParallelAcceptanceAttemptDecisionKind.TerminalWithoutRun) ||
             transient ||
             kind == ConductorParallelAcceptanceAttemptDecisionKind.Completed &&
             decision.Kind == FailedGoalFindingObservationKind.FindingEvidencePending))
        {
            result = MakeResult(goal.Id.Value, goalPrefix, policy,
                FocusedEvidencePendingHeld(fromState,
                    interruption == FocusedEvidenceInterruptionKind.Interrupted ? decision with { Evidence = FocusedEvidenceInterruption.HoldPrefix(attempt!.AttemptId) + decision.Evidence } : decision, kind));
            return true;
        }

        var candidate = (evidence?.Arms ?? []).Select(CreateFindingEvidenceArmReceipt)
            .FirstOrDefault(arm => arm.Arm == FindingEvidenceArm.Candidate &&
                                   string.Equals(arm.Sha, outcome.CandidateSha, StringComparison.OrdinalIgnoreCase));
        var failingTests = candidate?.FailingTestIdentities ?? [];
        // This attempt's own FullyQualifiedName~ selections permit short-name family coverage.
        var green = completed && evidence.IsValidEvidence &&
            candidate is { Accepted: true, Passed: true, Disposition: FindingEvidenceArmDisposition.Green,
                ExecutedTestCount: > 0 } &&
            AcceptanceCohortGateEvidence.HasContentBoundGreenTrxEvidence(
                candidate.TestResultPaths, candidate.ReceiptArtifacts,
                candidate.ExecutedTestCount!.Value,
                distinct.Select(selection => selection.TestClass).ToHashSet(StringComparer.OrdinalIgnoreCase),
                allowShortNamePrefixCoverage: true);
        var red = completed && evidence.Accepted &&
                  candidate is { Accepted: true, Disposition: FindingEvidenceArmDisposition.Red };
        RecordDeferredNoChangeEvidence(green ? "green" : red ? "red" : "unusable",
            failingTests, attempt?.ResultPath);
        if (green) return false;
        return RetryDeveloperForDeferredNoChange(
            goal, developer, outcome, receiptId, notRun, failingTests, candidate?.TestResultPaths,
            goalPrefix, policy, fromState, out result);

        void RecordDeferredNoChangeEvidence(
            string verdict, IReadOnlyList<string> failures, string? resultPath) =>
            _recordFindingEvidenceRun(goal.Id, owner.Id,
                DeferredNoChangeEvidenceIndexLines.FormatMarker(new DeferredNoChangeEvidenceEntry(
                    verdict, developer.Id, outcome.CandidateSha, receiptId,
                    selectionNames, notRun, resultPath, failures, Declared: outcome.TestClasses)));
    }

    private bool RetryDeveloperForDeferredNoChange(
        Goal goal,
        TaskSpec developer,
        DeferredNoChangeOutcome outcome,
        string receiptId,
        IReadOnlyList<string> notRun,
        IReadOnlyList<string> failingTests,
        IReadOnlyList<string>? testResultPaths,
        string goalPrefix,
        ConductorAutonomyPolicy policy,
        GoalLifecycleState fromState,
        out ConductorAdvanceResult result)
    {
        var feedback = failingTests.Count > 0
            ? AppendActionableCandidateRedFailureDetail(
                FindingEvidenceCandidateAttribution.FormatActionableCandidateRedMessage(
                    outcome.CandidateSha, receiptId, "deferred-no-change", failingTests,
                    $"Originating deferred no-change task={developer.Id.Value}."),
                receiptId, failingTests, testResultPaths)
            : $"DEFERRED_NO_CHANGE_EVIDENCE_UNUSABLE candidate_sha={outcome.CandidateSha}; " +
              $"receipt_id={receiptId}; not_run={string.Join(',', notRun)}; " +
              $"requested_classes={string.Join(',', outcome.TestClasses)}. Repair the class declaration or test evidence.";
        RetryDeveloperWithAcceptedFeedback(
            goal.Id, developer.Id, feedback, RetryRoundKind.Mechanical, RetryCause.NewTestFinding);
        var refreshed = GetCurrentGoal(goal);
        result = ExecuteDispatchAndStart(
            refreshed, goalPrefix, policy, GoalLifecycle.ResolveState(refreshed, GetFacts(refreshed)));
        return true;
    }
}
