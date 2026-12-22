using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class MainFixAdmissionHoldTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    private const string HoldMarker = "result=held reason=main-fix-pending";

    [Fact]
    public async Task Tick_WithFreeCapacity_AppliesAndHoldsSoloAndGroupedAdmission()
    {
        using var fixture = new Fixture();
        var intent = await fixture.Submit(fixture.Target);

        var tick = fixture.Tick();

        AssertHeld(tick, 1);
        Assert.Equal(0, fixture.SoloLaunches);
        Assert.Equal(0, fixture.GroupedLaunches);
        await AssertApplied(fixture, intent, tick);
    }

    [Fact]
    public async Task BatchLoop_AppliesAndKeepsFallbackAdmissionHeldOnTheSameTick()
    {
        using var fixture = new Fixture();
        var intent = await fixture.Submit(fixture.Target);
        var goal = CreateVerifiedSimpleGoal(fixture.Kernel, "A gate ready to run");
        var policy = ConductorAutonomyPolicy.Permissive;
        var candidateHead = fixture.DivergentTarget();
        string[] paths = ["src/Mcg.AgentOrchestrator.Core/Application/Ready.cs"];
        var launches = 0;
        var attempts = new ConductorParallelAcceptanceAttemptCoordinator(
            Path.Combine(fixture.Workspace.OrchestratorDirectory, "acceptance-gate-attempts"),
            "main", utcNow: () => fixture.Now, isProcessAlive: _ => true,
            launchOwnedProcess: _ =>
            {
                launches++;
                return new ConductorParallelAcceptanceOwnedProcessLaunchResult(9100);
            });
        var driver = MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            classifyRisk: _ => ChangeRiskTier.Behavior,
            getLandingFileScopes: _ => paths,
            isVerificationGateSatisfied: candidate => fixture.Kernel.BuildVerificationGate(candidate.Id).IsSatisfied,
            resolveAcceptanceHeads: _ => (candidateHead, fixture.Main()),
            gateReadyCandidateProjector: new GateReadyCandidateProjector(
                _ => new GateReadyCandidateRevisionPair(candidateHead, fixture.Main()),
                _ => new GateReadyLandingScopeObservation(true, paths),
                (_, _, _) => new GateReadyMergeTreeObservation(true)),
            utcNow: () => fixture.Now,
            parallelAcceptanceAttemptCoordinator: attempts,
            runAcceptanceWithSlot: (_, _) => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria);
        Assert.Equal(GoalStatus.Verified, goal.Status);
        var projection = driver.ProjectGateReadyCandidate(goal, policy);
        Assert.True(projection is GateReadyCandidateProjectionResult.Ready, $"Expected gate readiness, got {projection}.");
        using var liveGates = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);

        var log = AsyncLocalConsoleRouter.Capture(() => new ConductorBatchLoop(
            workspace: fixture.Workspace, operatorIntents: fixture.Coordinator,
            utcNow: () => fixture.Now, selfRelaunchEnabled: false).Run(
            fixture.Kernel, driver, policy, NoStopPath(), maxIterations: 1));

        Assert.StartsWith($"ADMISSION tick=1 {HoldMarker}", Assert.Single(log.Split('\n'),
            line => line.Contains(HoldMarker, StringComparison.Ordinal)));
        Assert.Contains(MainFixAdmissionHold.HoldReason, log, StringComparison.Ordinal);
        Assert.Equal(0, launches);
        Assert.Empty(attempts.GetUnreconciledAttempts([goal.Id.Value]));
        Assert.Equal(fixture.Target, fixture.Main());
        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.Read(intent)).Status);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task BatchLoop_RepeatedRelaunchDrainPasses_ReportOneHoldForTheTick()
    {
        using var fixture = new Fixture(withRuntimeLanding: true);
        var intent = await fixture.Submit(fixture.Target);
        var runningGoal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(
            fixture.Kernel, DefaultAgents(), "Existing worker");
        StartProcess(fixture.Kernel, runningGoal, runningGoal.Tasks.Single(), fixture.Now, fixture.OriginalMain);
        var stopPath = Path.Combine(fixture.Workspace.OrchestratorDirectory, "stop");
        var drainWaits = 0;
        var log = AsyncLocalConsoleRouter.Capture(() => new ConductorBatchLoop(
            workspace: fixture.Workspace, operatorIntents: fixture.Coordinator, utcNow: () => fixture.Now,
            runningBuildCommit: fixture.Parent, selfRelaunchEnabled: true, readRelaunchDrainCap: () => null,
            selfRelaunch: _ => throw new InvalidOperationException("The running dispatch should keep the drain open.")).Run(
            fixture.Kernel, MakeDriver(), ConductorAutonomyPolicy.Conservative, stopPath, maxIterations: 1,
            sleepFunc: _ =>
            {
                if (++drainWaits == 2)
                    File.WriteAllText(stopPath, "");
                return false;
            }));

        var lines = log.Split('\n');
        Assert.Equal(2, drainWaits);
        Assert.Equal(2, lines.Count(line =>
            line.StartsWith("LOOP_RELAUNCH_DRAIN ", StringComparison.Ordinal) &&
            line.Contains("active=1 admitting=false", StringComparison.Ordinal)));
        Assert.StartsWith($"ADMISSION tick=1 {HoldMarker} ", Assert.Single(lines,
            line => line.Contains(HoldMarker, StringComparison.Ordinal)));
        Assert.Equal(OperatorIntentStatus.Pending, (await fixture.Read(intent)).Status);
        Assert.Equal(fixture.OriginalMain, fixture.Main());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tick_BehindLiveAttempt_AppliesOnFirstTickAfterItSettles(bool grouped)
    {
        using var fixture = new Fixture();
        var settle = grouped ? fixture.ReserveTrain() : fixture.ReserveSolo();
        var intent = await fixture.Submit(fixture.Target);

        var first = fixture.Tick();

        AssertHeld(first, 1);
        Assert.Contains("result=deferred reason=main-fix-waiting live-attempts=", Assert.Single(first.IntentLines));
        Assert.Equal(fixture.OriginalMain, fixture.Main());
        Assert.Equal(OperatorIntentStatus.Claimed, (await fixture.Read(intent)).Status);
        Assert.Equal(0, fixture.SoloLaunches);
        Assert.Equal(0, fixture.GroupedLaunches);

        settle();
        var second = fixture.Tick();

        AssertHeld(second, 2);
        await AssertApplied(fixture, intent, second);
        Assert.Equal(0, fixture.SoloLaunches);
        Assert.Equal(0, fixture.GroupedLaunches);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public async Task Tick_MainAdvancesWhileDeferred_HoldsUntilReplayedFixApplies()
    {
        using var fixture = new Fixture();
        var settle = fixture.ReserveSolo();
        var intent = await fixture.Submit(fixture.Target);

        var first = fixture.Tick();
        AssertHeld(first, 1);
        Assert.Contains("result=deferred reason=main-fix-waiting", Assert.Single(first.IntentLines));
        Assert.Equal(OperatorIntentStatus.Claimed, (await fixture.Read(intent)).Status);

        var intervening = fixture.LandOnMain("intervening.txt");
        var second = fixture.Tick();
        AssertHeld(second, 2);
        Assert.Contains("result=deferred reason=main-fix-waiting", Assert.Single(second.IntentLines));
        Assert.Equal(OperatorIntentStatus.Claimed, (await fixture.Read(intent)).Status);
        Assert.Equal(intervening, fixture.Main());

        var latest = fixture.LandOnMain("later.txt");
        settle();
        var applied = fixture.Tick();

        AssertHeld(applied, 3);
        Assert.EndsWith("result=applied", Assert.Single(applied.IntentLines));
        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.Read(intent)).Status);
        var replayed = fixture.Main();
        Assert.NotEqual(fixture.Target, replayed);
        Assert.Equal(latest, fixture.ParentOf(replayed));
    }

    [Fact]
    public async Task Tick_PastGateDuration_AdmitsAndLeavesIntentQueuedToApplyLater()
    {
        using var fixture = new Fixture();
        var settle = fixture.ReserveSolo();
        var intent = await fixture.Submit(fixture.Target);
        fixture.Now = intent.CreatedAt + ConductorDriver.DefaultNoTickAcceptancePollTimeout;

        AssertHeld(fixture.Tick(), 1);
        fixture.Now = fixture.Now.AddTicks(1);
        var expired = fixture.Tick();

        AssertOpen(expired);
        var queued = await fixture.Read(intent);
        Assert.Equal(OperatorIntentStatus.Claimed, queued.Status);
        Assert.Equal(intent.CreatedAt, queued.CreatedAt);
        Assert.Contains("result=deferred reason=main-fix-waiting", Assert.Single(expired.IntentLines));
        Assert.Equal(fixture.OriginalMain, fixture.Main());
        Assert.Equal(1, fixture.SoloLaunches);
        Assert.Equal(1, fixture.GroupedLaunches);

        settle();
        var later = fixture.Tick();

        AssertOpen(later);
        await AssertApplied(fixture, intent, later);
    }

    [Theory]
    [InlineData(false, false, "main-fix-not-fast-forward")]
    [InlineData(false, true, "main-fix-not-fast-forward")]
    [InlineData(true, false, "main-fix-target-behind-main")]
    [InlineData(true, true, "main-fix-target-behind-main")]
    public async Task Tick_NonFastForward_RejectsWithReasonAndReleasesHold(
        bool behind, bool reserveSolo, string reason)
    {
        using var fixture = new Fixture();
        if (reserveSolo) _ = fixture.ReserveSolo();
        var intent = await fixture.Submit(behind ? fixture.Parent : fixture.DivergentMergeTarget());

        AssertHeld(fixture.Tick(serviceIntents: false), 1);
        Assert.Equal(OperatorIntentStatus.Pending, (await fixture.Read(intent)).Status);
        var rejected = fixture.Tick();

        AssertOpen(rejected);
        Assert.Contains($"result=rejected reason={reason}", Assert.Single(rejected.IntentLines));
        var persisted = await fixture.Read(intent);
        Assert.Equal(OperatorIntentStatus.Rejected, persisted.Status);
        Assert.StartsWith($"Rejected main-fix: {reason}", persisted.Outcome);
        Assert.Equal(fixture.OriginalMain, fixture.Main());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(OperatorIntentStatus.Applied)]
    [InlineData(OperatorIntentStatus.Rejected)]
    public async Task Tick_WithoutUnfinishedWorkspaceMainFix_LeavesAdmissionOpen(OperatorIntentStatus? status)
    {
        using var fixture = new Fixture();
        AssertOpen(fixture.Tick());
        if (status is { } terminal)
        {
            var intent = await fixture.Submit(terminal == OperatorIntentStatus.Applied ? fixture.Target : fixture.Parent);
            var priorTick = fixture.Tick();
            Assert.Equal(terminal, (await fixture.Read(intent)).Status);
            if (terminal == OperatorIntentStatus.Applied) AssertHeld(priorTick, 2);
            else AssertOpen(priorTick);
        }

        // Keep unrelated inputs pending so a broad query cannot pass by servicing them first.
        var otherVerb = await fixture.Submit(fixture.Target, verb: OperatorIntentVerbs.LessonRecord);
        var otherScope = await fixture.Submit(fixture.Target, scope: GoalId.New().Value);
        var priorSoloLaunches = fixture.SoloLaunches;
        var priorGroupedLaunches = fixture.GroupedLaunches;

        AssertOpen(fixture.Tick(serviceIntents: false));
        Assert.Equal(OperatorIntentStatus.Pending, (await fixture.Read(otherVerb)).Status);
        Assert.Equal(OperatorIntentStatus.Pending, (await fixture.Read(otherScope)).Status);
        Assert.Equal(priorSoloLaunches + 1, fixture.SoloLaunches);
        Assert.Equal(priorGroupedLaunches + 1, fixture.GroupedLaunches);
    }

    private static void AssertHeld(TickResult result, int tick)
    {
        Assert.True(result.SoloSuppressed);
        Assert.False(result.GroupedAdmitted);
        Assert.True(result.DrainSuppressed);
        Assert.Equal($"ADMISSION tick={tick} {HoldMarker}", Assert.Single(result.ProgressLines));
    }

    private static void AssertOpen(TickResult result)
    {
        Assert.False(result.SoloSuppressed);
        Assert.True(result.GroupedAdmitted);
        Assert.False(result.DrainSuppressed);
        Assert.Empty(result.ProgressLines);
    }

    private static async Task AssertApplied(Fixture fixture, OperatorIntentRecord intent, TickResult tick)
    {
        Assert.EndsWith("result=applied", Assert.Single(tick.IntentLines));
        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.Read(intent)).Status);
        Assert.Equal(fixture.Target, fixture.Main());
    }

    private sealed record TickResult(bool SoloSuppressed, bool GroupedAdmitted, bool DrainSuppressed,
        List<string> ProgressLines, List<string> IntentLines);

    private sealed class Fixture : IDisposable
    {
        private readonly InProcessGitFixture git = new();
        private readonly SqliteOperatorIntentStore store;
        private readonly SqliteOperatorIntentStore reader;
        private readonly AcceptanceHolderLease lease;
        private readonly SpawnProcessIdentity generation;
        private readonly ConductorParallelAcceptanceAttemptCoordinator solo;
        private readonly ConductorGroupedGateAttemptCoordinator grouped;
        private readonly string soloRoot;
        private readonly string groupedRoot;
        private readonly string goalId;
        private readonly string secondGoalId;
        private int tick;

        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddDays(20000);
        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal OrchestratorWorkspace Workspace { get; }
        internal OperatorIntentCoordinator Coordinator { get; }
        internal string Parent { get; }
        internal string OriginalMain { get; }
        internal string Target { get; }
        internal int SoloLaunches { get; private set; }
        internal int GroupedLaunches { get; private set; }

        internal Fixture(bool withRuntimeLanding = false)
        {
            git.Git("switch", "-c", "main");
            Parent = git.Git("rev-parse", "HEAD^");
            if (withRuntimeLanding)
            {
                const string runtimePath = "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.cs";
                var sourceFile = Path.Combine(git.Repository, runtimePath);
                Directory.CreateDirectory(Path.GetDirectoryName(sourceFile)!);
                File.WriteAllText(sourceFile, "// Previously landed runtime change.");
                git.Git("add", runtimePath);
                git.Git("commit", "-m", "Integrate goal/01234567");
            }
            OriginalMain = Main();
            git.Git("switch", "-c", "fix");
            File.WriteAllText(Path.Combine(git.Repository, "fix.txt"), "main fix\n");
            git.Git("add", "fix.txt");
            git.Git("commit", "-m", "Fix");
            Target = git.Git("rev-parse", "HEAD");
            git.Git("switch", "main");

            Workspace = OrchestratorWorkspace.ForDirectory(git.Repository) with { IntegrationBranch = "main" };
            soloRoot = Path.Combine(Workspace.OrchestratorDirectory, "acceptance-gate-attempts");
            groupedRoot = Path.Combine(Workspace.OrchestratorDirectory, "grouped-gate-attempts");
            generation = new(111, Now, "C:\\fake-dotnet.exe");
            lease = new(utcNow: () => Now, classify: _ => SpawnTrackedProcessStatus.LiveMatch);
            solo = new(soloRoot, "main", Workspace.ExecutionDirectory, utcNow: () => Now,
                isProcessAlive: _ => true, holderLease: lease, generationIdentity: generation);
            grouped = new(groupedRoot, generationId: generation.ProcessId, utcNow: () => Now,
                classifyHolder: _ => SpawnTrackedProcessStatus.LiveMatch, holderLease: lease, generationIdentity: generation);

            var persistedGoals = new AgentOrchestratorKernel();
            goalId = persistedGoals.CreateGoal("First member", [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]).Id.Value;
            secondGoalId = persistedGoals.CreateGoal("Second member", [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]).Id.Value;
            InfrastructureTestSupport.CreateMigratedStateRepository(Workspace.SqliteStatePath)
                .SaveAsync(persistedGoals).GetAwaiter().GetResult();
            store = SqliteOperatorIntentStore.ForDirectories(Workspace.OrchestratorDirectory, Workspace.LogDirectory);
            reader = new SqliteOperatorIntentStore(
                Path.Combine(Workspace.OrchestratorDirectory, SqliteOperatorIntentStore.DatabaseFileName),
                Workspace.LogDirectory, readOnly: true);
            Coordinator = OperatorIntentCoordinator.CreateDefault(Workspace);
        }

        internal Action ReserveSolo()
        {
            const string id = "solo-main-fix";
            var dir = Path.Combine(soloRoot, goalId);
            Directory.CreateDirectory(dir);
            var attempt = new ConductorParallelAcceptanceAttempt(id, goalId, goalId[..8], 0, Target, OriginalMain,
                Now, Now, 0, ConductorParallelAcceptanceAttemptOutcome.Running,
                Path.Combine(dir, id + ".out"), Path.Combine(dir, id + ".err"), Path.Combine(dir, id + ".exit"),
                Path.Combine(dir, id + ".heartbeat"), Path.Combine(dir, id + ".result"), Path.Combine(dir, id + ".attempt.json"))
            { HolderContractVersion = 1 };
            File.WriteAllText(attempt.MetadataPath, JsonSerializer.Serialize(attempt, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            lease.Reserve(AcceptanceHolderBinding.For(attempt), generation);
            Assert.Single(solo.GetCapacityReservingAttempts([goalId]));
            return () =>
            {
                lease.CancelUnstartedLaunch(AcceptanceHolderBinding.For(attempt), generation);
                Assert.Empty(solo.GetCapacityReservingAttempts([goalId]));
            };
        }

        internal Action ReserveTrain()
        {
            const string id = "train-main-fix";
            var dir = Path.Combine(groupedRoot, id);
            Directory.CreateDirectory(dir);
            var members = new[] { goalId, secondGoalId }.Select(memberGoalId =>
                new ConductorGroupedGateMember(memberGoalId, Target, Target, [], [], ChangeRiskTier.Behavior)).ToArray();
            var attempt = new ConductorGroupedGateAttempt(id, "train", members, OriginalMain, Target,
                "manifest", "train-identity", Now, 0, generation.ProcessId, Path.Combine(dir, id + ".attempt.json"),
                Path.Combine(dir, "result"), Path.Combine(dir, "exit"), Path.Combine(dir, "out"), Path.Combine(dir, "err"),
                git.Repository, "{}") { HolderContractVersion = 1 };
            ConductorGroupedGateAttemptCoordinator.Save(attempt);
            lease.Reserve(AcceptanceHolderBinding.For(attempt), generation);
            Assert.True(grouped.ReservesCapacity(attempt));
            return () =>
            {
                File.WriteAllText(attempt.ResultPath, "{\"Status\":\"completed\"}");
                File.WriteAllText(attempt.ExitCodePath, "0");
                Assert.False(grouped.ReservesCapacity(attempt));
            };
        }

        internal TickResult Tick(bool serviceIntents = true)
        {
            tick++;
            var progress = new List<string>();
            var (hold, intentLines) = MainFixAdmissionHold.ServiceTick(reader, Now, tick,
                serviceIntents ? () => Coordinator.ExecuteWorkspacePending(Kernel).ToList() : null,
                progress.Add);
            var admission = new ConductorAcceptanceAdmissionHold(Workspace.OrchestratorDirectory, () => Now,
                progress.Add, () => 0, tick, hold);
            var soloSuppressed = admission.Suppress(false, false);
            var groupedAdmitted = PairTrainAdmission.CanAdmitTrain(true, admission.Suppress(false, false), true);
            if (!soloSuppressed) SoloLaunches++;
            if (groupedAdmitted) GroupedLaunches++;
            return new(soloSuppressed, groupedAdmitted, admission.SuppressDrainAdmission(false, true), progress, intentLines);
        }

        internal string DivergentTarget()
        {
            git.Git("switch", "-c", "divergent", Parent);
            git.Git("commit", "--allow-empty", "-m", "Divergent fix");
            var target = git.Git("rev-parse", "HEAD");
            git.Git("switch", "main");
            return target;
        }

        internal string DivergentMergeTarget()
        {
            var side = DivergentTarget();
            var tree = git.Git("rev-parse", $"{Parent}^{{tree}}");
            var target = git.Git("commit-tree", tree, "-p", Parent, "-p", side, "-m", "Divergent merge fix");
            Assert.Equal($"{target} {Parent} {side}", git.Git("rev-list", "--parents", "-n", "1", target));
            Assert.Equal(Parent, git.Git("merge-base", OriginalMain, target));
            return target;
        }

        internal string LandOnMain(string path)
        {
            File.WriteAllText(Path.Combine(git.Repository, path), "intervening landing\n");
            git.Git("add", path);
            git.Git("commit", "-m", "Intervening landing");
            return Main();
        }

        internal string ParentOf(string commit) => git.Git("rev-parse", $"{commit}^");

        internal string Main() => git.Git("rev-parse", "refs/heads/main");

        internal Task<OperatorIntentRecord> Submit(string commit, string verb = OperatorIntentVerbs.MainFix,
            string scope = OperatorIntentScopes.Workspace)
        {
            var id = Guid.NewGuid().ToString("N");
            return store.EnqueueAsync(new(id, id, verb, scope, null,
                JsonSerializer.Serialize(new MainFixOperatorIntentPayload(commit, "operator note"), OperatorIntentJson.Options),
                [], "operator", "cli", "test", Now));
        }

        internal async Task<OperatorIntentRecord> Read(OperatorIntentRecord intent) =>
            Assert.IsType<OperatorIntentRecord>(await store.GetAsync(intent.Id));

        public void Dispose() => git.Dispose();
    }
}
