using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using static ConductorDriverSharedHelpers;

public sealed partial class ConductorDriverTestsFindingEvidence
{
    [Xunit.Fact]
    public async Task MethodOnlyRevertArm_UsesClassAndNameFilterAndReceiptMatchesRequest()
    {
        const string owner = "ConductorBatchLoopTestsStartupBuildLag";
        const string method = "Run_IncumbentReceivesBlockedHeadAndSchedulesOnlyAfterMainAdvances";
        const string filter = $"FullyQualifiedName={owner}&Name~{method}";
        using var fixture = new SourceRevertedProbeFixture(
            candidateTest: $"public class {owner} {{ [Xunit.Fact] public void {method}() {{ }} }}");
        var request = new FindingEvidenceRequest([new("Core.Tests", $"FullyQualifiedName~{method}")],
            FindingEvidenceNegativeControl.RevertSrc);
        var requestText = ConductorDriver.FormatFindingEvidenceSelection(Assert.Single(request.Selections));
        var launches = new List<(bool Reverted, string[] Arguments)>();
        var verifier = new GoalAcceptanceVerifier((arguments, root, _) =>
        {
            var resultsIndex = Array.IndexOf(arguments, "--results-directory");
            if (resultsIndex < 0) return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Built"));
            var reverted = !string.Equals(root, fixture.Root, StringComparison.OrdinalIgnoreCase);
            launches.Add((reverted, arguments));
            var directory = arguments[resultsIndex + 1];
            Directory.CreateDirectory(directory);
            var fileName = arguments[Array.IndexOf(arguments, "--report-trx-filename") + 1];
            var outcome = reverted ? "Failed" : "Passed";
            File.WriteAllText(Path.Combine(directory, fileName), $"""
                <TestRun><TestDefinitions><UnitTest id="case"><TestMethod className="{owner}" name="{method}"/></UnitTest></TestDefinitions>
                <Results><UnitTestResult testId="case" testName="{owner}.{method}" outcome="{outcome}"/></Results>
                <ResultSummary outcome="{outcome}"><Counters total="1" executed="1" passed="{(reverted ? 0 : 1)}" failed="{(reverted ? 1 : 0)}"/></ResultSummary></TestRun>
                """);
            return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(reverted ? 1 : 0, outcome));
        });

        var (_, goal) = SoftwareGoal();
        var task = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
        var evidence = await fixture.RunAsync(verifier, paths: null, selector: $"FullyQualifiedName~{method}");

        Assert.Equal(FindingEvidenceNegativeControlOutcome.Demonstrated, evidence.NegativeControlOutcome);
        Assert.Collection(launches, launch => Assert.False(launch.Reverted), launch => Assert.True(launch.Reverted));
        Assert.All(launches, launch =>
        {
            var classIndex = Array.IndexOf(launch.Arguments, "--filter-class");
            var methodIndex = Array.IndexOf(launch.Arguments, "--filter-method");
            Assert.True(classIndex >= 0);
            Assert.True(methodIndex >= 0);
            Assert.Equal(owner, launch.Arguments[classIndex + 1]);
            Assert.Equal($"*{method}*", launch.Arguments[methodIndex + 1]);
        });
        var arms = Assert.IsAssignableFrom<IReadOnlyList<FocusedEvidenceArmRunResult>>(evidence.Arms);
        Assert.All(arms, arm => Assert.EndsWith(filter, Assert.Single(arm.Checks).Name, StringComparison.Ordinal));
        var identity = ConductorDriver.BuildFindingEvidenceIdentity(request);
        var finding = EvidenceFindingWithRequest("Verify the reverted source", "method-only-revert") with { EvidenceRequest = request };
        var group = new FindingEvidenceRequestGroup(identity, requestText, request, [finding]);
        var batch = Assert.Single(FindingEvidenceRoundPlanner.BuildFindingEvidenceBatches([group]));
        const string round = "method-only-round";
        const string basis = "method-only-basis";
        var dispositions = FindingEvidenceRoundPlanner.BuildInitialRequestDispositions([batch], batch, fixture.CandidateSha, round, basis);
        var receiptId = ConductorDriver.CreateFindingEvidenceReceiptId(fixture.CandidateSha, round, identity, basis);
        var (receipt, _) = FindingEvidenceRequestCompletion.PrepareReceipt(goal, task, batch, evidence, receiptId,
            fixture.CandidateSha, round, basis, arms.Select(ConductorDriver.CreateFindingEvidenceArmReceipt).ToArray(),
            dispositions, homeRepository: true, supersededByActionableRed: null);

        Assert.Equal(FindingEvidenceArmDisposition.Red,
            Assert.Single(receipt.Arms!, arm => arm.Arm == FindingEvidenceArm.SourceReverted).Disposition);
        Assert.Equal(identity, ConductorDriver.BuildFindingEvidenceIdentity(receipt.Request));
        Assert.Equal(identity, Assert.Single(receipt.RequestDispositions!).RequestIdentity);
        Assert.Equal(receiptId, receipt.ReceiptId);
    }

    public static TheoryData<FindingEvidenceNotHonouredReason?, int> FindingEvidenceRefusalDispositionCases => new()
    {
        { FindingEvidenceNotHonouredReason.Unknown, 0 },
        { FindingEvidenceNotHonouredReason.UnsupportedProject, 0 },
        { FindingEvidenceNotHonouredReason.UnparseableSelection, 0 },
        { FindingEvidenceNotHonouredReason.CandidateShaMissing, 1 },
        { FindingEvidenceNotHonouredReason.ExecutorUnavailable, 1 },
        { FindingEvidenceNotHonouredReason.SelectionApparatusFailure, 1 },
        { FindingEvidenceNotHonouredReason.RunFailed, 1 },
        { FindingEvidenceNotHonouredReason.SupersededByActionableRed, 0 },
        { FindingEvidenceNotHonouredReason.PerRoundCap, 0 },
        { FindingEvidenceNotHonouredReason.SelectorMatchedZeroTests, 0 },
        { null, 0 },
        { (FindingEvidenceNotHonouredReason)int.MaxValue, 0 }
    };

    [Xunit.Theory]
    [Xunit.MemberData(nameof(FindingEvidenceRefusalDispositionCases))]
    public void PriorFindingEvidenceRefusalDispositionControlsNextRound(
        FindingEvidenceNotHonouredReason? reason,
        int expectedFocusedRuns)
    {
        var (kernel, goal) = SoftwareGoal();
        var reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
        foreach (var task in goal.Tasks.Where(task => task.RequiredRole != AgentRole.Reviewer))
        {
            PassVerification(kernel, goal, task);
        }

        var finding = EvidenceFindingWithRequest(
            "A prior refusal must control whether focused evidence is requested again.",
            id: "prior-refusal-disposition");
        FailReviewerNeedsWork(kernel, goal, reviewer, "focused evidence required", findings: [finding]);
        kernel.RecordFindingEvidenceOutcome(
            goal.Id,
            reviewer.Id,
            finding.StableId,
            new FindingEvidenceOutcome(Honoured: false, Reason: reason));
        var focusedRuns = 0;
        var driver = MakeDriver(
            getPreReviewEvidenceContext: _ => NoPreReviewContext("abc1234"),
            runFocusedEvidence: (_, request) =>
            {
                focusedRuns++;
                return new FocusedEvidenceRunResult(request, true, true, "focused evidence passed", []);
            },
            retryTask: (goalId, taskId, message) => kernel.RetryTask(goalId, taskId, message),
            retryTaskWithRoundKind: (goalId, taskId, message, roundKind) =>
                kernel.RetryTask(goalId, taskId, message, retryRoundKind: roundKind),
            recordFindingEvidenceOutcome: (goalId, taskId, findingId, outcome, receipt) =>
                kernel.RecordFindingEvidenceOutcome(goalId, taskId, findingId, outcome, receipt));

        driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

        Assert.Equal(expectedFocusedRuns, focusedRuns);
    }
}
