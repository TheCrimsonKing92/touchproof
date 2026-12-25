using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class FocusedEvidenceDerivedTimeoutTests
{
    [Theory]
    [InlineData(1, 897.7, true, 23)]
    [InlineData(2, 897.7, false, 10)]
    [InlineData(5, 897.7, false, null)]
    [InlineData(1, 300, true, 10)]
    [InlineData(5, 80, true, null)]
    [InlineData(5, 80.1, true, 11)]
    public void ResolverUsesWindowMaximumOnlyForCompleteHistory(int count, double seconds, bool complete, int? expected)
    {
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var project = Path.Combine(root, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests");
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            var classes = Enumerable.Range(1, count).Select(index => $"FamilyTests{index}").ToArray();
            File.WriteAllText(Path.Combine(project, "Family.cs"),
                string.Join(Environment.NewLine, classes.Select(name => $"public class {name} {{ }}")));
            foreach (var (attempt, duration) in new[] { ("first", 10d), ("loaded", seconds), ("last", 20d) })
            {
                Assert.Null(AcceptanceClassDurationHistoryStore.RecordAttempt(root, attempt,
                    classes.Take(complete ? count : count - 1).Select(name =>
                        new AcceptanceClassDurationHistoryStore.Sample(attempt, "Balanced 1", name, duration)).ToArray(),
                    20, true, true));
            }

            Assert.True(GoalAcceptanceVerifier.TryBuildFocusedEvidenceChecks(
                "Infrastructure.Tests: FullyQualifiedName~FamilyTests", new AcceptanceGateEngineSettings(), root,
                out var checks, out _, out var rejection), rejection.Detail);
            var check = Assert.Single(checks);
            Assert.Equal(count, Assert.Single(check.FocusedEvidenceMatchedClasses).ClassNames.Count);
            Assert.Equal(expected, check.TimeoutMinutes);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("acceptance-check-timeout: focused elapsed=23.1m budget=23m", true)]
    [InlineData("acceptance-check-capture-limit: focused elapsed=23.1m budget=23m", false)]
    [InlineData("exit 1 elapsed=23.1m budget=23m", false)]
    public void ChargedTimeoutSettlesOnlyTheMatchingCandidateAndRound(string name, bool timedOut)
    {
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
        var goal = kernel.CreateGoal("Focused evidence", [task]);
        var request = new FindingEvidenceRequest([new FindingEvidenceSelection("Infrastructure.Tests", "AlphaTests")]);
        var identity = ConductorDriver.BuildFindingEvidenceIdentity(request);
        var group = new FindingEvidenceRequestGroup(identity, identity, request,
            [new("alpha", ReviewFindingState.Open, new("tests/fixture.cs", "alpha"), "Evidence needed.")]);
        var batch = new FindingEvidenceBatch(identity, identity, request, group.Findings, [group]);
        var receipt = ConductorDriver.CreateFindingEvidenceReceiptId("candidate", "round", identity, "basis");
        var result = new FocusedEvidenceRunResult(identity, false, false, "failed", [new(name, false, -1, null)]);
        var fields = FindingRoundBatchCoordinator.TimeoutCheckpointFields(result);
        kernel.RecordFindingEvidenceRun(goal.Id, task.Id,
            $"{FindingRoundBatchCoordinator.FailedAttemptRunPrefix}one; finding_id=alpha; candidate_sha=candidate; " +
            $"receipt_id={receipt}; execution_basis=basis; reason=run-failed;{fields}");

        FindingRoundBatchPlan Plan(string candidate, string round) =>
            FindingRoundBatchSchedule.Plan([batch], task.Id, [], candidate, round, "basis", goal.Timeline);
        var plan = Plan("candidate", "round");
        if (!timedOut)
        {
            Assert.Empty(fields);
            Assert.Same(batch, Assert.Single(plan.Executable));
            Assert.Empty(plan.Unavailable);
            return;
        }

        Assert.Empty(plan.Executable);
        var settled = Assert.Single(plan.Unavailable);
        Assert.Equal(1, settled.Count);
        Assert.Equal(receipt, settled.ReceiptId);
        Assert.Same(batch, Assert.Single(Plan("next", "round").Executable));
        Assert.Same(batch, Assert.Single(Plan("candidate", "next").Executable));
        var decision = FindingRoundBatchSchedule.BuildRunCapDecision(goal, task, batch, settled.Count,
            settled.ReceiptId, "candidate", "round",
            (goalId, taskId, message) => kernel.RecordFindingEvidenceRequest(goalId, taskId, message));
        Assert.Contains("timed out", decision.Evidence, StringComparison.Ordinal);
        Assert.Contains("budget=23m", decision.Evidence, StringComparison.Ordinal);
        Assert.Contains("elapsed=23.1m", decision.Evidence, StringComparison.Ordinal);
    }
}
