using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class MainFixIntentHandlerTests
{
    [Fact]
    public async Task Tick_LiveSoloAttempt_DefersUntilSettledThenFastForwards()
    {
        using var fixture = new Fixture();
        var attempt = fixture.ReserveSolo();
        Assert.Single(fixture.Solo.GetCapacityReservingAttempts([attempt.GoalId]));
        var intent = await fixture.Submit(fixture.Target);

        await AssertDeferred(fixture, intent, attempt.AttemptId);

        fixture.Lease.CancelUnstartedLaunch(AcceptanceHolderBinding.For(attempt), fixture.Generation);
        Assert.Empty(fixture.Solo.GetCapacityReservingAttempts([attempt.GoalId]));
        await AssertApplied(fixture, intent);
    }

    [Fact]
    public async Task Tick_LiveGroupedTrainAttempt_DefersUntilSettledThenFastForwards()
    {
        using var fixture = new Fixture();
        var attempt = fixture.ReserveTrain();
        Assert.True(fixture.Grouped.ReservesCapacity(attempt));
        var intent = await fixture.Submit(fixture.Target);

        await AssertDeferred(fixture, intent, attempt.AttemptId);

        File.WriteAllText(attempt.ResultPath, "{\"Status\":\"completed\"}");
        File.WriteAllText(attempt.ExitCodePath, "0");
        Assert.False(fixture.Grouped.ReservesCapacity(attempt));
        await AssertApplied(fixture, intent);
    }

    [Fact]
    public async Task Tick_DeferredTargetAlreadyOnMain_RejectsOnRetryWhileAttemptStillReservesCapacity()
    {
        using var fixture = new Fixture();
        var attempt = fixture.ReserveSolo();
        var intent = await fixture.Submit(fixture.Target);
        await AssertDeferred(fixture, intent, attempt.AttemptId);
        fixture.AdvanceMainToTarget();

        var lines = fixture.Tick(out var deferred);

        Assert.False(deferred);
        Assert.Contains("result=rejected reason=main-fix-target-already-main", Assert.Single(lines));
        Assert.Equal(OperatorIntentStatus.Rejected, (await fixture.Read(intent)).Status);
        Assert.Equal(fixture.Target, fixture.Main());
        Assert.Single(fixture.Solo.GetCapacityReservingAttempts([attempt.GoalId]));
    }

    [Theory]
    [InlineData("divergent", "main-fix-not-fast-forward", false)]
    [InlineData("behind", "main-fix-target-behind-main", false)]
    [InlineData("equal", "main-fix-target-already-main", false)]
    [InlineData("missing", "main-fix-target-unresolvable", false)]
    [InlineData("divergent", "main-fix-not-fast-forward", true)]
    public async Task Tick_NonFastForwardTarget_RejectsWithReasonAndLeavesMain(
        string targetKind, string expectedReason, bool reserveSolo)
    {
        using var fixture = new Fixture();
        if (reserveSolo)
        {
            var attempt = fixture.ReserveSolo();
            Assert.Single(fixture.Solo.GetCapacityReservingAttempts([attempt.GoalId]));
        }
        var commit = targetKind switch
        {
            "divergent" => fixture.DivergentTarget(),
            "behind" => fixture.Parent,
            "equal" => fixture.OriginalMain,
            _ => new string('1', 40)
        };
        var intent = await fixture.Submit(commit);

        var lines = fixture.Tick(out var deferred);

        Assert.False(deferred);
        Assert.Contains($"result=rejected reason={expectedReason}", Assert.Single(lines));
        var persisted = await fixture.Read(intent);
        Assert.Equal(OperatorIntentStatus.Rejected, persisted.Status);
        Assert.StartsWith($"Rejected main-fix: {expectedReason}", persisted.Outcome);
        Assert.Equal(fixture.OriginalMain, fixture.Main());
    }

    private static async Task AssertDeferred(Fixture fixture, OperatorIntentRecord intent, string blockingAttempt)
    {
        var lines = fixture.Tick(out var deferred);
        Assert.True(deferred);
        Assert.Contains($"result=deferred reason=main-fix-waiting live-attempts={blockingAttempt}", Assert.Single(lines));
        Assert.Equal(fixture.OriginalMain, fixture.Main());
        Assert.Contains((await fixture.Read(intent)).Status, new[] { OperatorIntentStatus.Pending, OperatorIntentStatus.Claimed });
    }

    private static async Task AssertApplied(Fixture fixture, OperatorIntentRecord intent)
    {
        var lines = fixture.Tick(out var deferred);
        Assert.False(deferred);
        Assert.EndsWith("result=applied", Assert.Single(lines));
        Assert.Equal(fixture.Target, fixture.Main());
        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.Read(intent)).Status);
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(20000);
        private readonly InProcessGitFixture git = new();
        private readonly SqliteOperatorIntentStore store;
        private readonly OperatorIntentCoordinator coordinator;
        private readonly AgentOrchestratorKernel tickKernel = new();
        private readonly string soloRoot;
        private readonly string groupedRoot;
        private readonly string goalId;
        private readonly string secondGoalId;

        internal SpawnProcessIdentity Generation { get; } = new(111, Now, "C:\\fake-dotnet.exe");
        internal AcceptanceHolderLease Lease { get; }
        internal ConductorParallelAcceptanceAttemptCoordinator Solo { get; }
        internal ConductorGroupedGateAttemptCoordinator Grouped { get; }
        internal string Parent { get; }
        internal string OriginalMain { get; }
        internal string Target { get; }

        internal Fixture()
        {
            Git("switch", "-c", "main");
            Parent = Git("rev-parse", "HEAD^");
            OriginalMain = Main();
            Git("switch", "-c", "fix");
            File.WriteAllText(Path.Combine(git.Repository, "fix.txt"), "main fix\n");
            Git("add", "fix.txt");
            Git("commit", "-m", "Fix");
            Target = Git("rev-parse", "HEAD");
            Git("switch", "main");

            var workspace = OrchestratorWorkspace.ForDirectory(git.Repository) with { IntegrationBranch = "main" };
            soloRoot = Path.Combine(workspace.OrchestratorDirectory, "acceptance-gate-attempts");
            groupedRoot = Path.Combine(workspace.OrchestratorDirectory, "grouped-gate-attempts");
            Lease = new(utcNow: () => Now, classify: _ => SpawnTrackedProcessStatus.LiveMatch);
            Solo = new(soloRoot, "main", workspace.ExecutionDirectory, utcNow: () => Now,
                isProcessAlive: _ => true, holderLease: Lease, generationIdentity: Generation);
            Grouped = new(groupedRoot, generationId: Generation.ProcessId, utcNow: () => Now,
                classifyHolder: _ => SpawnTrackedProcessStatus.LiveMatch, holderLease: Lease, generationIdentity: Generation);

            // These goals are persisted outside the tick's selection.
            var allGoals = new AgentOrchestratorKernel();
            goalId = allGoals.CreateGoal("First member", [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]).Id.Value;
            secondGoalId = allGoals.CreateGoal("Second member", [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]).Id.Value;
            InfrastructureTestSupport.CreateMigratedStateRepository(workspace.SqliteStatePath)
                .SaveAsync(allGoals).GetAwaiter().GetResult();
            store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
            coordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        }

        internal ConductorParallelAcceptanceAttempt ReserveSolo()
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
            Lease.Reserve(AcceptanceHolderBinding.For(attempt), Generation);
            return attempt;
        }

        internal ConductorGroupedGateAttempt ReserveTrain()
        {
            const string id = "train-main-fix";
            var dir = Path.Combine(groupedRoot, id);
            Directory.CreateDirectory(dir);
            var members = new[] { goalId, secondGoalId }.Select(memberGoalId =>
                new ConductorGroupedGateMember(memberGoalId, Target, Target, [], [], ChangeRiskTier.Behavior)).ToArray();
            var attempt = new ConductorGroupedGateAttempt(id, "train", members, OriginalMain, Target,
                "manifest", "train-identity", Now, 0, Generation.ProcessId, Path.Combine(dir, id + ".attempt.json"),
                Path.Combine(dir, "result"), Path.Combine(dir, "exit"), Path.Combine(dir, "out"), Path.Combine(dir, "err"),
                git.Repository, "{}") { HolderContractVersion = 1 };
            ConductorGroupedGateAttemptCoordinator.Save(attempt);
            Lease.Reserve(AcceptanceHolderBinding.For(attempt), Generation);
            return attempt;
        }

        internal string DivergentTarget()
        {
            Git("switch", "-c", "divergent", Parent);
            Git("commit", "--allow-empty", "-m", "Divergent fix");
            var target = Git("rev-parse", "HEAD");
            Git("switch", "main");
            return target;
        }

        internal string Main() => Git("rev-parse", "refs/heads/main");
        internal void AdvanceMainToTarget() => Git("merge", "--ff-only", Target);
        private string Git(params string[] args) => git.Git(args);
        internal IReadOnlyList<string> Tick(out bool deferred) => coordinator.ExecuteWorkspacePending(tickKernel, out deferred);

        internal Task<OperatorIntentRecord> Submit(string commit)
        {
            var id = Guid.NewGuid().ToString("N");
            return store.EnqueueAsync(new(id, id, OperatorIntentVerbs.MainFix, OperatorIntentScopes.Workspace, null,
                JsonSerializer.Serialize(new MainFixOperatorIntentPayload(commit, "operator note"), OperatorIntentJson.Options),
                [], "operator", "cli", "test", Now));
        }

        internal async Task<OperatorIntentRecord> Read(OperatorIntentRecord intent) =>
            Assert.IsType<OperatorIntentRecord>(await store.GetAsync(intent.Id));

        public void Dispose() => git.Dispose();
    }
}
