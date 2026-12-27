using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class SoloRepairCheckRelaunchBoundTests
{
    [Fact]
    public void Relaunch_AfterChildExit_ArchivesFirstLaunchAndStampsNewStart()
    {
        using var check = new CheckHarness();
        var startedAt = check.Clock.GetUtcNow();
        check.StartOrObserve();
        var first = Assert.Single(check.Launches);
        check.Claim();

        check.Clock.Advance(TimeSpan.FromMinutes(5));
        var exitedAt = check.Clock.GetUtcNow();
        SoloRepairCheckAttemptCoordinator.RecordLaunchExit(first.Path, first.Id, 137, exitedAt);
        check.OwnerIsAbsent = true;

        check.Clock.Advance(TimeSpan.FromMinutes(15));
        check.StartOrObserve();

        Assert.Equal(2, check.Launches.Count);
        var attempt = ReadAttempt(first.Path);
        Assert.NotEqual(first.Id, attempt.LaunchId);
        Assert.Equal(check.Launches[1].Id, attempt.LaunchId);
        Assert.Equal(new SoloRepairCheckLaunchRecord(first.Id, startedAt, 137, exitedAt),
            Assert.Single(attempt.PriorLaunches));
        Assert.Equal(check.Clock.GetUtcNow(), attempt.LaunchedAt);
        Assert.Null(attempt.ExitCode);
        Assert.Null(attempt.ExitedAt);
    }

    [Fact]
    public void Relaunch_ThirdLaunch_AppendsOldestFirst()
    {
        using var check = new CheckHarness();
        check.Claim();
        check.StartOrObserve();
        var first = Assert.Single(check.Launches);
        var firstStart = check.Clock.GetUtcNow();
        check.OwnerIsAbsent = true;

        check.Clock.Advance(TimeSpan.FromMinutes(10));
        check.StartOrObserve();
        var second = check.Launches[1];
        var secondStart = check.Clock.GetUtcNow();

        check.Clock.Advance(TimeSpan.FromMinutes(10));
        check.StartOrObserve();

        Assert.Equal(3, check.Launches.Count);
        Assert.Equal(new[]
        {
            new SoloRepairCheckLaunchRecord(first.Id, firstStart),
            new SoloRepairCheckLaunchRecord(second.Id, secondStart)
        }, ReadAttempt(first.Path).PriorLaunches);
    }

    [Theory]
    [InlineData("passed", "completed", 0)]
    [InlineData("pending", "deferred", 0)]
    [InlineData(null, "failed", 1)]
    public void RunAttempt_Completion_RecordsExitCodeAndExitTime(
        string? receiptOutcome, string expectedOutcome, int expectedExitCode)
    {
        using var check = new CheckHarness();
        check.StartOrObserve();
        var launch = Assert.Single(check.Launches);
        check.Clock.Advance(TimeSpan.FromMinutes(3));

        var exitCode = SoloRepairCheckAttemptCoordinator.RunAttempt(launch.Path, launch.Id,
            _ => receiptOutcome is null ? throw new InvalidOperationException("Fake check failed.") :
                new SoloRepairCheckReceipt(receiptOutcome, "", []), clock: check.Clock);

        var attempt = ReadAttempt(launch.Path);
        Assert.Equal(expectedExitCode, exitCode);
        Assert.Equal(expectedOutcome, attempt.Outcome);
        Assert.Equal(exitCode, attempt.ExitCode);
        Assert.Equal(check.Clock.GetUtcNow(), attempt.ExitedAt);

        var completed = File.ReadAllBytes(launch.Path);
        check.Clock.Advance(TimeSpan.FromSeconds(1));
        SoloRepairCheckAttemptCoordinator.RecordLaunchExit(launch.Path, launch.Id, exitCode + 1, check.Clock.GetUtcNow());
        Assert.Equal(completed, File.ReadAllBytes(launch.Path));
    }

    [Fact]
    public void RecordLaunchExit_StaleLaunchId_LeavesCurrentLaunchUntouched()
    {
        using var check = new CheckHarness();
        check.StartOrObserve();
        var first = Assert.Single(check.Launches);
        check.OwnerIsAbsent = true;
        check.StartOrObserve();
        Assert.Equal(2, check.Launches.Count);

        var current = File.ReadAllBytes(first.Path);
        SoloRepairCheckAttemptCoordinator.RecordLaunchExit(first.Path, first.Id, 17, check.Clock.GetUtcNow());
        Assert.Equal(current, File.ReadAllBytes(first.Path));
    }

    [Fact]
    public void Relaunch_LegacyAttemptWithoutLaunchMetadata_ArchivesIdWithNullFacts()
    {
        using var check = new CheckHarness();
        check.StartOrObserve();
        var first = Assert.Single(check.Launches);
        var oldRecord = JsonNode.Parse(File.ReadAllText(first.Path))!.AsObject();
        oldRecord.Remove("LaunchedAt");
        oldRecord.Remove("ExitCode");
        oldRecord.Remove("ExitedAt");
        oldRecord.Remove("PriorLaunches");
        File.WriteAllText(first.Path, oldRecord.ToJsonString());

        check.StartOrObserve();
        Assert.Single(check.Launches);

        check.OwnerIsAbsent = true;
        check.StartOrObserve();
        Assert.Equal(2, check.Launches.Count);
        var prior = Assert.Single(ReadAttempt(first.Path).PriorLaunches);
        Assert.Equal(new SoloRepairCheckLaunchRecord(first.Id), prior);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Relaunch_FiftyFiveMinutesAfterClaim_LaunchesNothingAndLeavesRecordsUnchanged(bool hasPriorLaunch)
    {
        using var check = new CheckHarness(publishIdentity: false);
        if (hasPriorLaunch)
            check.StartOrObserve();
        check.Claim();
        var claimTime = Assert.IsType<long>(check.Database.ClaimTime(check.Request.Key));
        var attemptPath = hasPriorLaunch ? Assert.Single(check.Launches).Path : null;
        var prior = attemptPath is null ? null : File.ReadAllBytes(attemptPath);
        check.OwnerIsAbsent = true;
        check.Clock.Advance(TimeSpan.FromMinutes(55));

        check.StartOrObserve();

        if (attemptPath is null)
            Assert.Empty(check.Launches);
        else
        {
            Assert.Single(check.Launches);
            Assert.Equal(prior, File.ReadAllBytes(attemptPath));
        }
        Assert.Equal(claimTime, check.Database.ClaimTime(check.Request.Key));
        Assert.Null(check.Database.ResultJson(check.Request.Key));
    }

    [Fact]
    public void Relaunch_ExactlyMinimumBudgetRemaining_Launches()
    {
        using var check = new CheckHarness();
        check.Claim();
        check.StartOrObserve();
        check.OwnerIsAbsent = true;
        check.Clock.Advance(TimeSpan.FromMinutes(50));

        check.StartOrObserve();

        Assert.Equal(2, check.Launches.Count);
        var attempt = ReadAttempt(check.Launches[1].Path);
        Assert.Equal(check.Launches[1].Id, attempt.LaunchId);
        Assert.Equal(check.Clock.GetUtcNow(), attempt.LaunchedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartOrObserve_TerminalResult_LaunchesNothing(bool completesDuringAdmission)
    {
        using var check = new CheckHarness();
        check.StartOrObserve(check.Request with { Key = "other-check" });
        check.Claim();

        void Complete()
        {
            var outcome = check.Database.Apply(new SoloRepairCheckEvent.Complete(
                check.Request.Key, new("passed", "", [])));
            Assert.Equal(SoloRepairCheckState.CheckCompleted, outcome.State);
        }

        // Classifying the other attempt during the cap check lets completion occur
        // after StartOrObserve has read the target's earlier nonterminal state.
        if (completesDuringAdmission)
            check.OnClassifyHolder = Complete;
        else
            Complete();

        check.StartOrObserve();

        Assert.Single(check.Launches);
        Assert.NotNull(check.Database.ResultJson(check.Request.Key));
    }

    [Fact]
    public void StartOrObserve_ClaimThirtyMinutesOld_LaunchesOnceAndRecordsStart()
    {
        using var check = new CheckHarness();
        check.Claim();
        check.Clock.Advance(TimeSpan.FromMinutes(30));

        check.StartOrObserve();
        check.StartOrObserve();

        var launch = Assert.Single(check.Launches);
        Assert.Equal(check.Clock.GetUtcNow(), ReadAttempt(launch.Path).LaunchedAt);
    }

    private static SoloRepairCheckAttempt ReadAttempt(string path) =>
        Assert.IsType<SoloRepairCheckAttempt>(JsonSerializer.Deserialize<SoloRepairCheckAttempt>(File.ReadAllBytes(path)));

    private sealed class CheckHarness : IDisposable
    {
        private readonly SoloAttributedFailureRouteFixture _fixture = new();
        private readonly SoloRepairCheckAttemptCoordinator _coordinator;

        internal CheckHarness(bool publishIdentity = true)
        {
            var workspace = SoloRepairWorkflowTests.Workspace(_fixture);
            _coordinator = new(workspace, new DotnetBuildStorageRoot(Path.Combine(workspace.OrchestratorDirectory, "build")),
                (path, id) =>
                {
                    Launches.Add((path, id));
                    var pid = Launches.Count;
                    return new SoloRepairCheckLaunch(pid, publishIdentity ? new(pid, Clock.GetUtcNow(), "test-child") : null);
                },
                classifyHolder: _ =>
                {
                    OnClassifyHolder?.Invoke();
                    return OwnerIsAbsent ? SpawnTrackedProcessStatus.DeadOrRecycled : SpawnTrackedProcessStatus.LiveMatch;
                },
                isProcessAbsent: _ => OwnerIsAbsent, clock: Clock);

            const string key = "repair-check";
            var main = _fixture.Context.MainSha;
            var finding = SoloRepairReplaySupport.Finding() with { Baseline = main };
            Request = new(key, finding, main, main, false, false,
                SoloBaselineRepairStore.FocusedProofIdentity(key, finding, main, main, false, false));
        }

        internal SoloRepairCheckTestDatabase Database { get; } = new();
        internal SoloRepairCheckTestDatabase.ManualClock Clock => Database.Clock;
        internal SoloRepairCheckRequest Request { get; }
        internal List<(string Path, Guid Id)> Launches { get; } = [];
        internal bool OwnerIsAbsent { get; set; }
        internal Action? OnClassifyHolder { get; set; }

        internal void Claim() => Assert.Equal(SoloRepairCheckState.Claimed,
            Database.Apply(new SoloRepairCheckEvent.Claim(Request.Key)).State);

        internal void StartOrObserve(SoloRepairCheckRequest? request = null) =>
            _coordinator.StartOrObserve(Database.Store, request ?? Request, maxConcurrentChecks: 2);

        public void Dispose()
        {
            Database.Dispose();
            _fixture.Dispose();
        }
    }
}
