using Mcg.AgentOrchestrator.Core;

public sealed class SoloRepairBaselineReuseFallbackTests
{
    [Theory]
    [InlineData("proof-digest")]
    [InlineData("trx-digest")]
    [InlineData("different-main")]
    [InlineData("baseline-failed")]
    [InlineData("different-host")]
    [InlineData("missing-host")]
    [InlineData("duplicate-binding")]
    [InlineData("duplicate-row")]
    [InlineData("different-case")]
    public void Ineligible_gate_evidence_executes_both_arms(string fault)
    {
        using var scenario = new SoloRepairGateFixture(fault);
        var request = scenario.Request();
        var result = scenario.Run(request);

        Assert.Equal("introduced", result.Outcome);
        Assert.Equal([FindingEvidenceArm.Candidate, FindingEvidenceArm.Baseline], scenario.Verifier.Arms);
        Assert.Null(scenario.ReadEnvelope().LinkedBaseline);
        Assert.DoesNotContain(scenario.GateArtifact, result.Artifacts);
    }

    [Fact]
    public void A_host_change_after_eligibility_executes_ordinary_two_arm_verification()
    {
        using var scenario = new SoloRepairGateFixture();
        var request = scenario.Request();
        Assert.NotNull(request.LinkedBaseline);
        scenario.Verifier.CandidateHost = "other-execution-host";
        Assert.Equal("introduced", scenario.Run(request).Outcome);

        Assert.Equal([FindingEvidenceArm.Candidate, FindingEvidenceArm.Candidate, FindingEvidenceArm.Baseline],
            scenario.Verifier.Arms);
        Assert.Null(scenario.ReadEnvelope().LinkedBaseline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Local_only_project_uses_the_local_host_even_with_remote_first_layout(bool remoteBaseline)
    {
        using var scenario = new SoloRepairGateFixture(remoteBaseline ? "remote-baseline" : "local-only-remote-layout");
        var request = scenario.Request();
        Assert.NotNull(request.LinkedBaseline);
        Assert.Equal("introduced", scenario.Run(request).Outcome);
        Assert.Equal(remoteBaseline ? [FindingEvidenceArm.Candidate, FindingEvidenceArm.Baseline] : [FindingEvidenceArm.Candidate],
            scenario.Verifier.Arms);
        Assert.Equal(!remoteBaseline, scenario.ReadEnvelope().LinkedBaseline is not null);
    }

    [Fact]
    public void Publication_failure_surfaces_after_single_candidate_execution()
    {
        using var scenario = new SoloRepairGateFixture();
        var request = scenario.Request();
        Directory.CreateDirectory(Path.GetDirectoryName(scenario.EnvelopePath)!);
        using var obstruction = File.Open(scenario.EnvelopePath + ".tmp", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        Assert.ThrowsAny<IOException>(() => scenario.Run(request));
        Assert.Equal([FindingEvidenceArm.Candidate], scenario.Verifier.Arms);
        Assert.Null(scenario.Store.ReadCheckExecution(request.Key));
    }

    [Theory]
    [InlineData(false, "introduced")]
    [InlineData(true, "passed")]
    public void Matching_gate_executes_only_candidate_and_preserves_candidate_outcome(bool candidatePasses, string outcome)
    {
        using var scenario = new SoloRepairGateFixture();
        scenario.Verifier.CandidatePasses = candidatePasses;
        Assert.Equal(outcome, scenario.Run(scenario.Request()).Outcome);
        Assert.Equal([FindingEvidenceArm.Candidate], scenario.Verifier.Arms);
        Assert.NotNull(scenario.ReadEnvelope().LinkedBaseline);
    }

    [Fact]
    public void Gate_proof_changed_during_candidate_executes_both_arms_under_the_same_request()
    {
        using var scenario = new SoloRepairGateFixture();
        var request = scenario.Request();
        Assert.NotNull(request.LinkedBaseline);
        scenario.Verifier.Report = (_, _) =>
        {
            if (scenario.Verifier.Arms.Count == 1) File.AppendAllText(scenario.Gate.Evidence.Path, " ");
        };

        Assert.Equal("introduced", scenario.Run(request).Outcome);
        Assert.Equal([FindingEvidenceArm.Candidate, FindingEvidenceArm.Candidate, FindingEvidenceArm.Baseline],
            scenario.Verifier.Arms);
        Assert.Null(scenario.ReadEnvelope().LinkedBaseline);
        Assert.False(File.Exists(scenario.EnvelopePath + ".tmp"));
    }
}
