using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using static ConductorDriverSharedHelpers;

public sealed class FocusedEvidenceDeadlineCaptureStepTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    private const string CandidateSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private static readonly FocusedEvidenceDeadlineCaptureStep.Values Deadline = new(4321, 77, 19);
    private static readonly FocusedEvidenceDeadlineCaptureStep.Values Declared = new(5400, 77, 19);
    private static readonly DateTimeOffset StartedAt = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public async Task PreTesterLaunch_CaptureBlocked_TickReturnsAndHoldsLaunchPending()
    {
        using var fixture = new EvidenceFixture();
        var (goal, driver) = fixture.PreTester();

        var first = Task.Run(() => Advance(driver, goal));
        await TestHangGuard.WaitAsync(fixture.Entered.Task, "deadline capture entered");
        var held = await TestHangGuard.WaitAsync(first, "pre-tester tick returned with capture blocked");

        Assert.False(fixture.Release.Task.IsCompleted);
        Assert.Contains("pre-tester-deferred", held.Reason, StringComparison.Ordinal);
        Assert.Contains("FOCUSED_EVIDENCE_LAUNCH_PENDING", held.Reason, StringComparison.Ordinal);
        Assert.Equal(held.Reason, Advance(driver, goal).Reason);
        Assert.Equal(1, fixture.CaptureCount);
        Assert.Empty(fixture.Launches);
        Assert.Null(fixture.Coordinator.TryReadLatest(goal.Id.Value));
        await fixture.CompleteCapture(goal);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public async Task PreTesterLaunch_CaptureReleased_NextTickStartsOnceWithComputedDeadline()
    {
        using var fixture = new EvidenceFixture();
        var (goal, driver) = fixture.PreTester();

        var pending = await TestHangGuard.WaitAsync(Task.Run(() => Advance(driver, goal)), "pre-tester launch hold");
        Assert.Contains("FOCUSED_EVIDENCE_LAUNCH_PENDING", pending.Reason, StringComparison.Ordinal);
        Assert.Empty(fixture.Launches);
        await fixture.CompleteCapture(goal);

        var started = Advance(driver, goal);
        var launched = Assert.Single(fixture.Launches);
        Assert.Contains(launched.AttemptId, started.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("FOCUSED_EVIDENCE_LAUNCH_PENDING", started.Reason, StringComparison.Ordinal);
        Assert.Equal(1, launched.Ordinal);
        Assert.Equal(Deadline.CheckTimeoutSeconds, launched.FocusedEvidenceDeadlineCheckTimeoutSeconds);
        Assert.Equal(Deadline.GraceSeconds, launched.FocusedEvidenceDeadlineGraceSeconds);
        Assert.Equal(Deadline.CleanupMarginSeconds, launched.FocusedEvidenceDeadlineCleanupMarginSeconds);
        var persisted = Assert.IsType<ConductorParallelAcceptanceAttempt>(fixture.Coordinator.TryReadLatest(goal.Id.Value));
        Assert.Equal(launched.AttemptId, persisted.AttemptId);
        Assert.Equal(Deadline.CheckTimeoutSeconds, persisted.FocusedEvidenceDeadlineCheckTimeoutSeconds);
        Assert.Equal(Deadline.GraceSeconds, persisted.FocusedEvidenceDeadlineGraceSeconds);
        Assert.Equal(Deadline.CleanupMarginSeconds, persisted.FocusedEvidenceDeadlineCleanupMarginSeconds);
        fixture.Claim(persisted);

        var running = Advance(driver, goal);
        Assert.Equal(ConductorHoldOwner.BackgroundAttempt, running.Owner);
        Assert.Contains(launched.AttemptId, running.Reason, StringComparison.Ordinal);
        Assert.Single(fixture.Launches);
        Assert.Equal(1, fixture.CaptureCount);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task TryTake_KeysDifferingOnlyInInputsComputeIgnores_ReuseOneCapture()
    {
        var computed = 0;
        var step = new FocusedEvidenceDeadlineCaptureStep((_, _) => { Interlocked.Increment(ref computed); return Deadline; });
        var goal = GoalId.New();
        var first = CaptureRequest(goal, batchId: "batch-1", findingRound: "round-1", superseded: null, briefVersion: 1);
        var second = CaptureRequest(goal, batchId: "batch-2", findingRound: "round-2", superseded: "attempt-9", briefVersion: 2);

        Assert.Null(step.TryTake(first));
        await TestHangGuard.WaitAsync(step.CaptureForTests(goal), "capture completed");

        Assert.Equal(Deadline, step.TryTake(second));
        Assert.Equal(1, computed);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public void TryTake_CapturePendingPastBound_ReturnsDeclaredMaximumWithoutPlanningChecks()
    {
        var now = StartedAt;
        var release = new ManualResetEventSlim();
        var started = new ManualResetEventSlim();
        var computed = 0;
        var step = new FocusedEvidenceDeadlineCaptureStep((_, token) =>
        {
            if (Interlocked.Increment(ref computed) == 1)
            {
                started.Set();
                release.Wait(token);
            }
            return Deadline;
        }, () => now, _ => Declared);
        var goal = GoalId.New();
        var request = CaptureRequest(goal, "batch-1", "round-1", null, 1);
        try
        {
            Assert.Null(step.TryTake(request));
            Assert.True(started.Wait(TestHangGuard.HangSafetyBound), "Background capture did not start.");
            now +=FocusedEvidenceDeadlineCaptureStep.PendingBound - TimeSpan.FromSeconds(1);
            Assert.Null(step.TryTake(request));

            now += TimeSpan.FromSeconds(1);
            Assert.Equal(Declared, step.TryTake(request));
            Assert.Equal(1, computed);
        }
        finally { release.Set(); }
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData(700, 700)]
    [InlineData(null, 0)]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    public void TryTake_FreshStepSeedsAgeOnceAndAdvancesWithClock(int? priorSeconds, int expectedSeconds)
    {
        var now = DateTimeOffset.UnixEpoch;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var step = new FocusedEvidenceDeadlineCaptureStep((_, token) =>
        {
            release.Task.WaitAsync(token).GetAwaiter().GetResult();
            return Deadline;
        }, () => now);
        var goal = GoalId.New();
        var request = CaptureRequest(goal, "batch", "round", null, 1);
        if (priorSeconds is { } seconds)
            request = request with { PriorHoldAge = TimeSpan.FromSeconds(seconds) };
        try
        {
            Assert.Null(step.TryTake(request, out var key, out var first));
            Assert.Contains($" age={expectedSeconds}s ", first!.Detail, StringComparison.Ordinal);
            Assert.True(step.IsPendingWithinBound(goal, key));

            now += TimeSpan.FromSeconds(5);
            Assert.Null(step.TryTake(request with { PriorHoldAge = TimeSpan.FromSeconds(900) }, out var nextKey, out var next));
            Assert.Equal(key, nextKey);
            Assert.Contains($" age={expectedSeconds + 5}s ", next!.Detail, StringComparison.Ordinal);
        }
        finally { release.TrySetResult(); }
    }

    private const string PendingDetail = "FOCUSED_EVIDENCE_LAUNCH_PENDING: waiting for the focused-evidence launch deadline. " +
        "capture=83ef2ebcaeb8 age=0s status=running restarts=0";

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    [InlineData("WorkspaceReady", "pre-tester-deferred: " + PendingDetail, 700, 700)]
    [InlineData("WorkspaceReady", PendingDetail, 0, 0)]
    [InlineData("WorkspaceReady", PendingDetail, -1, 0)]
    [InlineData("WorkspaceReady", "PRE_TESTER_BUILD_PHASE_REFRESH: waiting", 700, null)]
    [InlineData("OtherState", PendingDetail, 700, null)]
    [InlineData(null, null, 700, null)]
    public async Task PreTesterLaunch_OnlyRestoredLaunchPendingHoldSuppliesPriorAge(
        string? state, string? blocker, int elapsedSeconds, int? expectedSeconds)
    {
        using var fixture = new EvidenceFixture();
        var (goal, driver) = fixture.PreTester();
        if (state is not null)
            goal.RestoreHold(new GoalHoldSnapshot("restored", state, blocker!, StartedAt.AddSeconds(-elapsedSeconds)));

        var held = Advance(driver, goal);
        Assert.Contains("FOCUSED_EVIDENCE_LAUNCH_PENDING", held.Reason, StringComparison.Ordinal);
        await TestHangGuard.WaitAsync(fixture.Entered.Task, "launch request received");
        TimeSpan? expected = expectedSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;
        Assert.Equal(expected, fixture.CapturedRequest!.PriorHoldAge);
        await fixture.CompleteCapture(goal);
    }

    private static FocusedEvidenceDeadlineCaptureStep.Request CaptureRequest(GoalId goal, string batchId,
        string findingRound, string? superseded, int briefVersion) =>
        new(new(goal, CandidateSha, briefVersion, "Infrastructure.Tests:FullyQualifiedName~SampleTests", findingRound,
            batchId, superseded, null, null, null, null), null);

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task EvidenceLaunchWalk_RecordsEveryLaunchSubstepName()
    {
        using var fixture = new EvidenceFixture();
        var (reviewKernel, reviewGoal) = SoftwareGoal();
        foreach (var task in reviewGoal.Tasks.TakeWhile(task => task.RequiredRole != AgentRole.Reviewer))
            ConductorDriverTests.PassVerification(reviewKernel, reviewGoal, task);
        var evidenceDriver = fixture.Driver(reviewKernel, FocusedPreReviewContext(CandidateSha));
        bool RunReviewStage(out ConductorAdvanceResult result) =>
            evidenceDriver.TryRunPreReviewEvidenceStage(reviewGoal, reviewGoal.Id.Value[..8],
                ConductorAutonomyPolicy.Permissive, GoalLifecycleState.WorkspaceReady, out result);

        var pending = await TestHangGuard.WaitAsync(Task.Run(() =>
        {
            Assert.True(RunReviewStage(out var result));
            return Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        }), "pre-review launch hold");
        Assert.Contains("FOCUSED_EVIDENCE_LAUNCH_PENDING", pending.Reason, StringComparison.Ordinal);
        await fixture.CompleteCapture(reviewGoal);

        var (kernel, _) = SimpleGoal();
        var walkDriver = MakeDriver(createWorkspace: _ =>
        {
            ConductorTickStepLedger.ObserveWalkSubstepCandidate(CandidateSha);
            Assert.True(RunReviewStage(out var result));
            Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
            return fixture.Root;
        });
        var tick = ConductorLoopStepFixture.OneTick(new ConductorBatchLoop(), kernel, walkDriver);
        var line = ConductorLoopStepFixture.Phase(tick, "per-goal-walk");
        var totals = line.Split(' ').Single(part => part.StartsWith("walk_substeps=", StringComparison.Ordinal));
        string[] expected =
        [
            "attempt-create", "attempt-persist", "capacity", "context-read", "deadline-capture",
            "events", "heartbeat", "holder-lease", "process-start"
        ];
        var names = totals["walk_substeps=".Length..].Split(',')
            .Select(entry => entry.Split(':')[0])
            .Where(name => name.StartsWith("candidate-evidence-launch-", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);

        Assert.Equal(expected.Select(name => "candidate-evidence-launch-" + name), names);
        Assert.Single(fixture.Launches);
    }

    private static ConductorAdvanceOutcome.Held Advance(ConductorDriver driver, Goal goal) =>
        Assert.IsType<ConductorAdvanceOutcome.Held>(
            driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Conservative).Outcome);

    private sealed class EvidenceFixture : IDisposable
    {
        private static readonly SpawnProcessIdentity Holder = new(7103, StartedAt, @"C:\fixture\dotnet.exe");
        private readonly AcceptanceHolderLease _lease = new(
            utcNow: () => StartedAt, classify: _ => SpawnTrackedProcessStatus.LiveMatch,
            job: (_, _, _, _) => new(true, false, "fixture-job"), attach: _ => new WriterLease());
        private readonly FocusedEvidenceDeadlineCaptureStep _capture;
        private int _captureCount;

        internal string Root { get; } = ConductorDriverTests.CreateTempDirectory();
        internal List<ConductorParallelAcceptanceAttempt> Launches { get; } = [];
        internal ConductorParallelAcceptanceAttemptCoordinator Coordinator { get; }
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int CaptureCount => Volatile.Read(ref _captureCount);
        internal FocusedEvidenceDeadlineCaptureStep.Request? CapturedRequest { get; private set; }

        internal EvidenceFixture()
        {
            _capture = new((request, cancellation) =>
            {
                CapturedRequest = request;
                Interlocked.Increment(ref _captureCount);
                Entered.TrySetResult();
                Release.Task.WaitAsync(cancellation).GetAwaiter().GetResult();
                return Deadline;
            }, utcNow: () => StartedAt);
            Coordinator = new(Path.Combine(Root, "attempts"), TrunkBranchName.Default, utcNow: () => StartedAt,
                holderLease: _lease, isProcessAlive: processId => processId == Holder.ProcessId,
                launchOwnedProcess: launch =>
                {
                    Launches.Add(launch.Attempt);
                    return new(Holder.ProcessId, Holder.StartedAt, Holder.ImagePath);
                },
                readPreReviewEvidenceCapacity: _ => new(1, 1, 0, true))
            {
                DeadlineCapture = _capture
            };
        }

        internal (Goal, ConductorDriver) PreTester()
        {
            var (kernel, goal) = SoftwareGoal("Pre-tester deferred focused evidence");
            var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
            foreach (var task in goal.Tasks.TakeWhile(task => task.Id != developer.Id))
                ConductorDriverTests.PassVerification(kernel, goal, task);
            DispatchTask(kernel, goal, developer, baseCommit: "aaa1111");
            const string result = """
                WORKER_RESULT:
                files: tests/DeferredAlphaTests.cs
                commands: none
                tests: deferred - DeferredAlphaTests
                commit: none
                blockers: none
                assigned_scope_complete: true
                model_fit: test/model - adequate - fixture
                skills: none
                confidence: high
                END_WORKER_RESULT
                """;
            kernel.RecordTaskVerification(goal.Id, developer.Id, new TaskVerificationRecord(
                "test.exe", Root, 0, result, "", StartedAt, WorkerResultPresent: true, HasCommittedChanges: true));
            var worktree = GoalWorktrees.WorktreePath(Root, goal.Id);
            var project = Path.Combine(worktree, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests");
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: fixture");
            File.WriteAllText(Path.Combine(project, "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            File.WriteAllText(Path.Combine(project, "DeferredAlphaTests.cs"),
                "public class DeferredAlphaTests { [Xunit.Fact] public void Runs() {} }");
            return (goal, Driver(kernel, NoPreReviewContext(CandidateSha)));
        }

        internal ConductorDriver Driver(AgentOrchestratorKernel kernel, PreReviewEvidenceContext context)
        {
            var driver = ConductorDriverTests.MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getPreReviewEvidenceContext: _ => context,
                getFindingEvidenceEngineSettings: _ => new(),
                focusedEvidenceAttemptCoordinator: Coordinator,
                runFocusedEvidence: (_, _) => throw new InvalidOperationException("The fake holder owns execution."),
                dispatchAndStart: _ => throw new InvalidOperationException("Evidence must hold task dispatch."),
                recordFindingEvidenceRequest: (goal, task, message) => kernel.RecordFindingEvidenceRequest(goal, task, message),
                recordFindingEvidenceRun: (goal, task, message) => kernel.RecordFindingEvidenceRun(goal, task, message),
                executionDirectory: Root);
            driver.OverrideDeveloperCompletionStructuralPreflightForTests(
                _ => new DeveloperCompletionStructuralFindings(false, "clean"), TimeSpan.FromSeconds(5));
            return driver;
        }

        internal async Task CompleteCapture(Goal goal)
        {
            var capture = _capture.CaptureForTests(goal.Id);
            Release.TrySetResult();
            await TestHangGuard.WaitAsync(capture, "deadline capture completed");
        }

        internal void Claim(ConductorParallelAcceptanceAttempt attempt)
        {
            using var claim = _lease.Claim(AcceptanceHolderBinding.For(attempt), Holder);
        }

        public void Dispose()
        {
            Release.TrySetResult();
            Directory.Delete(Root, recursive: true);
        }

        private sealed class WriterLease : IDisposable
        {
            public void Dispose() { }
        }
    }
}
