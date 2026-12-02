using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its run-event store, collaboration items, and suspension marker.
public sealed class EscapedFailureLedgerTests
{
    private const string Failure = "Candidate.X.First";

    [Fact]
    public async Task LedgerRecordsOncePerGoalAndTestWithLandingCommit()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var ledger = new EscapedFailureLedger(fixture.Events);

        Assert.True(await ledger.RecordAsync("goal-1", Failure, "main-1", "miss-1", fixture.Now));
        Assert.False(await ledger.RecordAsync("goal-1", Failure, "main-2", "miss-2", fixture.Now));
        Assert.True(await ledger.RecordAsync("goal-1", "Candidate.X.Second", "main-2", "miss-2", fixture.Now));
        Assert.True(await ledger.RecordAsync("goal-2", Failure, "main-3", "miss-3", fixture.Now));

        Assert.Equal(2, await ledger.CountAsync("goal-1"));
        Assert.Equal(1, await ledger.CountAsync("goal-2"));
        Assert.Collection(await ledger.ReadEntriesAsync("goal-1"),
            entry => Assert.Equal(new EscapedFailureLedger.Entry("goal-1", Failure, "main-1", "miss-1", fixture.Now), entry),
            entry => Assert.Equal(new EscapedFailureLedger.Entry("goal-1", "Candidate.X.Second", "main-2", "miss-2", fixture.Now), entry));
        Assert.Equal("main-3", Assert.Single(await ledger.ReadEntriesAsync("goal-2")).LandingCommit);

        var rows = await fixture.Events.ReadByTypeSinceAsync("acceptance.escaped-failure");
        Assert.Equal(new[] { "escaped-failure:goal-1:Candidate.X.First", "escaped-failure:goal-1:Candidate.X.Second",
            "escaped-failure:goal-2:Candidate.X.First" }, rows.Select(row => row.EventId));
    }

    [Fact]
    public async Task SkippedClassFailureCountsAgainstLandingGoalOnly()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var ledger = new EscapedFailureLedger(fixture.Events);
        var coordinator = CreateCoordinator(fixture, ledger);
        await coordinator.NoteLandingAsync("goal-1", "main-1", SelectedExecutionBackstopFixture.Applied, "main-0");

        var miss = Assert.Single((await ObserveAsync(coordinator)).Misses);

        Assert.Equal("goal-1", Assert.Single(miss.GoalIds));
        Assert.Equal(Failure, Assert.Single(miss.FailingTests));
        Assert.Equal(1, await ledger.CountAsync("goal-1"));
        Assert.Equal(0, await ledger.CountAsync("goal-2"));
        Assert.Equal(0, await ledger.CountAsync("gate-goal"));
        Assert.Equal("main-1", Assert.Single(await ledger.ReadEntriesAsync("goal-1")).LandingCommit);
    }

    [Theory]
    [InlineData("selected-class")]
    [InlineData("not-applied")]
    public async Task SelectedClassOrUnappliedLandingLeavesCountZero(string control)
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var ledger = new EscapedFailureLedger(fixture.Events);
        var coordinator = CreateCoordinator(fixture, ledger);
        var applied = SelectedExecutionBackstopFixture.Applied;
        var record = control == "selected-class"
            ? applied with { Lanes = [new("lane", "scoped", ["Candidate.X"], ["Other.Y"], null)] }
            : applied with { Applied = false, StructuralCoverageScoped = false };
        await coordinator.NoteLandingAsync("goal-1", "main-1", record, "main-0");

        var detection = await ObserveAsync(coordinator);

        Assert.Empty(detection.Misses);
        Assert.Equal(Failure, Assert.Single(detection.UnmatchedTests));
        Assert.Equal(0, await ledger.CountAsync("goal-1"));

        await coordinator.NoteLandingAsync("goal-2", "main-2", applied, "main-1");

        var miss = Assert.Single((await ObserveAsync(coordinator)).Misses);
        Assert.Equal("goal-2", Assert.Single(miss.GoalIds));
        Assert.Equal(1, await ledger.CountAsync("goal-2"));
        Assert.Equal(0, await ledger.CountAsync("goal-1"));
    }

    [Fact]
    public async Task SelectedFailureDoesNotRegressGuardUntilAnEscapeIsRecorded()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var ledger = new EscapedFailureLedger(fixture.Events);
        var coordinator = CreateCoordinator(fixture, ledger);
        var selected = SelectedExecutionBackstopFixture.Applied with
        {
            Lanes = [new("lane", "scoped", ["Candidate.X"], ["Other.Y"], null)]
        };
        await coordinator.NoteLandingAsync("goal-1", "main-1", selected, "main-0");

        var detection = await ObserveAsync(coordinator);
        Assert.Empty(detection.Misses);
        Assert.Equal(Failure, Assert.Single(detection.UnmatchedTests));
        Assert.Equal(0, await ledger.CountAsync("goal-1"));

        var source = EscapedFailureOutcomeSampleSource.Open(fixture.RunEventsPath);
        var line = new OutcomeMetricLine("selection-milliseconds", "decrease", "20%", 1,
            new("escaped-failure-count", "must-not-increase"));
        var filing = new CostGoalOutcomeFiling(fixture.Now.AddDays(-1), null, [new(line, 100, 1, null, new(0, 1))]);
        var record = new CostGoalOutcomeRecord(filing, [], [], null, false);
        var gate = CostGoalOutcomeBaselineTests.Gate("adopted", fixture.Now, 50, commit: "main-1");
        CostGoalOutcomeResult Evaluate() => Assert.Single(CostGoalOutcomeVerdict.Evaluate(record, [gate], "main-1",
            (_, _) => false, fixture.Now, fixture.Now, measureEscapedFailures: () => source.Measure("goal-1")));

        var before = Evaluate();
        Assert.Equal(CostGoalOutcomeState.Met, before.State);
        Assert.Equal(new OutcomeGuardResult(new(0, 1), new(0, 1)), before.Guard);

        Assert.True(await ledger.RecordAsync("goal-1", "Other.Y.Skipped", "main-1", "miss", fixture.Now));

        var after = Evaluate();
        Assert.Equal(CostGoalOutcomeState.Missed, after.State);
        Assert.Equal("guard-regressed", after.Reason);
        Assert.Equal(new OutcomeGuardResult(new(0, 1), new(1, 1)), after.Guard);
    }

    [Fact]
    public async Task RepeatedMissAndResolutionKeepCountAtOne()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var ledger = new EscapedFailureLedger(fixture.Events);
        var coordinator = CreateCoordinator(fixture, ledger);
        await coordinator.NoteLandingAsync("goal-1", "main-1", SelectedExecutionBackstopFixture.Applied, "main-0");

        var miss = Assert.Single((await ObserveAsync(coordinator)).Misses);
        Assert.Equal(1, await ledger.CountAsync("goal-1"));
        var repeat = Assert.Single((await ObserveAsync(coordinator)).Misses);
        Assert.Equal(miss.CorrelationKey, repeat.CorrelationKey);
        Assert.Equal(1, await ledger.CountAsync("goal-1"));
        Assert.Equal(miss.Id, (await fixture.Store.ReadAsync())!.OpenMiss?.Id);

        Assert.True(await fixture.Items.TryResolveAsync(miss.CorrelationKey, "operator verified fix"));
        await coordinator.ServiceAsync();

        Assert.True(CollaborationItemLifecycle.IsTerminal(Assert.Single(await fixture.Items.ListAsync()).Status));
        Assert.Null((await fixture.Store.ReadAsync())!.OpenMiss);
        var reopenedLedger = new EscapedFailureLedger(new SqliteRunEventStore(fixture.RunEventsPath, ensureSchema: false));
        Assert.Equal(1, await reopenedLedger.CountAsync("goal-1"));

        Assert.Single((await ObserveAsync(coordinator)).Misses);

        Assert.Null((await fixture.Store.ReadAsync())!.OpenMiss);
        Assert.Equal(1, await reopenedLedger.CountAsync("goal-1"));
        Assert.Equal("main-1", Assert.Single(await reopenedLedger.ReadEntriesAsync("goal-1")).LandingCommit);
    }

    private static SelectedExecutionBackstopCoordinator CreateCoordinator(SelectedExecutionBackstopFixture fixture,
        EscapedFailureLedger ledger) => new(fixture.Store, fixture.Items, fixture.Home, () => fixture.Now, _ => { }, ledger: ledger);

    private static Task<SelectedExecutionGateMissDetector.Detection> ObserveAsync(SelectedExecutionBackstopCoordinator coordinator) =>
        new SelectedExecutionGateMissDetector(coordinator).ObserveAsync("gate-goal",
            Arm(FindingEvidenceArm.Candidate), Arm(FindingEvidenceArm.Baseline));

    private static FindingEvidenceArmReceipt Arm(FindingEvidenceArm arm) =>
        new(arm, "gate-sha", FindingEvidenceArmDisposition.Red, Accepted: true, Passed: false,
            Summary: "synthetic gate failure", FailingTestIdentities: [Failure], TestResultPaths: []);
}
