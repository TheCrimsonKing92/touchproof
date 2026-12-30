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
        var finding = SoloRepairReplaySupport.Finding();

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

        var (receipt, baselineDigest, candidateDigest) = ReadAttribution(fixture.Root, SoloRepairReplaySupport.Finding(),
            baselinePassed: true, allowCandidatePass: true);

        Assert.Equal("passed", receipt.Outcome);
        Assert.Equal("The original exact identity passed.", receipt.Detail);
        Assert.Equal(baselineDigest, Assert.Single(receipt.Artifacts).Sha256);
        Assert.Equal(candidateDigest, Assert.Single(receipt.CandidateArtifacts!).Sha256);
    }

    [Fact]
    public void CandidatePassWithBaselineAbsentAtBaseline_IsNotReproduced()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = SoloRepairReplaySupport.Finding();
        var selector = AcceptanceFailureAttributionPlanner.NormalizeIdentity(finding.Identity);

        var (receipt, candidateDigest) = ReadAttribution(fixture.Root, finding, AbsentBaseline(finding));

        Assert.Equal("passed", receipt.Outcome);
        Assert.Contains("was not reproduced", receipt.Detail);
        Assert.Contains(finding.Identity, receipt.Detail);
        Assert.Contains($"Selector {selector} in {finding.Project}", receipt.Detail);
        Assert.Contains(finding.Baseline, receipt.Detail);
        Assert.True(receipt.LaneEnvironmentVerified);
        Assert.Equal(candidateDigest, Assert.Single(receipt.Artifacts).Sha256);
        Assert.Equal(candidateDigest, Assert.Single(receipt.CandidateArtifacts!).Sha256);
    }

    [Theory]
    [InlineData("wrong selector", "does not identify the original selector")]
    [InlineData("wrong project", "baseline absence check project")]
    [InlineData("wrong arm revision", "baseline arm revision")]
    [InlineData("wrong absence revision", "baseline absence revision")]
    [InlineData("apparatus failure", "reported an apparatus failure")]
    [InlineData("missing check", "returned no check")]
    [InlineData("multiple checks", "returned multiple checks")]
    [InlineData("executed check", "zero executed tests")]
    [InlineData("passing check", "non-passing check")]
    public void CandidatePassWithUnusableAbsenceEvidence_StaysUnresolved(string defect, string reason)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = SoloRepairReplaySupport.Finding();
        var baseline = AbsentBaseline(finding);
        var check = Assert.Single(baseline.Checks);
        var otherRevision = new string('b', 40);
        baseline = defect switch
        {
            "wrong selector" => baseline with { Checks = [check with { Name = $"{finding.BaselineCheck} [FullyQualifiedName~Other]" }] },
            "wrong project" => baseline with { Checks = [check with { TestProjectPath = "Other.Tests.csproj" }] },
            "wrong arm revision" => baseline with { Sha = otherRevision },
            "wrong absence revision" => baseline with
            {
                Checks = [check with
                {
                    BaselineSourceAbsence = new(otherRevision, AcceptanceFailureAttributionPlanner.NormalizeIdentity(finding.Identity))
                }]
            },
            "apparatus failure" => baseline with
            {
                Disposition = FindingEvidenceArmDisposition.ApparatusFailure,
                Passed = false,
                Checks = [check with { FailureClassification = AcceptanceFailureClassifications.FocusedSelectionApparatusFailure }]
            },
            "missing check" => baseline with { Disposition = FindingEvidenceArmDisposition.Inconclusive, Passed = false, Checks = [] },
            "multiple checks" => baseline with { Checks = [check, check] },
            "executed check" => baseline with { Checks = [check with { ExecutedTestCount = 1 }] },
            "passing check" => baseline with { Checks = [check with { Passed = true }] },
            _ => throw new ArgumentOutOfRangeException(nameof(defect), defect, null)
        };

        var (receipt, _) = ReadAttribution(fixture.Root, finding, baseline);

        Assert.Equal("unresolved", receipt.Outcome);
        Assert.Contains("did not confirm the original exact failure", receipt.Detail);
        Assert.Contains(reason, receipt.Detail);
    }

    [Theory]
    [InlineData(false, "inherited")]
    [InlineData(true, "passed")]
    public void CandidatePassWithoutAllowance_IsClassifiedByBaseline(bool baselinePassed, string expected)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = SoloRepairReplaySupport.Finding();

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
        Assert.Equal(1, SoloRepairReplaySupport.Count(storePath, "solo_repair_dependency"));
    }

    [Fact]
    public async Task UnmovedPairCandidatePassWithAbsentBaseline_EscalatesOnFirstTick()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (goal, finding, context) = await RecordUnmovedPairFailure(fixture);
        var verifier = new AbsentBaselineVerifier(fixture.Root, finding);
        const string testSource = "tests/Sample.Tests/SoloTests.cs";
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, verifier,
            _ => new(context.CandidateSha, context.MainSha), _ => context,
            () => throw new InvalidOperationException("Baseline absence unexpectedly routed an introduced failure."),
            _ => new(true, false, false, false, false, false),
            (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
            (_, _) => AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(workspace.OrchestratorDirectory),
            readRecheckScope: (_, _, _) => new(true, [testSource], ReverseDependencyTestSelection.Resolved(["SoloTests"]),
                new Dictionary<string, IReadOnlyList<string>> { ["Sample.Tests.SoloTests"] = [testSource] })
                { Reason = "resolved" });
        var policy = ConductorAutonomyPolicy.Permissive with { MaxCriterionRetries = 0 };

        var result = Assert.IsType<ConductorAdvanceResult>(
            coordinator.TryAdvance(goal, goal.Id.Value[..8], policy, pass: Guid.NewGuid()));

        Assert.Equal((finding.Request!, finding.Candidate), Assert.Single(verifier.FocusedRuns));
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var (key, allowCandidatePass) = store.ResolveAttributionRequest(goal.Id.Value, finding, finding.Candidate, finding.Main);
        var receipt = Assert.IsType<SoloRepairCheckReceipt>(store.ReadCheck(key));
        Assert.Equal("passed", receipt.Outcome);
        var proofIdentity = SoloBaselineRepairStore.FocusedProofIdentity(key, finding, finding.Candidate, finding.Main,
            runBaseline: true, allowCandidatePass: allowCandidatePass);
        Assert.Equal("passed", store.ReadVerifiedCheck(key, proofIdentity)?.Outcome);
        AssertHold(result, SoloHoldReasons.RepairEvidenceRequired, "operator");
        var pair = new SoloRepairAttributionPair(goal.Id.Value, SoloBaselineRepairStore.AttributionFindingKey(finding),
            finding.Candidate, finding.Main);
        var escalation = SoloBaselineRepairTransitions.ReadAttribution(store, pair);
        Assert.Equal(SoloRepairAttributionState.AttributionEscalated, escalation.State);
        Assert.Contains("FocusedPassedOnUnmovedPair", escalation.Detail);
        Assert.False(SoloFreshGateAdmission.WasAdmitted(goal, SoloHoldReasons.RepairValidated, finding.Candidate, finding.Main));
        Assert.True(coordinator.TryDeclineAdmission(goal, finding.Candidate, finding.Main, out var reason));
        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, reason);
    }

    private static (SoloRepairCheckReceipt Receipt, string BaselineDigest, string CandidateDigest) ReadAttribution(
        string root, SoloRepairFinding finding, bool baselinePassed, bool allowCandidatePass)
    {
        var baselinePath = Path.Combine(root, "baseline.trx");
        SoloAttributedFailureRouteFixture.WriteTrx(baselinePath, baselinePassed, finding.Identity);
        var baseline = SoloRepairEvidenceTests.FocusedResult(finding, finding.Baseline, baselinePath,
            baselinePassed, true, finding.Identity, FindingEvidenceArm.Baseline);
        var (receipt, candidateDigest) = ReadAttribution(root, finding, Assert.Single(baseline.Arms!), allowCandidatePass);
        return (receipt, SoloBaselineRepairStore.Digest(File.ReadAllBytes(baselinePath)), candidateDigest);
    }

    private static (SoloRepairCheckReceipt Receipt, string CandidateDigest) ReadAttribution(
        string root, SoloRepairFinding finding, FocusedEvidenceArmRunResult baseline, bool allowCandidatePass = true)
    {
        var candidatePath = Path.Combine(root, "candidate.trx");
        SoloAttributedFailureRouteFixture.WriteTrx(candidatePath, true, finding.Identity);
        var candidate = SoloRepairEvidenceTests.FocusedResult(finding, finding.Candidate, candidatePath,
            true, true, finding.Identity);
        var result = candidate with { Arms = [Assert.Single(candidate.Arms!), baseline] };

        var receipt = SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(result, finding.Candidate,
            finding.Baseline, finding, root, allowCandidatePass);

        return (receipt, SoloBaselineRepairStore.Digest(File.ReadAllBytes(candidatePath)));
    }

    private static FocusedEvidenceArmRunResult AbsentBaseline(SoloRepairFinding finding)
    {
        var token = $"FullyQualifiedName~{AcceptanceFailureAttributionPlanner.NormalizeIdentity(finding.Identity)}";
        var check = new AcceptanceCheckResult($"{finding.BaselineCheck} [{token}]", Passed: false, ExitCode: null,
            OutputTail: $"Focused identity {token} does not exist in baseline source at {finding.Baseline}.",
            FailureClassification: AcceptanceFailureClassifications.FocusedSelectionAbsentAtBaseline,
            ExecutedTestCount: 0, TestProjectPath: finding.Project);
        return new(FindingEvidenceArm.Baseline, finding.Baseline, FindingEvidenceArmDisposition.Green,
            Accepted: true, Passed: true, Summary: "absent-at-baseline=1", Checks: [check]);
    }

    private sealed class AbsentBaselineVerifier(string root, SoloRepairFinding finding) : IGoalAcceptanceVerifier
    {
        private readonly ControlledVerifier _candidate = new(root) { Finding = finding };

        internal IReadOnlyList<(string Request, string Sha)> FocusedRuns => _candidate.FocusedRuns;

        public async Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false)
        {
            Assert.True(runBaselineArm);
            var candidate = await _candidate.RunFocusedEvidenceOwnedAsync(worktreePath, goalId, request,
                executionOwner, stableSlotIndex, stableSlotLease);
            return candidate with { Arms = [Assert.Single(candidate.Arms!), AbsentBaseline(finding)] };
        }

        public Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner) =>
            throw new InvalidOperationException("The focused repair tick unexpectedly ran the fresh gate.");
    }
}
