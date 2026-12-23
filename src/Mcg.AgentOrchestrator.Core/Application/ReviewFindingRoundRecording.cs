namespace Mcg.AgentOrchestrator.Core;

internal static class ReviewFindingRoundRecording
{
    internal static bool TryReplayStoredRound(
        IReadOnlyList<ReviewFinding> priorState,
        ReviewFindingRound round,
        TaskVerificationRecord verification,
        bool sameReviewedCommit,
        out IReadOnlyList<ReviewFinding> state,
        out ReviewFindingContractViolation? replayedViolation,
        out string diagnostic)
    {
        replayedViolation = verification.ReviewFindingContractViolation;
        try
        {
            try
            {
                state = Apply(priorState, round, verification, null, [], null, [], [], out _, out _);
            }
            catch (ReviewFindingConvergenceException error) when (
                sameReviewedCommit && ReviewFindingConvergence.CanCanonicalizeIdentityTransitions(error.Violation))
            {
                state = ReviewFindingConvergence.ApplyCanonicalizedIdentityTransitionRound(
                    priorState, round, error.Violation, out _);
                replayedViolation = null;
            }

            diagnostic = string.Empty;
            return true;
        }
        catch (ReviewFindingConvergenceException error)
        {
            state = priorState;
            diagnostic = $"{error.Code}: {error.Message}";
            return false;
        }
    }

    internal static IReadOnlyList<ReviewFinding> Apply(
        IReadOnlyList<ReviewFinding> priorState,
        ReviewFindingRound round,
        TaskVerificationRecord verification,
        TaskSpec? currentTask,
        IReadOnlyList<ReviewFindingParseDiagnostic> advisoryRejections,
        ReviewRetryCapReceipt? reviewRetryCap,
        IReadOnlyList<EffectiveAcceptanceCriteriaCorrection> criteriaCorrections,
        IReadOnlyList<FindingEvidenceReceipt> evidenceReceipts,
        out IReadOnlyList<ReviewFindingIdentityCanonicalization> roundCanonicalizations,
        out string? roundResolvedTouchedAnchorId)
    {
        roundResolvedTouchedAnchorId = null;
        roundCanonicalizations = [];
        if (currentTask is null && verification.ReviewFindingContractViolation is { } rejected)
        {
            return rejected switch
            {
                _ when ReviewFindingConvergence.IsRejectedCapResolutionRound(rejected) =>
                    ReviewFindingConvergence.ApplyRejectedCapResolutionRound(priorState, round, rejected),
                _ when ReviewFindingConvergence.IsRejectedIdentityTransitionRound(rejected) =>
                    ReviewFindingConvergence.ApplyRejectedIdentityTransitionRound(priorState, round, rejected),
                _ => ReviewFindingConvergence.ApplyRound(priorState, round)
            };
        }

        try
        {
            return ApplyAndValidate(round, out roundCanonicalizations);
        }
        catch (ReviewFindingConvergenceException ex)
        {
            var resolution = ResolveTouchedAnchorClaim(priorState, ex.Violation, verification, currentTask);
            if (resolution is null)
                throw;

            var repairedRound = round with
            {
                Findings = round.Findings.Select(finding =>
                    finding.StableId == resolution.StableId ? resolution : finding).ToArray()
            };
            try
            {
                var merged = ApplyAndValidate(repairedRound, out roundCanonicalizations);
                roundResolvedTouchedAnchorId = resolution.StableId;
                return merged;
            }
            catch (ReviewFindingConvergenceException)
            {
                // A second violation makes this round ineligible for salvage.
            }

            throw;
        }

        IReadOnlyList<ReviewFinding> ApplyAndValidate(
            ReviewFindingRound candidateRound,
            out IReadOnlyList<ReviewFindingIdentityCanonicalization> identityCanonicalizations)
        {
            var merged = ReviewFindingConvergence.ApplyRound(priorState, candidateRound, out identityCanonicalizations);
            if (currentTask?.RequiredRole != AgentRole.Reviewer)
                return merged;

            if (WorkerResultBlockers.TryFindPassVerdict(verification))
            {
                ReviewFindingConvergence.ValidateExplicitOpenFindingCoverage(
                    priorState, candidateRound, identityCanonicalizations, advisoryRejections);
            }
            if (reviewRetryCap is { IsAtCap: true })
            {
                ReviewFindingConvergence.ValidateResolutionAtCap(priorState, candidateRound,
                    criteriaCorrections, verification.ReviewedCommit, evidenceReceipts);
            }
            else if (reviewRetryCap is null)
            {
                ReviewFindingConvergence.ValidateResolutionWithoutCapReceipt(priorState, candidateRound,
                    criteriaCorrections, verification.ReviewedCommit, evidenceReceipts);
            }

            return merged;
        }
    }

    private static ReviewFinding? ResolveTouchedAnchorClaim(
        IReadOnlyList<ReviewFinding> priorState,
        ReviewFindingContractViolation violation,
        TaskVerificationRecord verification,
        TaskSpec? currentTask)
    {
        if (violation.Code != ReviewFindingConvergence.TouchedAnchorClaimedUnchangedViolationCode ||
            violation.IdentityMismatches is { Count: > 0 } ||
            string.IsNullOrWhiteSpace(violation.PriorStableId) ||
            violation.PriorLocation is null ||
            !verification.WorkerResultPresent ||
            !WorkerResultBlockers.TryGetBlockersStatus(verification, out var blockers) ||
            blockers != WorkerResultBlockers.BlockersStatus.None ||
            WorkerResultBlockers.TryFindBlocker(verification, out _))
        {
            return null;
        }

        var prior = priorState.FirstOrDefault(finding =>
            finding.StableId == violation.PriorStableId && finding.Location == violation.PriorLocation);
        if (prior is null)
            return null;

        if (currentTask is null)
        {
            // Raw stdout still contains the claim. Replay requires the resolution recorded in the merged ledger.
            return verification.MergedReviewFindings?.FirstOrDefault(finding =>
                finding.StableId == prior.StableId && finding.Location == prior.Location &&
                finding.State == ReviewFindingState.Resolved);
        }

        var reportsPass = WorkerResultBlockers.TryFindPassVerdict(verification) ||
            (currentTask.RequiredRole == AgentRole.Tester &&
             WorkerResultBlockers.TryGetTestsStatus(verification, out var tests) &&
             tests == WorkerResultBlockers.TestsStatus.Pass);
        return reportsPass &&
            DispatchFailureClassifier.Classify(currentTask, verification, verification.ProviderFailureKind).Kind ==
                DispatchOutcomeKind.VerifiedSuccess
            ? prior with { State = ReviewFindingState.Resolved }
            : null;
    }
}
