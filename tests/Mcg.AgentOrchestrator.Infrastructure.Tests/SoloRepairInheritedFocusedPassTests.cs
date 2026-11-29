using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static SoloRepairWorkflowTests;

// Parallel-safe: each test owns its Git repository, SQLite stores and result artifacts.
public sealed class SoloRepairInheritedFocusedPassTests
{
    [Fact]
    public void CandidatePassWithRedBaseline_IsInheritedWithBothArmsArtifacts()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = SoloRepairReplayTests.Finding();

        var (receipt, baselineDigest, candidateDigest) = ReadAttribution(fixture.Root, finding,
            baselinePassed: false, allowCandidatePass: true);

        Assert.Equal("inherited", receipt.Outcome);
        Assert.Equal(finding.BaselineCheck, receipt.Detail);
        Assert.True(receipt.LaneEnvironmentVerified);
        Assert.NotEqual(baselineDigest, candidateDigest);
        Assert.Equal(baselineDigest, Assert.Single(receipt.Artifacts).Sha256);
        Assert.Equal(candidateDigest, Assert.Single(receipt.CandidateArtifacts!).Sha256);
    }

    [Fact]
    public void CandidatePassWithGreenBaseline_StaysPassed()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();

        var (receipt, baselineDigest, candidateDigest) = ReadAttribution(fixture.Root, SoloRepairReplayTests.Finding(),
            baselinePassed: true, allowCandidatePass: true);

        Assert.Equal("passed", receipt.Outcome);
        Assert.Equal("The original exact identity passed.", receipt.Detail);
        Assert.Equal(baselineDigest, Assert.Single(receipt.Artifacts).Sha256);
        Assert.Equal(candidateDigest, Assert.Single(receipt.CandidateArtifacts!).Sha256);
    }

    [Theory]
    [InlineData(false, "inherited")]
    [InlineData(true, "passed")]
    public void CandidatePassWithoutAllowance_IsClassifiedByBaseline(bool baselinePassed, string expected)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = SoloRepairReplayTests.Finding();

        var (receipt, baselineDigest, candidateDigest) = ReadAttribution(fixture.Root, finding,
            baselinePassed, allowCandidatePass: false);

        Assert.Equal(expected, receipt.Outcome);
        Assert.Equal(baselinePassed ? "The original exact identity passed." : finding.BaselineCheck, receipt.Detail);
        Assert.Equal(baselineDigest, Assert.Single(receipt.Artifacts).Sha256);
        Assert.Equal(candidateDigest, Assert.Single(receipt.CandidateArtifacts!).Sha256);
    }

    [Fact]
    public async Task UnmovedPairInheritedFocusedPass_EntersRepairPathOnFirstTick()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (goal, finding, context) = await RecordUnmovedPairFailure(fixture);
        await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(fixture.Kernel);
        await new PortfolioStore(workspace.PortfolioStorePath).AddEpicAsync("baseline-maintenance");
        var verifier = new ControlledVerifier(fixture.Root)
        {
            Finding = finding, AttributionCandidatePass = true, AttributionBaselinePass = false
        };
        var coordinator = UnmovedPairCoordinator(fixture, workspace, verifier, context);
        var policy = ConductorAutonomyPolicy.Permissive with { MaxCriterionRetries = 0 };

        var result = Assert.IsType<ConductorAdvanceResult>(coordinator.TryAdvance(goal, goal.Id.Value[..8], policy));

        AssertHold(result, SoloHoldReasons.RepairPending);
        Assert.Equal((finding.Request!, finding.Candidate), Assert.Single(verifier.FocusedRuns));
        Assert.Equal(GoalStatus.AcceptanceFailed, goal.Status);
        Assert.DoesNotContain(goal.Timeline, entry => entry.Message.StartsWith("SOLO_FRESH_GATE", StringComparison.Ordinal));
        var storePath = Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        var store = new SoloBaselineRepairStore(storePath);
        var key = SoloBaselineRepairStore.AttributionKey(goal.Id.Value, finding, finding.Candidate, finding.Main);
        var receipt = Assert.IsType<SoloRepairCheckReceipt>(store.ReadCheck(key));
        Assert.Equal("inherited", receipt.Outcome);
        var retained = Assert.Single(store.ReadFindings(goal.Id.Value).Where(row => row.Inherited));
        Assert.Equal((finding.Candidate, finding.Main, finding.Main), (retained.Candidate, retained.Main, retained.Baseline));
        Assert.Equal(finding.Identity, retained.Identity);
        Assert.Equal(finding.BaselineCheck, retained.BaselineCheck);
        Assert.Equal(receipt.Proof, retained.Proof);
        Assert.Equal(1, SoloRepairReplayTests.Count(storePath, "solo_repair_dependency"));
    }

    private static (SoloRepairCheckReceipt Receipt, string BaselineDigest, string CandidateDigest) ReadAttribution(
        string root, SoloRepairFinding finding, bool baselinePassed, bool allowCandidatePass)
    {
        var candidatePath = Path.Combine(root, "candidate.trx");
        var baselinePath = Path.Combine(root, "baseline.trx");
        SoloAttributedFailureRouteFixture.WriteTrx(candidatePath, true, finding.Identity);
        SoloAttributedFailureRouteFixture.WriteTrx(baselinePath, baselinePassed, finding.Identity);
        var candidate = SoloRepairEvidenceTests.FocusedResult(finding, finding.Candidate, candidatePath,
            true, true, finding.Identity);
        var baseline = SoloRepairEvidenceTests.FocusedResult(finding, finding.Baseline, baselinePath,
            baselinePassed, true, finding.Identity, FindingEvidenceArm.Baseline);
        var result = candidate with { Arms = [Assert.Single(candidate.Arms!), Assert.Single(baseline.Arms!)] };

        var receipt = SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(result, finding.Candidate,
            finding.Baseline, finding, root, allowCandidatePass);

        return (receipt, SoloBaselineRepairStore.Digest(File.ReadAllBytes(baselinePath)),
            SoloBaselineRepairStore.Digest(File.ReadAllBytes(candidatePath)));
    }
}
