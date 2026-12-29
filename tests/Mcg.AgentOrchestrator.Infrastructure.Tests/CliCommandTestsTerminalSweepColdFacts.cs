using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

[LiveTreeStructural]
public sealed class CliCommandTestsTerminalSweepColdFacts : CliCommandTestBase
{
    [Xunit.Fact]
    public void Run_ColdFactReaderEnabled_CountsOnlyRemainingGitLaunches()
    {
        var root = CreateAcceptanceRepository();
        try
        {
            (int Spawns, string[] Calls) Sweep(bool inProcessColdFacts)
            {
                var calls = new List<string>();
                GitCli.GitResult Record(string directory, IReadOnlyList<string> args)
                {
                    calls.Add(string.Join(' ', args));
                    return StableGitRunner(directory, args);
                }
                var result = TerminalGoalSweep.Run(new AgentOrchestratorKernel(), root, "main",
                    gitRunner: Record, inProcessColdFacts: inProcessColdFacts);
                Assert.Equal(calls.Count, result.GitSpawnCount);
                return (result.GitSpawnCount, calls.ToArray());
            }

            RunGit(root, "branch", "goal/landed");
            RunGit(root, "checkout", "-b", "goal/ahead");
            RunGit(root, "-c", "commit.gpgsign=false", "commit", "--allow-empty", "-m", "Ahead");
            RunGit(root, "checkout", "main");
            var cold = Sweep(true);
            var git = Sweep(false);

            Assert.Equal(1, git.Calls.Count(call => call == ColdTipQuery));
            Assert.Equal(1, git.Calls.Count(call => call == ColdWorktreeQuery));
            Assert.DoesNotContain(MergedGoalQuery, cold.Calls);
            Assert.Equal(git.Calls.Where(call => call is not (ColdTipQuery or ColdWorktreeQuery or MergedGoalQuery)).ToArray(), cold.Calls);
            Assert.Equal(git.Spawns - 3, cold.Spawns);
            using var attached = GoalGitFactIndex.Build(root, "main", coldFactReader: new GoalGitColdFactReader());
            Assert.Equal(0, attached.MergedSetFallbackCount);
            Assert.Equal("goal/landed", Assert.Single(attached.Snapshot.MergedGoalBranches));

            RunGit(root, "checkout", "--detach", "HEAD");
            var detached = Sweep(true);
            Assert.Equal(1, detached.Calls.Count(call => call == MergedGoalQuery));
            Assert.Equal(git.Spawns - 2, detached.Spawns);
            using var fallback = GoalGitFactIndex.Build(root, "main", coldFactReader: new GoalGitColdFactReader());
            Assert.Equal(1, fallback.MergedSetFallbackCount);
            Assert.True(attached.Snapshot.MergedGoalBranches.SetEquals(fallback.Snapshot.MergedGoalBranches));
        }
        finally
        {
            CleanupAcceptanceRepository(root, goalId: null);
        }
    }

    [Xunit.Fact]
    public void Run_ColdFactReaderWithChangedGoalRef_CleansUsingSecondSweepFacts()
    {
        var root = CreateAcceptanceRepository();
        GoalId? cleanupGoalId = null;
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var task = new TaskSpec(TaskId.New(), "Do work", AgentRole.Developer);
            var goal = kernel.CreateGoal("Completed goal with a changing branch", [task]);
            cleanupGoalId = goal.Id;
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            kernel.RecordTaskVerification(goal.Id, task.Id, new TaskVerificationRecord(
                "manual", root, 0, "passed", string.Empty, DateTimeOffset.UtcNow));
            var branch = GoalWorktrees.BranchName(goal.Id);
            RunGit(root, "checkout", "-b", branch);
            File.WriteAllText(Path.Combine(root, "cold-sweep-goal.txt"), "unmerged goal work");
            RunGit(root, "add", "cold-sweep-goal.txt");
            RunGit(root, "-c", "commit.gpgsign=false", "commit", "-m", "Unmerged goal work");
            RunGit(root, "checkout", "main");
            GoalOperationJournal.Completed(root, goal, "conductor:land", "landed");
            kernel = WithGoalStatus(kernel, goal.Id, GoalStatus.Completed);
            var cache = new TerminalGoalSweepCache();
            var calls = new List<string>();
            GitCli.GitResult RecordSweepQuery(string directory, IReadOnlyList<string> args)
            {
                calls.Add(string.Join(' ', args));
                return StableGitRunner(directory, args);
            }

            TerminalGoalSweepResult Sweep()
            {
                calls.Clear();
                var result = TerminalGoalSweep.Run(kernel, root, "main", goal.Id, cache,
                    gitRunner: RecordSweepQuery, inProcessColdFacts: true);
                Assert.DoesNotContain(ColdTipQuery, calls);
                Assert.DoesNotContain(MergedGoalQuery, calls);
                return result;
            }

            var first = Sweep();
            Assert.Contains(first.Goals.SelectMany(result => result.Blockers), blocker => blocker.Kind == "completed-branch-unmerged");
            var originalTip = RunGitOutput(root, "rev-parse", $"refs/heads/{branch}").Trim();
            var mainTip = RunGitOutput(root, "rev-parse", "refs/heads/main").Trim();
            Assert.NotEqual(originalTip, mainTip);
            RunGit(root, "update-ref", $"refs/heads/{branch}", mainTip, originalTip);

            var second = Sweep();

            Assert.Contains(second.Goals.SelectMany(result => result.Repairs), repair => repair.Kind == "merged-branch-cleanup");
            Assert.Equal(string.Empty, RunGitOutput(root, "branch", "--list", branch).Trim());
        }
        finally
        {
            CleanupAcceptanceRepository(root, cleanupGoalId);
        }
    }

    [Xunit.Fact]
    public void RunForConductor_ColdFactReaderEnabled_SkipsTipAndWorktreeListLaunches()
    {
        var root = CreateAcceptanceRepository();
        try
        {
            var workspace = InfrastructureTestSupport.CreateSetUpWorkspace(root);
            var coordinator = new ReconcileSweepRemediationCoordinator(
                new ReconcileSweepRemediationStore(workspace.SqliteStatePath), ReconcileSweepOptions.Default,
                _ => throw new InvalidOperationException("Remediation is disabled for this sweep."), _ => null);

            string[] Sweep(bool inProcessColdFacts) => ObserveSweepGitStarts(root, () => TerminalGoalSweep.RunForConductor(
                new AgentOrchestratorKernel(), workspace, new(), new(), coordinator, false,
                ConductorAutonomyPolicy.DefaultBuildRootReapIntervalSeconds,
                new Dictionary<string, ConductorGoalReloadObservation>(), new Dictionary<string, GoalStatus>(),
                new HashSet<string>(), new BackgroundDispatchRunner(), new SweepReceiptDigestMetrics(TimeProvider.System),
                inProcessColdFacts: inProcessColdFacts)).Calls;

            var cold = Sweep(true);
            var git = Sweep(false);
            Assert.DoesNotContain(ColdTipQuery, cold);
            Assert.DoesNotContain(ColdWorktreeQuery, cold);
            Assert.DoesNotContain(MergedGoalQuery, cold);
            Assert.Contains(ColdTipQuery, git);
            Assert.Contains(ColdWorktreeQuery, git);
            Assert.Contains(MergedGoalQuery, git);
        }
        finally
        {
            CleanupAcceptanceRepository(root, goalId: null);
        }
    }

    [Xunit.Fact]
    public void ConductLoop_ConductorSweepCall_EnablesInProcessColdFacts()
    {
        var snapshot = RepositorySourceSnapshotCache.Get(VerifiedRepositoryRoot.Find());
        var source = snapshot.GetSyntaxTree("src/Mcg.AgentOrchestrator.App/Cli/CliCommandHandlers.Goals.cs").GetRoot();
        var call = Assert.Single(source.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(call =>
            call.Expression is MemberAccessExpressionSyntax access &&
            access.Expression.GetLastToken().ValueText == nameof(TerminalGoalSweep) &&
            access.Name.Identifier.ValueText == nameof(TerminalGoalSweep.RunForConductor)));
        var optIn = Assert.Single(call.ArgumentList.Arguments.Where(argument =>
            argument.NameColon?.Name.Identifier.ValueText == "inProcessColdFacts"));
        Assert.Equal((int)SyntaxKind.TrueLiteralExpression, optIn.Expression.RawKind);
    }

    private const string ColdTipQuery = "for-each-ref --format=%(refname:lstrip=2) %(objectname) refs/heads/goal/ refs/heads/main";
    private const string MergedGoalQuery = "for-each-ref --format=%(refname:short) --merged HEAD refs/heads/goal/";
    private const string ColdWorktreeQuery = "worktree list --porcelain";

    private static (T Result, string[] Calls) ObserveSweepGitStarts<T>(string root, Func<T> sweep)
    {
        var calls = new List<string>();
        using var observer = FixtureGitLaunchBudget.ObserveThreadStarts(start =>
        {
            if (start.WorkingDirectory.Equals(root, StringComparison.OrdinalIgnoreCase))
                calls.Add(string.Join(' ', start.ArgumentList.Skip(GitCli.HardeningArguments.Count)));
        });
        var result = sweep();
        return (result, calls.ToArray());
    }

    private static GitCli.GitResult StableGitRunner(string workingDirectory, IReadOnlyList<string> args)
    {
        using var realGit = InProcessGitFunnel.Observe(realOnly: true);
        return InfrastructureTestSupport.RunFixtureGit(workingDirectory, args.ToArray());
    }

    [Xunit.Fact]
    public void Run_MixedBranchesMatchGitCleanup()
    {
        var landed = GoalId.New();
        var ahead = GoalId.New();
        string[] Sweep(bool cold)
        {
            var root = CreateAcceptanceRepository();
            try
            {
                var kernel = new AgentOrchestratorKernel();
                foreach (var id in new[] { landed, ahead })
                {
                    var task = new TaskSpec(TaskId.New(), "Do work", AgentRole.Developer);
                    var goal = kernel.CreateGoal(id, "Completed " + id, [task]);
                    kernel.ActivateGoal(id, AgentCatalog.Default().Agents);
                    kernel.RecordTaskVerification(id, task.Id, new TaskVerificationRecord(
                        "manual", root, 0, "passed", string.Empty, DateTimeOffset.UtcNow));
                    var branch = GoalWorktrees.BranchName(id);
                    if (id == landed) RunGit(root, "branch", branch);
                    else
                    {
                        RunGit(root, "checkout", "-b", branch);
                        File.WriteAllText(Path.Combine(root, "ahead.txt"), "unmerged");
                        RunGit(root, "add", "ahead.txt");
                        RunGit(root, "-c", "commit.gpgsign=false", "commit", "-m", "Ahead");
                        RunGit(root, "checkout", "main");
                    }
                    GoalOperationJournal.Completed(root, goal, "conductor:land", "landed");
                    kernel = WithGoalStatus(kernel, id, GoalStatus.Completed);
                }

                var calls = new List<string>();
                var result = TerminalGoalSweep.Run(kernel, root, "main", gitRunner: (directory, args) =>
                {
                    calls.Add(string.Join(' ', args));
                    return StableGitRunner(directory, args);
                }, inProcessColdFacts: cold);
                Assert.Equal(calls.Count, result.GitSpawnCount);
                Assert.Equal(cold ? 0 : 1, calls.Count(call => call == MergedGoalQuery));
                Assert.Contains(result.Goals.Single(g => g.GoalId == landed).Repairs,
                    repair => repair.Kind == "merged-branch-cleanup");
                Assert.Contains(result.Goals.Single(g => g.GoalId == ahead).Blockers,
                    blocker => blocker.Kind == "completed-branch-unmerged");
                var remaining = RunGitOutput(root, "branch", "--format=%(refname:short)", "--list", "goal/*").Trim();
                Assert.Equal(GoalWorktrees.BranchName(ahead), remaining);
                return result.Goals.SelectMany(g => g.Repairs.Select(r => $"{g.GoalId} repair {r.Kind}")
                    .Concat(g.Blockers.Select(b => $"{g.GoalId} blocker {b.Kind}"))).Order(StringComparer.Ordinal).ToArray();
            }
            finally { CleanupAcceptanceRepository(root, ahead); }
        }

        Assert.Equal(Sweep(false), Sweep(true));
    }
}
