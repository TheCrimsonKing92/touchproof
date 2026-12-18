using System.Reflection;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

// Parallel-safe: pure phrase mapping, instance-owned snapshots and a fixed clock; no GUI driver or I/O.
public sealed class OwnerConsoleHoldPhraseTests
{
    [Theory]
    [InlineData(ConductorHoldOwner.AcceptanceQueue, "waiting for gate")]
    [InlineData(ConductorHoldOwner.BackgroundAttempt, "focused tests running")]
    [InlineData(ConductorHoldOwner.WorkerCapacity, "waiting for a free worker")]
    [InlineData(ConductorHoldOwner.BuildCapacity, "waiting for build capacity")]
    [InlineData(ConductorHoldOwner.DurableOutbox, "waiting for spec refinement")]
    public void OwnersUsePlainPhrases(ConductorHoldOwner owner, string expected)
    {
        Assert.Equal(expected, OwnerConsoleHoldPhrase.ForOwner(owner));
        Assert.Equal(expected, OwnerConsoleHoldPhrase.For("untyped/" + owner));
    }

    [Theory]
    [InlineData("criterion-evidence-hold", "waiting for criterion evidence")]
    [InlineData("acceptance-apparatus-hold", "gate apparatus problem: operator retry needed")]
    [InlineData("environmental-apparatus-hold", "gate apparatus problem: operator retry needed")]
    [InlineData("evidence-mutation-lease-hold", "waiting for another evidence run")]
    [InlineData("replacement-evidence-mutation-lease", "waiting for another evidence run")]
    [InlineData("acceptance-width-admission", "waiting for a gate slot")]
    [InlineData("gate-start-infrastructure-deferred", "gate start deferred")]
    [InlineData("gate-start-build-slots-busy", "waiting for a build slot")]
    [InlineData("gate-start-build-lock-blocked", "waiting for the build lock")]
    [InlineData("attempt-running-in-background", "focused tests running")]
    public void TypedKindsUseTheirSpecificPhrase(string kind, string expected)
    {
        Assert.Equal(expected, OwnerConsoleHoldPhrase.For(kind));
        Assert.Equal(expected, OwnerConsoleHoldPhrase.For("verified-admission/" + kind, 3));
    }

    [Fact]
    public void EveryOwnerAndRecordedKindHasNoPascalCaseWord()
    {
        var owners = Enum.GetValues<ConductorHoldOwner>().Where(owner => owner != ConductorHoldOwner.None).ToArray();
        Assert.NotEmpty(owners);
        foreach (var owner in owners)
        {
            AssertPlain(OwnerConsoleHoldPhrase.ForOwner(owner));
            AssertPlain(OwnerConsoleHoldPhrase.For("untyped/" + owner));
        }

        var actions = ConductorLandingBlockerRecorder.NextActions;
        Assert.NotEmpty(actions);
        foreach (var kind in actions.Keys) AssertPlain(OwnerConsoleHoldPhrase.For("verified-admission/" + kind));
    }

    [Theory]
    [InlineData(1, "1st")]
    [InlineData(2, "2nd")]
    [InlineData(3, "3rd")]
    [InlineData(11, "11th")]
    [InlineData(12, "12th")]
    [InlineData(13, "13th")]
    [InlineData(21, "21st")]
    [InlineData(22, "22nd")]
    [InlineData(23, "23rd")]
    public void QueuePositionIsUsedOnlyForAcceptanceQueue(int position, string ordinal)
    {
        Assert.Equal($"waiting for gate ({ordinal} in queue)",
            OwnerConsoleHoldPhrase.For("untyped/AcceptanceQueue", position));
        Assert.Equal("focused tests running", OwnerConsoleHoldPhrase.For("untyped/BackgroundAttempt", position));
    }

    [Theory]
    [InlineData("stage/some-new-hold", "some new hold")]
    [InlineData("some-new-hold", "some new hold")]
    [InlineData("stage/outer/some-new-hold", "some new hold")]
    [InlineData("untyped/UnknownOwner", "unknown owner")]
    public void UnknownKindsUsePlainDiscriminator(string kind, string expected) =>
        Assert.Equal(expected, OwnerConsoleHoldPhrase.For(kind));

    [Fact]
    public async Task BoardCombinesQueuePositionAndAge()
    {
        var now = new DateTimeOffset(2026, 10, 28, 16, 0, 0, TimeSpan.Zero);
        var clock = new OwnerConsoleTestClock { Now = now };
        var harness = new OwnerConsoleHarness(clock);
        for (var index = 1; index <= 3; index++)
            harness.AddGoal($"{index}1111111-queued", "Verify the feature", AgentRole.Developer);
        var snapshot = harness.Kernel.ExportSnapshot();
        harness.Kernel.ReplaceWithSnapshot(snapshot with
        {
            Goals = snapshot.Goals.Select(goal => goal with
            {
                Status = GoalStatus.Verified,
                Tasks = goal.Tasks.Select(task => task with { Status = WorkTaskStatus.Completed }).ToArray(),
                Timeline = [new(goal.Id, null, ProgressKind.GoalPolicyDecision, "entered Verified", now.AddHours(-2))],
                LandingBlocker = new("untyped/AcceptanceQueue", "queue", "queue", now.AddMinutes(-108), "unmapped", "unmapped")
            }).ToArray()
        });
        var model = await new OwnerConsoleViewModelBuilder(harness.State, harness.Questions, harness.Liveness,
            new Epics(), clock, gateProgress: _ => OwnerConsoleGateProgress.Idle()).BuildBoardAsync();

        Assert.Equal(3, model.Board.Length);
        var row = Assert.Single(model.Board, row => row.GoalId == "31111111-queued");
        Assert.Equal(OwnerConsoleAttention.WaitingForGate, row.SortKey.Rank);
        Assert.Equal("waiting for gate (3rd in queue), 1h48m", row.Stage);
        Assert.Equal(row.Stage, row.StageWithoutQuestion);
    }

    [Fact]
    public async Task BoardNamesDependencyAndItsOwnBoardStatus()
    {
        const string dependent = "11111111000000000000000000000000";
        const string dependency = "22222222000000000000000000000001";
        const string samePrefix = "22222222000000000000000000000002";
        var model = await HeldBoard([
            (dependent, $"dependency:{dependency}/dependency-wait", "waiting on dependency 22222222"),
            (dependency, "untyped/AcceptanceQueue", "gate queue"),
            (samePrefix, "untyped/WorkerCapacity", "worker queue")], passedGoal: dependent);

        var dependencyRow = Assert.Single(model.Board, row => row.GoalId == dependency);
        Assert.Equal("waiting for gate (2nd in queue), 12m", dependencyRow.Stage);
        var dependentRow = Assert.Single(model.Board, row => row.GoalId == dependent);
        Assert.Equal($"waiting on 22222222 ({dependencyRow.Stage})", dependentRow.Stage);
        Assert.Equal(dependentRow.Stage, dependentRow.StageWithoutQuestion);
    }

    [Theory]
    [InlineData("untyped/None", "waiting on dependency 22222222", "waiting on dependency 22222222")]
    [InlineData("untyped/0", "holding for owner", "holding for owner")]
    [InlineData("landing/new-kind", "conductor detail\nsecond line", "conductor detail")]
    [InlineData("untyped/None", "  NoNe  ", "held")]
    [InlineData("untyped/UnknownOwner", " \n ", "held")]
    public async Task HeldGoalNeverRendersNone(string kind, string reason, string expected)
    {
        var model = await HeldBoard([("11111111000000000000000000000000", kind, reason)]);

        Assert.Equal($"{expected}, 12m", Assert.Single(model.Board).Stage);
    }

    [Fact]
    public async Task PassedGateHoldWithoutUsableReasonRendersHeld()
    {
        const string id = "11111111000000000000000000000000";
        var model = await HeldBoard([(id, "untyped/None", "NoNe")], passedGoal: id);

        var row = Assert.Single(model.Board);
        Assert.True(row.IsPassedGateHeld);
        Assert.Equal("gate passed, landing held: held, 12m", row.Stage);
    }

    [Fact]
    public async Task BoardShowsDependencyChainAndHandlesCyclesAndMissingGoals()
    {
        const string dependent = "11111111000000000000000000000000";
        const string dependency = "22222222000000000000000000000000";
        const string missing = "33333333000000000000000000000000";
        var model = await HeldBoard([
            (dependent, $"dependency:{dependency},{missing}/dependency-wait", "dependent hold"),
            (dependency, $"dependency:{dependent}/dependency-wait", "dependency hold")]);

        Assert.Equal("waiting on 22222222 (waiting on 11111111 (dependent hold)); waiting on 33333333 (status unavailable)",
            Assert.Single(model.Board, row => row.GoalId == dependent).Stage);
    }

    private static Task<OwnerConsoleViewModel> HeldBoard(
        (string Id, string Kind, string Reason)[] holds, string? passedGoal = null)
    {
        var now = new DateTimeOffset(2026, 10, 28, 16, 0, 0, TimeSpan.Zero);
        var clock = new OwnerConsoleTestClock { Now = now };
        var harness = new OwnerConsoleHarness(clock);
        foreach (var (id, _, _) in holds) harness.AddGoal(id, "Verify the feature", AgentRole.Developer);
        var byId = holds.ToDictionary(hold => hold.Id);
        var snapshot = harness.Kernel.ExportSnapshot();
        harness.Kernel.ReplaceWithSnapshot(snapshot with
        {
            Goals = snapshot.Goals.Select(goal => goal with
            {
                Status = GoalStatus.Verified,
                Tasks = goal.Tasks.Select(task => task with { Status = WorkTaskStatus.Completed }).ToArray(),
                Timeline = [new(goal.Id, null, ProgressKind.GoalPolicyDecision, "entered Verified", now.AddHours(-2))],
                LandingBlocker = new(byId[goal.Id].Kind, byId[goal.Id].Reason, "hold",
                    now.AddMinutes(-12), "conductor", "next-tick")
            }).ToArray()
        });
        const string candidate = "cccccccccccccccccccccccccccccccccccccccc";
        return new OwnerConsoleViewModelBuilder(harness.State, harness.Questions, harness.Liveness,
            new Epics(), clock, gateProgress: _ => OwnerConsoleGateProgress.Idle(),
            candidateGate: goal => goal.Id.Value == passedGoal ? (candidate, new[]
            {
                new GoalOperationJournalEntry("attempt", goal.Id, "acceptance", GoalOperationStatus.Completed,
                    now, "gate result", BranchHeadSha: candidate, AcceptanceOutcome: "passed")
            }) : null).BuildBoardAsync();
    }

    private static void AssertPlain(string phrase)
    {
        Assert.False(string.IsNullOrWhiteSpace(phrase));
        Assert.DoesNotMatch(@"\b[A-Z][a-z]+[A-Z]\w*", phrase);
        foreach (var name in Enum.GetNames<ConductorHoldOwner>()) Assert.DoesNotContain(name, phrase);
    }

    private sealed class Epics : IOwnerGoalEpicLookup
    {
        public Task<string> GetTitleAsync(string goalId, CancellationToken cancellationToken) => Task.FromResult("");
    }
}
