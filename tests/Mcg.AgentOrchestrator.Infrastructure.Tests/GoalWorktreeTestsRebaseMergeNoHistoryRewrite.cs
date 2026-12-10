using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static AdditiveConflictGitFixture;

// Parallel-safe: each case owns its seeded repository, worktree and any kernel or event log.
public sealed class GoalWorktreeTestsRebaseMergeNoHistoryRewrite : GoalWorktreeTestBase
{
    [Fact]
    public void MergeIntegratedHistory_PreservesEarlierGoalCommitsAndExactTree()
    {
        var repo = CreateSeededRepository();
        try
        {
            var (goalId, worktree, firstGoal, oldHead, mainHead) = CreateMergeHistory(repo);
            var expectedTree = RunGitOutput(repo, "merge-tree", "--write-tree", mainHead, oldHead);

            var result = GoalBranchMainMerge.TryMergeMainIntoGoalBranch(repo, goalId);

            Assert.Equal(GoalWorktreeRebaseStatus.Rebased, result.Status);
            Assert.True(result.UpdatedBranch);
            Assert.Equal("merged-main", result.Detail);
            var newHead = RunGitOutput(repo, "rev-parse", GoalWorktrees.BranchName(goalId));
            Assert.Equal(0, RunGitExitCode(repo, "merge-base", "--is-ancestor", firstGoal, newHead));
            Assert.Equal(0, RunGitExitCode(repo, "merge-base", "--is-ancestor", oldHead, newHead));
            Assert.Equal($"{newHead} {oldHead} {mainHead}", RunGitOutput(worktree, "rev-list", "--parents", "-n", "1", "HEAD"));
            Assert.Equal(expectedTree, RunGitOutput(worktree, "rev-parse", "HEAD^{tree}"));
            Assert.False(GitCli.IsWorktreeDirty(worktree));
        }
        finally { DeleteDirectory(repo); }
    }

    [Fact]
    public void ExistingSquashPath_NegativeControlDropsReviewedHeadFromAncestry()
    {
        var repo = CreateSeededRepository();
        try
        {
            var (goalId, worktree, _, oldHead, _) = CreateMergeHistory(repo);

            var result = GoalWorktrees.TryRebaseOntoMain(repo, goalId);

            Assert.Equal(GoalWorktreeRebaseStatus.Rebased, result.Status);
            Assert.Equal("squashed-merge-commits", result.Detail);
            var newHead = RunGitOutput(worktree, "rev-parse", "HEAD");
            Assert.Equal(1, RunGitExitCode(repo, "merge-base", "--is-ancestor", oldHead, newHead));
        }
        finally { DeleteDirectory(repo); }
    }

    [Fact]
    public void OverlappingConflict_AbortsAndLeavesBranchAndCheckoutUnchanged()
    {
        using var fixture = new AdditiveConflictGitFixture([new(WidgetPath, "base\n", "main\n", "goal\n")]);

        var result = GoalBranchMainMerge.TryMergeMainIntoGoalBranch(fixture.Repository, fixture.GoalId);

        Assert.Equal(GoalWorktreeRebaseStatus.Conflict, result.Status);
        Assert.Equal(new[] { WidgetPath }, result.ConflictFiles);
        Assert.Null(result.Detail);
        fixture.AssertRestored();
    }

    [Fact]
    public void AlreadyContainsMain_LeavesBranchUnchanged()
    {
        var repo = CreateSeededRepository();
        try
        {
            var goalId = GoalId.New();
            var worktree = GoalWorktrees.Ensure(repo, goalId);
            CommitFile(worktree, "goal.txt", "goal", "Goal change");
            var oldHead = RunGitOutput(worktree, "rev-parse", "HEAD");

            var result = GoalBranchMainMerge.TryMergeMainIntoGoalBranch(repo, goalId);

            Assert.Equal(GoalWorktreeRebaseStatus.AlreadyFastForwardable, result.Status);
            Assert.Equal(oldHead, RunGitOutput(repo, "rev-parse", GoalWorktrees.BranchName(goalId)));
            Assert.False(GitCli.IsWorktreeDirty(worktree));
        }
        finally { DeleteDirectory(repo); }
    }

    [Fact]
    public void DirtyWorktree_PreservesBranchAndUncommittedContent()
    {
        using var fixture = new AdditiveConflictGitFixture();
        File.WriteAllText(Path.Combine(fixture.Worktree, WidgetPath), "uncommitted\n");

        var result = GoalBranchMainMerge.TryMergeMainIntoGoalBranch(fixture.Repository, fixture.GoalId);

        Assert.Equal(GoalWorktreeRebaseStatus.DirtyWorktree, result.Status);
        Assert.Equal(fixture.OriginalHead, Git(fixture.Repository, "rev-parse", GoalWorktrees.BranchName(fixture.GoalId)).Trim());
        Assert.Equal(fixture.OriginalHead, Git(fixture.Worktree, "rev-parse", "HEAD").Trim());
        Assert.Equal("uncommitted\n", fixture.Read());
    }

    [Fact]
    public void AdditiveConflict_MergesWithOriginalHeadAsFirstParent()
    {
        var (kernel, goal) = ConductorDriverTests.SimpleGoal();
        using var fixture = new AdditiveConflictGitFixture(goalId: goal.Id);
        var logPath = Path.Combine(fixture.Repository, ".orchestrator", "logs", "conduct-events.log");

        var result = GoalBranchMainMerge.TryMergeMainIntoGoalBranch(fixture.Repository, goal.Id,
            ConductorDriver.CreateAdditiveConflictMergeOptions(kernel, goal, logPath));

        Assert.Equal(GoalWorktreeRebaseStatus.Rebased, result.Status);
        Assert.Equal("additive-conflict-auto-merge", result.Detail);
        Assert.Equal(MergedText, fixture.Read());
        var head = Git(fixture.Worktree, "rev-parse", "HEAD").Trim();
        Assert.Equal($"{head} {fixture.OriginalHead} {fixture.MainHead}", Git(fixture.Worktree, "rev-list", "--parents", "-n", "1", "HEAD").Trim());
        Assert.Equal(0, RunGitExitCode(fixture.Repository, "merge-base", "--is-ancestor", fixture.OriginalHead, head));
        Assert.False(GitCli.IsWorktreeDirty(fixture.Worktree));
    }

    [Fact]
    public void LandingRetriesPendingAdditiveValidationBeforeRebindingObligations()
    {
        var (kernel, goal) = ConductorDriverTests.SimpleGoal();
        using var fixture = new AdditiveConflictGitFixture(goalId: goal.Id);
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
            ["acceptance evidence"], VerificationClass.TestVerifiable, [], []));
        kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance, "seed",
            CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: fixture.OriginalHead);
        var scans = 0;
        using var deadline = WorktreeScanDeadline.UseFactory((root, site) =>
            root == fixture.Worktree && site == "GoalWorktrees.RunAdditiveGit" && ++scans is 2 or 3
                ? WorktreeChangeSetScannerDeadlineTests.DeadlineAfter(0)
                : null);
        var events = new List<string>();

        var initial = TryLand();
        Assert.Equal(GoalWorktreeRebaseStatus.Failed, initial.Status);
        Assert.StartsWith("scan-deadline", initial.Detail);
        var candidate = Git(fixture.Worktree, "rev-parse", "HEAD").Trim();
        Assert.NotEqual(fixture.OriginalHead, candidate);
        Assert.Equal(fixture.OriginalHead, Assert.Single(goal.OutstandingCriterionEvidenceObligations).ExpectedCandidateSha);

        var stillPending = TryLand();
        Assert.Equal(GoalWorktreeRebaseStatus.Failed, stillPending.Status);
        Assert.StartsWith("scan-deadline", stillPending.Detail);
        Assert.Equal(fixture.OriginalHead, Assert.Single(goal.OutstandingCriterionEvidenceObligations).ExpectedCandidateSha);

        var resumed = TryLand();
        Assert.Equal(GoalWorktreeRebaseStatus.Rebased, resumed.Status);
        Assert.Equal("additive-conflict-auto-merge", resumed.Detail);
        Assert.Equal(candidate, Git(fixture.Worktree, "rev-parse", "HEAD").Trim());
        Assert.Equal(candidate, Assert.Single(goal.OutstandingCriterionEvidenceObligations).ExpectedCandidateSha);
        Assert.Equal(GoalWorktreeRebaseStatus.AlreadyFastForwardable, TryLand().Status);
        Assert.Equal(4, scans);

        GoalWorktreeRebaseResult TryLand() => RatchetConflictDispatchIntegration.MergeMainBeforeLanding(
            kernel, fixture.Repository, goal, new([], events.Add), TrunkBranchName.Default);
    }

    [Fact]
    public void LandingRetriesRestoredCheckoutAfterRollbackScanExpires()
    {
        var (kernel, goal) = ConductorDriverTests.SimpleGoal();
        using var fixture = new AdditiveConflictGitFixture(goalId: goal.Id);
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
            ["acceptance evidence"], VerificationClass.TestVerifiable, [], []));
        kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance, "seed",
            CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: fixture.OriginalHead);
        var scans = 0;
        using var deadline = WorktreeScanDeadline.UseFactory((root, site) =>
        {
            if (root != fixture.Worktree || site != "GoalWorktrees.RunAdditiveGit")
                return null;
            ++scans;
            if (scans == 2)
                File.AppendAllText(Path.Combine(root, WidgetPath), "// Fail candidate checkout validation.\n");
            return scans is 3 or 4 ? WorktreeChangeSetScannerDeadlineTests.DeadlineAfter(0) : null;
        });
        var events = new List<string>();

        var rollbackExpired = TryLand();
        Assert.Equal(GoalWorktreeRebaseStatus.Failed, rollbackExpired.Status);
        Assert.StartsWith("scan-deadline", rollbackExpired.Detail);
        fixture.AssertRestored();
        Assert.Equal(3, scans);

        var retryExpired = TryLand();
        Assert.Equal(GoalWorktreeRebaseStatus.Failed, retryExpired.Status);
        Assert.StartsWith("scan-deadline", retryExpired.Detail);
        fixture.AssertRestored();
        Assert.Equal(4, scans);
        Assert.Single(events);
        Assert.Equal(fixture.OriginalHead, Assert.Single(goal.OutstandingCriterionEvidenceObligations).ExpectedCandidateSha);

        var landed = TryLand();
        Assert.Equal(GoalWorktreeRebaseStatus.Rebased, landed.Status);
        Assert.Equal(GoalWorktrees.AdditiveMergeCompletedDetail, landed.Detail);
        Assert.Equal(MergedText, fixture.Read());
        var head = Git(fixture.Worktree, "rev-parse", "HEAD").Trim();
        Assert.NotEqual(fixture.OriginalHead, head);
        Assert.Equal(head, Assert.Single(goal.OutstandingCriterionEvidenceObligations).ExpectedCandidateSha);
        Assert.Equal(GoalWorktreeRebaseStatus.AlreadyFastForwardable, TryLand().Status);

        GoalWorktreeRebaseResult TryLand() => RatchetConflictDispatchIntegration.MergeMainBeforeLanding(
            kernel, fixture.Repository, goal, new([], events.Add), TrunkBranchName.Default);
    }

    [Fact]
    public void LandingHoldsPendingAdditiveMergeWhenTrunkAdvances()
    {
        var (kernel, goal) = ConductorDriverTests.SimpleGoal();
        using var fixture = new AdditiveConflictGitFixture(goalId: goal.Id);
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
            ["acceptance evidence"], VerificationClass.TestVerifiable, [], []));
        kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance, "seed",
            CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: fixture.OriginalHead);
        var pending = LeaveAdditiveValidationPending(fixture);
        CommitFile(fixture.Repository, "trunk-advance.txt", "trunk advance", "Advance trunk");

        var result = RatchetConflictDispatchIntegration.MergeMainBeforeLanding(kernel, fixture.Repository,
            goal, new([], _ => { }), TrunkBranchName.Default);

        Assert.Equal(GoalWorktreeRebaseStatus.Failed, result.Status);
        Assert.False(result.UpdatedBranch);
        Assert.Contains("saved additive merge contains current main", result.Message);
        Assert.Equal(pending.CandidateHead, Git(fixture.Worktree, "rev-parse", "HEAD").Trim());
        Assert.Equal(pending, GoalWorktrees.PendingAdditiveMergeValidation.Read(fixture.Worktree));
        Assert.Equal(fixture.OriginalHead, Assert.Single(goal.OutstandingCriterionEvidenceObligations).ExpectedCandidateSha);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CliWorkspaceRebaseCompletesPendingValidationOnlyForCurrentTrunk(bool advanceTrunk)
    {
        var (kernel, goal) = ConductorDriverTests.SimpleGoal();
        using var fixture = new AdditiveConflictGitFixture(goalId: goal.Id);
        var pending = LeaveAdditiveValidationPending(fixture);
        if (advanceTrunk)
            CommitFile(fixture.Repository, "trunk-advance.txt", "trunk advance", "Advance trunk");
        var workspace = OrchestratorWorkspace.ForDirectory(fixture.Repository);
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var providers = new InMemoryModelProviderRegistry([]);
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = goal;

        var output = CaptureConsole(() => CliCommandDispatcher.ExecuteCommand(
            ["workspace", "rebase"], kernel, workspace, ref agents, providers, ref profiles, ref currentGoal,
            cleanupContext: CreateIsolatedCleanupContext(workspace.ExecutionDirectory)));

        Assert.Equal(pending.CandidateHead, Git(fixture.Worktree, "rev-parse", "HEAD").Trim());
        if (advanceTrunk)
        {
            Assert.Contains("saved additive merge contains current main", output);
            Assert.Equal(pending, GoalWorktrees.PendingAdditiveMergeValidation.Read(fixture.Worktree));
            return;
        }

        Assert.Contains("Rebased", output);
        Assert.Null(GoalWorktrees.PendingAdditiveMergeValidation.Read(fixture.Worktree));
        CommitFile(fixture.Worktree, "follow-up.txt", "follow-up", "Continue goal after recovery");
        Assert.Equal(GoalWorktreeRebaseStatus.AlreadyFastForwardable,
            GoalBranchMainMerge.TryMergeMainIntoGoalBranch(fixture.Repository, goal.Id).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CliWorkspaceRebasePreservesPendingRatchetBuildForDeveloperDispatch(bool buildPasses)
    {
        var (kernel, goal) = ConductorDriverTests.SimpleGoal();
        using var fixture = new AdditiveConflictGitFixture(RatchetFiles(), goal.Id);
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
            ["acceptance evidence"], VerificationClass.TestVerifiable, [], []));
        kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance, "seed",
            CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: fixture.OriginalHead);
        var pending = LeaveAdditiveValidationPending(fixture);
        Assert.True(pending.RatchetOnly);
        var workspace = OrchestratorWorkspace.ForDirectory(fixture.Repository);
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var providers = new InMemoryModelProviderRegistry([]);
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = goal;

        var output = CaptureConsole(() => CliCommandDispatcher.ExecuteCommand(
            ["workspace", "rebase"], kernel, workspace, ref agents, providers, ref profiles, ref currentGoal,
            cleanupContext: CreateIsolatedCleanupContext(workspace.ExecutionDirectory)));

        var builtHeads = new List<string>();
        var integration = new RatchetConflictDispatchIntegration(kernel, fixture.Repository, TrunkBranchName.Default,
            workspace.ConductEventsLogPath, path =>
            {
                builtHeads.Add(Git(path, "rev-parse", "HEAD").Trim());
                return buildPasses ? new(true, 0, "build passes") : new(true, 1, "ratchet build failed");
            });
        var preserved = GoalWorktrees.PendingAdditiveMergeValidation.Read(fixture.Worktree);
        var result = integration.IntegrateMainBeforeDeveloperDispatch(goal);

        Assert.Equal(pending.CandidateHead, Assert.Single(builtHeads));
        Assert.Equal(buildPasses, result.CanDispatch);
        Assert.Equal(pending, preserved);
        Assert.Contains("still requires a build check and evidence rebind before Developer dispatch", output);
        Assert.Null(GoalWorktrees.PendingAdditiveMergeValidation.Read(fixture.Worktree));
        var expectedHead = buildPasses ? pending.CandidateHead : fixture.OriginalHead;
        Assert.Equal(expectedHead, Git(fixture.Worktree, "rev-parse", "HEAD").Trim());
        Assert.Equal(expectedHead, Assert.Single(goal.OutstandingCriterionEvidenceObligations).ExpectedCandidateSha);
        if (!buildPasses)
            Assert.Contains("ratchet build failed", result.Message);
    }

    private static GoalWorktrees.PendingAdditiveMergeValidation LeaveAdditiveValidationPending(AdditiveConflictGitFixture fixture)
    {
        var scans = 0;
        using var deadline = WorktreeScanDeadline.UseFactory((root, site) =>
            root == fixture.Worktree && site == "GoalWorktrees.RunAdditiveGit" && ++scans == 2
                ? WorktreeChangeSetScannerDeadlineTests.DeadlineAfter(0)
                : null);
        var interrupted = GoalBranchMainMerge.TryMergeMainIntoGoalBranch(fixture.Repository, fixture.GoalId,
            new([], _ => { }));
        Assert.Equal(GoalWorktreeRebaseStatus.Failed, interrupted.Status);
        Assert.StartsWith("scan-deadline", interrupted.Detail);
        var pending = Assert.IsType<GoalWorktrees.PendingAdditiveMergeValidation>(
            GoalWorktrees.PendingAdditiveMergeValidation.Read(fixture.Worktree));
        Assert.Equal(fixture.OriginalHead, pending.OriginalHead);
        Assert.Equal(pending.CandidateHead, Git(fixture.Worktree, "rev-parse", "HEAD").Trim());
        return pending;
    }

    [Fact]
    public void MissingBranch_ReturnsRecoveryWithoutCreatingBranch()
    {
        var repo = CreateSeededRepository();
        try
        {
            var goalId = GoalId.New();
            var result = GoalBranchMainMerge.TryMergeMainIntoGoalBranch(repo, goalId);
            Assert.Equal(GoalWorktreeRebaseStatus.MissingBranch, result.Status);
            Assert.False(GoalWorktrees.HasBranch(repo, goalId));
        }
        finally { DeleteDirectory(repo); }
    }

    [Fact]
    public void MissingWorktree_LeavesExistingBranchUnchanged()
    {
        var repo = CreateSeededRepository();
        try
        {
            var goalId = GoalId.New();
            var branch = GoalWorktrees.BranchName(goalId);
            var oldHead = RunGitOutput(repo, "rev-parse", "HEAD");
            RunGit(repo, "branch", branch);

            var result = GoalBranchMainMerge.TryMergeMainIntoGoalBranch(repo, goalId);

            Assert.Equal(GoalWorktreeRebaseStatus.MissingWorktree, result.Status);
            Assert.Equal(oldHead, RunGitOutput(repo, "rev-parse", branch));
        }
        finally { DeleteDirectory(repo); }
    }

    private static (GoalId GoalId, string Worktree, string FirstGoal, string OldHead, string MainHead) CreateMergeHistory(string repo)
    {
        var goalId = GoalId.New();
        var baseBranch = RunGitOutput(repo, "branch", "--show-current");
        var worktree = GoalWorktrees.Ensure(repo, goalId);
        CommitFile(worktree, "one.txt", "first goal change", "Goal A");
        var firstGoal = RunGitOutput(worktree, "rev-parse", "HEAD");
        CommitFile(repo, "main-a.txt", "first main change", "Main A");
        RunGit(worktree, "merge", "--no-edit", baseBranch);
        CommitFile(worktree, "two.txt", "second goal change", "Goal B");
        var oldHead = RunGitOutput(worktree, "rev-parse", "HEAD");
        CommitFile(repo, "main-b.txt", "later main change", "Main B");
        return (goalId, worktree, firstGoal, oldHead, RunGitOutput(repo, "rev-parse", "HEAD"));
    }

    private static void CommitFile(string directory, string path, string text, string message)
    {
        File.WriteAllText(Path.Combine(directory, path), text);
        RunGit(directory, "add", path);
        RunGit(directory, "commit", "-m", message);
    }
}
