using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: every case owns its Git repositories, worktrees, SQLite and receipts.
public sealed class MultiRepositoryLandingRepairTests(MultiRepositoryLandingRepairTests.RepositorySeed seed)
    : IClassFixture<MultiRepositoryLandingRepairTests.RepositorySeed>
{
    public sealed class RepositorySeed
    {
        private readonly object gate = new();
        private RepositoryCandidateTuple? initialTuple;

        // Fresh fixture copies share the same patch, base closure and manifests.
        internal RepositoryCandidateTuple InitialTuple(MultiRepositoryAcceptanceGateFixture fixture)
        {
            lock (gate)
                return initialTuple ??= fixture.Tuple();
        }
    }

    [Fact]
    public void Run_CompensatedTuple_RebuildsCandidateAndRequiresRegating()
    {
        using var f = CompensatedTuple();
        var store = Store(f);
        var failure = store.ReadFailure(f.Goal.Id)!;
        Assert.Single(failure.CompensatingCommits["crosswalk"]);
        Assert.NotNull(store.ReadAttempt(f.Goal.Id));
        var crosswalk = f.Repositories.Crosswalk;
        var integration = FixtureRefFileReader.Read(crosswalk.CheckoutPath, "main");
        var homeIntegration = FixtureRefFileReader.Read(f.Repositories.Home.CheckoutPath, "main");
        var candidate = FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD");
        var wanted = Git(f.SecondaryWorktree, "show", "HEAD:example.txt");
        Assert.Equal("seed", crosswalk.Git("show", "main:example.txt"));

        // Even a receipt refreshed since compensation must be invalidated by repair.
        f.RecordPassingAcceptance(f.Tuple());
        Assert.NotNull(f.Gate.Store.TryRead(f.Goal.Id));
        var result = Repair(f).Run(f.Goal);

        Assert.True(result.Repaired, result.Detail);
        Assert.Equal(integration, FixtureRefFileReader.Read(crosswalk.CheckoutPath, "main"));
        Assert.Equal(homeIntegration, FixtureRefFileReader.Read(f.Repositories.Home.CheckoutPath, "main"));
        Git(f.SecondaryWorktree, "merge-base", "--is-ancestor", candidate, "HEAD");
        Assert.Null(store.ReadFailure(f.Goal.Id));
        Assert.Null(store.ReadAttempt(f.Goal.Id)); // Includes all write-ahead repair progress.
        Assert.Null(f.Gate.Store.TryRead(f.Goal.Id));
        var landing = new MultiRepositoryTupleLanding(f.Repositories.Workspace, f.Repositories.Registry);
        Assert.False(landing.RequiresRecovery(f.Goal));
        var checksBefore = f.Calls.Count;
        var next = MultiRepositoryAcceptanceExecution.Run(f.Goal, GoalLifecycleState.Verified,
            f.Gate, landing, f.RunHome, () => throw new InvalidOperationException("Must stop before re-landing."),
            () => null, () => "fixture stop after re-gating", () => { }, _ => { });
        Assert.Equal(checksBefore + 2, f.Calls.Count); // Both repositories must gate again.
        Assert.Equal("multi-repository-landing-blocked", next.Hold!.Decision!.DiscriminatingEvidence);
        Assert.NotEqual(MultiRepositoryLandingFailedHold.Kind, next.Hold.Decision.DiscriminatingEvidence);
        crosswalk.Git("merge", "--no-edit", FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD"));
        Assert.Equal(wanted, crosswalk.Git("show", "main:example.txt"));
        Assert.Equal("fixture secondary change", wanted);
    }

    [Theory]
    [InlineData(false, "no-failure-record")]
    [InlineData(true, "manual-repair-required")]
    public void Run_MandatoryRefusal_LeavesRefsWorktreesAndRecordsUnchanged(bool manual, string reason)
    {
        using var f = new MultiRepositoryAcceptanceGateFixture();
        var initialTuple = seed.InitialTuple(f);
        f.RecordPassingAcceptance(initialTuple);
        Assert.NotNull(f.Gate.Store.TryRead(f.Goal.Id));
        var store = Store(f);
        var tuple = initialTuple.Canonical;
        store.Write(new MultiRepositoryLandingAttempt(f.Goal.Id, tuple, []));
        if (manual)
            store.Write(new MultiRepositoryLandingFailure(f.Goal.Id, tuple, "default", "fixture",
                new Dictionary<string, IReadOnlyList<string>> { ["crosswalk"] = ["missing-commit"] },
                ["crosswalk"], DateTimeOffset.UtcNow));
        var before = Snapshot(f);

        var result = Repair(f).Run(f.Goal);

        Assert.False(result.Repaired);
        Assert.Equal(reason, result.Reason);
        Assert.Equal(before, Snapshot(f));
    }

    [Theory]
    [InlineData("dirty", "workspace-dirty")]
    [InlineData("commit", "repository-unavailable")]
    [InlineData("branch", "repository-unavailable")]
    public void Run_UnsafeInputs_RefusesBeforeMutation(string input, string reason)
    {
        using var f = CompensatedTuple();
        if (input == "dirty") File.WriteAllText(Path.Combine(f.SecondaryWorktree, "untracked.txt"), "preserve");
        if (input == "commit")
        {
            var store = Store(f);
            store.Write(store.ReadFailure(f.Goal.Id)! with
            {
                CompensatingCommits = new Dictionary<string, IReadOnlyList<string>> { ["crosswalk"] = [new string('a', 40)] }
            });
        }
        if (input == "branch")
        {
            var branch = Git(f.SecondaryWorktree, "symbolic-ref", "--short", "HEAD");
            Git(f.SecondaryWorktree, "checkout", "--detach");
            f.Repositories.Crosswalk.Git("branch", "-D", branch);
        }
        var before = Snapshot(f);

        var result = Repair(f).Run(f.Goal);

        Assert.Equal(reason, result.Reason);
        Assert.Equal(before, Snapshot(f));
    }

    [Fact]
    public void Run_RevertConflict_PreservesCandidateAndCanRetry()
    {
        using var f = CompensatedTuple();
        // A later integration edit conflicts with reversing the compensation.
        GoalRepositoryWorktreeProvisionerFixture.CommitChange(f.Repositories.Crosswalk.CheckoutPath, "unrelated edit\n");
        var before = FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD");
        var integration = FixtureRefFileReader.Read(f.Repositories.Crosswalk.CheckoutPath, "main");
        var result = Repair(f).Run(f.Goal);

        Assert.False(result.Repaired);
        Assert.Equal("repair-conflict", result.Reason);
        Assert.Equal(before, FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD"));
        Assert.Equal("", Git(f.SecondaryWorktree, "status", "--porcelain"));
        Assert.Equal(integration, FixtureRefFileReader.Read(f.Repositories.Crosswalk.CheckoutPath, "main"));
        Assert.NotNull(Store(f).ReadFailure(f.Goal.Id));
        Assert.NotNull(Store(f).ReadAttempt(f.Goal.Id));
        // Remove the conflicting integration edit additively, then resume the same repair.
        f.Repositories.Crosswalk.Git("revert", "--no-edit", "HEAD");
        var retried = Repair(f).Run(f.Goal);
        Assert.True(retried.Repaired, retried.Detail);
    }

    [Fact]
    public void Run_RevertConflict_ResolvedCandidateCanRetry()
    {
        using var f = CompensatedTuple();
        var crosswalk = f.Repositories.Crosswalk;
        GoalRepositoryWorktreeProvisionerFixture.CommitChange(crosswalk.CheckoutPath, "unrelated edit\n");
        var integration = FixtureRefFileReader.Read(crosswalk.CheckoutPath, "main");
        var startingTip = FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD");
        var conflicted = Repair(f).Run(f.Goal);
        Assert.Equal("repair-conflict", conflicted.Reason);
        Assert.Equal(startingTip, FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD"));
        Assert.Null(Store(f).ReadAttempt(f.Goal.Id)!.RepairProgress!["crosswalk"].RebuiltTip);

        // Resolve on the candidate: retain integration history but restore the compensation's
        // tree so its reversal can apply. The integration branch needs no operator edit.
        Git(f.SecondaryWorktree, "merge", "--no-edit", integration);
        var resolved = GoalRepositoryWorktreeProvisionerFixture.CommitChange(f.SecondaryWorktree, "seed\n");
        Assert.NotEqual(startingTip, resolved);

        var retried = Repair(f).Run(f.Goal);

        Assert.True(retried.Repaired, retried.Detail);
        Git(f.SecondaryWorktree, "merge-base", "--is-ancestor", resolved, "HEAD");
        Assert.Equal(integration, FixtureRefFileReader.Read(crosswalk.CheckoutPath, "main"));
        Assert.Equal("fixture secondary change", Git(f.SecondaryWorktree, "show", "HEAD:example.txt"));
        Assert.Null(Store(f).ReadFailure(f.Goal.Id));
        Assert.Null(Store(f).ReadAttempt(f.Goal.Id));
    }

    [Fact]
    public void Run_CandidateMovesBeforePublication_RestartsWithItsNewWork()
    {
        using var f = CompensatedTuple();
        var integration = FixtureRefFileReader.Read(f.Repositories.Crosswalk.CheckoutPath, "main");
        var interrupted = 0;
        using (LandingExecutor.UseGitRunner((root, args) =>
        {
            if (args.SequenceEqual(new[] { "rev-parse", "HEAD" }))
            {
                interrupted++;
                File.WriteAllText(Path.Combine(f.SecondaryWorktree, "later.txt"), "preserve this candidate work\n");
                Git(f.SecondaryWorktree, "add", "later.txt");
                Git(f.SecondaryWorktree, "commit", "-m", "Later candidate work");
            }
            return GitCli.Run(root, args);
        }))
        {
            var result = Repair(f).Run(f.Goal);
            Assert.Equal("repair-conflict", result.Reason);
            Assert.Contains("candidate changed before publication", result.Detail);
        }
        Assert.Equal(1, interrupted);
        var progress = Store(f).ReadAttempt(f.Goal.Id)!.RepairProgress!["crosswalk"];
        Assert.NotNull(progress.RebuiltTip);
        Assert.True(Directory.Exists(progress.WorktreePath));
        // The retry needs a non-fast-forward merge, which invokes Git's stash child.
        // Bound the administrative name independently of the case's temporary root length.
        var gitDirectory = Git(progress.WorktreePath, "rev-parse", "--absolute-git-dir");
        Assert.InRange(Path.GetFileName(gitDirectory).Length, 1, 32);
        var movedTip = FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD");
        Assert.NotEqual(progress.StartingTip, movedTip);
        Assert.Equal(1, GitCli.Run(f.SecondaryWorktree,
            ["merge-base", "--is-ancestor", progress.RebuiltTip!, movedTip]).ExitCode);

        var retried = Repair(f).Run(f.Goal);

        Assert.True(retried.Repaired, retried.Detail);
        Assert.False(Directory.Exists(progress.WorktreePath));
        Git(f.SecondaryWorktree, "merge-base", "--is-ancestor", movedTip, "HEAD");
        Assert.Equal("preserve this candidate work", Git(f.SecondaryWorktree, "show", "HEAD:later.txt"));
        Assert.Equal("fixture secondary change", Git(f.SecondaryWorktree, "show", "HEAD:example.txt"));
        Assert.Equal(integration, FixtureRefFileReader.Read(f.Repositories.Crosswalk.CheckoutPath, "main"));
        Assert.Null(Store(f).ReadFailure(f.Goal.Id));
        Assert.Null(Store(f).ReadAttempt(f.Goal.Id));
    }

    [Fact]
    public void Run_ConflictCleanupFails_RetainsNamedReasonAndCanRetry()
    {
        using var f = CompensatedTuple();
        var candidate = FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD");
        var integration = FixtureRefFileReader.Read(f.Repositories.Crosswalk.CheckoutPath, "main");
        var reverts = 0;
        var removals = 0;
        using (LandingExecutor.UseGitRunner((root, args) =>
        {
            if (args[0] == "revert" && args.Contains("--no-edit"))
            {
                reverts++;
                return new GitCli.GitResult(1, "", "fixture revert failed");
            }
            if (args[0] == "worktree" && args[1] == "remove")
            {
                removals++;
                return new GitCli.GitResult(1, "", "fixture cleanup failed");
            }
            return GitCli.Run(root, args);
        }))
        {
            var result = Repair(f).Run(f.Goal);
            Assert.Equal("repair-conflict", result.Reason);
            Assert.Contains("fixture revert failed", result.Detail);
            Assert.Contains("fixture cleanup failed", result.Detail);
        }
        Assert.Equal(1, reverts);
        Assert.Equal(1, removals);
        var progress = Store(f).ReadAttempt(f.Goal.Id)!.RepairProgress!["crosswalk"];
        Assert.Null(progress.RebuiltTip);
        Assert.True(Directory.Exists(progress.WorktreePath));
        Assert.NotNull(Store(f).ReadFailure(f.Goal.Id));
        Assert.Equal(candidate, FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD"));
        Assert.Equal(integration, FixtureRefFileReader.Read(f.Repositories.Crosswalk.CheckoutPath, "main"));

        var retried = Repair(f).Run(f.Goal);

        Assert.True(retried.Repaired, retried.Detail);
        Assert.False(Directory.Exists(progress.WorktreePath));
        Assert.Equal(integration, FixtureRefFileReader.Read(f.Repositories.Crosswalk.CheckoutPath, "main"));
        Assert.Equal("fixture secondary change", Git(f.SecondaryWorktree, "show", "HEAD:example.txt"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Run_PublicationInterrupted_ResumesWithoutDoubleRevert(bool published, bool legacyPath)
    {
        using var f = CompensatedTuple();
        var ownedWorktrees = new List<string>();
        var originalWorktrees = WorktreePaths();
        try
        {
            var candidate = FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD");
            var integration = FixtureRefFileReader.Read(f.Repositories.Crosswalk.CheckoutPath, "main");
            var intercepted = 0;
            using (LandingExecutor.UseGitRunner((root, args) =>
            {
                if (args[0] == "worktree" && args[1] == "add")
                    ownedWorktrees.Add(args[3]);
                if (Path.GetFullPath(root) == Path.GetFullPath(f.SecondaryWorktree) &&
                    args[0] == "merge" && args.Contains("--ff-only"))
                {
                    intercepted++;
                    if (published) Assert.True(GitCli.Run(root, args).Succeeded);
                    throw new IOException("fixture interrupted publication");
                }
                return GitCli.Run(root, args);
            }))
            {
                Assert.Equal("repair-conflict", Repair(f).Run(f.Goal).Reason);
            }
            Assert.Equal(1, intercepted);
            var attempt = Store(f).ReadAttempt(f.Goal.Id)!;
            var progress = Assert.Single(attempt.RepairProgress!).Value;
            Assert.NotNull(progress.RebuiltTip);
            Assert.NotNull(Store(f).ReadFailure(f.Goal.Id));
            Assert.Equal(published ? progress.RebuiltTip : candidate, FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD"));
            if (legacyPath)
            {
                // Persist an older flat-layout path to exercise recovery across the layout change.
                var container = Path.GetDirectoryName(progress.WorktreePath)!;
                var previousPath = Path.Combine(OrchestratorTempRoot.GetParent(), Path.GetFileName(container));
                var legacyWorktree = previousPath + "-legacy";
                ownedWorktrees.Add(legacyWorktree);
                Git(f.Repositories.Crosswalk.CheckoutPath, "worktree", "move", progress.WorktreePath, legacyWorktree);
                Directory.Delete(container); // Empty, case-owned container only.
                progress = progress with { WorktreePath = legacyWorktree };
                // Recovery progress belongs to the failed attempt, even after candidate refs move.
                Store(f).RecordRepairProgress(f.Goal.Id, attempt.TupleCanonical, "crosswalk", progress);
            }

            var result = Repair(f).Run(f.Goal);

            Assert.True(result.Repaired, result.Detail);
            Assert.False(Directory.Exists(progress.WorktreePath));
            Assert.Equal(progress.RebuiltTip, FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD"));
            Assert.Equal(integration, FixtureRefFileReader.Read(f.Repositories.Crosswalk.CheckoutPath, "main"));
            Assert.Equal("fixture secondary change", Git(f.SecondaryWorktree, "show", "HEAD:example.txt"));
            Assert.Null(Store(f).ReadAttempt(f.Goal.Id));
            Assert.Equal(originalWorktrees, WorktreePaths());
        }
        finally
        {
            // Repair deliberately retains prepared work after interruption. The fixture only
            // owns worktrees under its root, so remove this case's external paths before it
            // disposes, even if arrangement or an assertion fails. Success is asserted above.
            foreach (var path in ownedWorktrees.Where(Directory.Exists))
                Git(f.Repositories.Crosswalk.CheckoutPath, "worktree", "remove", "--force", path);
        }

        string[] WorktreePaths() => f.Repositories.Crosswalk.Git("worktree", "list", "--porcelain", "-z")
            .Split('\0').Where(field => field.StartsWith("worktree ", StringComparison.Ordinal)).ToArray();
    }

    [Fact]
    public void Run_EmptyCompensation_ClearsRecoveryWithoutGitMutation()
    {
        using var f = new MultiRepositoryAcceptanceGateFixture();
        Store(f).Write(new MultiRepositoryLandingFailure(f.Goal.Id, seed.InitialTuple(f).Canonical,
            "default", "fixture", new Dictionary<string, IReadOnlyList<string>>(), [], DateTimeOffset.UtcNow));
        var before = Repositories(f);
        Assert.True(Repair(f).Run(f.Goal).Repaired);
        Assert.Equal(before, Repositories(f));
        Assert.Null(Store(f).ReadFailure(f.Goal.Id));
        Assert.Null(Store(f).ReadAttempt(f.Goal.Id));
    }

    [Fact]
    public void Run_LaterRepositoryFails_RetainsEarlierRebuildForResume()
    {
        using var f = new MultiRepositoryAcceptanceGateFixture();
        LandingResult LandHome()
        {
            var landing = LandingExecutor.Execute(f.Repositories.Kernel, f.Goal, f.Repositories.Workspace);
            Assert.True(landing.MainAdvanced, landing.Message);
            GoalOperationJournal.Completed(f.Repositories.Home.CheckoutPath, f.Goal, "conductor:land");
            throw new IOException("fixture failure after both repositories landed");
        }
        var receipt = f.RecordPassingAcceptance(seed.InitialTuple(f));
        var tupleLanding = new MultiRepositoryTupleLanding(f.Repositories.Workspace, f.Repositories.Registry);
        Assert.IsType<ConductorAdvanceOutcome.Held>(tupleLanding.Execute(f.Goal, GoalLifecycleState.Verified,
            receipt, LandHome, () => null).Hold);
        var failure = Store(f).ReadFailure(f.Goal.Id)!;
        Assert.Empty(failure.ManualRepairKeys);
        Assert.Equal(2, failure.CompensatingCommits.Count);
        var integration = FixtureRefFileReader.Read(f.Repositories.Crosswalk.CheckoutPath, "main");
        var homeIntegration = FixtureRefFileReader.Read(f.Repositories.Home.CheckoutPath, "main");
        var homeStart = FixtureRefFileReader.Read(f.HomeWorktree, "HEAD");
        var interrupted = 0;
        using (LandingExecutor.UseGitRunner((root, args) =>
        {
            if (root.Contains("-default-", StringComparison.Ordinal) && args[0] == "revert" && args.Contains("--no-edit"))
            {
                interrupted++;
                // The preceding repository's prepared/published tip must already be durable.
                var saved = Store(f).ReadAttempt(f.Goal.Id)!.RepairProgress!["crosswalk"];
                Assert.Equal(saved.RebuiltTip, FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD"));
                return new GitCli.GitResult(1, "", "fixture later repository failed");
            }
            return GitCli.Run(root, args);
        }))
        {
            Assert.Equal("repair-conflict", Repair(f).Run(f.Goal).Reason);
        }
        Assert.Equal(1, interrupted);
        Assert.Equal(homeStart, FixtureRefFileReader.Read(f.HomeWorktree, "HEAD"));
        var rebuilt = FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD");
        // Candidate work added after a completed rebuild remains intact on retry.
        File.WriteAllText(Path.Combine(f.SecondaryWorktree, "later.txt"), "preserve this candidate work\n");
        using (var launches = new GoalRepositoryWorktreeProvisionerFixtureSeedTests.GitLaunches())
        using (var setup = new InProcessGitFunnel.Scope(realOnly: false, preserveCensusLaunches: false))
        {
            Git(f.SecondaryWorktree, "add", "later.txt");
            Git(f.SecondaryWorktree, "commit", "-m", "Later candidate work");
            Assert.Empty(launches.Commands);
            Assert.Empty(setup.Launched);
        }
        var later = FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD");

        var result = Repair(f).Run(f.Goal);

        Assert.True(result.Repaired, result.Detail);
        Assert.Equal(later, FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD"));
        Git(f.SecondaryWorktree, "merge-base", "--is-ancestor", rebuilt, "HEAD");
        Assert.Equal(integration, FixtureRefFileReader.Read(f.Repositories.Crosswalk.CheckoutPath, "main"));
        Assert.Equal(homeIntegration, FixtureRefFileReader.Read(f.Repositories.Home.CheckoutPath, "main"));
        Assert.Equal("fixture home change", Git(f.HomeWorktree, "show", "HEAD:example.txt"));
        Assert.Null(Store(f).ReadFailure(f.Goal.Id));
        Assert.Null(Store(f).ReadAttempt(f.Goal.Id));
    }

    [Fact]
    public void Run_InterruptedPreparation_RestartsFromUntouchedCandidate()
    {
        using var f = CompensatedTuple();
        var before = FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD");
        var interrupted = 0;
        using (LandingExecutor.UseGitRunner((root, args) =>
        {
            var result = GitCli.Run(root, args);
            if (args[0] == "revert" && args.Contains("--no-edit"))
            {
                Assert.True(result.Succeeded, result.Error);
                interrupted++;
                throw new IOException("fixture stop after revert before progress write");
            }
            return result;
        }))
        {
            Assert.Equal("repair-conflict", Repair(f).Run(f.Goal).Reason);
        }
        Assert.Equal(1, interrupted);
        Assert.Equal(before, FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD"));
        Assert.Null(Store(f).ReadAttempt(f.Goal.Id)!.RepairProgress!["crosswalk"].RebuiltTip);
        var result = Repair(f).Run(f.Goal);
        Assert.True(result.Repaired, result.Detail);
        Assert.Equal("fixture secondary change", Git(f.SecondaryWorktree, "show", "HEAD:example.txt"));
    }

    [Fact]
    public void Run_MultipleCompensations_UndoesThemInReverseApplicationOrder()
    {
        using var f = new MultiRepositoryAcceptanceGateFixture();
        var first = FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD");
        var second = GoalRepositoryWorktreeProvisionerFixture.CommitChange(f.SecondaryWorktree, "second dependent edit\n");
        var crosswalk = f.Repositories.Crosswalk;
        crosswalk.Git("merge", "--ff-only", second);
        crosswalk.Git("revert", "--no-edit", second);
        var compensation1 = FixtureRefFileReader.Read(crosswalk.CheckoutPath, "HEAD");
        crosswalk.Git("revert", "--no-edit", first);
        var compensation2 = FixtureRefFileReader.Read(crosswalk.CheckoutPath, "HEAD");
        Store(f).Write(new MultiRepositoryLandingFailure(f.Goal.Id, f.Tuple().Canonical, "default", "fixture",
            new Dictionary<string, IReadOnlyList<string>> { ["crosswalk"] = [compensation1, compensation2] }, [], DateTimeOffset.UtcNow));
        Assert.Equal("seed", crosswalk.Git("show", "main:example.txt"));

        var result = Repair(f).Run(f.Goal);

        Assert.True(result.Repaired, result.Detail);
        Assert.Equal(compensation2, FixtureRefFileReader.Read(crosswalk.CheckoutPath, "main"));
        Assert.Equal("second dependent edit", Git(f.SecondaryWorktree, "show", "HEAD:example.txt"));
        crosswalk.Git("merge", "--no-edit", FixtureRefFileReader.Read(f.SecondaryWorktree, "HEAD"));
        Assert.Equal("second dependent edit", crosswalk.Git("show", "main:example.txt"));
    }

    [Fact]
    public void Setup_CompensatedTuple_MatchesConductorFailure()
    {
        using var dates = GoalRepositoryWorktreeProvisionerFixture.WithCommitDates("2026-01-02T03:04:05+00:00");
        using var conductor = FailedTuple();
        using var direct = CompensatedTuple();
        var expected = AssertCompensatedState(conductor);
        var actual = AssertCompensatedState(direct);
        Assert.Equal(expected.TupleCanonical, actual.TupleCanonical);
        Assert.Equal(expected.Steps.Select(step => (step.Key, step.Branch, step.PreTip, step.CandidateTip)),
            actual.Steps.Select(step => (step.Key, step.Branch, step.PreTip, step.CandidateTip)));
        Assert.Equal(conductor.Repositories.Crosswalk.ReadTree("main^{tree}"),
            direct.Repositories.Crosswalk.ReadTree("main^{tree}"));

        static MultiRepositoryLandingAttempt AssertCompensatedState(MultiRepositoryAcceptanceGateFixture fixture)
        {
            var store = Store(fixture);
            var goalId = fixture.Goal.Id;
            var failure = Assert.IsType<MultiRepositoryLandingFailure>(store.ReadFailure(goalId));
            var attempt = Assert.IsType<MultiRepositoryLandingAttempt>(store.ReadAttempt(goalId));
            Assert.Equal(goalId, failure.GoalId);
            Assert.Equal(goalId, attempt.GoalId);
            Assert.Equal("default", failure.FailingKey);
            Assert.Empty(failure.ManualRepairKeys);
            Assert.Equal(attempt.TupleCanonical, failure.TupleCanonical);
            Assert.Null(attempt.RepairProgress);
            Assert.Null(store.ReadLanding(goalId));
            Assert.Null(fixture.Gate.Store.TryRead(goalId));

            var crosswalk = fixture.Repositories.Crosswalk;
            var home = fixture.Repositories.Home;
            Assert.Collection(attempt.Steps,
                step =>
                {
                    var compensated = Assert.Single(failure.CompensatingCommits);
                    Assert.Equal("crosswalk", compensated.Key);
                    Assert.Equal(FixtureRefFileReader.Read(crosswalk.CheckoutPath, "main"), Assert.Single(compensated.Value));
                    var landed = crosswalk.Git("rev-parse", "main^");
                    var candidate = FixtureRefFileReader.Read(fixture.SecondaryWorktree, "HEAD");
                    Assert.Equal(new RepositoryLandingStep("crosswalk", crosswalk.CheckoutPath, "main",
                        step.PreTip, candidate, landed), step);
                    Assert.Equal($"{landed} {step.PreTip} {candidate}",
                        crosswalk.Git("rev-list", "--parents", "-n", "1", landed));
                    Assert.Equal(crosswalk.ReadTree(step.PreTip + "^{tree}"),
                        crosswalk.ReadTree("main^{tree}"));
                },
                step => Assert.Equal(new RepositoryLandingStep("default", home.CheckoutPath, "main",
                    FixtureRefFileReader.Read(home.CheckoutPath, "main"), FixtureRefFileReader.Read(fixture.HomeWorktree, "HEAD")), step));
            AssertWorktrees(crosswalk.CheckoutPath, fixture.SecondaryWorktree);
            AssertWorktrees(home.CheckoutPath, fixture.HomeWorktree);
            return attempt;
        }

        static void AssertWorktrees(string checkout, string candidate)
        {
            var paths = Git(checkout, "worktree", "list", "--porcelain", "-z").Split('\0')
                .Where(field => field.StartsWith("worktree ", StringComparison.Ordinal))
                .Select(field => Path.GetFullPath(field["worktree ".Length..]));
            Assert.Equal(new[] { Path.GetFullPath(checkout), Path.GetFullPath(candidate) }, paths);
        }
    }

    private MultiRepositoryAcceptanceGateFixture CompensatedTuple()
    {
        var fixture = new MultiRepositoryAcceptanceGateFixture();
        try
        {
            fixture.RecordCompensatedLandingFailure(seed.InitialTuple(fixture));
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    private static MultiRepositoryAcceptanceGateFixture FailedTuple()
    {
        var f = new MultiRepositoryAcceptanceGateFixture();
        f.HomeLanding = () => throw new IOException("fixture default landing failed");
        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(f.Driver().AdvanceOnce(f.Goal,
            ConductorAutonomyPolicy.Conservative).Outcome);
        Assert.Equal(MultiRepositoryLandingFailedHold.Kind, held.Decision!.DiscriminatingEvidence);
        Assert.Empty(Store(f).ReadFailure(f.Goal.Id)!.ManualRepairKeys);
        return f;
    }

    private static MultiRepositoryLandingRepair Repair(MultiRepositoryAcceptanceGateFixture f) =>
        new(f.Repositories.Workspace, f.Repositories.Registry);
    private static MultiRepositoryLandingRecordStore Store(MultiRepositoryAcceptanceGateFixture f) =>
        new(f.Repositories.Workspace.OrchestratorDirectory);
    private static string Git(string root, params string[] args) => GoalRepositoryWorktreeProvisionerFixture.Run(root, args);
    internal static string Repositories(MultiRepositoryAcceptanceGateFixture f) => JsonSerializer.Serialize(new
    {
        // Linked worktrees share these refs and registrations with their main checkout.
        Shared = new[] { f.Repositories.Home.CheckoutPath, f.Repositories.Crosswalk.CheckoutPath }
            .Select(path => new { Refs = Git(path, "show-ref"), Worktrees = Git(path, "worktree", "list", "--porcelain") }),
        Checkouts = new[] { f.Repositories.Home.CheckoutPath, f.Repositories.Crosswalk.CheckoutPath, f.HomeWorktree, f.SecondaryWorktree }
            // Porcelain v2 includes branch.oid (HEAD), including for detached worktrees.
            .Select(path => new { Status = Git(path, "status", "--porcelain=v2", "--branch"), Diff = Git(path, "diff", "HEAD") })
    });
    private static string Snapshot(MultiRepositoryAcceptanceGateFixture f) => JsonSerializer.Serialize(new
    {
        Repos = Repositories(f), Failure = Store(f).ReadFailure(f.Goal.Id),
        Attempt = Store(f).ReadAttempt(f.Goal.Id), Landing = Store(f).ReadLanding(f.Goal.Id),
        Receipt = f.Gate.Store.TryRead(f.Goal.Id)
    });
}
