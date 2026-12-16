using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static LandingExecutorTests;

// Each test uses its own landing repository and store. The loop collection owns build-slot state.
[Collection(TestCollections.DotnetBuildSlots)]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class ConductorBatchLoopTestsStartupBuildLag(ITestOutputHelper output)
    : ConductorBatchLoopTests(output)
{
    private const string EnginePath = "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.cs";
    private const string DocsPath = "docs/landing.md";
    private const string Phase = "startup-build-lag-relaunch";
    private const string FirstGoalId = "11111111222233334444555555555555";
    private const string LastGoalId = "aaaaaaaa222233334444555555555555";
    private const string IntegrationDate = "2026-01-02T00:00:00Z";

    [Fact]
    public void Detect_LaggingBuild_UsesNewestValidIntegrationAndEntireDiff()
    {
        var root = CreateGitRepository();
        try
        {
            var running = ReadGit(root, "rev-parse", "HEAD");
            ReadGit(root, "update-ref", "refs/remotes/origin/main", running);
            AppendCommit(root, EnginePath, "changed before the integrations");
            Integrate(root, FirstGoalId, "docs/earlier.md");
            Integrate(root, LastGoalId, DocsPath);
            ReadGit(root, "commit", "--allow-empty", "-m", "Integrate goal/not-a-goal-id");
            var main = ReadGit(root, "rev-parse", "HEAD");

            var receipt = StartupBuildLagRelaunchDetector.Detect(root, "main", running[..12], [FirstGoalId, LastGoalId]);

            Assert.NotNull(receipt);
            Assert.Equal(LastGoalId, receipt.GoalId);
            Assert.Equal(["docs/earlier.md", DocsPath, EnginePath], receipt.ChangedFiles);
            Assert.Equal(main, receipt.LandingSha);
            Assert.Equal(running, receipt.PreviousMainSha);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Theory]
    [InlineData(true, "2026-01-01T00:00:00Z", LastGoalId)]
    [InlineData(false, "2026-01-03T00:00:00Z", LastGoalId)]
    [InlineData(false, "2026-01-01T00:00:00Z", FirstGoalId)]
    public void Detect_MergedHistory_UsesAncestryThenCommitterDate(
        bool sideDescends, string sideCommitterDate, string expectedGoalId)
    {
        var root = CreateGitRepository();
        try
        {
            var running = ReadGit(root, "rev-parse", "HEAD");
            var firstParent = CommitAt(root, $"Integrate goal/{FirstGoalId[..8]}", IntegrationDate, running);
            var sideBase = sideDescends ? CommitAt(root, "Maintenance", IntegrationDate, firstParent) : running;
            var side = CommitAt(root, $"Integrate goal/{LastGoalId[..8]}", sideCommitterDate, sideBase);
            var main = CommitAt(root, "Merge side history", IntegrationDate, firstParent, side);
            ReadGit(root, "update-ref", "refs/heads/main", main);

            var receipt = StartupBuildLagRelaunchDetector.Detect(root, "main", running, [FirstGoalId, LastGoalId]);

            Assert.NotNull(receipt);
            Assert.Equal(expectedGoalId, receipt.GoalId);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void Detect_IncomparableGoalsWithEqualCommitterDates_UsesObjectId()
    {
        var root = CreateGitRepository();
        try
        {
            var running = ReadGit(root, "rev-parse", "HEAD");
            var first = CommitAt(root, $"Integrate goal/{FirstGoalId[..8]}", IntegrationDate, running);
            var second = CommitAt(root, $"Integrate goal/{LastGoalId[..8]}", IntegrationDate, running);
            var expectedGoal = string.CompareOrdinal(first, second) > 0 ? FirstGoalId : LastGoalId;
            var mergeHeads = new[]
            {
                CommitAt(root, "Merge side history", IntegrationDate, first, second),
                CommitAt(root, "Merge side history", IntegrationDate, second, first)
            };

            foreach (var main in mergeHeads)
            {
                ReadGit(root, "update-ref", "refs/heads/main", main);
                var receipt = StartupBuildLagRelaunchDetector.Detect(root, "main", running, [FirstGoalId, LastGoalId]);
                Assert.NotNull(receipt);
                Assert.Equal(expectedGoal, receipt.GoalId);
            }
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("unknown")]
    [InlineData("main^{commit}")]
    [InlineData("ffffffffffffffffffffffffffffffffffffffff")]
    public void Detect_UnknownBuild_ReturnsNoReceipt(string? running)
    {
        var root = CreateGitRepository();
        try
        {
            Integrate(root, FirstGoalId, EnginePath);

            Assert.Null(StartupBuildLagRelaunchDetector.Detect(root, "main", running, [FirstGoalId]));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void Detect_BuildMatchesMain_ReturnsNoReceipt()
    {
        var root = CreateGitRepository();
        try
        {
            var main = Integrate(root, FirstGoalId, EnginePath);

            Assert.Null(StartupBuildLagRelaunchDetector.Detect(root, "main", main, [FirstGoalId]));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void Detect_DivergentBuild_ReturnsNoReceipt()
    {
        var root = CreateGitRepository();
        try
        {
            AddGoalBranchCommit(root, "build-side", "side.txt", "divergent build");
            var side = ReadGit(root, "rev-parse", "build-side");
            Integrate(root, FirstGoalId, EnginePath);

            Assert.Null(StartupBuildLagRelaunchDetector.Detect(root, "main", side, [FirstGoalId]));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void Detect_IntervalHasNoIntegration_ReturnsNoReceipt()
    {
        var root = CreateGitRepository();
        try
        {
            var running = Integrate(root, FirstGoalId, DocsPath);
            AppendCommit(root, EnginePath, "unrelated change after build");
            ReadGit(root, "commit", "--allow-empty", "-m", "Maintenance", "-m", $"Integrate goal/{LastGoalId[..8]}");

            Assert.Null(StartupBuildLagRelaunchDetector.Detect(root, "main", running, [FirstGoalId, LastGoalId]));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void Run_RuntimeLandingAhead_SchedulesOnFirstTickAndRequestsOnce()
    {
        var root = CreateGitRepository();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateVerifiedSimpleGoal(kernel, "Previously integrated runtime change");
            kernel.CompleteGoal(goal.Id, "Already landed");
            var running = ReadGit(root, "rev-parse", "HEAD");
            Integrate(root, goal.Id.Value, EnginePath);
            var requests = new List<ConductorSelfRelaunchRequest>();
            var loop = new ConductorBatchLoop(measuredSweep: _ => null, workspace: OrchestratorWorkspace.ForDirectory(root),
                selfRelaunch: request => RecordHandoff(requests, request), runningBuildCommit: running);

            var text = AsyncLocalConsoleRouter.Capture(() => loop.Run(kernel, MakeDriver(land: UnexpectedLanding),
                ConductorAutonomyPolicy.Conservative, Path.Combine(root, ".stop"), maxIterations: 2));

            Assert.StartsWith($"LOOP_RELAUNCH_SCHEDULED tick=1 goal={goal.Id.Value} ", Assert.Single(Decisions(text)));
            var request = Assert.Single(requests);
            Assert.Equal(goal.Id.Value, request.GoalId);
            Assert.Equal(1, request.Tick);
            Assert.Equal([EnginePath], request.ChangedFiles);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public async Task Run_DocumentationLandingAhead_LogsOneDecisionAcrossThreeTicks()
    {
        var root = CreateGitRepository();
        try
        {
            var (kernel, _) = SimpleGoal("Keep the watch loop active");
            var goal = CreateVerifiedSimpleGoal(kernel, "Previously integrated docs");
            kernel.CompleteGoal(goal.Id, "Already landed");
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(kernel);
            var running = ReadGit(root, "rev-parse", "HEAD");
            Integrate(root, goal.Id.Value, DocsPath);
            var requests = new List<ConductorSelfRelaunchRequest>();
            var ticks = new List<int>();
            var comparisons = 0;
            var policy = ConductorAutonomyPolicy.Conservative;
            var driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getRunningCount: () => policy.MaxConcurrentPaidWorkers, land: UnexpectedLanding);
            var loop = new ConductorBatchLoop(measuredSweep: _ => null, workspace: workspace,
                selfRelaunch: request => RecordHandoff(requests, request), runningBuildCommit: running,
                janitorialPhaseProbe: phase => { if (phase == Phase) comparisons++; });

            var text = AsyncLocalConsoleRouter.Capture(() => loop.Run(kernel, driver, policy, Path.Combine(root, ".stop"),
                maxIterations: 3, watchInterval: TimeSpan.FromSeconds(1), sleepFunc: _ => false, onTick: tick => ticks.Add(tick.Tick)));

            Assert.Equal([1, 2, 3], ticks);
            Assert.Equal(3, comparisons);
            Assert.StartsWith($"LOOP_RELAUNCH_NOT_REQUIRED tick=1 goal={goal.Id.Value} changedFiles=1 classification=documentation ",
                Assert.Single(Decisions(text)));
            Assert.Empty(requests);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public async Task Run_LiveLandingAlreadyHandled_DeduplicatesTheNextEligibleComparison()
    {
        var root = CreateGitRepository();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateVerifiedSimpleGoal(kernel, "Land the runtime change live");
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(kernel);
            var running = ReadGit(root, "rev-parse", "HEAD");
            string? integrated = null;
            var liveLandings = 0;
            var driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                land: candidate =>
                {
                    integrated = Integrate(root, candidate.Id.Value, EnginePath);
                    return new LandingResult(candidate.Id.Value, candidate.Id.Value[..8], new LandingDecision.Promote(),
                        "integration", true, "Landed", integrated, [EnginePath]);
                }, getLandingFileScopes: _ => [EnginePath]);
            driver.SuccessfulLandingSink = _ => liveLandings++;
            var comparisons = new List<string?>();
            var requests = new List<ConductorSelfRelaunchRequest>();
            var loop = new ConductorBatchLoop(measuredSweep: _ => null, workspace: workspace,
                selfRelaunch: request => RecordHandoff(requests, request), runningBuildCommit: running,
                janitorialPhaseProbe: phase => { if (phase == Phase) comparisons.Add(integrated); });
            var stopPath = Path.Combine(root, ".stop");

            var live = AsyncLocalConsoleRouter.Capture(() => loop.Run(kernel, driver,
                ConductorAutonomyPolicy.Conservative, stopPath, maxIterations: 2));

            Assert.Equal(1, liveLandings);
            Assert.NotNull(integrated);
            Assert.Null(Assert.Single(comparisons)); // Tick 2 drains the live request.
            Assert.StartsWith($"LOOP_RELAUNCH_SCHEDULED tick=1 goal={goal.Id.Value} ", Assert.Single(Decisions(live)));

            // The fake handoff ends Run without replacing the build or the process-local decision set.
            var recovered = AsyncLocalConsoleRouter.Capture(() => loop.Run(kernel, MakeDriver(land: UnexpectedLanding),
                ConductorAutonomyPolicy.Conservative, stopPath, maxIterations: 1));

            Assert.Equal([null, integrated], comparisons);
            Assert.Empty(Decisions(recovered));
            Assert.Equal(goal.Id.Value, Assert.Single(requests).GoalId);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public async Task Run_IncumbentReceivesBlockedHeadAndSchedulesOnlyAfterMainAdvances()
    {
        var root = CreateGitRepository();
        try
        {
            var (kernel, _) = SimpleGoal("Keep the watch loop active");
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            var blockedGoal = CreateVerifiedSimpleGoal(kernel, "Blocked runtime change");
            kernel.CompleteGoal(blockedGoal.Id, "Already landed");
            var nextGoal = CreateVerifiedSimpleGoal(kernel, "Next runtime change");
            kernel.CompleteGoal(nextGoal.Id, "Already landed");
            await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(kernel);
            var running = ReadGit(root, "rev-parse", "HEAD");
            var blocked = Integrate(root, blockedGoal.Id.Value, EnginePath);
            var ticksBeforeAdvance = new List<int>();
            var requests = new List<ConductorSelfRelaunchRequest>();
            var incumbentLog = string.Empty;
            var host = new ScriptedChildHost((child, index) =>
            {
                if (index == 0)
                    return new("max-duration", 1, 0, RestartRequested: true);

                incumbentLog = RunSupervisedFixtureLoop(child, kernel, workspace, running, request => RecordHandoff(requests, request),
                    maxIterations: 5, onTick: tick =>
                    {
                        if (tick.Tick > 3) return;
                        ticksBeforeAdvance.Add(tick.Tick);
                        if (tick.Tick == 3)
                            Integrate(root, nextGoal.Id.Value, "src/Mcg.AgentOrchestrator.App/NextRuntimeChange.cs");
                    }).Text;
                return new("stop-file", 5, 0, RestartRequested: false);
            });
            // An unavailable store inventory blocks the staged build before it can launch.
            var supervisor = new ConductorContinuitySupervisor(host, new SqliteRunEventStore(workspace.RunEventStorePath),
                stageSuccessor: _ => new(root, Path.Combine(root, "candidate.dll"), blocked, blocked, "self-check=true"));

            Assert.Equal(0, await supervisor.RunAsync(["conduct", "--loop"], root,
                Path.Combine(workspace.OrchestratorDirectory, "continuity"), "default", "default"));

            Assert.Equal(2, host.Requests.Count);
            Assert.Equal(blocked, CliCommandHandlers.GetFlagValue(host.Requests[1].Arguments, "--home-build-blocked-commit"));
            Assert.Equal([1, 2, 3], ticksBeforeAdvance);
            Assert.StartsWith($"LOOP_RELAUNCH_SCHEDULED tick=4 goal={nextGoal.Id.Value} ", Assert.Single(Decisions(incumbentLog)));
            Assert.Equal(nextGoal.Id.Value, Assert.Single(requests).GoalId);
            Assert.DoesNotContain("LOOP_JANITORIAL_FAILED", incumbentLog, StringComparison.Ordinal);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "CrossTick")]
    public async Task Run_ExhaustedHeadDoesNotRearmInRestartedIncumbent(bool failInSupervisor)
    {
        var root = CreateGitRepository();
        try
        {
            var (kernel, _) = SimpleGoal("Keep the watch loop active");
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            var goal = CreateVerifiedSimpleGoal(kernel, "Runtime change that exhausts relaunch retries");
            kernel.CompleteGoal(goal.Id, "Already landed");
            await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(kernel);
            var running = ReadGit(root, "rev-parse", "HEAD");
            var exhausted = Integrate(root, goal.Id.Value, EnginePath);
            var attemptCount = 1 + PendingSelfRelaunchState.MaxSelfRelaunchRetries;
            var restartingAt = failInSupervisor ? attemptCount : 1;
            var logs = new List<string>();
            var requests = new List<ConductorSelfRelaunchRequest>();
            var restartedTicks = new List<int>();
            var staged = 0;
            var delegated = ConductorSelfRelaunch.CreateSupervisorDelegated();
            var restartHost = new ScriptedChildHost((child, index) =>
            {
                if (index == restartingAt)
                {
                    var restart = RunSupervisedFixtureLoop(child, kernel, workspace, running,
                        request => RecordHandoff(requests, request), maxIterations: 3,
                        onTick: tick => restartedTicks.Add(tick.Tick));
                    logs.Add(restart.Text);
                    return new("stop-file", restart.Summary.Ticks, 0, RestartRequested: false);
                }

                var previous = RunSupervisedFixtureLoop(child, kernel, workspace, running, request =>
                {
                    requests.Add(request);
                    return failInSupervisor ? delegated(request) : ConductorSelfRelaunchResult.PreparationFailed("stage", "fixture failure");
                }, maxIterations: attemptCount + 2);
                logs.Add(previous.Text);
                return failInSupervisor
                    ? ConductorContinuityExitArtifactFactory.FromLoopSummary(previous.Summary, delegateSelfRelaunchToSupervisor: true)
                    : new("max-duration", previous.Summary.Ticks, 0, RestartRequested: true);
            });
            var events = new List<string>();
            var supervisor = new ConductorContinuitySupervisor(restartHost, new SqliteRunEventStore(workspace.RunEventStorePath),
                stageSuccessor: failInSupervisor ? _ =>
                {
                    staged++;
                    throw new ConductorSelfRelaunchPreparationException("stage", "fixture failure");
                } : null,
                appendConductEvent: (_, _, line) => events.Add(line));

            Assert.Equal(0, await supervisor.RunAsync(["conduct", "--loop"], root,
                Path.Combine(workspace.OrchestratorDirectory, "continuity"), "default", "default"));

            Assert.Equal(restartingAt + 1, restartHost.Requests.Count);
            Assert.Equal(failInSupervisor ? attemptCount : 0, staged);
            var givenUp = Assert.Single(events.Concat(logs.SelectMany(text => text.Split('\n'))),
                line => line.StartsWith("LOOP_RELAUNCH_GIVEN_UP ", StringComparison.Ordinal));
            Assert.Contains($"goal={goal.Id.Value} retries={PendingSelfRelaunchState.MaxSelfRelaunchRetries}/", givenUp, StringComparison.Ordinal);
            Assert.Equal(exhausted, ReadGit(root, "rev-parse", "HEAD"));
            Assert.Equal([1, 2, 3], restartedTicks);
            Assert.Empty(Decisions(logs[^1]));
            Assert.DoesNotContain("LOOP_JANITORIAL_FAILED", logs[^1], StringComparison.Ordinal);
            Assert.Equal(attemptCount, requests.Count);
            Assert.All(requests, request => Assert.Equal(goal.Id.Value, request.GoalId));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private sealed class ScriptedChildHost(Func<ConductorSupervisorProcessRequest, int, ConductorContinuityExitArtifact> run)
        : IConductorSupervisorProcessHost
    {
        internal List<ConductorSupervisorProcessRequest> Requests { get; } = [];

        public Task<ConductorSupervisorProcessResult> RunAsync(
            ConductorSupervisorProcessRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var index = Requests.Count;
            Requests.Add(request);
            var processId = 500 + index;
            request.OnProcessStarted?.Invoke(processId);
            ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, run(request, index));
            return Task.FromResult(new ConductorSupervisorProcessResult(0, processId));
        }
    }

    private static (BatchLoopSummary Summary, string Text) RunSupervisedFixtureLoop(
        ConductorSupervisorProcessRequest child, AgentOrchestratorKernel kernel, OrchestratorWorkspace workspace, string running,
        Func<ConductorSelfRelaunchRequest, ConductorSelfRelaunchResult> relaunch, int maxIterations,
        Action<BatchTickSummary>? onTick = null)
    {
        var blockedCommit = CliCommandHandlers.GetFlagValue(child.Arguments, "--home-build-blocked-commit");
        var policy = ConductorAutonomyPolicy.Conservative;
        var driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            getRunningCount: () => policy.MaxConcurrentPaidWorkers, land: UnexpectedLanding);
        var loop = new ConductorBatchLoop(measuredSweep: _ => null, workspace: workspace, selfRelaunch: relaunch,
            runningBuildCommit: running, initialPendingSelfRelaunch: PendingSelfRelaunchState.ReadLaunch(child.Arguments, child.ExitArtifactPath),
            relaunchHeadSuppression: PendingSelfRelaunchState.ReadHeadSuppression(child.Arguments, child.ExitArtifactPath, blockedCommit));
        BatchLoopSummary? summary = null;
        var text = AsyncLocalConsoleRouter.Capture(() => summary = loop.Run(kernel, driver, policy,
            Path.Combine(workspace.ExecutionDirectory, ".stop"), maxIterations: maxIterations,
            watchInterval: TimeSpan.FromSeconds(1), sleepFunc: _ => false, onTick: onTick));
        return (summary!, text);
    }

    private static string CommitAt(string root, string subject, string committerDate, params string[] parents)
    {
        var tree = ReadGit(root, "rev-parse", "HEAD^{tree}");
        var args = new List<string> { "commit-tree", tree, "-m", subject };
        foreach (var parent in parents)
        {
            args.Add("-p");
            args.Add(parent);
        }

        var dates = new Dictionary<string, string>
        {
            ["GIT_AUTHOR_DATE"] = IntegrationDate,
            ["GIT_COMMITTER_DATE"] = committerDate
        };
        var arguments = args.ToArray();
        var commit = InfrastructureTestSupport.RunFixtureGit(root, arguments,
            () => GitCli.RunWithEnvironment(root, dates, arguments), dates);
        Assert.True(commit.Succeeded, commit.Error);
        return commit.Output.Trim();
    }

    private static string Integrate(string root, string goalId, string path)
    {
        var branch = GoalWorktrees.BranchName(new GoalId(goalId));
        AddGoalBranchCommit(root, branch, path, "landed change");
        ReadGit(root, "merge", "--no-ff", branch, "-m", $"Integrate {branch}");
        return ReadGit(root, "rev-parse", "HEAD");
    }

    private static LandingResult UnexpectedLanding(Goal goal) =>
        throw new InvalidOperationException($"Unexpected attempt to land {goal.Id.Value}.");

    private static ConductorSelfRelaunchResult RecordHandoff(
        List<ConductorSelfRelaunchRequest> requests, ConductorSelfRelaunchRequest request)
    {
        requests.Add(request);
        return new(true, null, null, ConductorLoopHandoffResult.StartedProcess(42, "successor.out", "successor.err"));
    }

    private static IEnumerable<string> Decisions(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Where(line =>
            line.StartsWith("LOOP_RELAUNCH_SCHEDULED ", StringComparison.Ordinal) ||
            line.StartsWith("LOOP_RELAUNCH_NOT_REQUIRED ", StringComparison.Ordinal));
}
