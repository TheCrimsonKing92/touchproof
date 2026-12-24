using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using static ConductorDriverSharedHelpers;
using ExitScenario = ConductorDriverTestsPreTesterDeferredEvidenceExitNotes.Scenario;

public sealed class PreTesterSelectionMemoTests
{
    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public async Task ReusesSelectionAfterCapacityRefusal()
    {
        using var fixture = new EvidenceFixture { CapacityBusy = true };
        var goal = fixture.CreateGoal();

        fixture.AdvanceWhileBusy(goal);
        var firstRequest = Assert.Single(fixture.LaunchRequests);
        Assert.Equal((1, 1, 1), fixture.SelectionCalls);

        fixture.AdvanceWhileBusy(goal);
        Assert.Equal((1, 1, 1), fixture.SelectionCalls);
        Assert.Equal(2, fixture.CapacityReads);
        Assert.Equal(new[] { firstRequest, firstRequest }, fixture.LaunchRequests);
        Assert.Empty(fixture.Launches);

        fixture.CapacityBusy = false;
        fixture.AssertPending(goal);
        await fixture.CompleteCapture(goal);
        fixture.AssertLaunch(goal, firstRequest);
        Assert.Equal((1, 1, 1), fixture.SelectionCalls);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public async Task ReusesSelectionWhileDeadlineCaptureIsPending()
    {
        using var fixture = new EvidenceFixture();
        var goal = fixture.CreateGoal();

        await TestHangGuard.WaitAsync(Task.Run(() => fixture.AssertPending(goal)), "first pre-Tester launch hold");
        await TestHangGuard.WaitAsync(fixture.CaptureEntered.Task, "deadline capture entered");
        var firstRequest = Assert.Single(fixture.LaunchRequests);
        Assert.Equal((1, 1, 1), fixture.SelectionCalls);

        fixture.AssertPending(goal);
        Assert.Equal((1, 1, 1), fixture.SelectionCalls);
        Assert.Equal(new[] { firstRequest, firstRequest }, fixture.LaunchRequests);
        Assert.Empty(fixture.Launches);

        await fixture.CompleteCapture(goal);
        fixture.AssertLaunch(goal, firstRequest);
        Assert.Equal((1, 1, 1), fixture.SelectionCalls);
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData("candidate", null)]
    [InlineData("open finding", "RequestedTests")]
    [InlineData("deferred tests", "DeferredBetaTests")]
    [Trait("Category", "CrossTick")]
    public void ChangedSelectionInputRecomputes(string changedInput, string? newClass)
    {
        using var fixture = new EvidenceFixture { CapacityBusy = true };
        var goal = fixture.CreateGoal();
        fixture.AdvanceWhileBusy(goal);
        var original = Assert.Single(fixture.LaunchRequests);
        Assert.Equal((1, 1, 1), fixture.SelectionCalls);

        switch (changedInput)
        {
            case "candidate":
                fixture.CandidateSha = new string('c', 40);
                break;
            case "open finding":
                var reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
                // Record the finding while leaving the Tester as the next task to dispatch.
                reviewer.RecordVerification(new("review", fixture.Root, 1, "evidence requested", "", EvidenceFixture.StartedAt,
                    MergedReviewFindings: [EvidenceFindingWithRequest("evidence requested", classes: [newClass!])]));
                break;
            case "deferred tests":
                goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer)
                    .RecordVerification(fixture.DeveloperVerification(newClass!));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(changedInput), changedInput, null);
        }

        fixture.AdvanceWhileBusy(goal);
        Assert.Equal((2, 2, 2), fixture.SelectionCalls);
        Assert.Equal(2, fixture.LaunchRequests.Count);
        Assert.Equal(1, fixture.Driver.PreTesterSelections.Count);
        if (newClass is not null)
        {
            Assert.DoesNotContain(newClass, original.Request, StringComparison.Ordinal);
            Assert.Contains(newClass, fixture.LaunchRequests[1].Request, StringComparison.Ordinal);
        }
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void AdvancingIntegrationTipRecomputesWithUnchangedMergeBase()
    {
        using var fixture = new EvidenceFixture { CapacityBusy = true };
        var goal = fixture.CreateGoal();
        var worktree = GoalWorktrees.WorktreePath(fixture.Root, goal.Id);
        EvidenceFixture.Commit(worktree, "candidate");
        EvidenceFixture.Commit(fixture.Root, "first integration advance");
        fixture.CandidateSha = EvidenceFixture.RunGit(worktree, "rev-parse", "HEAD");
        var firstTip = EvidenceFixture.RunGit(fixture.Root, "rev-parse", "HEAD");
        var mergeBase = EvidenceFixture.RunGit(worktree, "merge-base", fixture.CandidateSha, firstTip);
        Assert.NotEqual(fixture.CandidateSha, mergeBase);
        Assert.NotEqual(firstTip, mergeBase);

        fixture.AdvanceWhileBusy(goal);
        Assert.Equal((1, 1, 1), fixture.SelectionCalls);
        Assert.Equal(1, fixture.Driver.PreTesterSelections.Count);

        EvidenceFixture.Commit(fixture.Root, "second integration advance");
        var secondTip = EvidenceFixture.RunGit(fixture.Root, "rev-parse", "HEAD");
        Assert.NotEqual(firstTip, secondTip);
        Assert.Equal(fixture.CandidateSha, EvidenceFixture.RunGit(worktree, "rev-parse", "HEAD"));
        Assert.Equal(mergeBase, EvidenceFixture.RunGit(worktree, "merge-base", fixture.CandidateSha, secondTip));

        fixture.AdvanceWhileBusy(goal);
        Assert.Equal((2, 2, 2), fixture.SelectionCalls);
        Assert.Equal(2, fixture.LaunchRequests.Count);
        Assert.Equal(1, fixture.Driver.PreTesterSelections.Count);
    }

    [Theory]
    [InlineData(true, "clause=candidate-diff-unavailable")]
    [InlineData(false, "exit=no-test-class-changed")]
    public void SelectionExitPrecedesGuardMergeBaseRead(bool diffUnavailable, string expectedNote)
    {
        using var scenario = new ExitScenario("deferred naming MissingClass");
        var dispatched = new List<AgentRole>();
        var driver = scenario.Driver(_ => throw new InvalidOperationException("Declined evidence must not run."), dispatched.Add);
        driver.PreTesterDiffSelection = (_, _, _) =>
            diffUnavailable ? throw new IOException("candidate source is unavailable") : [];
        driver.PreTesterMainRevision = _ => throw new InvalidDataException("Fixture merge base is unavailable.");

        driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        var note = Assert.Single(scenario.Goal.Timeline.Where(evt =>
            evt.TaskId == scenario.Developer.Id && evt.Kind == ProgressKind.TaskNote &&
            evt.Message.Contains(expectedNote, StringComparison.Ordinal)));
        Assert.StartsWith("pre-tester-deferred-evidence ", note.Message, StringComparison.Ordinal);
        Assert.Equal([AgentRole.Tester], dispatched);
        Assert.Equal(0, driver.PreTesterSelections.Count);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void PlanningHoldLeavesNoMemoEntry()
    {
        using var fixture = new EvidenceFixture();
        var goal = fixture.CreateGoal();
        fixture.Driver.PreTesterPlanningAttempts = new(Path.Combine(fixture.Root, "planning"), fixture.Root,
            (_, _) => throw new InvalidOperationException("The fixture has no resolvable Git candidate."), _ => SpawnTrackedProcessStatus.LiveMatch);

        for (var visit = 1; visit <= 2; visit++)
        {
            var held = fixture.Advance(goal);
            Assert.StartsWith("PRE_TESTER_PLANNING_FAILED:", held.Reason, StringComparison.Ordinal);
            Assert.Equal((visit, visit, visit), fixture.SelectionCalls);
            Assert.Equal(0, fixture.Driver.PreTesterSelections.Count);
        }
        Assert.Empty(fixture.LaunchRequests);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void EvictsLeastRecentlyUsedGoalAtSixteenEntries()
    {
        using var fixture = new EvidenceFixture { CapacityBusy = true };
        var goals = Enumerable.Range(0, 17).Select(_ => fixture.CreateGoal()).ToArray();
        foreach (var goal in goals.Take(16))
            fixture.AdvanceWhileBusy(goal);
        Assert.Equal(16, fixture.Driver.PreTesterSelections.Count);
        Assert.Equal((16, 16, 16), fixture.SelectionCalls);

        fixture.AdvanceWhileBusy(goals[0]);
        Assert.Equal((16, 16, 16), fixture.SelectionCalls);
        fixture.AdvanceWhileBusy(goals[16]);
        Assert.Equal(16, fixture.Driver.PreTesterSelections.Count);
        Assert.Equal((17, 17, 17), fixture.SelectionCalls);

        fixture.AdvanceWhileBusy(goals[0]);
        Assert.Equal((17, 17, 17), fixture.SelectionCalls);
        fixture.AdvanceWhileBusy(goals[1]);
        Assert.Equal((18, 18, 18), fixture.SelectionCalls);
        Assert.Equal(16, fixture.Driver.PreTesterSelections.Count);
    }

    private sealed class EvidenceFixture : IDisposable
    {
        internal static readonly DateTimeOffset StartedAt = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
        private static readonly SpawnProcessIdentity Holder = new(7103, StartedAt, @"C:\fixture\dotnet.exe");
        private readonly AgentOrchestratorKernel _kernel = new();
        private readonly FocusedEvidenceDeadlineCaptureStep _capture;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _diffReads;
        private int _declarationCalls;
        private int _guardCalls;

        internal string Root { get; } = ConductorDriverTests.CreateTempDirectory();
        internal string CandidateSha { get; set; } = new string('b', 40);
        internal bool CapacityBusy { get; set; }
        internal int CapacityReads { get; private set; }
        internal TaskCompletionSource CaptureEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<(string Request, string ReceiptId)> LaunchRequests { get; } = [];
        internal List<ConductorParallelAcceptanceAttempt> Launches { get; } = [];
        internal (int Diff, int Declaration, int Guard) SelectionCalls => (_diffReads, _declarationCalls, _guardCalls);
        internal ConductorDriver Driver { get; }

        internal EvidenceFixture()
        {
            RunGit(Root, "init", "-b", TrunkBranchName.Default);
            Commit(Root, "fixture base");
            _capture = new((_, cancellation) =>
            {
                CaptureEntered.TrySetResult();
                _release.Task.WaitAsync(cancellation).GetAwaiter().GetResult();
                return new(4321, 77, 19);
            });
            var lease = new AcceptanceHolderLease(utcNow: () => StartedAt,
                classify: _ => SpawnTrackedProcessStatus.LiveMatch,
                job: (_, _, _, _) => new(true, false, "fixture-job"), attach: _ => new WriterLease());
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                Path.Combine(Root, "attempts"), TrunkBranchName.Default, utcNow: () => StartedAt,
                holderLease: lease, isProcessAlive: processId => processId == Holder.ProcessId,
                launchOwnedProcess: launch =>
                {
                    Launches.Add(launch.Attempt);
                    return new(Holder.ProcessId, Holder.StartedAt, Holder.ImagePath);
                },
                readPreReviewEvidenceCapacity: _ =>
                {
                    CapacityReads++;
                    return new(CapacityBusy ? 0 : 1, 1, 0, true);
                })
            {
                DeadlineCapture = _capture
            };
            var settings = new AcceptanceGateEngineSettings();
            Driver = MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getPreReviewEvidenceContext: _ => NoPreReviewContext(CandidateSha),
                getFindingEvidenceEngineSettings: _ => settings,
                getLandingFileScopes: _ => [],
                focusedEvidenceAttemptCoordinator: coordinator,
                runFocusedEvidence: (_, _) => throw new InvalidOperationException("The fake holder owns execution."),
                dispatchAndStart: _ => throw new InvalidOperationException("Evidence must hold task dispatch."),
                recordFindingEvidenceRequest: (goal, task, message) => _kernel.RecordFindingEvidenceRequest(goal, task, message),
                recordFindingEvidenceRun: (goal, task, message) => _kernel.RecordFindingEvidenceRun(goal, task, message),
                executionDirectory: Root);
            Driver.OverrideDeveloperCompletionStructuralPreflightForTests(
                _ => new DeveloperCompletionStructuralFindings(false, "clean"), TimeSpan.FromSeconds(5));
            Driver.PreTesterDiffSelection = (_, _, _) =>
            {
                _diffReads++;
                return [new("Infrastructure.Tests", "DiffTests")];
            };
            Driver.PreTesterSelectionStepProbe = step =>
            {
                switch (step)
                {
                    case "declared-resolve": _declarationCalls++; break;
                    case "guard-request": _guardCalls++; break;
                    default: throw new ArgumentOutOfRangeException(nameof(step), step, null);
                }
            };
            Driver.PreTesterLaunchRequestProbe = (request, receiptId) => LaunchRequests.Add((request, receiptId));
        }

        internal Goal CreateGoal()
        {
            var goal = GoalLifecycleCommands.CreateAndActivateGoal(_kernel, DefaultAgents(), "Pre-Tester selection memo fixture");
            var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
            foreach (var task in goal.Tasks.TakeWhile(task => task.Id != developer.Id))
                PassVerification(_kernel, goal, task);
            DispatchTask(_kernel, goal, developer, baseCommit: "aaa1111");
            _kernel.RecordTaskVerification(goal.Id, developer.Id, DeveloperVerification("DeferredAlphaTests"));

            var worktree = GoalWorktrees.WorktreePath(Root, goal.Id);
            RunGit(Root, "worktree", "add", "--detach", worktree);
            var project = Path.Combine(worktree, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests");
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            foreach (var name in new[] { "DeferredAlphaTests", "DeferredBetaTests" })
                File.WriteAllText(Path.Combine(project, name + ".cs"),
                    $"public class {name} {{ [Xunit.Fact] public void Runs() {{}} }}");
            return goal;
        }

        internal static void Commit(string path, string subject) =>
            RunGit(path, "-c", "user.name=Tests", "-c", "user.email=tests@example.invalid",
                "-c", "commit.gpgsign=false", "-c", $"core.hooksPath={Path.Combine(path, "fixture-no-hooks")}",
                "commit", "--allow-empty", "-m", subject);

        internal static string RunGit(string path, params string[] arguments)
        {
            // Each fixture owns its repository and linked worktrees. Git configuration is command-local.
            var result = InfrastructureTestSupport.RunGitProbe(path, arguments);
            Assert.True(result.Succeeded, $"git {string.Join(' ', arguments)}: {result}");
            return result.StandardOutput.Trim();
        }

        internal TaskVerificationRecord DeveloperVerification(string testClass) => new(
            "test.exe", Root, 0, $"""
                WORKER_RESULT:
                files: tests/{testClass}.cs
                commands: none
                tests: deferred - {testClass}
                commit: none
                blockers: none
                assigned_scope_complete: true
                model_fit: test/model - adequate - fixture
                skills: none
                confidence: high
                END_WORKER_RESULT
                """, "", StartedAt, WorkerResultPresent: true, HasCommittedChanges: true);

        internal ConductorAdvanceOutcome.Held Advance(Goal goal) => Assert.IsType<ConductorAdvanceOutcome.Held>(
            Driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Conservative).Outcome);

        internal void AssertPending(Goal goal) =>
            Assert.Contains("FOCUSED_EVIDENCE_LAUNCH_PENDING", Advance(goal).Reason, StringComparison.Ordinal);

        internal void AdvanceWhileBusy(Goal goal) =>
            Assert.Contains("waiting for build capacity", Advance(goal).Reason, StringComparison.Ordinal);

        internal async Task CompleteCapture(Goal goal)
        {
            var capture = _capture.CaptureForTests(goal.Id);
            _release.TrySetResult();
            await TestHangGuard.WaitAsync(capture, "deadline capture completed");
        }

        internal void AssertLaunch(Goal goal, (string Request, string ReceiptId) expected)
        {
            var started = Advance(goal);
            var launched = Assert.Single(Launches);
            Assert.Contains(launched.AttemptId, started.Reason, StringComparison.Ordinal);
            Assert.Equal(expected.Request, launched.FocusedEvidenceRequest);
            Assert.Equal(expected.ReceiptId, launched.FocusedEvidenceReceiptId);
        }

        public void Dispose()
        {
            _release.TrySetResult();
            foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, ".git"), "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(Root, recursive: true);
        }

        private sealed class WriterLease : IDisposable
        {
            public void Dispose() { }
        }
    }
}
