using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using AcceptanceManifestCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using PlanningAttempt = Mcg.AgentOrchestrator.App.Orchestration.PreTesterTestImpactPlanAttemptCoordinator;

[Trait("Isolation", "ProcessSpawning")]
public sealed class TickTestImpactPlanMemoTests
{
    private const string Source = "src/Mcg.AgentOrchestrator.Infrastructure/Widget.cs";
    private const string Generated = "src/Widget/obj/Generated.cs";
    private const string IgnoredGenerated = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/obj/Debug/IgnoredGenerated.cs";
    private const string IgnoredSource = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/IgnoredWidgetInput.cs";
    private const string GuardSource = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/WidgetGuardTests.cs";

    [Fact]
    public void FourDispatchStartConsumersShareOnePlannerCall()
    {
        using var fixture = new Fixture();
        fixture.WriteIgnoredSource(IgnoredGenerated);
        var goal = fixture.CreateGoal(out var kernel);
        var driver = fixture.CreateDriver(kernel);
        var reviewer = Assert.Single(goal.Tasks);

        // Advance main before each cold tick so neither the cross-tick candidate
        // identity nor the tick planner result can hide a direct-planner bypass.
        Action[] consumers =
        [
            () =>
            {
                ReadGuards(driver, fixture);
                Assert.Equal(fixture.Candidate.Head, driver.GetPreReviewEvidenceContext(goal).CandidateSha);
            },
            () =>
            {
                FindingEvidenceContinuationCoordinator.TrySelectFindingEvidenceContinuation(driver, goal, reviewer, out _, out var reason);
                Assert.NotEqual("candidate-unavailable", reason);
            },
            () => Assert.NotNull(driver._resolveCandidateIdentity(goal).Identity),
            () => Assert.True(driver.GetPreReviewEvidenceContext(goal).MappingNeedsInput)
        ];
        foreach (var consumer in consumers)
        {
            Git(fixture.Root, "commit", "--allow-empty", "-m", "Advance main for cold tick");
            using var coldTick = driver.BeginTestImpactPlanTick();
            driver.BeginTick();
            var before = fixture.PlannerCalls;
            consumer();
            Assert.Equal(before + 1, fixture.PlannerCalls);
        }

        using var warmTick = driver.BeginTestImpactPlanTick();
        driver.BeginTick();
        var plannerCalls = fixture.PlannerCalls;
        var guardCalls = fixture.GuardCalls;
        foreach (var consumer in consumers)
            consumer();
        ReadGuards(driver, fixture);
        ReadDecision(driver, goal);

        Assert.Equal(plannerCalls + 1, fixture.PlannerCalls);
        Assert.Equal(guardCalls + 1, fixture.GuardCalls);
    }

    [Theory]
    [InlineData(IgnoredSource, false)]
    [InlineData(IgnoredGenerated, true)]
    public void IgnoredPlanningInputsDoNotReuseMemo(string ignoredPath, bool explicitlyChanged)
    {
        using var fixture = new Fixture();
        fixture.WriteIgnoredSource(ignoredPath);
        var candidate = fixture.Candidate;
        var memo = fixture.CreateMemo();
        string[] paths = explicitlyChanged ? [Source, ignoredPath] : [Source];
        var summary = RepositoryChangeClassifier.Classify(paths);

        memo.Plan(candidate, summary);
        memo.Plan(candidate, summary);
        memo.SelectReverseDependents(candidate, paths);
        memo.SelectReverseDependents(candidate, paths);

        Assert.Equal(2, fixture.PlannerCalls);
        Assert.Equal(2, fixture.GuardCalls);
    }

    [Fact]
    public void PreReviewRecordedIdentitySharesCandidateManifestPlan()
    {
        using var fixture = new Fixture();
        var goal = fixture.CreateGoal(out var kernel);
        var driver = fixture.CreateDriver(kernel);
        var candidateSha = fixture.Candidate.Head;
        var manifest = GoalAcceptanceVerifier.ComputeEffectiveAcceptancePlanIdentity(fixture.Worktree, fixture.ChangedFiles);
        var direct = PreReviewEvidenceReceipts.ResolveRecordedCandidateIdentity(
            fixture.Root, goal.Id, candidateSha, "main", projectHomeDirectory: null, executedManifestIdentity: manifest);
        Assert.False(string.IsNullOrWhiteSpace(direct.TreeSha));
        Assert.Equal(manifest, direct.ManifestIdentity);

        var memo = fixture.CreateMemo();
        driver.TestImpactPlanMemoFactory = () => memo;
        (string? TreeSha, string? ManifestIdentity) ReadRecordedIdentity() =>
            TickTestImpactPlanMemo.ResolvePreReviewRecordedCandidateIdentity(
                memo, fixture.Root, goal.Id, candidateSha, "main", projectHomeDirectory: null, executedManifestIdentity: manifest);

        using var tick = driver.BeginTestImpactPlanTick();
        driver.BeginTick();
        Assert.Equal(direct, ReadRecordedIdentity());
        Assert.Equal(1, fixture.PlannerCalls);
        Assert.NotNull(driver._resolveCandidateIdentity(goal).Identity);
        Assert.Equal(direct, ReadRecordedIdentity());
        Assert.Equal(1, fixture.PlannerCalls);
    }

    [Fact]
    public void DistinctCandidateHeadsPlanSeparately()
    {
        using var fixture = new Fixture();
        var memo = fixture.CreateMemo();
        var candidate = fixture.Candidate;
        var summary = RepositoryChangeClassifier.Classify([Source]);
        memo.Plan(candidate, summary);
        Git(fixture.Worktree, "commit", "--allow-empty", "-m", "Advance candidate");
        var next = fixture.Candidate;
        Assert.NotEqual(candidate.Head, next.Head);
        Assert.Equal(candidate.MainRevision, next.MainRevision);

        memo.Plan(next, summary);
        memo.Plan(next, summary);

        Assert.Equal(2, fixture.PlannerCalls);
    }

    [Fact]
    public void DistinctMainRevisionsPlanSeparately()
    {
        using var fixture = new Fixture();
        var memo = fixture.CreateMemo();
        var candidate = fixture.Candidate;
        var summary = RepositoryChangeClassifier.Classify([Source]);
        memo.Plan(candidate, summary);
        Git(fixture.Root, "commit", "--allow-empty", "-m", "Advance main");
        var next = fixture.Candidate;
        Assert.NotEqual(candidate.MainRevision, next.MainRevision);
        Assert.Equal(candidate.Head, next.Head);
        Assert.Equal(candidate.MergeBase, next.MergeBase);

        memo.Plan(next, summary);
        memo.Plan(next, summary);

        Assert.Equal(2, fixture.PlannerCalls);
    }

    [Fact]
    public void DistinctChangedFileSetsPlanSeparately()
    {
        using var fixture = new Fixture();
        var memo = fixture.CreateMemo();
        var candidate = fixture.Candidate;
        memo.Plan(candidate, RepositoryChangeClassifier.Classify([Source]));
        var withGenerated = memo.Plan(candidate, RepositoryChangeClassifier.Classify([Generated, Source]));
        var reordered = memo.Plan(candidate, RepositoryChangeClassifier.Classify([Source, Generated]));

        Assert.Same(withGenerated, reordered);
        Assert.Equal(2, fixture.PlannerCalls);
    }

    [Fact]
    public void NextTickDoesNotReuseMemo()
    {
        using var fixture = new Fixture();
        var goal = fixture.CreateGoal(out var kernel);
        var driver = fixture.CreateDriver(kernel);

        using (driver.BeginTestImpactPlanTick())
        {
            driver.BeginTick(kernel, 1);
            driver.GetPreReviewEvidenceContext(goal);
            driver.BeginTick(kernel, 1);
            driver.GetPreReviewEvidenceContext(goal);
            Assert.Equal(1, fixture.PlannerCalls);
        }

        using (driver.BeginTestImpactPlanTick())
        {
            driver.BeginTick(kernel, 2);
            driver.GetPreReviewEvidenceContext(goal);
            Assert.Equal(2, fixture.PlannerCalls);
        }

        Git(fixture.Worktree, "commit", "--allow-empty", "-m", "Advance candidate outside the tick");
        Assert.Equal(fixture.Candidate.Head, driver.GetPreReviewEvidenceContext(goal).CandidateSha);
        Assert.Equal(2, fixture.PlannerCalls);
    }

    [Fact]
    public void PlannerFailureIsNotCached()
    {
        using var fixture = new Fixture();
        var calls = 0;
        var memo = new TickTestImpactPlanMemo((summary, path) =>
        {
            if (++calls == 1)
                throw new InvalidOperationException("Injected planning failure");
            return RepositoryTestImpactPlanner.Plan(summary, path);
        });
        var candidate = fixture.Candidate;
        var change = RepositoryChangeClassifier.Classify([Source]);

        Assert.Throws<InvalidOperationException>(() => memo.Plan(candidate, change));
        var recovered = memo.Plan(candidate, change);
        Assert.Same(recovered, memo.Plan(candidate, change));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void DistinctManifestChecksScopeSeparately()
    {
        using var fixture = new Fixture();
        var calls = 0;
        var memo = new TickTestImpactPlanMemo((_, _) =>
        {
            calls++;
            return new(true, false, "Focused impact",
                [new("widget tests", ["dotnet", "test", "--project", "tests/Widget.Tests/Widget.Tests.csproj"], "Changed widget")]);
        });
        var candidate = fixture.Candidate;
        var summary = RepositoryChangeClassifier.Classify([Source]);
        var declared = new AcceptanceManifestCheck { Type = "dotnet-test", Project = "tests/Widget.Tests/Widget.Tests.csproj" };
        var other = new AcceptanceManifestCheck { Type = "dotnet-test", Project = "tests/Other.Tests/Other.Tests.csproj" };

        ManifestScopedImpactPlan.WithRawPlanner((changes, _) => memo.Plan(candidate, changes), () =>
        {
            Assert.Single(ManifestScopedImpactPlan.Plan(summary, fixture.Worktree, [declared]).Checks);
            Assert.Empty(ManifestScopedImpactPlan.Plan(summary, fixture.Worktree, [other]).Checks);
            Assert.Single(ManifestScopedImpactPlan.Plan(summary, fixture.Worktree, [declared]).Checks);
            return true;
        });
        Assert.Equal(1, calls);
    }

    [Fact]
    public void DistinctTargetHomesScopeSeparately()
    {
        using var fixture = new Fixture();
        var memo = fixture.CreateMemo();
        var candidate = fixture.Candidate;
        var summary = RepositoryChangeClassifier.Classify([Source]);
        var home = new WorkerTargetHome();
        var foreign = new WorkerTargetHome(false, _ => Path.Combine(fixture.Worktree, "missing-target-manifest.json"));
        RepositoryTestImpactPlan Plan(WorkerTargetHome target) =>
            GoalTargetImpactPlanScope.Plan(summary, fixture.Worktree, target, (changes, _) => memo.Plan(candidate, changes));

        var homePlan = Plan(home);
        Assert.NotEmpty(homePlan.Checks);
        var foreignPlan = Plan(foreign);
        Assert.Empty(foreignPlan.Checks);
        Assert.Contains("missing-target-manifest.json", foreignPlan.Summary, StringComparison.Ordinal);
        Assert.Equal(JsonSerializer.Serialize(homePlan), JsonSerializer.Serialize(Plan(home)));
        Assert.Equal(1, fixture.PlannerCalls);
    }

    [Fact]
    public void MemoBackedOutputsEqualDirectPlanning()
    {
        using var fixture = new Fixture();
        var directGoal = fixture.CreateGoal(out var directKernel);
        var memoGoal = fixture.CreateGoal(out var memoKernel);
        var directDriver = fixture.CreateDriver(directKernel);
        var memoDriver = fixture.CreateDriver(memoKernel);
        var direct = ReadOutputs(directDriver, directGoal, fixture);
        Assert.Equal(0, fixture.PlannerCalls);
        Assert.Equal(0, fixture.GuardCalls);

        using var tick = memoDriver.BeginTestImpactPlanTick();
        memoDriver.BeginTick();
        var memoBacked = ReadOutputs(memoDriver, memoGoal, fixture);

        Assert.Equal(direct, memoBacked);
        Assert.Equal(1, fixture.PlannerCalls);
        Assert.Equal(1, fixture.GuardCalls);
    }

    [Theory]
    [InlineData(false, "failed: planning worker failed")]
    [InlineData(true, "owner-dead: Planning process 42 exited without a result.")]
    public void BackgroundGuardRequestHoldsWithoutPlanningOrDispatch(bool ownerDied, string failure)
    {
        using var fixture = new Fixture();
        var candidate = fixture.Candidate;
        var goal = fixture.CreateDeferredGoal(candidate.MergeBase);
        var launch = new PlanningLaunch(fixture.Root);
        var dispatches = 0;
        var evidenceRuns = 0;
        var driver = ConductorDriverTests.MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            getPreReviewEvidenceContext: _ => ConductorDriverTests.NoPreReviewContext(candidate.Head),
            getLandingFileScopes: _ => fixture.ChangedFiles,
            getFindingEvidenceEngineSettings: _ => AcceptanceGateEngineSettings.Load(fixture.Worktree),
            runFocusedEvidence: (_, _) =>
            {
                evidenceRuns++;
                throw new InvalidOperationException("Focused evidence ran before planning was ready.");
            },
            dispatchAndStart: _ =>
            {
                dispatches++;
                return DispatchStartOutcome.Started();
            },
            executionDirectory: fixture.Root);
        driver.PreTesterMainRevision = _ => candidate.MergeBase;
        driver.PreTesterPlanningAttempts = launch.Coordinator;
        driver.TestImpactPlanMemoFactory = fixture.CreateMemo;
        driver.OverrideDeveloperCompletionStructuralPreflightForTests(
            _ => new DeveloperCompletionStructuralFindings(false, "clean"), TimeSpan.FromSeconds(5));

        Assert.StartsWith("PRE_TESTER_PLANNING_PENDING:", Advance().Reason, StringComparison.Ordinal);
        var (path, id) = Assert.Single(launch.Attempts);
        if (ownerDied)
            launch.OwnerStatus = SpawnTrackedProcessStatus.DeadOrRecycled;
        else
            Assert.Equal(1, PlanningAttempt.RunAttempt(path, id, _ => throw new InvalidOperationException("planning worker failed")));

        var failed = Advance();
        Assert.StartsWith("PRE_TESTER_PLANNING_FAILED:", failed.Reason, StringComparison.Ordinal);
        Assert.Contains(failure, failed.Reason, StringComparison.Ordinal);
        Assert.Equal(failed.Reason, Advance().Reason);
        Assert.Single(launch.Attempts);

        ConductorAdvanceOutcome.Held Advance()
        {
            using var tick = driver.BeginTestImpactPlanTick();
            var result = driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Conservative);
            Assert.Equal(0, fixture.PlannerCalls);
            Assert.Equal(0, fixture.GuardCalls);
            Assert.Equal(0, dispatches);
            Assert.Equal(0, evidenceRuns);
            return Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        }
    }

    [Fact]
    public void BackgroundGuardRequestServesStoredResultEqualToInlinePlanning()
    {
        using var fixture = new Fixture();
        var launch = new PlanningLaunch(fixture.Root);
        var memo = fixture.CreateMemo();
        var candidate = fixture.Candidate;
        var changed = fixture.ChangedFiles;
        var settings = AcceptanceGateEngineSettings.Load(fixture.Worktree);
        var cache = new PreTesterChangedFileGuardClasses();

        Assert.Null(ReadBackground(out var hold));
        Assert.StartsWith("PRE_TESTER_PLANNING_PENDING:", hold, StringComparison.Ordinal);
        Assert.Equal(0, fixture.PlannerCalls);
        Assert.Equal(0, fixture.GuardCalls);
        var (path, id) = Assert.Single(launch.Attempts);
        Assert.Equal(0, PlanningAttempt.RunAttempt(path, id, key => PlanningAttempt.Compute(key)));

        var ready = ReadBackground(out hold);
        Assert.Null(hold);
        Assert.True(ready.HasValue);
        Assert.Equal(0, fixture.PlannerCalls);
        Assert.Equal(0, fixture.GuardCalls);
        Assert.Contains(ready.Value.Guards.Selections, selection => selection.TestClass == "WidgetGuardTests");
        var expected = TickTestImpactPlanMemo.CreateGuardRequest(fixture.CreateMemo(), "main", cache,
            fixture.Worktree, changed, candidate.MergeBase, new([], []), settings, null, selection => selection.TestClass,
            (_, _) => { }, null, null);
        Assert.Equal(JsonSerializer.Serialize(expected.Guards.Selections), JsonSerializer.Serialize(ready.Value.Guards.Selections));
        Assert.Equal(JsonSerializer.Serialize(expected.Selection), JsonSerializer.Serialize(ready.Value.Selection));
        Assert.Equal(1, fixture.PlannerCalls);
        Assert.Equal(1, fixture.GuardCalls);

        // A second lookup in this tick uses the memo even if the attempt artifact disappears.
        File.Delete(Path.Combine(Path.GetDirectoryName(path)!, "result.json"));
        var memoized = ReadBackground(out hold);
        Assert.Null(hold);
        Assert.True(memoized.HasValue);
        Assert.Equal(JsonSerializer.Serialize(expected.Selection), JsonSerializer.Serialize(memoized.Value.Selection));
        Assert.Equal(1, fixture.PlannerCalls);
        Assert.Equal(1, fixture.GuardCalls);
        Assert.Single(launch.Attempts);

        (PreTesterGuardSelections Guards, DeveloperDeferredTestSelection Selection, bool Abandoned)? ReadBackground(out string? reason) =>
            TickTestImpactPlanMemo.CreateGuardRequestOrPending(launch.Coordinator, memo, "main", cache, fixture.Worktree,
                changed, candidate.MergeBase, candidate.Head, new([], []), settings, null, selection => selection.TestClass,
                (_, _) => { }, null, null, out reason);
    }

    [Fact]
    public void UnchangedCandidatePendingAttemptHoldsWithoutTickThreadPlanning()
    {
        using var fixture = new Fixture();
        var goal = fixture.CreateGoal(out var kernel);
        var reviewer = Assert.Single(ConductorDriver.ReadyCandidateTasks(goal));
        var driver = fixture.CreateDriver(kernel);
        Assert.Null(driver.UnchangedCandidatePlanningAttempts);
        var launch = new PlanningLaunch(fixture.Root);
        driver.UnchangedCandidatePlanningAttempts = launch.UnchangedCandidateCoordinator;
        var timeline = goal.Timeline.Count;

        AssertUnchangedCandidatePlanningHold(driver, goal, "UNCHANGED_CANDIDATE_PLANNING_PENDING");
        AssertUnchangedCandidatePlanningHold(driver, goal, "UNCHANGED_CANDIDATE_PLANNING_PENDING");

        Assert.Single(launch.Attempts);
        Assert.Equal(0, fixture.PlannerCalls);
        Assert.Equal(WorkTaskStatus.Assigned, reviewer.Status);
        Assert.Equal(timeline, goal.Timeline.Count);
    }

    [Theory]
    [InlineData("reinstated")]
    [InlineData("refused")]
    [InlineData("changed")]
    public void UnchangedCandidateCompletedAttemptMatchesInlineDecisions(string scenario)
    {
        using var fixture = new Fixture();
        var prior = fixture.ReadCandidateIdentityWithoutMemo();
        if (scenario == "changed")
            fixture.CommitAnotherCandidateEdit();

        var launch = new PlanningLaunch(fixture.Root);
        var backgroundGoal = CreateRetriedReview(out var backgroundKernel);
        var background = fixture.CreateDriver(backgroundKernel);
        background.UnchangedCandidatePlanningAttempts = launch.UnchangedCandidateCoordinator;
        AssertUnchangedCandidatePlanningHold(background, backgroundGoal, "UNCHANGED_CANDIDATE_PLANNING_PENDING");
        var attempt = Assert.Single(launch.Attempts);
        Assert.Equal(0, PlanningAttempt.RunAttempt(attempt.Path, attempt.Id, key => PlanningAttempt.Compute(key)));

        var backgroundResult = ReadDispatchDecision(background, backgroundGoal, backgroundKernel);
        Assert.Equal(0, fixture.PlannerCalls);
        Assert.Single(launch.Attempts);

        // Keep the patch and merge base while forcing a cold identity read for the inline driver.
        Git(fixture.Root, "commit", "--allow-empty", "-m", "Advance main for inline comparison");
        var inlineGoal = CreateRetriedReview(out var inlineKernel);
        var inline = fixture.CreateDriver(inlineKernel);
        var inlineResult = ReadDispatchDecision(inline, inlineGoal, inlineKernel);
        Assert.Equal(1, fixture.PlannerCalls);
        Assert.Equal(inlineResult.Identity, backgroundResult.Identity);
        Assert.Equal(inlineResult.Exclusions, backgroundResult.Exclusions);
        Assert.Equal(inlineResult.Context, backgroundResult.Context);
        Assert.Equal(inlineResult.Outcome, backgroundResult.Outcome);
        Assert.Equal(inlineResult.Status, backgroundResult.Status);

        if (scenario == "changed")
        {
            Assert.NotEqual(prior, backgroundResult.Identity);
            Assert.Empty(backgroundResult.Exclusions);
            Assert.Null(backgroundResult.Outcome);
            Assert.Equal(WorkTaskStatus.Assigned, backgroundResult.Status);
        }
        else
        {
            Assert.Equal(prior, backgroundResult.Identity);
            Assert.Equal(Assert.Single(backgroundGoal.Tasks).Id, Assert.Single(backgroundResult.Exclusions));
            Assert.Equal(scenario == "reinstated" ? WorkTaskStatus.Completed : WorkTaskStatus.Assigned, backgroundResult.Status);
            Assert.StartsWith(scenario == "reinstated" ? "Executed:" : "Held:", backgroundResult.Outcome);
        }

        Goal CreateRetriedReview(out AgentOrchestratorKernel kernel)
        {
            var goal = fixture.CreateGoal(out kernel, activate: true);
            var reviewer = Assert.Single(goal.Tasks);
            var at = DateTimeOffset.UnixEpoch;
            kernel.RecordTaskDispatch(goal.Id, reviewer.Id, new TaskDispatchRecord(
                "fixture", "test.exe", fixture.Worktree, at, CandidateIdentity: prior));
            kernel.RecordTaskVerification(goal.Id, reviewer.Id, new TaskVerificationRecord(
                "test.exe", fixture.Worktree, 0,
                "WORKER_RESULT:\nblockers: none\nfindings: []\ntouched_anchors: []\nverdict: pass\nEND_WORKER_RESULT",
                "", at.AddSeconds(1), WorkerResultPresent: true, CandidateIdentity: prior));
            Assert.Equal(WorkTaskStatus.Completed, reviewer.Status);
            kernel.RetryTask(goal.Id, reviewer.Id, "Review the candidate again.", RetryCause.UnchangedContextRepeat);
            if (scenario == "reinstated")
                reviewer.RecordRetry(reviewer.LatestRetryAt!.Value, RetryCause.UnchangedContextRepeat, inherited: true);
            Assert.Same(reviewer, Assert.Single(ConductorDriver.ReadyCandidateTasks(goal)));
            return goal;
        }

        (CandidateIdentity Identity, TaskId[] Exclusions, string Context, string? Outcome, WorkTaskStatus Status)
            ReadDispatchDecision(ConductorDriver driver, Goal goal, AgentOrchestratorKernel kernel)
        {
            using var tick = driver.BeginTestImpactPlanTick();
            driver.BeginTick();
            var handled = TryUnchangedCandidateDispatch(driver, goal, out var result);
            var outcome = result?.Outcome switch
            {
                ConductorAdvanceOutcome.Executed executed => $"Executed:{executed.Description}",
                ConductorAdvanceOutcome.Held held => $"Held:{held.Reason}",
                null => null,
                _ => throw new InvalidOperationException($"Unexpected outcome {result.Outcome}.")
            };
            Assert.Equal(outcome is not null, handled);
            // Use a ready copy so reinstatement cannot make the exclusion comparison vacuous.
            var ready = CreateRetriedReview(out _);
            return (Assert.IsType<CandidateIdentity>(driver._resolveCandidateIdentity(goal).Identity),
                driver.GetUnchangedCandidateExclusions(ready).ToArray(),
                JsonSerializer.Serialize(driver.GetPreReviewEvidenceContext(goal) with { FailureSourceRevisions = null }),
                outcome, Assert.Single(kernel.GetGoal(goal.Id).Tasks).Status);
        }
    }

    [Fact]
    public void UnchangedCandidateConsumersShareOnePlannerCallPerCandidatePair()
    {
        using var fixture = new Fixture();
        var goal = fixture.CreateGoal(out var kernel);
        var driver = fixture.CreateDriver(kernel);
        var launch = new PlanningLaunch(fixture.Root);
        driver.UnchangedCandidatePlanningAttempts = launch.UnchangedCandidateCoordinator;
        var planned = new List<PlanningAttempt.AttemptKey>();

        for (var pair = 1; pair <= 2; pair++)
        {
            Assert.Single(ConductorDriver.ReadyCandidateTasks(goal));
            AssertUnchangedCandidatePlanningHold(driver, goal, "UNCHANGED_CANDIDATE_PLANNING_PENDING");
            Assert.Equal(pair, launch.Attempts.Count);
            var attempt = launch.Attempts[^1];
            Assert.Equal(0, PlanningAttempt.RunAttempt(attempt.Path, attempt.Id, key => PlanningAttempt.Compute(key, (summary, root) =>
            {
                planned.Add(key);
                return RepositoryTestImpactPlanner.Plan(summary, root);
            })));
            using (driver.BeginTestImpactPlanTick())
            {
                driver.BeginTick();
                Assert.False(TryUnchangedCandidateDispatch(driver, goal, out _));
                Assert.NotNull(driver._resolveCandidateIdentity(goal).Identity);
                Assert.Equal(fixture.Candidate.Head, driver.GetPreReviewEvidenceContext(goal).CandidateSha);
                Assert.Empty(driver.GetUnchangedCandidateExclusions(goal));
            }
            Assert.Equal(pair, planned.Count);
            Assert.Equal(pair, launch.Attempts.Count);
            Assert.Equal(fixture.Candidate, planned[^1].Candidate);
            Assert.Equal(0, fixture.PlannerCalls);

            if (pair == 1)
                Git(fixture.Root, "commit", "--allow-empty", "-m", "Advance main for another planning pair");
        }

        Assert.Equal(planned[0].Candidate.Head, planned[1].Candidate.Head);
        Assert.NotEqual(planned[0].Candidate.MainRevision, planned[1].Candidate.MainRevision);
    }

    [Fact]
    public void UnchangedCandidateFailedAttemptHoldsThenStartsFreshObservation()
    {
        using var fixture = new Fixture();
        var goal = fixture.CreateGoal(out var kernel);
        var driver = fixture.CreateDriver(kernel);
        var launch = new PlanningLaunch(fixture.Root);
        driver.UnchangedCandidatePlanningAttempts = launch.UnchangedCandidateCoordinator;

        AssertUnchangedCandidatePlanningHold(driver, goal, "UNCHANGED_CANDIDATE_PLANNING_PENDING");
        var first = Assert.Single(launch.Attempts);
        Assert.Equal(1, PlanningAttempt.RunAttempt(first.Path, first.Id,
            _ => throw new InvalidOperationException("fixture planning failed")));

        var failed = AssertUnchangedCandidatePlanningHold(driver, goal, "UNCHANGED_CANDIDATE_PLANNING_FAILED");
        Assert.Contains("fixture planning failed", failed.Reason, StringComparison.Ordinal);
        Assert.Equal(0, fixture.PlannerCalls);
        Assert.Single(launch.Attempts);

        AssertUnchangedCandidatePlanningHold(driver, goal, "UNCHANGED_CANDIDATE_PLANNING_PENDING");
        Assert.Equal(2, launch.Attempts.Count);
        Assert.Equal(first.Path, launch.Attempts[1].Path);
        Assert.NotEqual(first.Id, launch.Attempts[1].Id);
        Assert.Equal(0, fixture.PlannerCalls);
    }

    [Fact]
    public void PreReviewPendingAttemptHoldsWithoutTickThreadPlanning()
    {
        using var fixture = new Fixture();
        var goal = fixture.CreateGoal(out var kernel);
        Assert.Null(fixture.CreateDriver(kernel).PreReviewPlanningAttempts);
        var driver = fixture.CreateDriver(kernel, runAcceptanceAttemptsInCurrentProcess: false);
        Assert.NotNull(driver.PreReviewPlanningAttempts);
        var launch = new PlanningLaunch(fixture.Root);
        driver.PreReviewPlanningAttempts = launch.PreReviewCoordinator;

        AssertPreReviewPlanningHold(driver, goal, "PRE_REVIEW_PLANNING_PENDING");
        AssertPreReviewPlanningHold(driver, goal, "PRE_REVIEW_PLANNING_PENDING");
        Assert.Single(launch.Attempts);
        Assert.Equal(0, fixture.PlannerCalls);
        Assert.Null(Assert.Single(goal.Tasks).PreReviewEvidenceReceipt);

        Assert.Equal(1, CompletePlanningAttempt(launch));
        using var tick = driver.BeginTestImpactPlanTick();
        driver.BeginTick();
        ReadDecision(driver, goal);
        Assert.Single(launch.Attempts);
        Assert.Equal(0, fixture.PlannerCalls);
    }

    [Fact]
    public void PreReviewFailedAttemptHoldsWithFailureCode()
    {
        using var fixture = new Fixture();
        var goal = fixture.CreateGoal(out var kernel);
        var driver = fixture.CreateDriver(kernel);
        var launch = new PlanningLaunch(fixture.Root);
        driver.PreReviewPlanningAttempts = launch.PreReviewCoordinator;

        AssertPreReviewPlanningHold(driver, goal, "PRE_REVIEW_PLANNING_PENDING");
        var attempt = Assert.Single(launch.Attempts);
        Assert.Equal(1, PlanningAttempt.RunAttempt(attempt.Path, attempt.Id,
            _ => throw new InvalidOperationException("fixture planning failed")));

        var failed = AssertPreReviewPlanningHold(driver, goal, "PRE_REVIEW_PLANNING_FAILED");
        Assert.Contains("fixture planning failed", failed.Reason, StringComparison.Ordinal);
        Assert.Null(Assert.Single(goal.Tasks).PreReviewEvidenceReceipt);
        Assert.Equal(0, fixture.PlannerCalls);
        Assert.Single(launch.Attempts);
    }

    [Fact]
    public void PreReviewCompletedAttemptMatchesInlineContext()
    {
        using var fixture = new Fixture();
        var goal = fixture.CreateGoal(out var kernel);
        var background = fixture.CreateDriver(kernel);
        var launch = new PlanningLaunch(fixture.Root);
        background.PreReviewPlanningAttempts = launch.PreReviewCoordinator;

        AssertPreReviewPlanningHold(background, goal, "PRE_REVIEW_PLANNING_PENDING");
        Assert.Equal(1, CompletePlanningAttempt(launch));
        PreReviewEvidenceContext actual;
        using (background.BeginTestImpactPlanTick())
        {
            background.BeginTick();
            ReadDecision(background, goal);
            actual = background.GetPreReviewEvidenceContext(goal);
        }
        Assert.Equal(0, fixture.PlannerCalls);
        Assert.Single(launch.Attempts);

        var inline = fixture.CreateDriver(kernel);
        using var tick = inline.BeginTestImpactPlanTick();
        inline.BeginTick();
        var expected = inline.GetPreReviewEvidenceContext(goal);
        Assert.Equal(1, fixture.PlannerCalls);
        Assert.Equal(fixture.Candidate.Head, expected.CandidateSha);
        Assert.Equal(expected.CandidateSha, actual.CandidateSha);
        Assert.Equal(expected.SelectedFocusedTests.ToArray(), actual.SelectedFocusedTests.ToArray());
        Assert.Equal(expected.NoApplicableTests, actual.NoApplicableTests);
    }

    [Fact]
    public void PreReviewMemoHitLaunchesNoAttempt()
    {
        using var fixture = new Fixture();
        var goal = fixture.CreateGoal(out var kernel);
        var driver = fixture.CreateDriver(kernel);
        var launch = new PlanningLaunch(fixture.Root);
        driver.PreReviewPlanningAttempts = launch.PreReviewCoordinator;

        using var tick = driver.BeginTestImpactPlanTick();
        driver.BeginTick();
        Assert.Equal(fixture.Candidate.Head, driver.GetPreReviewEvidenceContext(goal).CandidateSha);
        Assert.Equal(1, fixture.PlannerCalls);
        ReadDecision(driver, goal);
        Assert.Empty(launch.Attempts);
        Assert.Equal(1, fixture.PlannerCalls);
    }

    [Fact]
    public void PreReviewStageReusesUnchangedCandidateSeededPlan()
    {
        using var fixture = new Fixture();
        var goal = fixture.CreateGoal(out var kernel);
        var driver = fixture.CreateDriver(kernel);
        var launch = new PlanningLaunch(fixture.Root);
        driver.UnchangedCandidatePlanningAttempts = launch.UnchangedCandidateCoordinator;
        driver.PreReviewPlanningAttempts = launch.PreReviewCoordinator;

        AssertUnchangedCandidatePlanningHold(driver, goal, "UNCHANGED_CANDIDATE_PLANNING_PENDING");
        Assert.Equal(1, CompletePlanningAttempt(launch));
        using (driver.BeginTestImpactPlanTick())
        {
            driver.BeginTick();
            Assert.False(TryUnchangedCandidateDispatch(driver, goal, out _));
            ReadDecision(driver, goal);
        }
        Assert.Single(launch.Attempts);
        Assert.Equal(0, fixture.PlannerCalls);
    }

    private static int CompletePlanningAttempt(PlanningLaunch launch)
    {
        var attempt = Assert.Single(launch.Attempts);
        var plannerCalls = 0;
        Assert.Equal(0, PlanningAttempt.RunAttempt(attempt.Path, attempt.Id, key =>
            PlanningAttempt.Compute(key, (summary, root) =>
            {
                plannerCalls++;
                return RepositoryTestImpactPlanner.Plan(summary, root);
            })));
        return plannerCalls;
    }

    private static ConductorAdvanceOutcome.Held AssertPreReviewPlanningHold(
        ConductorDriver driver, Goal goal, string reasonCode)
    {
        using var tick = driver.BeginTestImpactPlanTick();
        driver.BeginTick();
        Assert.True(TryPreReviewEvidenceStage(driver, goal, out var result));
        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.StartsWith(reasonCode + ":", held.Reason);
        Assert.Equal("pre-review-planning", held.Decision?.Stage);
        Assert.Equal("Hold", held.Decision?.Action);
        Assert.Equal(reasonCode, held.Decision?.DiscriminatingEvidence);
        return held;
    }

    private static ConductorAdvanceOutcome.Held AssertUnchangedCandidatePlanningHold(
        ConductorDriver driver, Goal goal, string reasonCode)
    {
        using var tick = driver.BeginTestImpactPlanTick();
        driver.BeginTick();
        Assert.True(TryUnchangedCandidateDispatch(driver, goal, out var result));
        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.StartsWith(reasonCode + ":", held.Reason);
        Assert.Equal("unchanged-candidate-planning", held.Decision?.Stage);
        Assert.Equal("Hold", held.Decision?.Action);
        Assert.Equal(reasonCode, held.Decision?.DiscriminatingEvidence);
        return held;
    }

    private static bool TryUnchangedCandidateDispatch(ConductorDriver driver, Goal goal, out ConductorAdvanceResult result) =>
        driver.TryRefuseUnchangedCandidateDispatch(goal, goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive,
            GoalLifecycleState.WorkspaceReady, out result);

    private sealed class PlanningLaunch
    {
        internal List<(string Path, Guid Id)> Attempts { get; } = [];
        internal SpawnTrackedProcessStatus OwnerStatus { get; set; } = SpawnTrackedProcessStatus.LiveMatch;
        internal PlanningAttempt Coordinator { get; }
        internal UnchangedCandidatePlanningAttemptCoordinator UnchangedCandidateCoordinator { get; }
        internal PreReviewPlanningAttemptCoordinator PreReviewCoordinator { get; }

        internal PlanningLaunch(string root)
        {
            Coordinator = new(Path.Combine(root, "planning"), root, Launch, _ => OwnerStatus);
            UnchangedCandidateCoordinator = new(Path.Combine(root, "unchanged-planning"), root, "main", Launch, _ => OwnerStatus);
            PreReviewCoordinator = new(Path.Combine(root, "pre-review-planning"), root, "main", Launch, _ => OwnerStatus);
        }

        private SpawnProcessIdentity Launch(string path, Guid id)
        {
            Attempts.Add((path, id));
            return new(42, DateTimeOffset.UnixEpoch, "planning-child");
        }
    }

    private static string ReadOutputs(ConductorDriver driver, Goal goal, Fixture fixture)
    {
        var guards = ReadGuards(driver, fixture);
        Assert.Contains(guards.Guards.Selections, selection => selection.TestClass == "WidgetGuardTests");
        var identity = driver._resolveCandidateIdentity(goal);
        Assert.True(identity.Identity is not null, identity.Failure);
        var context = driver.GetPreReviewEvidenceContext(goal);
        var decision = ReadDecision(driver, goal);
        var receipt = Assert.IsType<PreReviewEvidenceReceipt>(Assert.Single(goal.Tasks).PreReviewEvidenceReceipt);
        return JsonSerializer.Serialize(new
        {
            Guards = guards.Guards.Selections,
            guards.Selection,
            identity.Identity,
            Context = context,
            Decision = decision,
            Receipt = receipt with { RecordedAt = DateTimeOffset.UnixEpoch }
        });
    }

    private static (PreTesterGuardSelections Guards, DeveloperDeferredTestSelection Selection, bool Abandoned)
        ReadGuards(ConductorDriver driver, Fixture fixture) =>
        TickTestImpactPlanMemo.CreateGuardRequestOrPending(null, driver.CurrentTestImpactPlanMemo, "main",
            new(), fixture.Worktree, fixture.ChangedFiles, fixture.Candidate.MergeBase, fixture.Candidate.Head,
            new([], []), AcceptanceGateEngineSettings.Load(fixture.Worktree), null, ConductorDriver.FormatFindingEvidenceSelection,
            (_, _) => { }, null, null, out _)!.Value;

    private static ConductorAdvanceOutcome.Escalated ReadDecision(ConductorDriver driver, Goal goal)
    {
        Assert.True(TryPreReviewEvidenceStage(driver, goal, out var result));
        var outcome = Assert.IsType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
        Assert.Contains("PRE_REVIEW_MAPPING_NEEDS_INPUT", outcome.Reason, StringComparison.Ordinal);
        return outcome;
    }

    private static bool TryPreReviewEvidenceStage(ConductorDriver driver, Goal goal, out ConductorAdvanceResult result) =>
        driver.TryRunPreReviewEvidenceStage(goal, goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive,
            GoalLifecycleState.WorkspaceReady, out result);

    private static void Git(string root, params string[] args)
    {
        var result = GitCli.Run(root, args);
        Assert.True(result.ProcessStarted && !result.DrainTimedOut && result.ExitCode == 0,
            $"git {string.Join(' ', args)}: {result.Error}{result.Output}");
    }

    private sealed class Fixture : IDisposable
    {
        private const string TestProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
        private readonly GoalId _goalId = GoalId.New();
        private readonly TaskId _reviewerId = TaskId.New();

        internal string Root { get; } = SharedTestSupport.CreateTempDirectory();
        internal string Worktree { get; }
        internal string[] ChangedFiles => GoalAcceptanceEvidenceBundleBuilder.GetChangedFiles(Worktree, "main");
        internal int PlannerCalls { get; private set; }
        internal int GuardCalls { get; private set; }
        internal TickTestImpactPlanMemo.Candidate Candidate =>
            Assert.IsType<TickTestImpactPlanMemo.Candidate>(TickTestImpactPlanMemo.Candidate.Read(Worktree, "main"));

        internal Fixture()
        {
            MainBranchGitRepositoryTemplate.CopyTo(Root, includeSkillCatalog: false);
            Write(Root, ".gitignore", ".orchestrator/\n**/obj/\nIgnoredWidgetInput.cs\n");
            Write(Root, Source, "public sealed class Widget { }");
            Write(Root, TestProject, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write(Root, "config/acceptance-manifest.json",
                $$"""{"checks":[{"name":"infrastructure tests","type":"dotnet-test","project":"{{TestProject}}"}]}""");
            Git(Root, "add", ".");
            Git(Root, "commit", "-m", "Add test impact inputs");
            Worktree = GoalWorktrees.Ensure(Root, _goalId, trunkBranch: "main");
            Write(Worktree, Source, "public sealed class Widget { public int Value => 1; }");
            Write(Worktree, Generated, "public sealed class Generated { }");
            Write(Worktree, GuardSource, "using Xunit; public sealed class WidgetGuardTests { [Fact] public void ChecksWidget() { } }");
            Git(Worktree, "add", "--force", Source, Generated, GuardSource);
            Git(Worktree, "commit", "-m", "Change candidate");
        }

        internal void WriteIgnoredSource(string path)
        {
            Write(Worktree, path, "public sealed class IgnoredWidgetInput { }");
            Git(Worktree, "check-ignore", "--", path);
        }

        internal CandidateIdentity ReadCandidateIdentityWithoutMemo()
        {
            var workspace = CreateSetUpWorkspace(Root);
            Assert.True(GoalWorktrees.TryComputeCandidateIdentity(Worktree, "main", out var identity, out var failure,
                (path, changed) => GoalAcceptanceVerifier.ComputeEffectiveAcceptancePlanIdentity(
                    path, changed, workspace.ProjectHomeDirectoryOrNull)), failure);
            return Assert.IsType<CandidateIdentity>(identity);
        }

        internal void CommitAnotherCandidateEdit()
        {
            Write(Worktree, Source, "public sealed class Widget { public int Value => 2; }");
            Git(Worktree, "add", Source);
            Git(Worktree, "commit", "-m", "Change the candidate again");
        }

        internal Goal CreateGoal(out AgentOrchestratorKernel kernel, bool activate = false)
        {
            kernel = new();
            var reviewer = new TaskSpec(_reviewerId, "Review the candidate", AgentRole.Reviewer);
            if (!activate)
                reviewer.SetStatus(WorkTaskStatus.Assigned);
            var goal = kernel.CreateGoal(_goalId, "Verify test impact reuse", [reviewer]);
            if (activate)
                kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            return goal;
        }

        internal Goal CreateDeferredGoal(string baseCommit)
        {
            var kernel = new AgentOrchestratorKernel();
            var developer = new TaskSpec(TaskId.New(), "Implement the candidate", AgentRole.Developer);
            var tester = new TaskSpec(TaskId.New(), "Test the candidate", AgentRole.Tester);
            var goal = kernel.CreateGoal(_goalId, "Verify pre-Tester planning", [developer, tester]);
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            ConductorDriverTests.DispatchTask(kernel, goal, developer, baseCommit: baseCommit);
            var report = """
                WORKER_RESULT:
                files: tests/Mcg.AgentOrchestrator.Infrastructure.Tests/WidgetGuardTests.cs
                commands: none
                tests: deferred - WidgetGuardTests
                commit: none
                blockers: none
                assigned_scope_complete: true
                model_fit: test/model - adequate - fixture
                skills: none
                confidence: high
                END_WORKER_RESULT
                """;
            kernel.RecordTaskVerification(goal.Id, developer.Id, new TaskVerificationRecord(
                "test.exe", Worktree, 0, report, "", DateTimeOffset.UnixEpoch,
                WorkerResultPresent: true, HasCommittedChanges: true));
            return goal;
        }

        internal ConductorDriver CreateDriver(AgentOrchestratorKernel kernel, bool runAcceptanceAttemptsInCurrentProcess = true)
        {
            var workspace = CreateSetUpWorkspace(Root);
            return new(kernel, workspace, new GoalAcceptanceVerifier(new CrosswalkExecutableResolver()),
                AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(), runAcceptanceAttemptsInCurrentProcess: runAcceptanceAttemptsInCurrentProcess)
            {
                TestImpactPlanMemoFactory = CreateMemo
            };
        }

        internal TickTestImpactPlanMemo CreateMemo() => new(
            (summary, root) =>
            {
                PlannerCalls++;
                return RepositoryTestImpactPlanner.Plan(summary, root);
            },
            (root, paths) =>
            {
                GuardCalls++;
                return RepositoryRecheckTestSelection.Read(root, paths);
            });

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(Root);

        private static void Write(string root, string path, string content)
        {
            var fullPath = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, content);
        }
    }
}
