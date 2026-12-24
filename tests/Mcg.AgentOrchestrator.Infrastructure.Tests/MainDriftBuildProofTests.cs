using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

// Parallel-safe. Each case owns its kernel, receipt store, repository, and worktree.
public sealed class MainDriftBuildProofTests
{
    private const string MainBranch = "main";

    [Fact]
    public void HeldReviewer_RetriesCompletedDeveloperForStoredCollision()
    {
        using var fixture = new Fixture(rename: true, reviewer: true);
        PassVerification(fixture.Kernel, fixture.Goal, fixture.Developer);
        Assert.Equal(WorkTaskStatus.Completed, fixture.Developer.Status);
        var receipt = fixture.Scan();
        var collision = Assert.Single(receipt.Collisions);
        fixture.Store.Write(receipt);
        var driver = CreateDriver(fixture.Kernel, fixture.Integrate,
            _ => throw new InvalidOperationException("Reviewer must wait for Developer retry."));
        driver.SelectMainDriftDispatchTaskIds = (goal, policy) =>
            DispatchReadinessRules.SelectFirstParallelSafeAssignedBatch(goal, DefaultAgents(), policy.AllowsAutonomousHighRiskOwnership).TaskIds;
        MainDriftDispatchIntegration.ConfigureDeveloperRouting(driver, fixture.Kernel, fixture.Store, fixture.Git.Repository, MainBranch,
            new(fixture.Git.Repository, build: (_, _, _) => throw new InvalidOperationException("No integration occurred.")));

        Assert.IsType<ConductorAdvanceOutcome.Held>(
            driver.AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive).Outcome);

        Assert.Equal(0, fixture.IntegrationCalls);
        Assert.Equal(WorkTaskStatus.Assigned, fixture.Developer.Status);
        Assert.Equal(RetryCause.MainDriftConflict, fixture.Developer.PendingRetryCause);
        AssertCollision(collision, Assert.Single(fixture.RetryNotes).Message);
    }

    [Fact]
    public void HeldTester_OpensConflictRoundAndDispatchesDeveloperWithEveryDriftDetail()
    {
        using var fixture = new ConductorConflictIntegrationRecordTests.Fixture(files:
        [
            new("src/First.cs", "base\n", "main\n", "goal\n"),
            new("src/Second.cs", "base\n", "main\n", "goal\n")
        ]);
        var git = fixture.GitFixture;
        var store = new MainDriftReceiptStore(Path.Combine(git.Repository, ".orchestrator"));
        var scanned = new MainDriftScanner().Scan(fixture.Goal.Id, git.Worktree, git.MainHead, git.OriginalHead);
        Assert.Equal(["src/First.cs", "src/Second.cs"], scanned.ConflictPaths);
        MainDriftSymbolCollision[] collisions =
        [
            new("FirstHelper", "src/GoalFirst.cs", git.MainHead, "src/MainFirst.cs"),
            new("SecondHelper", "src/GoalSecond.cs", scanned.MergeBase, "src/MainSecond.cs")
        ];
        store.Write(scanned with { Collisions = collisions });
        Assert.Equal(WorkTaskStatus.Completed, fixture.Developer.Status);
        var starts = 0;
        var driver = CreateDriver(fixture.Kernel, fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch, goal =>
        {
            starts++;
            Assert.Equal(RetryCause.MainDriftConflict, fixture.Developer.PendingRetryCause);
            Assert.True(ConductorConflictIntegrationMarker.Admits(fixture.Developer, git.Worktree));
            var note = Assert.Single(goal.Timeline, evt => evt.TaskId == fixture.Developer.Id &&
                evt.Kind == ProgressKind.TaskNote && evt.Message.Contains("Symbol collision FirstHelper", StringComparison.Ordinal)).Message;
            Assert.All(scanned.ConflictPaths, path => Assert.Contains($"Conflict path {path}", note));
            Assert.All(collisions, collision => AssertCollision(collision, note));
            return DispatchStartOutcome.Started();
        });
        driver.ConfigureDeveloperCompletionStructuralPreflightRetry(fixture.Kernel, fixture.Coordinator);
        driver.SelectMainDriftDispatchTaskIds = (goal, policy) =>
            DispatchReadinessRules.SelectFirstParallelSafeAssignedBatch(goal, DefaultAgents(), policy.AllowsAutonomousHighRiskOwnership).TaskIds;
        MainDriftDispatchIntegration.ConfigureDeveloperRouting(driver, fixture.Kernel, store, git.Repository, MainBranch,
            new(git.Repository, build: (_, _, _) => throw new InvalidOperationException("Unexpected clean integration proof.")));

        var hold = driver.AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.IsType<ConductorAdvanceOutcome.Held>(hold.Outcome);
        Assert.Equal(0, starts);
        Assert.Equal(1, fixture.RetryCalls);
        Assert.Equal(GoalOperationStatus.Begin, fixture.Entry.Status);
        Assert.IsType<ConductorAdvanceOutcome.Executed>(
            driver.AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive).Outcome);
        Assert.Equal(1, starts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CleanCollision_DispatchesDeveloperWithEveryCollisionAndRetryCause(bool overlap)
    {
        using var fixture = new Fixture(rename: true);
        var scanned = fixture.Scan();
        var collision = Assert.Single(scanned.Collisions);
        var second = new MainDriftSymbolCollision("Other", "src/Other.cs", scanned.MergeBase, "src/OtherCaller.cs");
        fixture.Store.Write(scanned with { Collisions = [collision, second], Overlaps = overlap ? scanned.Overlaps : [] });
        var builds = 0;
        var starts = 0;
        var driver = CreateDriver(fixture.Kernel, fixture.Integrate, goal =>
        {
            starts++;
            Assert.Equal(RetryCause.MainDriftConflict, fixture.Developer.PendingRetryCause);
            var note = Assert.IsType<AcceptedRetryFeedback>(goal.FindTask(fixture.Developer.Id).AcceptedRetryFeedback).Message;
            AssertCollision(collision, note);
            AssertCollision(second, note);
            return DispatchStartOutcome.Started();
        });
        MainDriftDispatchIntegration.ConfigureDeveloperRouting(driver, fixture.Kernel, fixture.Store, fixture.Git.Repository, MainBranch,
            new(fixture.Git.Repository, build: (_, _, _) =>
            {
                builds++;
                return new(true, 0, "");
            }));

        var advance = driver.AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(advance.Outcome);
        Assert.Equal(1, starts);
        Assert.Equal(overlap ? 1 : 0, builds);
        Assert.Single(fixture.RetryNotes);
        Assert.Equal(fixture.Merge!.ResultingCandidateSha, fixture.Head);
    }

    [Fact]
    public void CleanCollision_PreservesPendingFindingAndObligationInDeveloperDispatch()
    {
        using var fixture = new Fixture(rename: true);
        const string finding = "Reviewer finding: split the oversized source file.";
        var obligation = RetryCorrectionObligation.ForSourceSizeRatchet(fixture.Git.OriginalHead);
        fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Developer.Id, finding, RetryCause.NewSourceFinding,
            retryRoundKind: RetryRoundKind.Mechanical, authoritativeRetryFeedback: true, obligation: obligation);
        Assert.Equal(WorkTaskStatus.Assigned, fixture.Developer.Status);
        Assert.Equal(RetryCause.NewSourceFinding, fixture.Developer.PendingRetryCause);
        Assert.Null(fixture.Developer.LastDispatch);

        var scanned = fixture.Scan();
        var collision = Assert.Single(scanned.Collisions);
        fixture.Store.Write(scanned);
        var starts = 0;
        var driver = CreateDriver(fixture.Kernel, fixture.Integrate, goal =>
        {
            starts++;
            var developer = goal.FindTask(fixture.Developer.Id);
            Assert.Equal(RetryCause.MainDriftConflict, developer.PendingRetryCause);
            var feedback = Assert.IsType<AcceptedRetryFeedback>(developer.AcceptedRetryFeedback);
            AssertCollision(collision, feedback.Message);
            Assert.Equal(MainDriftDeveloperRoute.RenderNote(scanned) + "\n\n" + finding, feedback.Message);
            Assert.Equal(obligation with { FeedbackSha256 = RetryCorrectionObligation.HashFeedback(feedback.Message) },
                feedback.Obligation);
            Assert.Equal(feedback.Message, Assert.Single(developer.CriterionRetryFeedback));
            Assert.Same(developer, MainDriftDeveloperRoute.TryRoute(goal, scanned,
                (_, _, _, _, _, _) => throw new InvalidOperationException("Drift feedback was already routed.")));
            return DispatchStartOutcome.Started();
        });
        MainDriftDispatchIntegration.ConfigureDeveloperRouting(driver, fixture.Kernel, fixture.Store, fixture.Git.Repository,
            MainBranch, new(fixture.Git.Repository, build: (_, _, _) => new(true, 0, "")));

        var advance = driver.AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(advance.Outcome);
        Assert.Equal(1, starts);
        Assert.Equal(2, fixture.RetryNotes.Count());
        Assert.Equal(DeveloperBranchIntegrationStatus.Integrated, fixture.Merge!.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QueuedConflict_DispatchesDeveloperWithEveryDriftDetailAndRetryCause(bool previouslyRouted)
    {
        using var fixture = new ConductorConflictIntegrationRecordTests.Fixture(verifyDeveloper: false, files:
        [
            new("src/First.cs", "base\n", previouslyRouted ? "base\n" : "main\n", "goal\n"),
            new("src/Second.cs", "base\n", previouslyRouted ? "base\n" : "main\n", "goal\n"),
            new("src/Helpers.cs", "class Helpers { internal static int FirstHelper() => 1; internal static int SecondHelper() => 2; }\n",
                "class Helpers { internal static int FirstHelper() => 1; internal static int SecondHelper() => 2; }\n", "class Helpers { }\n"),
            new("src/Callers.cs", "class Callers { }\n",
                "class Callers { int Run() => Helpers.FirstHelper() + Helpers.SecondHelper(); }\n", "class Callers { }\n")
        ]);
        var git = fixture.GitFixture;
        var store = new MainDriftReceiptStore(Path.Combine(git.Repository, ".orchestrator"));
        var scanner = new MainDriftScanner();
        var mainHead = git.MainHead;
        if (previouslyRouted)
        {
            var collisionOnly = scanner.Scan(fixture.Goal.Id, git.Worktree, mainHead, git.OriginalHead);
            Assert.Empty(collisionOnly.ConflictPaths);
            Assert.NotEmpty(collisionOnly.Collisions);
            Assert.NotNull(MainDriftDeveloperRoute.TryRoute(fixture.Goal, collisionOnly,
                (goal, task, note, kind, cause, _) => fixture.Retry(goal, task, note, kind, cause)));
            Assert.Equal(RetryCause.MainDriftConflict, fixture.Developer.PendingRetryCause);
            Assert.Empty(GoalOperationJournal.Read(git.Repository, fixture.Goal.Id).LatestByOperation);

            File.WriteAllText(Path.Combine(git.Repository, "src/First.cs"), "main\n");
            File.WriteAllText(Path.Combine(git.Repository, "src/Second.cs"), "main\n");
            AdditiveConflictGitFixture.Commit(git.Repository, "Introduce conflicts after collision routing");
            mainHead = AdditiveConflictGitFixture.Git(git.Repository, "rev-parse", "HEAD").Trim();
        }
        else
        {
            Assert.Equal(RetryCause.Unknown, fixture.Developer.PendingRetryCause);
            Assert.Null(fixture.Developer.LatestRetryAt);
        }
        var receipt = scanner.Scan(fixture.Goal.Id, git.Worktree, mainHead, git.OriginalHead);
        Assert.Equal(["src/First.cs", "src/Second.cs"], receipt.ConflictPaths);
        Assert.Equal(["FirstHelper", "SecondHelper"], receipt.Collisions.Select(collision => collision.Identifier));
        store.Write(receipt);
        var instruction = MainDriftDeveloperRoute.ConflictInstruction(MainDriftDeveloperRoute.RenderNote(receipt));
        Assert.Equal(WorkTaskStatus.Assigned, fixture.Developer.Status);
        var priorRetryAt = fixture.Developer.LatestRetryAt;
        var starts = 0;
        var driver = CreateDriver(fixture.Kernel, fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch, goal =>
        {
            starts++;
            Assert.Equal(RetryCause.MainDriftConflict, fixture.Developer.PendingRetryCause);
            Assert.True(ConductorConflictIntegrationMarker.Admits(fixture.Developer, git.Worktree));
            var note = previouslyRouted
                ? Assert.Single(goal.Timeline, evt => evt.TaskId == fixture.Developer.Id &&
                    evt.Kind == ProgressKind.TaskNote && evt.Message == instruction).Message
                : Assert.IsType<AcceptedRetryFeedback>(fixture.Developer.AcceptedRetryFeedback).Message;
            var brief = fixture.Kernel.BuildTaskBrief(goal.Id, fixture.Developer.Id).Content;
            Assert.All(receipt.ConflictPaths, path => Assert.Contains($"Conflict path {path}", note));
            Assert.All(receipt.Collisions, collision => AssertCollision(collision, note));
            Assert.Contains(note.ReplaceLineEndings(Environment.NewLine), brief.ReplaceLineEndings(Environment.NewLine));
            return DispatchStartOutcome.Started();
        });
        driver.ConfigureDeveloperCompletionStructuralPreflightRetry(fixture.Kernel, fixture.Coordinator);
        MainDriftDispatchIntegration.ConfigureDeveloperRouting(driver, fixture.Kernel, store, git.Repository, MainBranch,
            new(git.Repository, build: (_, _, _) => throw new InvalidOperationException("Unexpected clean integration proof.")));

        Assert.IsType<ConductorAdvanceOutcome.Executed>(
            driver.AdvanceOnce(fixture.Goal, ConductorAutonomyPolicy.Permissive).Outcome);

        Assert.Equal(1, starts);
        Assert.Equal(1, fixture.RetryCalls);
        Assert.Equal(GoalOperationStatus.Begin, fixture.Entry.Status);
        if (previouslyRouted)
            Assert.Equal(priorRetryAt, fixture.Developer.LatestRetryAt);
    }

    [Fact]
    public void CurrentDriftReceipt_DoesNotReopenRetiredConflictForSameRetry()
    {
        using var fixture = new ConductorConflictIntegrationRecordTests.Fixture();
        Assert.True(fixture.Coordinator.TryRecord(fixture.Goal).Started);
        var git = fixture.GitFixture;
        File.WriteAllText(Path.Combine(git.Worktree, "src/Operator.cs"), "class OperatorRecovery { }\n");
        AdditiveConflictGitFixture.Commit(git.Worktree, "Operator recovery while conflict retry is pending");
        var head = AdditiveConflictGitFixture.Git(git.Worktree, "rev-parse", "HEAD").Trim();
        var receipt = new MainDriftScanner().Scan(fixture.Goal.Id, git.Worktree, git.MainHead, head);
        Assert.Equal(AdditiveConflictGitFixture.WidgetPath, Assert.Single(receipt.ConflictPaths));

        var result = fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal, receipt);

        Assert.Same(fixture.InnerResult, result);
        Assert.Equal(DeveloperBranchIntegrationStatus.Conflict, result.Status);
        Assert.False(result.CanDispatch);
        Assert.Equal(GoalOperationStatus.Failed, fixture.Entry.Status);
        Assert.Equal(1, fixture.RetryCalls);
        Assert.Equal(head, AdditiveConflictGitFixture.Git(git.Worktree, "rev-parse", "HEAD").Trim());
        Assert.False(GitCli.IsWorktreeDirty(git.Worktree));
    }

    [Fact]
    public void RatchetConflictWithOverlap_BuildsResolvedHeadOnceAndRoutesDrift()
    {
        var (kernel, goal) = SimpleGoal();
        const string helper = "class Original { }\n";
        const string caller = "class Caller { }\n";
        using var git = new AdditiveConflictGitFixture(
        [
            .. AdditiveConflictGitFixture.RatchetFiles(),
            new("src/Original.cs", helper, helper, "class Original\n{\n    internal static int Finding() => 1;\n}\n"),
            new("src/Caller.cs", caller, "class Caller { int Run() => Original.Finding(); }\n", caller)
        ], goal.Id);
        var receipt = new MainDriftScanner().Scan(goal.Id, git.Worktree, git.MainHead, git.OriginalHead);
        Assert.Equal(SourceSizeRatchet.SourcePath, Assert.Single(receipt.ConflictPaths));
        Assert.Equal(
        [
            new MainDriftSymbolOverlap("Finding", "src/Original.cs", git.MainHead, "src/Caller.cs"),
            new MainDriftSymbolOverlap("Original", "src/Original.cs", git.MainHead, "src/Caller.cs")
        ], receipt.Overlaps);
        var builtHeads = new List<string>();
        OrchestratorBuildCheckResult Build(string worktree)
        {
            builtHeads.Add(AdditiveConflictGitFixture.Git(worktree, "rev-parse", "HEAD").Trim());
            return new(true, 0, "");
        }

        var ratchet = new RatchetConflictDispatchIntegration(kernel, git.Repository, MainBranch,
            Path.Combine(git.Repository, ".orchestrator", "conduct-events.log"), Build);
        var proof = new MainDriftBuildProof(git.Repository, build: (worktree, _, _) => Build(worktree));

        var result = proof.Integrate(goal, ratchet.IntegrateMainBeforeDeveloperDispatch,
            (receipt, git.MainHead, git.OriginalHead), (goalId, taskId, note, kind, cause, obligation) =>
                kernel.RetryTaskAutomatically(goalId, taskId, note, cause, retryRoundKind: kind, authoritativeRetryFeedback: true,
                    obligation: obligation));

        Assert.Equal(DeveloperBranchIntegrationStatus.Integrated, result.Status);
        Assert.Equal(result.ResultingCandidateSha, Assert.Single(builtHeads));
        var developer = Assert.Single(goal.Tasks, task => task.RequiredRole == AgentRole.Developer);
        Assert.Equal(RetryCause.MainDriftConflict, developer.PendingRetryCause);
        var feedback = Assert.IsType<AcceptedRetryFeedback>(developer.AcceptedRetryFeedback);
        Assert.Contains($"Conflict path {SourceSizeRatchet.SourcePath}", feedback.Message);
    }

    [Fact]
    public void CompileFailure_KeepsMergedCandidateAndRoutesBoundedDiagnosticsOnce()
    {
        using var fixture = new Fixture();
        var receipt = fixture.Scan();
        fixture.Store.Write(receipt);
        Assert.Equal(new MainDriftSymbolOverlap("Finding", "src/Original.cs", fixture.Git.MainHead, "src/Caller.cs"),
            Assert.Single(receipt.Overlaps));
        Assert.False(receipt.HasDrift);
        var output = "error CS0103: Missing helper\n" +
            string.Concat(Enumerable.Repeat("long compiler output\n", 2000)) +
            "compiler summary";
        var calls = new List<(string Worktree, string Before, string After)>();
        OrchestratorBuildCheckResult Build(string worktree, string before, string after)
        {
            calls.Add((worktree, before, after));
            Assert.Equal(after, fixture.Head);
            return new(true, 1, output);
        }
        var proof = new MainDriftBuildProof(fixture.Git.Repository, build: Build);

        var result = proof.Integrate(fixture.Goal, fixture.Integrate, fixture.Observe(), fixture.Retry);

        Assert.Equal(DeveloperBranchIntegrationStatus.Integrated, result.Status);
        Assert.Same(fixture.Merge, result);
        var merged = result.ResultingCandidateSha;
        Assert.Equal((fixture.Git.Worktree, fixture.Git.OriginalHead, merged), Assert.Single(calls));
        Assert.NotEqual(fixture.Git.OriginalHead, fixture.Head);
        Assert.Equal(merged, fixture.Head);
        Assert.False(GitCli.IsWorktreeDirty(fixture.Git.Worktree));
        Assert.Equal(RetryCause.MainDriftConflict, fixture.Developer.PendingRetryCause);
        var note = Assert.Single(fixture.RetryNotes).Message;
        Assert.Contains("Kept the merged candidate", note);
        Assert.DoesNotContain("Restored the pre-merge head", note);
        Assert.Contains("Compile diagnostics (exit 1)", note);
        Assert.Contains(VerificationTextBounds.BoundText(output, path: null), note);
        Assert.Contains("error CS0103: Missing helper", note);
        Assert.Contains("compiler summary", note);
        Assert.DoesNotContain(output, note);
        Assert.DoesNotContain(GoalOperationJournal.Read(fixture.Git.Repository, fixture.Goal.Id).LatestByOperation,
            entry => entry.Operation == "conductor:main-drift-proof-restoration");

        var reloaded = new MainDriftBuildProof(fixture.Git.Repository, build: Build);
        var subsequent = reloaded.Integrate(fixture.Goal, fixture.Integrate, fixture.Observe(), fixture.Retry);
        Assert.Equal(DeveloperBranchIntegrationStatus.Current, subsequent.Status);
        Assert.Equal(2, fixture.IntegrationCalls);
        Assert.Equal(merged, fixture.Head);
        Assert.Single(calls);
        Assert.Single(fixture.RetryNotes);
    }

    [Theory]
    [InlineData(true, "Build check failed: build host unavailable")]
    [InlineData(false, "launcher missing")]
    public void BuildNotRun_RestoresPreMergeHeadAndRoutesDiagnosticsOnce(bool throws, string diagnostic)
    {
        using var fixture = new Fixture();
        fixture.Store.Write(fixture.Scan());
        var builds = 0;
        OrchestratorBuildCheckResult Build(string worktree, string before, string after)
        {
            builds++;
            if (throws)
                throw new InvalidOperationException("build host unavailable");
            return new(false, 7, "launcher missing");
        }

        var proof = new MainDriftBuildProof(fixture.Git.Repository, build: Build);
        var result = proof.Integrate(fixture.Goal, fixture.Integrate, fixture.Observe(), fixture.Retry);

        Assert.Equal(DeveloperBranchIntegrationStatus.Current, result.Status);
        fixture.Git.AssertRestored();
        Assert.Equal(RetryCause.MainDriftConflict, fixture.Developer.PendingRetryCause);
        var note = Assert.Single(fixture.RetryNotes).Message;
        Assert.Contains("Restored the pre-merge head", note);
        Assert.Contains("Build check did not run", note);
        Assert.Contains(diagnostic, note);
        Assert.Contains(GoalOperationJournal.Read(fixture.Git.Repository, fixture.Goal.Id).LatestByOperation,
            entry => entry.Operation == "conductor:main-drift-proof-restoration" &&
                entry.Status == GoalOperationStatus.Completed);

        var reloaded = new MainDriftBuildProof(fixture.Git.Repository, build: Build);
        Assert.Equal(result, reloaded.Integrate(fixture.Goal, fixture.Integrate, fixture.Observe(), fixture.Retry));
        Assert.Equal(1, fixture.IntegrationCalls);
        Assert.Equal(1, builds);
        Assert.Single(fixture.RetryNotes);
    }

    [Fact]
    public void CompileFailureOnDirtyWorktree_RestoresPreMergeHead()
    {
        using var fixture = new Fixture();
        fixture.Store.Write(fixture.Scan());
        var proof = new MainDriftBuildProof(fixture.Git.Repository, build: (worktree, _, _) =>
        {
            File.AppendAllText(Path.Combine(worktree, "src", "Caller.cs"), "// edited during build\n");
            return new(true, 1, "error CS0103: Missing helper");
        });

        var result = proof.Integrate(fixture.Goal, fixture.Integrate, fixture.Observe(), fixture.Retry);

        Assert.Equal(DeveloperBranchIntegrationStatus.Current, result.Status);
        fixture.Git.AssertRestored();
        var note = Assert.Single(fixture.RetryNotes).Message;
        Assert.Contains("Restored the pre-merge head", note);
        Assert.Contains("Compile diagnostics (exit 1)", note);
    }

    [Fact]
    public void FailedBuildKeepsSuccessorWhenCompareAndSwapLoses()
    {
        using var fixture = new Fixture();
        fixture.Store.Write(fixture.Scan());
        string? successor = null;
        var proof = new MainDriftBuildProof(fixture.Git.Repository, build: (_, _, _) =>
        {
            var commit = InfrastructureTestSupport.RunGitProbe(fixture.Git.Worktree,
                ["commit", "--allow-empty", "-m", "Advance while build is running"]);
            Assert.True(commit.Succeeded, commit.StandardError);
            successor = fixture.Head;
            return new(true, 1, "error CS0103: Missing helper");
        });

        var result = proof.Integrate(fixture.Goal, fixture.Integrate, fixture.Observe(), fixture.Retry);

        Assert.NotNull(successor);
        Assert.NotEqual(fixture.Merge!.ResultingCandidateSha, successor);
        Assert.Equal(successor, fixture.Head);
        Assert.Equal(DeveloperBranchIntegrationStatus.Failed, result.Status);
        Assert.Contains("operator recovery required", result.Message);
        var note = Assert.Single(fixture.RetryNotes).Message;
        Assert.Contains("operator recovery required", note);
        Assert.Contains("error CS0103: Missing helper", note);
    }

    [Fact]
    public void CancelledBuild_RestoresCandidateAndPropagatesCancellation()
    {
        using var fixture = new Fixture();
        fixture.Store.Write(fixture.Scan());
        var cancelled = new OperationCanceledException("cancelled proof");
        var builds = 0;
        var proof = new MainDriftBuildProof(fixture.Git.Repository, build: (_, _, _) =>
        {
            builds++;
            throw cancelled;
        });

        Assert.Same(cancelled, Assert.Throws<OperationCanceledException>(() =>
            proof.Integrate(fixture.Goal, fixture.Integrate, fixture.Observe(), fixture.Retry)));
        Assert.Equal(1, builds);
        fixture.Git.AssertRestored();
        Assert.Empty(fixture.RetryNotes);
    }

    [Theory]
    [InlineData("unrelated")]
    [InlineData("stale-main")]
    [InlineData("stale-goal")]
    public void IntegrationWithoutCurrentOverlapOrDriftKeepsMergeAndSkipsBuildAndRetry(string scenario)
    {
        using var fixture = new Fixture(rename: scenario != "unrelated", unrelated: scenario == "unrelated");
        var receipt = fixture.Scan();
        if (scenario == "unrelated")
        {
            Assert.Empty(receipt.Overlaps);
            Assert.False(receipt.HasDrift);
        }
        else
        {
            Assert.Equal(new MainDriftSymbolOverlap("Finding", "src/Original.cs", fixture.Git.MainHead, "src/Caller.cs"),
                Assert.Single(receipt.Overlaps));
            Assert.True(receipt.HasDrift);
        }
        fixture.Store.Write(scenario switch
        {
            "stale-main" => receipt with { MainRevision = receipt.MergeBase },
            "stale-goal" => receipt with { GoalRevision = receipt.MergeBase },
            _ => receipt
        });
        var builds = 0;
        var proof = new MainDriftBuildProof(fixture.Git.Repository, build: (_, _, _) =>
        {
            builds++;
            return new(true, 0, "");
        });

        var result = proof.Integrate(fixture.Goal, fixture.Integrate, fixture.Observe(), fixture.Retry);

        Assert.Equal(0, builds);
        Assert.Equal(DeveloperBranchIntegrationStatus.Integrated, result.Status);
        Assert.Same(fixture.Merge, result);
        Assert.NotEqual(fixture.Git.OriginalHead, fixture.Head);
        Assert.Equal(result.ResultingCandidateSha, fixture.Head);
        Assert.Empty(fixture.RetryNotes);
        Assert.Equal(RetryCause.Unknown, fixture.Developer.PendingRetryCause);
    }

    private static void AssertCollision(MainDriftSymbolCollision collision, string note) =>
        Assert.Contains($"Symbol collision {collision.Identifier} (goal path {collision.GoalPath}, " +
            $"main commit {collision.MainCommit}, main path {collision.MainPath})", note);

    private static ConductorDriver CreateDriver(AgentOrchestratorKernel kernel,
        Func<Goal, DeveloperBranchIntegrationResult> integrate, Func<Goal, DispatchStartOutcome> start) => new(
        getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
        getRunningPaidWorkerCount: () => 0,
        createWorkspace: _ => throw new InvalidOperationException("Unexpected workspace creation."),
        dispatchAndStart: start,
        startRecordedDispatches: null,
        buildServerShutdown: null,
        runAcceptanceVerification: _ => throw new InvalidOperationException("Unexpected acceptance verification."),
        runAdvisorySemanticAcceptance: null,
        retryTask: null,
        recordTaskNote: (goal, task, note) => kernel.RecordTaskNote(goal, task, note),
        recordCriterionRetryFeedback: null,
        clearCriterionRetryFeedback: null,
        rebaseOntoMain: _ => throw new InvalidOperationException("Unexpected landing rebase."),
        land: (_, _) => throw new InvalidOperationException("Unexpected landing."),
        afterSuccessfulLanding: null,
        record: _ => throw new InvalidOperationException("Unexpected goal recording."),
        cleanup: _ => throw new InvalidOperationException("Unexpected cleanup."),
        writeEscalation: (_, _, reason) => throw new InvalidOperationException($"Unexpected escalation: {reason}"),
        classifyChangeRisk: _ => null,
        integrateMainBeforeDeveloperDispatch: integrate,
        retryTaskWithCause: (goal, task, note, kind, cause) =>
            kernel.RetryTaskAutomatically(goal, task, note, cause, retryRoundKind: kind, authoritativeRetryFeedback: true),
        recordPreDispatchIntegrationReceipt: new PreDispatchIntegrationReceiptRecorder(kernel).Record);

    private sealed class Fixture : IDisposable
    {
        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal Goal Goal { get; }
        internal TaskSpec Developer => Goal.Tasks.First();
        internal AdditiveConflictGitFixture Git { get; }
        internal MainDriftReceiptStore Store { get; }
        internal int IntegrationCalls { get; private set; }
        internal DeveloperBranchIntegrationResult? Merge { get; private set; }
        internal string Head => AdditiveConflictGitFixture.Git(Git.Worktree, "rev-parse", "HEAD").Trim();
        internal IEnumerable<ProgressEvent> RetryNotes => Goal.Timeline.Where(evt =>
            evt.TaskId == Developer.Id && evt.Kind == ProgressKind.TaskRetried);

        internal Fixture(bool rename = false, bool unrelated = false, bool reviewer = false)
        {
            Goal = Kernel.CreateGoal("Change the helper", reviewer
                ? [new(TaskId.New(), "Implement", AgentRole.Developer), new(TaskId.New(), "Review", AgentRole.Reviewer)]
                : [new(TaskId.New(), "Implement", AgentRole.Developer)]);
            Kernel.ActivateGoal(Goal.Id, DefaultAgents());
            const string original = "class Original\n{\n    internal static int Finding(int value) => 1;\n}\n";
            const string noCall = "class Caller { }\n";
            var edited = rename ? original.Replace("Finding", "Renamed", StringComparison.Ordinal) :
                original.Replace("int value", "long value", StringComparison.Ordinal);
            Git = new([
                new("src/Original.cs", original, original, edited),
                new("src/Caller.cs", noCall,
                    unrelated ? "class Caller { int Run() => 1; }\n" : "class Caller { int Run() => Original.Finding(1); }\n",
                    noCall)
            ], Goal.Id);
            Store = new(Path.Combine(Git.Repository, ".orchestrator"));
        }

        internal MainDriftReceipt Scan() => new MainDriftScanner().Scan(Goal.Id, Git.Worktree, Git.MainHead, Git.OriginalHead);

        internal (MainDriftReceipt?, string?, string?) Observe() =>
            MainDriftDispatchIntegration.ObserveMainDrift(Store, Git.Repository, MainBranch, Goal.Id);

        internal DeveloperBranchIntegrationResult Integrate(Goal goal)
        {
            IntegrationCalls++;
            return Merge = ConductorDriver.IntegrateMainBeforeDispatch(Git.Repository, goal, AgentRole.Developer, MainBranch);
        }

        internal TaskSpec Retry(GoalId goalId, TaskId taskId, string note, RetryRoundKind? kind, RetryCause cause,
            RetryCorrectionObligation? obligation) =>
            Kernel.RetryTaskAutomatically(goalId, taskId, note, cause, retryRoundKind: kind, authoritativeRetryFeedback: true,
                obligation: obligation);

        public void Dispose() => Git.Dispose();
    }
}
