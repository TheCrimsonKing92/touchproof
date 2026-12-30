using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class GoalTargetImpactPlanScopeStageTimingTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Theory]
    [InlineData(7, 4, 0, 0)]
    [InlineData(0, 0, 9, 5)]
    public void WalkAttributesPlannerAndHeadReadTime(int planWall, int planCpu, int headWall, int headCpu)
    {
        var (kernel, goal) = SimpleGoal();
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            MainBranchGitRepositoryTemplate.CopyTo(root, includeSkillCatalog: false);
            var worktree = GoalWorktrees.Ensure(root, goal.Id, trunkBranch: "main");
            var head = Assert.IsType<string>(ConductorDriver.TryResolveGitHead(worktree));
            var clock = new RecordingTimeProvider();
            var cpu = TimeSpan.Zero;
            var memo = new TickTestImpactPlanMemo((_, _) =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(planWall));
                cpu += TimeSpan.FromMilliseconds(planCpu);
                return new RepositoryTestImpactPlan(false, false, "fixture", []);
            });
            var driver = MakeDriver(createWorkspace: visited =>
            {
                ConductorTickStepLedger.ObserveWalkSubstepCandidate(head);
                GoalTargetImpactPlanScope.BuildEvidenceContext(visited, root, "main", null, root, memo, path =>
                {
                    clock.Advance(TimeSpan.FromMilliseconds(headWall));
                    cpu += TimeSpan.FromMilliseconds(headCpu);
                    return ConductorDriver.TryResolveGitHead(path);
                });
                return worktree;
            });
            var loop = new ConductorBatchLoop(processCpuTime: () => cpu).WithDiagnosticTimeProvider(clock);

            var tick = ConductorLoopStepFixture.OneTick(loop, kernel, driver);
            var line = ConductorLoopStepFixture.Phase(tick, "per-goal-walk");

            Assert.Equal(1, tick.Advanced);
            var totals = line.Split(" walk_substeps=", StringSplitOptions.None)[1].Split(' ')[0].Split(',');
            Assert.Contains($"candidate-context-plan:{planWall}:{planCpu}:1", totals);
            Assert.Contains($"candidate-context-head-read:{headWall}:{headCpu}:1", totals);
            Assert.Contains("candidate-context-changed-files:0:0:1", totals);
            Assert.Contains("candidate-context-memo-candidate:0:0:1", totals);
            Assert.Contains("candidate-context-classify:0:0:1", totals);
            Assert.Contains("candidate-context-breadth-bound:0:0:1", totals);
            Assert.Contains("candidate-context-cost-gate:0:0:1", totals);
            Assert.Contains("candidate-context-build:0:0:1", totals);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }
}
