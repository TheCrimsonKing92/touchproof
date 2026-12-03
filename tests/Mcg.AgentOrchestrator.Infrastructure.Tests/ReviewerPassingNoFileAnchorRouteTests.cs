using Mcg.AgentOrchestrator.Core;

// Parallel-safe: all I/O and state are scoped by the fixture; no child process is launched.
public sealed class ReviewerPassingNoFileAnchorRouteTests
{
    private const string Region = "34-37,70-76";

    [Fact]
    public void DeliveredGreen_RetainedNoFileAnchor_RoutesOneDeveloperCorrection()
    {
        using var fixture = new ReviewerPassingFindingEvidenceFixture();
        var finding = DeliverPassingEvidenceAndRetainFinding(fixture);

        Assert.True(fixture.Decide(out var route));
        Assert.Equal(FailedGoalFindingObservationKind.FindingRouteObserved, route.Kind);
        Assert.Equal(fixture.Developer.Id, route.TargetTaskId);
        Assert.Contains("REVIEWER_PASSING_EVIDENCE_CORRECTION", route.Evidence);
        Assert.Contains($"routed_finding_ids={finding.StableId};", route.Evidence);
        Assert.DoesNotContain("actionable-change-unavailable", route.Evidence);

        fixture.AdvanceToDecision();
        Assert.Equal(2, fixture.Retries.Count);
        Assert.Equal(fixture.Developer.Id, fixture.Retries[1].Task);
        Assert.Equal(RetryCause.NewSourceFinding, fixture.Retries[1].Cause);
        Assert.Single(fixture.Executions);
    }

    [Theory]
    [InlineData(ReviewFindingConvergence.NoFileAnchor, "", FindingCategory.Correctness)]
    [InlineData(ReviewFindingConvergence.NoFileAnchor, Region, FindingCategory.OperatorOwned)]
    [InlineData("docs/operator-runbook.md", Region, FindingCategory.Correctness)]
    public void DeliveredGreen_IneligibleRetainedFinding_HoldsWithOpenFinding(
        string file, string region, FindingCategory category)
    {
        using var fixture = new ReviewerPassingFindingEvidenceFixture();
        var finding = DeliverPassingEvidenceAndRetainFinding(fixture);
        Assert.True(fixture.Decide(out var eligible));
        Assert.Equal(FailedGoalFindingObservationKind.FindingRouteObserved, eligible.Kind);
        Assert.Equal(fixture.Developer.Id, eligible.TargetTaskId);

        // Change only the retained ledger after delivery to isolate each router eligibility check.
        fixture.ReattachVerification(fixture.Reviewer.LastVerification! with
        {
            MergedReviewFindings = [finding with { Location = new(file, region), Category = category }]
        });

        Assert.True(fixture.Decide(out var hold));
        Assert.Equal(FailedGoalFindingObservationKind.FindingEvidencePending, hold.Kind);
        Assert.Null(hold.TargetTaskId);
        Assert.Contains("reason=actionable-change-unavailable;", hold.Evidence);
        Assert.Contains($"held_finding_ids={finding.StableId}:actionable-change-unavailable;", hold.Evidence);
        Assert.Contains(Assert.Single(fixture.Receipts).ReceiptId, hold.Evidence);
        Assert.Equal(fixture.Reviewer.Id, Assert.Single(fixture.Retries).Task);
        Assert.Single(fixture.Executions);
        Assert.Equal(ReviewFindingState.Open, Assert.Single(fixture.Reviewer.LastVerification!.MergedReviewFindings!).State);
    }

    private static ReviewFinding DeliverPassingEvidenceAndRetainFinding(ReviewerPassingFindingEvidenceFixture fixture)
    {
        var finding = ReviewerPassingFindingEvidenceFixture.CliFinding() with
        {
            Location = new(ReviewFindingConvergence.NoFileAnchor, Region)
        };
        fixture.Report([finding]);
        fixture.AdvanceToDecision();
        Assert.Equal(fixture.Reviewer.Id, Assert.Single(fixture.Retries).Task);
        Assert.Single(fixture.Executions);
        Assert.True(Assert.Single(fixture.Receipts).Passed);

        fixture.Report([finding]);
        var retained = Assert.Single(fixture.Reviewer.LastVerification!.MergedReviewFindings!);
        Assert.Equal(finding.StableId, retained.StableId);
        Assert.Equal(ReviewFindingState.Open, retained.State);
        Assert.Equal(ReviewFindingConvergence.NoFileAnchor, retained.Location.File);
        return retained;
    }
}
