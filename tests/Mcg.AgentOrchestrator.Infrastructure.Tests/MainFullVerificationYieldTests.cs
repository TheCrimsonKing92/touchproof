using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Xunit;
using static Mcg.AgentOrchestrator.App.Orchestration.MainFullVerificationScheduler.Decision;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class MainFullVerificationYieldTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    private const string First = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Second = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const int ChildPid = 4242;
    private const int Interval = 3600;
    private static readonly DateTimeOffset Start = new(2026, 12, 14, 22, 0, 0, TimeSpan.Zero);
    private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Conservative with { AcceptanceWidth = 1 };

    [Fact]
    public void IdleRunYieldsPermitBeforeGoalLaunchOnTheSameTick()
    {
        using var scenario = new Scenario();
        var verification = scenario.Create();
        var child = scenario.StartAndClaim(verification);
        scenario.Now = Start.AddSeconds(37);
        var kernel = new AgentOrchestratorKernel();
        var goal = CreateVerifiedSimpleGoal(kernel, "Update src/GoalOnly.cs");
        var launched = new List<GoalId>();
        var admission = Assert.IsType<MainFullVerificationRecord>(scenario.Store.Latest("admitted"));
        Assert.Equal("idle", scenario.Store.Read(admission, "started")?.AdmissionMode);
        using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() =>
            [new(ChildPid, null, 0, TimeSpan.Zero, RunId: child.RunId)]);
        var driver = MakeAcceptanceDriver(scenario, launch =>
        {
            Assert.Equal(1, scenario.PermitReleases);
            Assert.Equal(1, scenario.Permit.CurrentCount);
            Assert.Null(verification.ActiveRunId);
            Assert.Equal("yielded", scenario.Store.Read(admission, "completed")?.Result?.Outcome);
            launched.Add(new GoalId(launch.Attempt.GoalId));
        });

        new ConductorBatchLoop(utcNow: () => scenario.Now, mainFullVerification: verification)
            .Run(kernel, driver, Policy, NoStopPath(), maxIterations: 1);

        Assert.Equal(goal.Id, Assert.Single(launched));
        Assert.Equal(ChildPid, Assert.Single(scenario.Stopped));
        Assert.Equal(1, scenario.PermitReleases);
        Assert.Equal(37d, scenario.Store.Read(admission, "completed")?.DurationSeconds);
        Assert.Single(scenario.Lines, line => line == $"MAIN_FULL_VERIFICATION result=yielded commit={First} elapsedSeconds=37");
        Assert.False(scenario.Publish(child, new("passed")));
        Assert.Single(scenario.Launches);
    }

    [Fact]
    public async Task YieldedCommitRemainsDueAndTakesOverduePriorityAfterGrace()
    {
        using var scenario = new Scenario();
        using var verification = scenario.Create();
        scenario.CompletePrevious();
        scenario.Now = Start.AddSeconds(Interval);
        scenario.Tip = Second;
        scenario.StartAndClaim(verification);
        scenario.Now = scenario.Now.AddMinutes(10);
        Assert.True(verification.TryYield(() => true));
        verification.Poll();
        Assert.Empty(await scenario.Items.ListAsync());
        foreach (var operation in new[] { "incomplete-item-raised", "hold-published", "item-raised" })
            Assert.False(scenario.Store.Contains(Second, operation));
        Assert.DoesNotContain(scenario.Lines, line => line.Contains("MAIN_FULL_VERIFICATION_HOLD", StringComparison.Ordinal) ||
            line.Contains("result=incomplete", StringComparison.Ordinal));

        scenario.Now = Start.AddSeconds(Interval).AddMinutes(30);
        Assert.Equal(Deferred, verification.Service(1, () => throw new InvalidOperationException("Waiting goal has priority.")));
        Assert.False(verification.IsOverdue());
        scenario.Now = scenario.Now.AddSeconds(1);
        var hold = MainFullVerificationCoordinator.GoalAdmissionHold(verification, () => false, out var overdue);
        Assert.True(overdue);
        Assert.True(hold());
        Assert.Equal(Admit, verification.Service(overdue ? 0 : 1, () => true, overduePriority: overdue));
        var rerun = Assert.IsType<MainFullVerificationRecord>(scenario.Store.Latest("admitted"));
        Assert.Equal(Second, rerun.Commit);
        Assert.Equal(2, rerun.Attempt);
        Assert.Equal(Start, rerun.IntervalBaselineAt);
        Assert.Equal("overdue-priority", scenario.Store.Read(rerun, "started")?.AdmissionMode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void TickKeepsPermitWhenNoGoalCanDisplaceTheRun(bool overduePriority, bool goalReady)
    {
        using var scenario = new Scenario();
        var verification = scenario.Create();
        scenario.StartAndClaim(verification, overduePriority);
        var kernel = new AgentOrchestratorKernel();
        CreateVerifiedSimpleGoal(kernel, "Update src/Ready.cs");
        using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);
        var driver = MakeAcceptanceDriver(scenario,
            _ => throw new InvalidOperationException("No gate should launch."), goalReady);
        scenario.Now = Start.AddMinutes(5);

        new ConductorBatchLoop(utcNow: () => scenario.Now, mainFullVerification: verification)
            .Run(kernel, driver, Policy, NoStopPath(), maxIterations: 1);

        Assert.Empty(scenario.Stopped);
        Assert.Equal(0, scenario.PermitReleases);
        Assert.Equal(0, scenario.Permit.CurrentCount);
        Assert.Null(scenario.Store.Latest("completed"));
        var admission = Assert.IsType<MainFullVerificationRecord>(scenario.Store.Latest("admitted"));
        Assert.Equal(overduePriority ? "overdue-priority" : "idle", scenario.Store.Read(admission, "started")?.AdmissionMode);
        Assert.Single(scenario.Launches);
        Assert.DoesNotContain(scenario.Lines, line => line.Contains("result=yielded", StringComparison.Ordinal));
    }

    [Fact]
    public void DeferredSoloReceiptHoldKeepsIdleRunAndPermit()
    {
        const string criterion = "The operator confirms the landing result.";
        const string path = "src/GoalWithReceipt.cs";
        using var scenario = new Scenario();
        var verification = scenario.Create();
        var child = scenario.StartAndClaim(verification);
        scenario.Now = Start.AddSeconds(37);
        var kernel = new AgentOrchestratorKernel();
        var senior = CreateVerifiedSimpleGoal(kernel, "Update src/Senior.cs");
        var goal = CreateVerifiedSimpleGoal(kernel, $"Update {path}");
        var root = scenario.Workspace.ExecutionDirectory;
        var attempts = Path.Combine(scenario.Workspace.OrchestratorDirectory, "goal-attempts");

        kernel.RecordGoalRefinement(senior.Id, new RefinedSpec(senior.Objective, [criterion],
            VerificationClass.TestVerifiable, [], []) { AcceptanceGateOwnedAcceptanceCriteria = [criterion] });
        var obligation = kernel.MapCriterionEvidenceOwner(senior.Id, 0, 1, CriterionEvidenceOwner.Acceptance,
            "fixture", CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: new string('e', 40));
        GoalOperationJournal.RecordRefusedCarryHold(root, senior, Second, First, [obligation], "Fixture refused carry.");

        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective, [criterion],
            VerificationClass.TestVerifiable, [], []) { OperatorOwnedAcceptanceCriteria = [criterion] });
        kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Operator, "fixture",
            "operator observation", expectedCandidateSha: Second);
        var trx = Path.Combine(scenario.Workspace.OrchestratorDirectory, "solo-pass.trx");
        File.WriteAllText(trx, """
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results><UnitTestResult testId="1" testName="Passes" outcome="Passed" /></Results>
              <ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
            </TestRun>
            """);
        var seeder = new ConductorParallelAcceptanceAttemptCoordinator(attempts, scenario.Workspace.IntegrationBranch,
            utcNow: () => scenario.Now, runInline: true, acquireStableSlotLease: (_, _) => null);
        var candidate = ConductorParallelAcceptanceCandidate.Create(goal, 0, [path], Second, new string('c', 40));
        var seed = seeder.Evaluate(candidate, Policy, (current, _, _, _, _) =>
            ConductorParallelAcceptanceRunResult.Accepted(current, new(true, [], TestResultPaths: [trx],
                BranchHeadSha: current.BranchHeadSha, MainHeadSha: current.MainHeadSha)));
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, seed.Kind);
        seeder.MarkReconciled(seed.Attempt);
        Assert.True(seeder.HasPassedReconciledReceipt(goal.Id.Value), "The goal needs a reconciled passed receipt to defer.");

        var goalLaunches = new List<string>();
        var integratedGoals = new List<GoalId>();
        var driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            rebaseOntoMain: goalToRebase =>
            {
                integratedGoals.Add(goalToRebase.Id);
                return DefaultRebaseSuccess();
            },
            runAcceptanceWithSlot: (_, _) => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
            getAcceptanceSlotCount: _ => 1, getLandingFileScopes: _ => [path], resolveAcceptanceHeads: _ => (Second, First),
            executionDirectory: root, utcNow: () => scenario.Now, mergeTrainsEnabled: false,
            parallelAcceptanceAttemptCoordinator: new(attempts, scenario.Workspace.IntegrationBranch,
                utcNow: () => scenario.Now, launchOwnedProcess: launch =>
                {
                    goalLaunches.Add(launch.Attempt.GoalId);
                    return new(ChildPid + 1);
                }));
        Assert.True(driver.ParallelAcceptanceEnabled, "The deadline tick must exercise parallel solo admission.");
        using var census = GateLoadContextProbe.PushLiveGateOccupantProbe(() =>
            [new(ChildPid, null, 0, TimeSpan.Zero, RunId: child.RunId)]);
        var loop = new ConductorBatchLoop(utcNow: () => scenario.Now, mainFullVerification: verification);
        loop.BypassSeniority.RecordRepairPendingOldest(senior.Id);
        loop.BypassSeniority.RecordAdmission(goal.Id, senior.Id, 0, []);
        loop.BypassSeniority.BeginTick([senior, goal], ConductorBatchLoop.SoloRepairBypassSeniorityMaxTicks - 1, []);
        Assert.Equal(senior.Id, loop.BypassSeniority.GoalId);

        BatchTickSummary? summary = null;
        string? activeRunAtTickEnd = null;
        loop.Run(kernel, driver, Policy, NoStopPath(), maxIterations: 1, onTick: tick =>
        {
            summary = tick;
            activeRunAtTickEnd = verification.ActiveRunId;
        });

        var progress = Assert.IsType<BatchTickSummary>(summary).ProgressLines!.ToArray();
        var expiry = Array.FindIndex(progress, line => line.Contains("reason=solo-baseline-repair-seniority-expired", StringComparison.Ordinal));
        var hold = Array.FindIndex(progress, line => line.Contains(
            $"result=held reason=operator-prelanding-repeat-gate goal={goal.Id.Value[..8]} gatesLaunched=0", StringComparison.Ordinal));
        Assert.True(expiry >= 0 && hold > expiry, string.Join(Environment.NewLine, progress));
        Assert.Equal(seed.Attempt.AttemptId, driver.ParallelAcceptanceAttemptCoordinator.TryReadLatest(goal.Id.Value)?.AttemptId);
        Assert.DoesNotContain(goal.Id, integratedGoals);
        Assert.Empty(goalLaunches);
        Assert.Equal(child.RunId, activeRunAtTickEnd);
        Assert.Empty(scenario.Stopped);
        Assert.Equal(0, scenario.PermitReleases);
        Assert.Equal(0, scenario.Permit.CurrentCount);
        Assert.Null(scenario.Store.Latest("completed"));
    }

    [Fact]
    public void YieldPreservesAlreadyPublishedCompletion()
    {
        using var scenario = new Scenario();
        using var verification = scenario.Create();
        var claimed = scenario.StartAndClaim(verification);
        Assert.True(scenario.Publish(claimed, new("passed")));

        Assert.True(verification.TryYield(() => true));
        verification.Poll();

        Assert.Empty(scenario.Stopped);
        Assert.Equal("passed", scenario.Store.Latest("completed")?.Result?.Outcome);
        Assert.Single(scenario.Lines, line => line.Contains("result=passed", StringComparison.Ordinal));
        Assert.DoesNotContain(scenario.Lines, line => line.Contains("result=yielded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalYieldAwaitsExecutionAndDisposesItsPermitOnce()
    {
        using var scenario = new Scenario();
        using var entered = new ManualResetEventSlim();
        using var cleanup = new CancellationTokenSource();
        var lease = new CountingLease();
        using var verification = new MainFullVerificationCoordinator(scenario.Store, scenario.Items, Interval,
            () => First, (_, _) => new((_, token) =>
            {
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, cleanup.Token);
                entered.Set();
                cancellation.Token.WaitHandle.WaitOne();
                token.ThrowIfCancellationRequested();
                return new("passed");
            }, lease),
            () => scenario.Now, scenario.Lines.Add);

        Assert.Equal(Admit, verification.Service(0, () => true));
        var execution = Assert.IsAssignableFrom<Task>(verification.ActiveExecution);
        try
        {
            Assert.True(entered.Wait(TestHangGuard.Bound), "Local verification did not enter execution.");
            Assert.True(verification.TryYield(() => true));
            Assert.True(execution.IsCompletedSuccessfully);
            Assert.Equal(1, lease.Disposals);
            Assert.Equal("yielded", scenario.Store.Latest("completed")?.Result?.Outcome);
        }
        finally
        {
            cleanup.Cancel();
            try { await execution.WaitAsync(TestHangGuard.Bound); }
            catch (TimeoutException ex) { throw new TimeoutException("Local verification did not finish cleanup.", ex); }
        }
    }

    private static ConductorDriver MakeAcceptanceDriver(Scenario scenario,
        Action<ConductorParallelAcceptanceOwnedProcessLaunch> onLaunch, bool goalReady = true) =>
        MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            runAcceptanceWithSlot: (_, _) => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
            getAcceptanceSlotCount: _ => 1, getLandingFileScopes: _ => ["src/GoalOnly.cs"],
            resolveAcceptanceHeads: _ => (Second, First), mergeTrainsEnabled: false,
            tryAcquireEvidenceMutationLease: (_, operation) =>
                !goalReady && operation == "conductor:pre-acceptance-integration" ? null : new CountingLease(),
            parallelAcceptanceAttemptCoordinator: new(
                Path.Combine(scenario.Workspace.OrchestratorDirectory, "goal-attempts"), scenario.Workspace.IntegrationBranch,
                utcNow: () => scenario.Now, isProcessAlive: pid => pid == ChildPid + 1,
                launchOwnedProcess: launch =>
                {
                    onLaunch(launch);
                    return new(ChildPid + 1);
                }));

    private sealed class CountingLease : IDisposable
    {
        internal int Disposals { get; private set; }
        public void Dispose() => Disposals++;
    }

    private sealed class Scenario : IDisposable
    {
        private readonly ConductorVerbStartTests.Fixture _fixture = new();
        private ProcessInspectionRecord? _child;
        internal OrchestratorWorkspace Workspace => _fixture.Workspace;
        internal DateTimeOffset Now { get; set; } = Start;
        internal string Tip { get; set; } = First;
        internal MainFullVerificationStore Store { get; }
        internal ICollaborationItemStore Items { get; }
        internal SemaphoreSlim Permit { get; } = new(1, 1);
        internal int PermitReleases { get; private set; }
        internal List<int> Stopped { get; } = [];
        internal List<string> Lines { get; } = [];
        internal List<(string Path, Guid LaunchId)> Launches { get; } = [];

        internal Scenario()
        {
            _ = new SqliteRunEventStore(Workspace.RunEventStorePath);
            Store = new(Workspace.RunEventStorePath);
            Items = CollaborationItemStore.ForDirectory(Workspace.OrchestratorDirectory);
        }

        internal MainFullVerificationCoordinator Create() => new(Store, Items, Interval, () => Tip,
            (_, _) => new((_, _) => throw new InvalidOperationException("Conductor must use the owned process.")),
            () => Now, Lines.Add, new MainFullVerificationAttemptCoordinator(Workspace, () => Now,
                launch: (path, id) => { Launches.Add((path, id)); return ChildPid; },
                inspect: pid => pid == ChildPid ? _child : null,
                stop: pid =>
                {
                    Stopped.Add(pid);
                    ReleaseChild();
                    return true;
                }));

        internal MainFullVerificationAttempt StartAndClaim(MainFullVerificationCoordinator verification, bool overduePriority = false)
        {
            Assert.Equal(Admit, verification.Service(0, () => Permit.CurrentCount == 1, overduePriority));
            var (path, launchId) = Launches[^1];
            var owner = new SpawnProcessIdentity(ChildPid, Now, Path.Combine(Workspace.ExecutionDirectory, "dotnet.exe"));
            var claimed = Assert.IsType<MainFullVerificationAttempt>(
                MainFullVerificationAttemptCoordinator.Claim(path, launchId, owner, () => Now));
            Assert.Equal(1, Permit.CurrentCount);
            Permit.Wait();
            _child = new(ChildPid, 1, "dotnet", owner.ImagePath, owner.StartedAt,
                $"dotnet app.dll __main-full-verification-attempt \"{path}\" {launchId:D}", ProcessInspectionStatus.Available);
            return claimed;
        }

        internal bool Publish(MainFullVerificationAttempt claimed, MainFullVerificationResult result)
        {
            if (_child is not null) ReleaseChild();
            return MainFullVerificationAttemptCoordinator.Publish(Launches[^1].Path, claimed, result, Now);
        }

        internal void CompletePrevious()
        {
            var previous = new MainFullVerificationRecord(First, Start, Interval);
            Store.Write("admitted", previous, Start);
            Store.Write("completed", previous with { CompletedAt = Start, Result = new("passed") }, Start);
        }

        private void ReleaseChild()
        {
            _child = null;
            PermitReleases++;
            Permit.Release();
        }

        public void Dispose()
        {
            Permit.Dispose();
            _fixture.Dispose();
        }
    }
}
