using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static AttributedFailureDeveloperRouteTests;
using static ConductorDriverTests;

public sealed class FailedTesterOutOfDiffRedRecoveryTests
{
    private const string TestClass = "HostCapacitySlotGitCallerTests";
    private const string TestProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests";
    private const string TestSource = TestProject + "/" + TestClass + ".cs";
    private const string SourceReceipt = "finding-evidence-0b4a3498768813c07c22c784";
    private const string RerunReceipt = "isolated-rerun-receipt";
    private static readonly string[] FailingTests =
    [
        TestClass + ".Release_ProductAndHelperLaunches_RecordsSourceCallers",
        TestClass + ".Release_GeneratedFrames_UsesEnclosingSourceMethods",
        TestClass + ".Release_ProbeLaunch_SkipsProbeInfrastructureFrames",
        TestClass + ".Release_NestedGenericType_PreservesOrdinaryMoveNextMethod"
    ];

    [Fact]
    public void ReplayedFallthroughWithGreenOutOfDiffRerunAdvancesTester()
    {
        using var fixture = new Fixture("green");
        var priorEvents = fixture.Goal.Timeline.Count;

        var result = fixture.Advance();

        var outcome = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        var decision = Assert.IsType<PolicyDecisionRecord>(outcome.Decision);
        Assert.Equal("failed-tester-out-of-diff-red-recovery", decision.Stage);
        Assert.Equal(nameof(FailedGoalRecoveryAction.Hold), decision.Action);
        Assert.Equal("pre-tester-out-of-diff-interference", decision.DiscriminatingEvidence);
        Assert.Contains(new PolicyDecisionFact("targetTaskId", fixture.Tester.Id.Value), decision.Facts);
        Assert.Contains(new PolicyDecisionFact("candidateSha", Candidate), decision.Facts);
        Assert.Contains(new PolicyDecisionFact("sourceReceipt", SourceReceipt), decision.Facts);
        Assert.Contains(new PolicyDecisionFact("rerunReceipt", RerunReceipt), decision.Facts);
        Assert.Contains(new PolicyDecisionFact("failingTests", string.Join(',', FailingTests)), decision.Facts);
        Assert.False(result.WasEscalated);
        Assert.Empty(fixture.Escalations);
        Assert.Equal(WorkTaskStatus.Completed, fixture.Tester.Status);
        Assert.Equal(Candidate, fixture.Tester.LastVerification!.ReviewedCommit);
        Assert.True(fixture.Tester.LastVerification.Succeeded);
        var events = fixture.Goal.Timeline.Skip(priorEvents).ToArray();
        var finding = Assert.Single(events, evt => evt.Kind == ProgressKind.TaskNote && evt.TaskId == fixture.Tester.Id &&
            evt.Message.StartsWith(FailedTesterOutOfDiffRedRecovery.InterferencePrefix, StringComparison.Ordinal));
        Assert.Contains("source_receipt=" + SourceReceipt, finding.Message);
        Assert.Contains("rerun_receipt=" + RerunReceipt, finding.Message);
        Assert.All(FailingTests, identity => Assert.Contains(identity, finding.Message));
        Assert.DoesNotContain("operator action required", outcome.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.All(events, evt => Assert.DoesNotContain("operator action required", evt.Message, StringComparison.OrdinalIgnoreCase));
        Assert.Empty(MarkerRetries(fixture.Goal));
    }

    [Theory]
    [InlineData("green", true, "not-eligible")]
    [InlineData(null, false, "no-rerun-marker")]
    public void DeclinedShapeKeepsFallthroughEscalation(string? rerun, bool inDiff, string expectedReason)
    {
        using var fixture = new Fixture(rerun, inDiff);
        var decline = Assert.IsType<FailedTesterOutOfDiffRedDecision.Decline>(fixture.Decide());
        Assert.Equal(expectedReason, decline.Reason);

        var result = fixture.Advance();

        var outcome = Assert.IsType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
        Assert.Equal("failed-terminal-fallthrough", outcome.Decision!.DiscriminatingEvidence);
        Assert.Contains("operator action required", outcome.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(outcome.Reason, Assert.Single(fixture.Escalations));
        Assert.Equal(WorkTaskStatus.Failed, fixture.Tester.Status);
        Assert.DoesNotContain(fixture.Goal.Timeline, evt =>
            evt.Message.StartsWith(FailedTesterOutOfDiffRedRecovery.InterferencePrefix, StringComparison.Ordinal));
        Assert.Empty(MarkerRetries(fixture.Goal));
    }

    [Fact]
    public void RedOutOfDiffRerunRoutesDeveloperOnceThenDeclines()
    {
        using var fixture = new Fixture("red");
        var route = Assert.IsType<FailedTesterOutOfDiffRedDecision.Route>(fixture.Decide()).Decision;
        Assert.Equal(fixture.Developer.Id, route.DeveloperTaskId);
        Assert.All(FailingTests, identity => Assert.Contains(identity, route.Feedback!));
        Assert.Contains("source_receipt=" + SourceReceipt, route.Feedback!);
        Assert.Contains(RerunReceipt, route.Feedback!);

        fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Developer.Id, route.Feedback!, RetryCause.NewTestFinding);
        PassVerification(fixture.Kernel, fixture.Goal, fixture.Developer, hasCommittedChanges: true);
        fixture.FailTester();

        var repeat = Assert.IsType<FailedTesterOutOfDiffRedDecision.Decline>(fixture.Decide());
        Assert.Equal(SoloHoldReasons.AlreadyRouted, repeat.Reason);
        Assert.Single(MarkerRetries(fixture.Goal));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
        private readonly string _worktree;
        private readonly string[] _changedPaths;
        public AgentOrchestratorKernel Kernel { get; } = new();
        public TaskSpec Developer { get; } = new(TaskId.New(), "Implement", AgentRole.Developer);
        public TaskSpec Tester { get; } = new(TaskId.New(), "Verify", AgentRole.Tester);
        public Goal Goal { get; }
        public List<string> Escalations { get; } = [];

        public Fixture(string? rerun, bool inDiff = false)
        {
            _changedPaths =
            [
                "src/Mcg.AgentOrchestrator.App/Cli/CliCommandHelp.cs",
                "src/Mcg.AgentOrchestrator.App/Cli/CliArgumentParser.CommandCatalog.cs",
                "src/Mcg.AgentOrchestrator.App/Cli/CliInspectionQueryCommand.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Reporting/GateLandingsReport.cs",
                inDiff ? TestSource : "tests/Mcg.AgentOrchestrator.Infrastructure.Cli.Tests/GateStatsLandingsTests.cs"
            ];
            Goal = Kernel.CreateGoal("Replay 4a437d16 Tester recovery", [Developer, Tester]);
            Kernel.ActivateGoal(Goal.Id, DefaultAgents());
            _worktree = GoalWorktrees.WorktreePath(_root.FullName, Goal.Id);
            var project = Path.Combine(_worktree, TestProject);
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(_worktree, TestSource), $"public class {TestClass} {{ }}");

            PassVerification(Kernel, Goal, Developer, hasCommittedChanges: true);
            FailTester();
            Kernel.RecordFindingEvidenceRun(Goal.Id, Tester.Id, PreTesterEvidenceIndexLines.FormatMarker(
                new("red", Candidate, SourceReceipt, ["Infrastructure.Tests:" + TestClass], [], null, FailingTests)));
            if (rerun is not null)
                Kernel.RecordFindingEvidenceRun(Goal.Id, Tester.Id, new PreTesterOutOfDiffRerunMarker(
                    Candidate, SourceReceipt, RerunReceipt, rerun, FailingTests,
                    new Dictionary<string, IReadOnlyList<string>>(), "blocking").Format());
        }

        public void FailTester()
        {
            DispatchTask(Kernel, Goal, Tester, "verify", workingDirectory: _worktree);
            Kernel.RecordDispatchExecutionResult(Goal.Id, Tester.Id, new("verify", _worktree, 0,
                "WORKER_RESULT:\nfiles: none\ntests: fail - retained evidence\nblockers: none\nEND_WORKER_RESULT",
                "", DateTimeOffset.UtcNow, WorkerResultPresent: true, DispatchStartedAt: Tester.LastDispatch!.DispatchedAt));
            Assert.Equal(WorkTaskStatus.Failed, Tester.Status);
        }

        public FailedTesterOutOfDiffRedDecision Decide() =>
            FailedTesterOutOfDiffRedRecovery.Decide(Goal, Tester, Candidate, _changedPaths, _worktree, _root.FullName);

        public ConductorAdvanceResult Advance()
        {
            var policy = ConductorAutonomyPolicy.Permissive;
            var driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getPreReviewEvidenceContext: _ => NoPreReviewContext(Candidate), getLandingFileScopes: _ => _changedPaths,
                dispatchAndStart: _ => throw new InvalidOperationException("This recovery must not start a worker."),
                executionDirectory: _root.FullName, writeEscalation: (_, _, reason) => Escalations.Add(reason));
            driver.BeginTick(Kernel, 1);
            var facts = driver.BuildFailedGoalRecoveryFacts(Goal, policy, GoalLifecycleState.Failed)
                .WithReviewContractObservation(null).WithVerifyingFindingObservation(null);
            Assert.Equal("failed-terminal-fallthrough", FailedGoalRecoveryPolicy.Evaluate(facts).DiscriminatingEvidence);
            Assert.Null(AttributedFailureDeveloperRoute.ReadTesterReceipt(Goal, Tester, Candidate));
            return driver.AdvanceOnce(Goal, policy);
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
