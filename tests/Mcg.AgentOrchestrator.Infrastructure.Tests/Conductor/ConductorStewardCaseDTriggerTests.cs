using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each fixture owns its filesystem and SQLite stores; time and git head are injected.
public sealed class ConductorStewardCaseDTriggerTests
{
    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void Gate_reopen_without_commits_emits_D_with_failure_evidence(bool rejection)
    {
        using var harness = new StewardCaseDHarness();
        harness.Seed(rejection: rejection);

        Assert.Null(harness.Goal.LatestAcceptanceFailure);
        Assert.Equal(StewardCaseDHarness.Sha, harness.Goal.RetainedAcceptanceFailure?.BranchHeadSha);
        var trigger = Assert.Single(harness.Detector.Detect(harness.Goal));

        Assert.Equal(ConductorStewardTriggerKind.DeveloperGateReopenNoCommit, trigger.Kind);
        Assert.Equal("D", trigger.CaseLetter);
        Assert.Equal(harness.Task.Id.Value, trigger.TaskId);
        Assert.Equal(StewardCaseDHarness.Sha, trigger.CandidateSha);
        Assert.Contains("failed-lane", trigger.Evidence, StringComparison.Ordinal);
        Assert.Contains(StewardCaseDHarness.TestIdentity, trigger.Evidence, StringComparison.Ordinal);
        Assert.Contains("Assert.Equal expected 1 actual 2", trigger.Evidence, StringComparison.Ordinal);
        Assert.Contains(StewardCaseDHarness.GenuineReason, trigger.Evidence, StringComparison.Ordinal);
        Assert.Contains("src/Changed.cs", trigger.Evidence, StringComparison.Ordinal);
        Assert.Contains("goalId=other-goal", trigger.Evidence, StringComparison.Ordinal);
        Assert.Contains("insideChangedPaths=False", trigger.Evidence, StringComparison.Ordinal);
        Assert.Contains($"failing-test={StewardCaseDHarness.TestIdentity}", trigger.EvidenceReferences);
        Assert.Equal(StewardCaseDHarness.WorkerResult, trigger.WorkerResult);
        Assert.Empty(harness.Detector.Detect(harness.Goal, (_, _, _) => false));
    }

    [Xunit.Theory]
    [Xunit.InlineData("moved-head")]
    [Xunit.InlineData("unrelated-retry")]
    [Xunit.InlineData("committed-result")]
    [Xunit.InlineData("no-blocker")]
    [Xunit.InlineData("result-has-commit")]
    public void Ineligible_no_commit_round_does_not_emit_D(string invalidCase)
    {
        using var harness = new StewardCaseDHarness();
        harness.Seed(rejection: false, acceptanceRetry: invalidCase != "unrelated-retry",
            resultCommit: invalidCase == "committed-result" ? StewardCaseDHarness.OtherSha : null,
            workerResult: invalidCase switch
            {
                "no-blocker" => StewardCaseDHarness.WorkerResult.Replace("exact-blocker - cause undetermined", "none"),
                "result-has-commit" => StewardCaseDHarness.WorkerResult.Replace("commit: none", $"commit: {StewardCaseDHarness.OtherSha}"),
                _ => null
            });
        if (invalidCase == "moved-head") harness.Head = StewardCaseDHarness.OtherSha;

        Assert.Empty(harness.Detector.Detect(harness.Goal));
    }

    [Xunit.Fact]
    public void Confirmed_candidate_red_keeps_A_precedence_over_D()
    {
        using var harness = new StewardCaseDHarness();
        harness.Seed(confirmedRed: true);

        var trigger = Assert.Single(harness.Detector.Detect(harness.Goal));

        Assert.Equal(ConductorStewardTriggerKind.DeveloperNoChangeWithConfirmedRed, trigger.Kind);
        Assert.DoesNotContain(harness.Detector.Detect(harness.Goal), item =>
            item.Kind == ConductorStewardTriggerKind.DeveloperGateReopenNoCommit);
    }

    [Xunit.Fact]
    public void Missing_case_D_sources_preserve_route_only_detection()
    {
        using var harness = new StewardCaseDHarness();
        harness.Seed();

        Assert.Empty(new ConductorStewardTriggerDetector().Detect(harness.Goal));
    }
}
