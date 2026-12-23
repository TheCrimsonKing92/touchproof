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
    [InlineData(0)]
    [InlineData(33_000)]
    public async Task Tick_TargetDivergedByCleanLanding_ReplaysOntoMainWithoutResubmission(int paddingLength)
    {
        var padding = new string('x', paddingLength);
        var message = $"Fix\n\nKeep the fix message body. {padding}café\n\nTested-by: Fixture\n";
        using var fixture = new Fixture(message);
        Assert.Equal(message, fixture.ReadCommitMessage(fixture.Target));
        var intent = await fixture.Submit(fixture.Target);
        var intervening = fixture.LandOnMain("intervening.txt", "intervening landing\n");

        var lines = fixture.Tick(out var deferred);

        Assert.False(deferred);
        Assert.EndsWith("result=applied", Assert.Single(lines));
        var persisted = await fixture.Read(intent);
        Assert.Equal(OperatorIntentStatus.Applied, persisted.Status);
        var replayed = fixture.Main();
        Assert.NotEqual(fixture.Target, replayed);
        Assert.Equal($"{replayed} {intervening}", fixture.Git("rev-list", "--parents", "-n", "1", replayed));
        Assert.Equal("main fix", fixture.Git("show", $"{replayed}:fix.txt"));
        Assert.Equal("intervening landing", fixture.Git("show", $"{replayed}:intervening.txt"));
        Assert.Equal(message, fixture.ReadCommitMessage(replayed));
        Assert.Contains($"submitted={fixture.Target}", persisted.Outcome);
        Assert.Contains($"replay-commit={replayed}", persisted.Outcome);
    }

    [Fact]
    public async Task Tick_TargetConflictsWithIntermediateLanding_RejectsWithConflictPathsAndLeavesMain()
    {
        using var fixture = new Fixture();
        var target = fixture.ConflictingTarget();
        var intent = await fixture.Submit(target);
        var intervening = fixture.LandOnMain("seed.txt", "intervening landing\n");

        var lines = fixture.Tick(out var deferred);

        Assert.False(deferred);
        Assert.EndsWith("result=rejected reason=main-fix-replay-conflict: seed.txt", Assert.Single(lines));
        var persisted = await fixture.Read(intent);
        Assert.Equal(OperatorIntentStatus.Rejected, persisted.Status);
        Assert.Equal("Rejected main-fix: main-fix-replay-conflict: seed.txt", persisted.Outcome);
        Assert.Equal(intervening, fixture.Main());
    }

    [Theory]
    [InlineData("divergent-merge", "main-fix-not-fast-forward", false)]
    [InlineData("behind", "main-fix-target-behind-main", false)]
    [InlineData("equal", "main-fix-target-already-main", false)]
    [InlineData("missing", "main-fix-target-unresolvable", false)]
    [InlineData("divergent-merge", "main-fix-not-fast-forward", true)]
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
            "divergent-merge" => fixture.DivergentMergeTarget(),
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_LiveFocusedEvidence_StopsAttemptAndAdvancesMain(bool overdue)
    {
        using var fixture = new Fixture();
        var attempt = fixture.ReserveFocused(overdue: overdue);
        AssertFocusedStillRunning(fixture, attempt);
        var intent = await fixture.Submit(fixture.Target);

        fixture.Apply(intent, out var summary);

        Assert.Equal(fixture.Target, fixture.Main());
        var stopped = Fixture.ReadSolo(attempt);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Cancelled, stopped.Outcome);
        Assert.NotNull(stopped.ReconciledAt);
        Assert.Equal($"operator-cancelled intent={intent.Id}", stopped.Detail);
        Assert.Equal("Cancelled", fixture.Lease.Read(AcceptanceHolderBinding.For(attempt)).Phase);
        Assert.Empty(fixture.Focused.GetCapacityReservingAttempts([attempt.GoalId]));
        Assert.EndsWith($" stopped-focused-evidence={attempt.AttemptId}", summary);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_PendingDeadlineCancellation_PublishesOverdueOutcome(bool deferWhileWriterBusy)
    {
        using var fixture = new Fixture { FocusedWriterAvailable = false };
        var attempt = fixture.ReserveFocused(overdue: true);
        AssertFocusedStillRunning(fixture, attempt);

        Assert.Equal(attempt.AttemptId, Assert.Single(fixture.Focused.GetCapacityReservingAttempts([attempt.GoalId])).AttemptId);
        var lease = fixture.Lease.Read(AcceptanceHolderBinding.For(attempt));
        Assert.Equal("Cancelled", lease.Phase);
        Assert.StartsWith(FocusedEvidenceAttemptDeadline.OverdueDetailPrefix + ":", lease.Receipts.Last().Reason);
        Assert.Equal(1, fixture.CancelRequests);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, Fixture.ReadSolo(attempt).Outcome);
        Assert.False(File.Exists(attempt.ExitCodePath));
        var intent = await fixture.Submit(fixture.Target);

        if (deferWhileWriterBusy)
        {
            var deferred = Assert.Throws<GoalCreationIntentDeferredException>(() => fixture.Apply(intent, out _));
            Assert.Equal($"main-fix-waiting focused-evidence-deadline-settlement attempt={attempt.AttemptId}", deferred.Message);
            Assert.Equal(fixture.OriginalMain, fixture.Main());
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, Fixture.ReadSolo(attempt).Outcome);
            Assert.False(File.Exists(attempt.ExitCodePath));
        }

        fixture.FocusedWriterAvailable = true;
        fixture.Apply(intent, out var summary);

        Assert.Equal(fixture.Target, fixture.Main());
        var published = Fixture.ReadSolo(attempt);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Cancelled, published.Outcome);
        Assert.Equal(1, PreTesterOverdueAttemptCount.Count([published]));
        Assert.Equal("1", File.ReadAllText(attempt.ExitCodePath));
        Assert.Equal(1, fixture.CancelRequests);
        Assert.DoesNotContain("stopped-focused-evidence=", summary);
    }

    [Fact]
    public async Task Apply_MultipleFocusedAttempts_StopsAllAndReportsIdsInOrdinalOrder()
    {
        using var fixture = new Fixture();
        var last = fixture.ReserveFocused("focused-a");
        var first = fixture.ReserveFocused("focused-Z");
        Assert.Equal(2, fixture.Focused.GetCapacityReservingAttempts([first.GoalId]).Count);
        var intent = await fixture.Submit(fixture.Target);

        fixture.Apply(intent, out var summary);

        Assert.Equal(fixture.Target, fixture.Main());
        Assert.Equal(2, fixture.CancelRequests);
        Assert.Empty(fixture.Focused.GetCapacityReservingAttempts([first.GoalId]));
        Assert.EndsWith($" stopped-focused-evidence={first.AttemptId},{last.AttemptId}", summary);
    }

    [Fact]
    public async Task Apply_LiveGate_DefersWithoutCancelling()
    {
        using var fixture = new Fixture();
        var gate = fixture.ReserveSolo();
        Assert.Equal(gate.AttemptId, Assert.Single(fixture.Solo.GetCapacityReservingAttempts([gate.GoalId])).AttemptId);
        var before = File.ReadAllBytes(gate.MetadataPath);
        var intent = await fixture.Submit(fixture.Target);

        var deferred = Assert.Throws<GoalCreationIntentDeferredException>(() => fixture.Apply(intent, out _));

        Assert.Equal($"main-fix-waiting live-attempts={gate.AttemptId}", deferred.Message);
        Assert.Equal(fixture.OriginalMain, fixture.Main());
        Assert.Equal(before, File.ReadAllBytes(gate.MetadataPath));
        Assert.Equal("Reserved", fixture.Lease.Read(AcceptanceHolderBinding.For(gate)).Phase);
        Assert.Equal(0, fixture.CancelRequests);

        fixture.Lease.CancelUnstartedLaunch(AcceptanceHolderBinding.For(gate), fixture.Generation);
        Assert.Empty(fixture.Solo.GetCapacityReservingAttempts([gate.GoalId]));
        AssertRetryStopsFocusedEvidence(fixture, intent);
    }

    [Fact]
    public async Task Apply_LiveGroupedTrain_DefersWithoutCancelling()
    {
        using var fixture = new Fixture();
        var train = fixture.ReserveTrain();
        Assert.True(fixture.Grouped.ReservesCapacity(train));
        var before = File.ReadAllBytes(train.MetadataPath);
        var intent = await fixture.Submit(fixture.Target);

        var deferred = Assert.Throws<GoalCreationIntentDeferredException>(() => fixture.Apply(intent, out _));

        Assert.Equal($"main-fix-waiting live-attempts={train.AttemptId}", deferred.Message);
        Assert.Equal(fixture.OriginalMain, fixture.Main());
        Assert.Equal(before, File.ReadAllBytes(train.MetadataPath));
        Assert.Equal("Reserved", fixture.Lease.Read(AcceptanceHolderBinding.For(train)).Phase);
        Assert.True(fixture.Grouped.ReservesCapacity(train));
        Assert.Equal(0, fixture.CancelRequests);

        File.WriteAllText(train.ResultPath, "{\"Status\":\"completed\"}");
        File.WriteAllText(train.ExitCodePath, "0");
        Assert.False(fixture.Grouped.ReservesCapacity(train));
        AssertRetryStopsFocusedEvidence(fixture, intent);
    }

    [Theory]
    [InlineData(false, false, "Unproven", 1)]
    [InlineData(false, true, "Unproven", 1)]
    [InlineData(true, false, "NotCancellable", 0)]
    public async Task Apply_UnsuccessfulFocusedStop_DefersWithAttemptAndStatus(
        bool inProcess, bool overdue, string status, int cancelRequests)
    {
        using var fixture = new Fixture { CancelSettles = false };
        var attempt = fixture.ReserveFocused(inProcess: inProcess, overdue: overdue);
        AssertFocusedStillRunning(fixture, attempt);
        var intent = await fixture.Submit(fixture.Target);

        var deferred = Assert.Throws<GoalCreationIntentDeferredException>(() => fixture.Apply(intent, out _));

        Assert.Equal($"main-fix-waiting focused-evidence-stop attempt={attempt.AttemptId} status={status}", deferred.Message);
        Assert.Equal(fixture.OriginalMain, fixture.Main());
        Assert.Equal(cancelRequests, fixture.CancelRequests);
        AssertFocusedStillRunning(fixture, attempt);
    }

    [Fact]
    public async Task Apply_FocusedStopFailsAfterSuccess_KeepsEarlierStopAndDefers()
    {
        using var fixture = new Fixture();
        var remaining = fixture.ReserveFocused("focused-z");
        var blocked = fixture.ReserveFocused("focused-m", inProcess: true);
        var stopped = fixture.ReserveFocused("focused-a");
        Assert.Equal(3, fixture.Focused.GetCapacityReservingAttempts([stopped.GoalId]).Count);
        var intent = await fixture.Submit(fixture.Target);

        var deferred = Assert.Throws<GoalCreationIntentDeferredException>(() => fixture.Apply(intent, out _));

        Assert.Equal($"main-fix-waiting focused-evidence-stop attempt={blocked.AttemptId} status=NotCancellable", deferred.Message);
        Assert.Equal(fixture.OriginalMain, fixture.Main());
        Assert.Equal(1, fixture.CancelRequests);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Cancelled, Fixture.ReadSolo(stopped).Outcome);
        Assert.DoesNotContain(fixture.Focused.GetCapacityReservingAttempts([stopped.GoalId]),
            attempt => attempt.AttemptId == stopped.AttemptId);
        AssertFocusedStillRunning(fixture, blocked);
        AssertFocusedStillRunning(fixture, remaining);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Apply_LiveBlockerAndFocusedEvidence_DefersBeforeStoppingFocusedEvidence(bool grouped, bool overdue)
    {
        using var fixture = new Fixture();
        var blockerId = grouped ? fixture.ReserveTrain().AttemptId : fixture.ReserveSolo().AttemptId;
        var focused = fixture.ReserveFocused(overdue: overdue);
        AssertFocusedStillRunning(fixture, focused);
        var intent = await fixture.Submit(fixture.Target);

        var deferred = Assert.Throws<GoalCreationIntentDeferredException>(() => fixture.Apply(intent, out _));

        Assert.Equal($"main-fix-waiting live-attempts={blockerId}", deferred.Message);
        Assert.Equal(fixture.OriginalMain, fixture.Main());
        Assert.Equal(0, fixture.CancelRequests);
        AssertFocusedStillRunning(fixture, focused);
    }

    private static void AssertRetryStopsFocusedEvidence(Fixture fixture, OperatorIntentRecord intent)
    {
        var attempt = fixture.ReserveFocused(overdue: true);
        AssertFocusedStillRunning(fixture, attempt);

        fixture.Apply(intent, out var summary);

        Assert.Equal(fixture.Target, fixture.Main());
        Assert.Equal(1, fixture.CancelRequests);
        Assert.EndsWith($" stopped-focused-evidence={attempt.AttemptId}", summary);
    }

    private static void AssertFocusedStillRunning(Fixture fixture, ConductorParallelAcceptanceAttempt attempt)
    {
        var current = Fixture.ReadSolo(attempt);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, current.Outcome);
        Assert.Null(current.ReconciledAt);
        Assert.False(File.Exists(attempt.ExitCodePath));
        Assert.Equal("Claimed", fixture.Lease.Read(AcceptanceHolderBinding.For(attempt)).Phase);
        Assert.True(fixture.Focused.ReservesCapacityReadOnly(current));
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

    private sealed class EmptyDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(20000);
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private static readonly SpawnProcessIdentity FocusedHolder = new(222, Now, "C:\\fake-dotnet.exe");
        private readonly InProcessGitFixture git = new();
        private readonly SqliteOperatorIntentStore store;
        private readonly OperatorIntentCoordinator coordinator;
        private readonly MainFixIntentHandler handler;
        private readonly AgentOrchestratorKernel tickKernel = new();
        private readonly string soloRoot;
        private readonly string focusedRoot;
        private readonly string groupedRoot;
        private readonly string goalId;
        private readonly string secondGoalId;

        internal SpawnProcessIdentity Generation { get; } = new(111, Now, "C:\\fake-dotnet.exe");
        internal AcceptanceHolderLease Lease { get; }
        internal ConductorParallelAcceptanceAttemptCoordinator Solo { get; }
        internal ConductorParallelAcceptanceAttemptCoordinator Focused { get; }
        internal ConductorGroupedGateAttemptCoordinator Grouped { get; }
        internal bool CancelSettles { get; init; } = true;
        internal bool FocusedWriterAvailable { get; set; } = true;
        internal int CancelRequests { get; private set; }
        internal string Parent { get; }
        internal string OriginalMain { get; }
        internal string Target { get; }

        internal Fixture(string targetMessage = "Fix\n\nKeep the fix message body.\n\nTested-by: Fixture\n")
        {
            Git("switch", "-c", "main");
            Parent = Git("rev-parse", "HEAD^");
            OriginalMain = Main();
            Git("switch", "-c", "fix");
            File.WriteAllText(Path.Combine(git.Repository, "fix.txt"), "main fix\n");
            Git("add", "fix.txt");
            var messagePath = Path.Combine(git.Repository, ".git", "fix-message");
            File.WriteAllText(messagePath, targetMessage);
            Git("-c", "i18n.commitEncoding=UTF-8", "commit", "--cleanup=verbatim", "-F", messagePath);
            Target = Git("rev-parse", "HEAD");
            Git("switch", "main");

            var workspace = OrchestratorWorkspace.ForDirectory(git.Repository) with { IntegrationBranch = "main" };
            soloRoot = Path.Combine(workspace.OrchestratorDirectory, "acceptance-gate-attempts");
            focusedRoot = Path.Combine(workspace.OrchestratorDirectory, "pre-review-evidence-attempts");
            groupedRoot = Path.Combine(workspace.OrchestratorDirectory, "grouped-gate-attempts");
            var settledJobs = new HashSet<string>(StringComparer.Ordinal);
            Lease = new(utcNow: () => Now, classify: _ => SpawnTrackedProcessStatus.LiveMatch,
                job: (job, _, _, cancel) =>
                {
                    if (cancel)
                    {
                        CancelRequests++;
                        if (CancelSettles) settledJobs.Add(job);
                    }
                    var settled = settledJobs.Contains(job);
                    return new(!settled, settled, "fake-job");
                }, attach: _ => new EmptyDisposable(), stopUnclaimed: _ => false);
            Solo = new(soloRoot, "main", workspace.ExecutionDirectory, utcNow: () => Now,
                isProcessAlive: _ => true, holderLease: Lease, generationIdentity: Generation);
            Focused = new(focusedRoot, "main", workspace.ExecutionDirectory, utcNow: () => Now,
                isProcessAlive: _ => true, holderLease: Lease, generationIdentity: Generation,
                tryAcquireAttemptWriterLease: (_, _) => FocusedWriterAvailable ? new EmptyDisposable() : null);
            Grouped = new(groupedRoot, generationId: Generation.ProcessId, utcNow: () => Now,
                classifyHolder: _ => SpawnTrackedProcessStatus.LiveMatch, holderLease: Lease, generationIdentity: Generation);
            handler = new([Solo, Focused], Grouped, workspace);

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
            File.WriteAllText(attempt.MetadataPath, JsonSerializer.Serialize(attempt, Json));
            Lease.Reserve(AcceptanceHolderBinding.For(attempt), Generation);
            return attempt;
        }

        internal ConductorParallelAcceptanceAttempt ReserveFocused(
            string id = "focused-main-fix", bool inProcess = false, bool overdue = false)
        {
            var dir = Path.Combine(focusedRoot, goalId);
            Directory.CreateDirectory(dir);
            var startedAt = overdue ? Now.AddMinutes(-1) : Now;
            var attempt = new ConductorParallelAcceptanceAttempt(id, goalId, goalId[..8], 0, Target, OriginalMain,
                startedAt, Now, FocusedHolder.ProcessId, ConductorParallelAcceptanceAttemptOutcome.Running,
                Path.Combine(dir, id + ".out"), Path.Combine(dir, id + ".err"), Path.Combine(dir, id + ".exit"),
                Path.Combine(dir, id + ".heartbeat"), Path.Combine(dir, id + ".result"), Path.Combine(dir, id + ".attempt.json"),
                ExecutionProtocol: inProcess ? "in-process" : "out-of-process")
            {
                Kind = ConductorParallelAcceptanceAttemptCoordinator.PreReviewEvidenceDispatchKind,
                HolderContractVersion = 1,
                OwnerProcessStartedAt = FocusedHolder.StartedAt,
                OwnerExecutablePath = FocusedHolder.ImagePath,
                FocusedEvidenceDeadlineCheckTimeoutSeconds = 5,
                FocusedEvidenceDeadlineGraceSeconds = 5,
                FocusedEvidenceDeadlineCleanupMarginSeconds = 5
            };
            Assert.Equal(overdue, FocusedEvidenceAttemptDeadline.IsOverdue(attempt, Now, out _, out _));
            File.WriteAllText(attempt.MetadataPath, JsonSerializer.Serialize(attempt, Json));
            var binding = AcceptanceHolderBinding.For(attempt);
            Lease.Reserve(binding, Generation);
            using var claim = Lease.Claim(binding, FocusedHolder);
            return attempt;
        }

        internal static ConductorParallelAcceptanceAttempt ReadSolo(ConductorParallelAcceptanceAttempt attempt) =>
            JsonSerializer.Deserialize<ConductorParallelAcceptanceAttempt>(File.ReadAllText(attempt.MetadataPath), Json)!;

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

        internal string DivergentMergeTarget()
        {
            var tree = Git("rev-parse", $"{Parent}^{{tree}}");
            var side = Git("commit-tree", tree, "-p", Parent, "-m", "Divergent fix");
            var target = Git("commit-tree", tree, "-p", Parent, "-p", side, "-m", "Divergent merge fix");
            Assert.Equal($"{target} {Parent} {side}", Git("rev-list", "--parents", "-n", "1", target));
            Assert.Equal(Parent, Git("merge-base", OriginalMain, target));
            return target;
        }

        internal string ConflictingTarget()
        {
            Git("switch", "-c", "conflicting-fix", OriginalMain);
            var target = CommitFile("seed.txt", "change from fix\n", "Conflicting fix");
            Git("switch", "main");
            return target;
        }

        internal string LandOnMain(string path, string content) => CommitFile(path, content, "Intervening landing");

        private string CommitFile(string path, string content, string message)
        {
            File.WriteAllText(Path.Combine(git.Repository, path), content);
            Git("add", path);
            Git("commit", "-m", message);
            return Git("rev-parse", "HEAD");
        }

        internal string Main() => Git("rev-parse", "refs/heads/main");
        internal void AdvanceMainToTarget() => Git("merge", "--ff-only", Target);
        internal string Git(params string[] args) => git.Git(args);

        internal string ReadCommitMessage(string commit)
        {
            var result = GitCli.RunWithRawUtf8Output(git.Repository, "log", "-1", "--no-show-signature",
                "--encoding=UTF-8", "--format=format:%B", commit);
            Assert.True(result.ProcessStarted && !result.DrainTimedOut && result.Succeeded, result.Error);
            return result.Output;
        }

        internal IReadOnlyList<string> Tick(out bool deferred) => coordinator.ExecuteWorkspacePending(tickKernel, out deferred);

        internal void Apply(OperatorIntentRecord intent, out string summary) => handler.Apply(tickKernel, intent, out summary);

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
