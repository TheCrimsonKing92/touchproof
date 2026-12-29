// Parallel-safe: only reads tracked orchestration source.
public sealed class PreReviewCandidateShaCallSiteGuardTests
{
    // Original audit lines identify sites even after surrounding code moves.
    private static readonly (string File, int Line, string Anchor)[] Sites =
    [
        ("ConductorDriver.DeferredNoChangeEvidence.cs", 38, "var currentSha = _getPreReviewCandidateSha(goal)?.Trim();"),
        ("ConductorDriver.DeveloperCompletionStructuralPreflight.cs", 81, "var candidateSha = ConductorTickStepLedger.ObserveWalkSubstepCandidate(_getPreReviewCandidateSha(goal)?.Trim());"),
        ("ConductorDriver.FailedGoalRecovery.cs", 14, "() => RecoveryCandidateRevision is { } read ? read(goal) : _getPreReviewCandidateSha(goal));"),
        ("ConductorDriver.FailedGoalRecovery.cs", 120, "_getPreReviewCandidateSha(goal) is { } candidate)"),
        ("ConductorDriver.FindingEvidenceDeveloperHandoff.cs", 50, "var candidateSha = _getPreReviewCandidateSha(goal)?.Trim();"),
        ("ConductorDriver.FindingEvidenceRequests.cs", 32, "var candidateContext = _getPreReviewEvidenceContext(goal);"),
        ("ConductorDriver.FindingEvidenceReuse.cs", 39, "var candidateSha = _getPreReviewCandidateSha(goal)?.Trim();"),
        ("ConductorDriver.FindingEvidenceReuse.cs", 113, "var candidateSha = _getPreReviewCandidateSha(goal)?.Trim();"),
        ("ConductorDriver.IncompleteScopeRetryContext.cs", 42, "var candidateSha = _getPreReviewCandidateSha(goal)?.Trim();"),
        ("ConductorDriver.PreReviewEvidence.cs", 69, "() => _getPreReviewEvidenceContext(goal));"),
        ("ConductorDriver.PreTesterDeferredEvidence.cs", 203, "var liveContext = _getPreReviewEvidenceContext(goal);"),
        ("ConductorDriver.TimedOutSelectionRerun.cs", 23, "var currentSha = _getPreReviewCandidateSha(goal)?.Trim();"),
        ("ConductorDriver.TimedOutSelectionRerun.cs", 60, "var candidateSha = _getPreReviewCandidateSha(goal)?.Trim();"),
        ("ConductorSelfRelaunchDrainIdleGoals.cs", 111, "var context = driver.GetPreReviewEvidenceContext(goal);"),
        ("FindingEvidenceContinuationCoordinator.cs", 48, "var sha = driver.GetPreReviewCandidateSha(goal)?.Trim();"),
        ("FindingRoundBatchCoordinator.cs", 825, "if (driver.GetPreReviewCandidateSha(goal)?.Trim() is not { } candidate ||"),
        ("OutsideDiffFindingRerun.cs", 27, "var candidateContext = driver._getPreReviewEvidenceContext(goal);"),
        ("OutsideDiffFindingRerun.cs", 153, "var candidateContext = driver._getPreReviewEvidenceContext(goal);"),
        ("OutsideDiffFindingRerun.cs", 165, "candidateContext = driver._getPreReviewEvidenceContext(goal);"),
        ("PreTesterCoverageComposition.cs", 82, "var liveSha = driver.GetPreReviewCandidateSha(goal)?.Trim();"),
        ("ReviewerPassingFindingEvidenceRouter.cs", 32, "var candidate = driver.GetPreReviewCandidateSha(goal)?.Trim();"),
        ("TesterTestFileFindingRoute.cs", 56, "!ConductorGitRevisionReader.TryNormalize(driver.GetPreReviewCandidateSha(goal), out var sha))")
    ];

    [Fact]
    public void CandidateAndFullContextReadsStayAtTheirAuditedSites()
    {
        var root = Path.Combine(VerifiedRepositoryRoot.Find(), "src", "Mcg.AgentOrchestrator.App", "Orchestration");
        foreach (var file in Sites.GroupBy(site => site.File))
        {
            var source = File.ReadAllText(Path.Combine(root, file.Key));
            var candidateOnly = file.First().Anchor.Contains("CandidateSha(", StringComparison.Ordinal);
            var forbidden = candidateOnly ? "PreReviewEvidenceContext" : "PreReviewCandidateSha";
            Assert.DoesNotMatch($@"(?:_get|Get){forbidden}\s*\(", source);

            var lines = source.Split('\n').Select(line => line.Trim()).ToList();
            foreach (var site in file)
                Assert.True(lines.Remove(site.Anchor), $"Missing read at {site.File}:{site.Line} ({site.Anchor})");
        }
    }
}
