using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class FailedGateLaneSerialCostTests
{
    private const string Alias = "Infrastructure.Tests";
    private const string FailedRequest = Alias + ": FullyQualifiedName~FailedTests";
    private static readonly PreReviewEvidenceContext Unmapped =
        new("candidate", [], null, "no changed tests mapped", NoApplicableTests: true, MappingNeedsInput: false);

    [Fact]
    public void ExpensiveLane_KeepsOnlyFailingIdentityAndNamesBothEstimates()
    {
        var laneClasses = Enumerable.Range(0, 40).Select(index => (Alias, $"LaneSibling{index:D2}Tests")).ToArray();
        var merged = PreReviewEvidenceContextBuilder.WithFailedGateClasses(
            Unmapped, [(Alias, "FailedTests")], [.. laneClasses, (Alias, "FailedTests"), laneClasses[0]],
            additions => EvaluateFromHistory(additions));

        Assert.Equal([FailedRequest], merged.SelectedFocusedTests);
        Assert.Equal(FailedRequest, merged.FocusedRequest);
        Assert.False(merged.NoApplicableTests);
        Assert.Contains("failed-gate lane breadth deferred to the acceptance gate", merged.MappingReason);
        Assert.Contains("serial_seconds=1200 parallel_full_gate_seconds=500", merged.MappingReason);
    }

    [Fact]
    public void AffordableLane_MergesSiblingsIntoTheFocusedRequest()
    {
        var merged = PreReviewEvidenceContextBuilder.WithFailedGateClasses(
            Unmapped, [(Alias, "FailedTests")], [(Alias, "LaneSibling00Tests"), (Alias, "LaneSibling01Tests")],
            additions => EvaluateFromHistory(additions));

        const string request = FailedRequest + "|FullyQualifiedName~LaneSibling00Tests|FullyQualifiedName~LaneSibling01Tests";
        Assert.Equal([request], merged.SelectedFocusedTests);
        Assert.Equal(request, merged.FocusedRequest);
        Assert.DoesNotContain("deferred to the acceptance gate", merged.MappingReason);
    }

    [Fact]
    public void UnavailableLaneCount_KeepsOtherEvidenceAndNamesTheMissingEstimate()
    {
        const string mappedRequest = "Core.Tests: FullyQualifiedName~MappedTests";
        var context = Unmapped with
        {
            SelectedFocusedTests = [mappedRequest],
            FocusedRequest = mappedRequest,
            NoApplicableTests = false
        };
        var merged = PreReviewEvidenceContextBuilder.WithFailedGateClasses(
            context, [(Alias, "FailedTests")], [(Alias, "LaneSibling00Tests")],
            additions => EvaluateFromHistory(additions, laneCount: 0));

        Assert.Equal([mappedRequest, FailedRequest], merged.SelectedFocusedTests);
        Assert.Equal(mappedRequest + "; " + FailedRequest, merged.FocusedRequest);
        Assert.Contains("failed-gate lane breadth deferred to the acceptance gate", merged.MappingReason);
        Assert.Contains("serial_seconds=30 parallel_full_gate_seconds=unavailable", merged.MappingReason);
    }

    [Fact]
    public void StaticLanesWithoutBalancedPool_WithholdLaneBreadth()
    {
        var repository = SeededGitRepositoryTemplate.CreateCopy();
        try
        {
            var goal = GoalId.New();
            var worktree = GoalWorktrees.WorktreePath(repository, goal);
            var checkout = InfrastructureTestSupport.RunGitProbe(repository, ["worktree", "add", "--detach", worktree, "HEAD"]);
            Assert.True(checkout.Succeeded, checkout.StandardError);
            var config = Directory.CreateDirectory(Path.Combine(worktree, "config"));
            File.WriteAllText(Path.Combine(config.FullName, "acceptance-manifest.json"), """
                {
                  "version": 1,
                  "engine": { "infrastructureTestLanes": [{ "name": "Static", "filter": "FullyQualifiedName~LaneSibling" }] },
                  "checks": []
                }
                """);

            var merged = PreReviewEvidenceContextBuilder.WithFailedGateClasses(
                Unmapped, [(Alias, "FailedTests")], [(Alias, "LaneSiblingTests")],
                additions => FailedGateLaneSerialCostGuard.Read(repository, goal, "HEAD", null, additions));

            Assert.Equal([FailedRequest], merged.SelectedFocusedTests);
            Assert.Equal(FailedRequest, merged.FocusedRequest);
            Assert.Contains("failed-gate lane breadth deferred to the acceptance gate", merged.MappingReason);
            Assert.Contains("serial_seconds=1 parallel_full_gate_seconds=unavailable", merged.MappingReason);
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(repository);
        }
    }

    [Fact]
    public void EqualEstimates_AdmitLane()
    {
        var decision = FailedGateLaneSerialCostGuard.Evaluate(new(50, 200, null), laneCount: 4);

        Assert.True(decision.Run);
    }

    private static FailedGateLaneSerialCostGuard.Decision EvaluateFromHistory(
        IReadOnlyList<(string Alias, string ClassName)> additions, int laneCount = 4)
    {
        var gateClasses = Enumerable.Range(0, 100).Select(index => $"GateTests{index:D2}").ToArray();
        var medians = gateClasses.ToDictionary(name => name, _ => 20d, StringComparer.Ordinal);
        foreach (var (_, className) in additions)
            medians["Example." + className] = 30;
        var inputs = ReverseDependencyEvidenceCostInputs.Compute(additions.Select(item => item.ClassName).ToArray(),
            gateClasses, medians, defaultSeconds: 1, [], DateTimeOffset.UnixEpoch);
        return FailedGateLaneSerialCostGuard.Evaluate(inputs, laneCount);
    }
}
