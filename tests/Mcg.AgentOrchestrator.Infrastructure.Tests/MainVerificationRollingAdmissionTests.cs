using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.MainFullVerificationScheduler.Decision;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class MainVerificationRollingAdmissionTests
{
    private const string Green = "Example.AGreenTests";
    private const string Skipped = "Example.YSkippedTests";
    private const string Red = "Example.ZRedTests";
    private static readonly string First = new('a', 40);
    private static readonly string Second = new('b', 40);
    private static readonly string Third = new('c', 40);

    [Fact]
    public void IdleAdmitsOneShardAndWaitingGatesYieldOnlyWhenOverdue()
    {
        using var fixture = new Fixture();
        using var coordinator = fixture.Create(_ => [new([Green], 600), new([Skipped], 600), new([Red], 600)]);

        Assert.Equal(Deferred, coordinator.Service(0, () => false));
        Assert.Empty(fixture.Launches);
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext([Green], Passed(Green));
        coordinator.Poll();

        Assert.Equal(Deferred, coordinator.Service(2, () => true));
        Assert.Single(fixture.Launches);
        Assert.False(coordinator.IsOverdue());
        fixture.Now += MainFullVerificationCoordinator.OverdueGrace;
        Assert.False(coordinator.IsOverdue());
        coordinator.ObserveGoalGateOccupancy(true);
        Assert.True(coordinator.IsOverdue());
        Assert.Equal(Deferred, coordinator.Service(2, () => false));
        Assert.Single(fixture.Launches);
        Assert.Equal(Admit, coordinator.Service(2, () => true));
        fixture.ExecuteNext([Skipped], Passed(Skipped), expectedAttempt: 2);
        coordinator.Poll();

        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext([Red], Passed(Red), expectedAttempt: 3);
        Assert.Equal(3, fixture.Launches.Count);
    }

    [Fact]
    public void OverdueIntervalReleasesGoalGatesAfterEachShardBeforeHoldingThemForTheNext()
    {
        using var fixture = new Fixture();
        using var coordinator = fixture.Create(_ => [new([Green], 600), new([Skipped], 600), new([Red], 600)]);

        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext([Green], Passed(Green));
        coordinator.Poll();
        fixture.Now += MainFullVerificationCoordinator.OverdueGrace + TimeSpan.FromMinutes(5);
        coordinator.ObserveGoalGateOccupancy(true);
        Assert.True(coordinator.IsOverdue());
        Assert.Equal(Admit, coordinator.Service(0, () => true, overduePriority: true));
        fixture.ExecuteNext([Skipped], Passed(Skipped), expectedAttempt: 2);
        coordinator.Poll();

        // The freed slot goes to waiting goal gates: no hold, and the shard defers to them.
        Assert.False(coordinator.IsOverdue());
        var hold = MainFullVerificationCoordinator.GoalAdmissionHold(coordinator, () => false, out var overdue);
        Assert.False(overdue);
        Assert.False(hold());
        Assert.Equal(Deferred, coordinator.Service(1, () => false, overduePriority: overdue));
        Assert.Equal(2, fixture.Launches.Count);

        // The turn is owed however long the slot stays free; only a goal gate's occupancy repays it.
        fixture.Now += TimeSpan.FromHours(2);
        coordinator.ObserveGoalGateOccupancy(false);
        Assert.False(coordinator.IsOverdue());
        coordinator.ObserveGoalGateOccupancy(true);
        Assert.True(coordinator.IsOverdue());
        Assert.Equal(Admit, coordinator.Service(0, () => true, overduePriority: true));
        fixture.ExecuteNext([Red], Passed(Red), expectedAttempt: 3);
        Assert.Equal(3, fixture.Launches.Count);
    }

    [Fact]
    public void AdmittingAShardResetsTheGoalTurnSoTheNextShardYieldsAgain()
    {
        using var fixture = new Fixture();
        using var coordinator = fixture.Create(_ => [new([Green], 600), new([Skipped], 600), new([Red], 600)]);

        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext([Green], Passed(Green));
        coordinator.Poll();
        fixture.Now += MainFullVerificationCoordinator.OverdueGrace + TimeSpan.FromMinutes(5);
        coordinator.ObserveGoalGateOccupancy(true);
        Assert.True(coordinator.IsOverdue());
        Assert.Equal(Admit, coordinator.Service(0, () => true, overduePriority: true));
        fixture.ExecuteNext([Skipped], Passed(Skipped), expectedAttempt: 2);
        coordinator.Poll();

        // The occupancy seen before the second shard does not carry over to the third.
        Assert.False(coordinator.IsOverdue());
    }

    [Fact]
    public void ConfirmedRedPublishesItsShardClassesBeforeTheNextAdmission()
    {
        using var fixture = new Fixture();
        using var coordinator = fixture.Create(_ => [new([Red, Skipped], 600), new([Green], 600)]);
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        Assert.Equal(NotDue, coordinator.Service(0, () => true));
        Assert.Single(fixture.Launches);

        var key = Assert.IsType<MainFullVerificationRecord>(fixture.Store.Latest("admitted"));
        var hold = $"{MainFullVerificationCoordinator.HoldEvent} commit={First} test={Red}.Runs " +
            $"landing=undetermined landingGoal=none revert=withheld reason=confirmed-by-rerun shardClasses={Red},{Skipped}";
        fixture.ExecuteNext([Red, Skipped], new("failed", Failures: [new(Red + ".Runs")], Unconfirmed: [],
            ExecutedClasses: [Red, Skipped]));
        Assert.DoesNotContain(hold, fixture.Progress);
        Assert.Single(fixture.Executed);

        fixture.BeforeProbe = () =>
        {
            Assert.Equal(key.Attempt, fixture.Store.Latest("admitted")?.Attempt);
            Assert.Contains(hold, fixture.Progress);
            var published = Assert.IsType<MainFullVerificationRecord>(fixture.Store.Read(key, "hold-published"));
            Assert.Equal(new[] { Red, Skipped }, published.Result?.ExecutedClasses);
            Assert.NotNull(fixture.Store.Read(key, "shard-hold-1"));
            Assert.Single(fixture.Executed);
        };
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext([Green], Passed(Green), expectedAttempt: 2);
        Assert.Equal(2, fixture.Executed.Count);
    }

    [Fact]
    public void PassingCoverageAcrossTipsGatesTheNextPrioritizedPlan()
    {
        using var fixture = new Fixture();
        string[] inventory = [Green, Skipped, Red];
        IReadOnlyCollection<string> recentFailures = [];
        SelectedExecutionBackstopState? backstop = null;
        var plannedTips = new List<string>();
        var feed = new MainVerificationShardPlanFeed(commit =>
        {
            plannedTips.Add(commit);
            return (inventory, 1);
        }, () => inventory.ToDictionary(name => name, _ => 3000d), () => recentFailures, () => backstop,
            fixture.Progress.Add);

        using (var coordinator = fixture.Create(feed.Plan))
        {
            Assert.Equal(Admit, coordinator.Service(0, () => true));
            fixture.ExecuteNext([Green], Passed(Green));
            coordinator.Poll();
            Assert.Equal(new[] { Green }, fixture.Interval.CoveredClasses);
            Assert.Equal(new[] { First }, plannedTips);
        }

        fixture.Tip = Second;
        fixture.Now += TimeSpan.FromHours(1);
        recentFailures = [Red + ".Runs"];
        backstop = new(First, Landings: [new(1, "goal", Second, true) { SkippedClasses = [Skipped] }],
            LandingInstants: [new(1, fixture.Now)]);
        using var resumed = fixture.Create(feed.Plan);
        Assert.Equal(Admit, resumed.Service(0, () => true));
        fixture.ExecuteNext([Skipped], Passed(Skipped));
        resumed.Poll();
        Assert.Equal(new[] { Green, Skipped }, fixture.Interval.CoveredClasses);
        Assert.False(fixture.Interval.IsComplete);

        Assert.Equal(Admit, resumed.Service(0, () => true));
        fixture.ExecuteNext([Red], Passed(Red), expectedAttempt: 2);
        resumed.Poll();
        Assert.Equal(inventory, fixture.Interval.CoveredClasses);
        Assert.True(fixture.Interval.IsComplete);
        Assert.Equal(new[] { First, Second, Second }, fixture.Executed);
        Assert.Equal(new[] { First }, plannedTips);
        Assert.Equal(NotDue, resumed.Service(0, () => true));

        fixture.Tip = Third;
        Assert.Equal(Admit, resumed.Service(0, () => true));
        Assert.Equal(new[] { First, Third }, plannedTips);
        Assert.Equal(new[] { Red, Skipped, Green }, fixture.Interval.Plan.SelectMany(shard => shard.Classes));
        fixture.ExecuteNext([Red], Passed(Red));
    }

    [Theory]
    [InlineData("passed")]
    [InlineData("incomplete")]
    [InlineData("passed-with-unconfirmed")]
    public void ExhaustedPlanRetriesOnlyUncoveredClassesOnceThenReplansAfterTheCadence(string outcome)
    {
        using var fixture = new Fixture();
        var plans = 0;
        using var coordinator = fixture.Create(_ =>
        {
            plans++;
            return [new([Green], 600), new([Skipped, Red], 600)];
        });

        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext([Green], Passed(Green, "Example.OutsideInventory"));
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext([Skipped, Red], new(outcome, ExecutedClasses: [Skipped]), expectedAttempt: 2);

        // The retry round reruns only the shard's uncovered classes, in their original grouping, without replanning.
        string[] uncovered = outcome == "passed" ? [Red] : [Skipped, Red];
        Assert.True(fixture.Interval.CanRetryUncovered);
        Assert.False(coordinator.IsOverdue());
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        Assert.Equal(1, fixture.Interval.RetryRounds);
        Assert.Equal(1, plans);
        Assert.Single(fixture.Progress, line => line.Contains("result=interval-retry", StringComparison.Ordinal) &&
            line.Contains($"retryShards=1 uncoveredClasses={uncovered.Length}", StringComparison.Ordinal));
        fixture.ExecuteNext(uncovered, new(outcome, ExecutedClasses: ["Example.OutsideInventory"]), expectedAttempt: 3);

        // Still uncovered after the retry round: no second retry; a new interval is the only exit, once the cadence elapses.
        Assert.True(fixture.Interval.IsExhausted);
        Assert.False(fixture.Interval.CanRetryUncovered);
        fixture.Tip = Second;
        fixture.Now += TimeSpan.FromHours(1);
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        Assert.Equal(2, plans);
        Assert.Equal(0, fixture.Interval.RetryRounds);
        Assert.Equal(1, fixture.Interval.NextPosition);
        fixture.ExecuteNext([Green], Passed(Green));
        Assert.Equal(4, fixture.Launches.Count);
    }

    [Fact]
    public void RetryUncovered_FeedPlan_QueuesOnlyTheUncoveredRunnableClass()
    {
        using var source = new MainVerificationShardPlanFeedTests.Fixture();
        var commit = source.CommitUnrunnableIncident(greenSeconds: MainVerificationShardPlanFeed.TargetSeconds + 1);
        var guard = MainVerificationShardPlanFeedTests.Fixture.IncidentGuardClass;
        var hostOnly = MainVerificationShardPlanFeedTests.Fixture.IncidentHostOnlyClasses;
        var reported = hostOnly.Append(guard).Order(StringComparer.Ordinal).ToArray();
        using var fixture = new Fixture { Tip = commit };
        var feed = MainVerificationShardPlanFeed.ForWorkspace(source.Workspace, fixture.Progress.Add);
        using var coordinator = fixture.Create(feed.Plan);

        Assert.Equal(Admit, coordinator.Service(0, () => true));
        var originalPlan = fixture.Interval.Plan;
        Assert.Equal(reported.Append(Green).Order(StringComparer.Ordinal),
            originalPlan.SelectMany(shard => shard.Classes).Order(StringComparer.Ordinal));
        var normalShard = Assert.Single(originalPlan, shard => shard.Classes.Contains(Green));
        Assert.Equal(Green, Assert.Single(normalShard.Classes));

        for (var index = 0; index < originalPlan.Count; index++)
        {
            if (index > 0)
                Assert.Equal(Admit, coordinator.Service(0, () => true));

            var shard = originalPlan[index];
            var isNormalShard = shard == normalShard;
            // A zero-row TRX is unparseable. Omit the TRX for the shard with no reported classes.
            var execution = MainFullVerificationRunner.ExecuteShard(shard,
                selected => isNormalShard
                    ? new(Passed: true, Skipped: false, ExitCode: 0, OutputTail: null)
                    : source.PassWithClassOutcomes(selected.Select(name => (name, name == guard ? "Passed" : "NotExecuted"))),
                _ => new("passed"));
            Assert.Equal(isNormalShard ? "incomplete" : "passed", execution.Outcome);
            Assert.Equal(isNormalShard ? [Green] : Array.Empty<string>(), execution.MissingClasses ?? []);
            fixture.ExecuteNext(shard.Classes.ToArray(), execution, expectedAttempt: index + 1);
            coordinator.Poll();
        }

        Assert.True(fixture.Interval.IsExhausted);
        Assert.True(fixture.Interval.CanRetryUncovered);
        Assert.Equal(reported, fixture.Interval.CoveredClasses);
        Assert.Equal(Admit, coordinator.Service(0, () => true));

        Assert.Equal(1, fixture.Interval.RetryRounds);
        var retry = Assert.Single(fixture.Interval.Plan.Skip(originalPlan.Count));
        Assert.Equal(Green, Assert.Single(retry.Classes));
        fixture.ExecuteNext([Green], Passed(Green), expectedAttempt: originalPlan.Count + 1);
        coordinator.Poll();
        Assert.True(fixture.Interval.IsComplete);
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("Inconclusive")]
    [InlineData("NotExecuted")]
    public void IncompleteShardCreditsFullyPassingClassesAndRetriesOnlyTheRest(string nonPassingOutcome)
    {
        const string missing = "Example.MissingTests";
        string[] planned = [Green, Skipped, Red, missing];
        using var fixture = new Fixture();
        using var coordinator = fixture.Create(_ => [new(planned, 600)]);
        var passedTrx = Path.Combine(fixture.ExecutionDirectory, "passing.trx");
        var otherTrx = Path.Combine(fixture.ExecutionDirectory, "non-passing.trx");
        MainVerificationShardRunTests.WriteClassOutcomesTrx(passedTrx,
            [(Green, "Passed"), (Skipped, "Passed"), (Red, "Passed")]);
        MainVerificationShardRunTests.WriteClassOutcomesTrx(otherTrx, [(Red, nonPassingOutcome)]);
        var result = MainFullVerificationRunner.ExecuteShard(new(planned, 600),
            _ => new(false, false, 1, null, TestResultPaths: [passedTrx, otherTrx]),
            _ => throw new InvalidOperationException("The shard is missing a planned class."));

        Assert.Equal("incomplete", result.Outcome);
        Assert.Equal(missing, Assert.Single(result.MissingClasses!));
        Assert.Equal(new[] { Green, Skipped, Red }, result.ExecutedClasses!);
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext(planned, result);
        coordinator.Poll();
        Assert.Equal(new[] { Green, Skipped }, fixture.Interval.CoveredClasses);

        Assert.Equal(Admit, coordinator.Service(0, () => true));
        Assert.Equal(1, fixture.Interval.RetryRounds);
        var retry = fixture.ExecuteNext([Red, missing], Passed(Red, missing), expectedAttempt: 2);
        Assert.True(retry.Classes.ToHashSet(StringComparer.Ordinal).SetEquals([Red, missing]));
    }

    [Fact]
    public void PassedWithUnconfirmedShardCreditsClassesWithoutAnUnconfirmedTestAndRetriesOnlyTheRest()
    {
        string[] planned = [Green, Skipped, Red];
        using var fixture = new Fixture();
        using var coordinator = fixture.Create(_ => [new(planned, 600)]);
        var trx = Path.Combine(fixture.ExecutionDirectory, "unconfirmed.trx");
        MainVerificationShardRunTests.WriteClassOutcomesTrx(trx,
            [(Green, "Passed"), (Skipped, "Failed"), (Red, "Passed")]);
        var result = MainFullVerificationRunner.ExecuteShard(new(planned, 600),
            _ => new(false, false, 1, null, TestResultPaths: [trx]),
            _ => new(MainFullVerificationResult.PassedWithUnconfirmed, Failures: [], Unconfirmed: [Skipped + ".Runs"]));

        Assert.Equal(planned, result.ExecutedClasses!);
        Assert.Equal(Skipped + ".Runs", Assert.Single(result.Unconfirmed!));
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext(planned, result);
        coordinator.Poll();
        Assert.Equal(new[] { Green, Red }, fixture.Interval.CoveredClasses);

        Assert.Equal(Admit, coordinator.Service(0, () => true));
        Assert.Equal(1, fixture.Interval.RetryRounds);
        fixture.ExecuteNext([Skipped], Passed(Skipped), expectedAttempt: 2);
    }

    [Theory]
    [InlineData(Skipped + ".Runs")]
    [InlineData("YSkippedTests.Runs")]
    public void PassedWithUnconfirmedShardExcludesTheClassOfAFullyQualifiedOrShortUnconfirmedName(string unconfirmed)
    {
        string[] planned = [Green, Skipped, Red];
        using var fixture = new Fixture();
        using var coordinator = fixture.Create(_ => [new(planned, 600)]);

        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext(planned, new(MainFullVerificationResult.PassedWithUnconfirmed,
            Failures: [], Unconfirmed: [unconfirmed], ExecutedClasses: planned));
        coordinator.Poll();

        Assert.Equal(new[] { Green, Red }, fixture.Interval.CoveredClasses);
    }

    [Fact]
    public void PassedWithUnconfirmedShardWithAnUnmappedUnconfirmedNameCreditsNothing()
    {
        string[] planned = [Green, Skipped, Red];
        using var fixture = new Fixture();
        using var coordinator = fixture.Create(_ => [new(planned, 600)]);

        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext(planned, new(MainFullVerificationResult.PassedWithUnconfirmed,
            Failures: [], Unconfirmed: [Skipped + ".Runs", "Other.UnknownTests.Runs"], ExecutedClasses: planned));
        coordinator.Poll();

        Assert.Empty(fixture.Interval.CoveredClasses);
    }

    [Fact]
    public void FailedShardCreditsNoClasses()
    {
        string[] planned = [Green, Skipped, Red];
        using var fixture = new Fixture();
        using var coordinator = fixture.Create(_ => [new(planned, 600)]);
        var failed = new MainFullVerificationResult("failed", Failures: [new(Red + ".Runs")],
            Unconfirmed: [Green + ".Runs"], ExecutedClasses: planned);

        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext(planned, failed);
        coordinator.Poll();
        Assert.Empty(fixture.Interval.CoveredClasses);

        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext(planned, failed with
        {
            Outcome = MainFullVerificationResult.PassedWithUnconfirmed,
            Failures = []
        }, expectedAttempt: 2);
        coordinator.Poll();
        Assert.Equal(new[] { Skipped, Red }, fixture.Interval.CoveredClasses);
    }

    [Fact]
    public void PassedShardCreditsExecutedClassesAndRecordsNoMissingList()
    {
        string[] planned = [Red, Green];
        using var fixture = new Fixture();
        using var coordinator = fixture.Create(_ => [new(planned, 600)]);
        var trx = Path.Combine(fixture.ExecutionDirectory, "passed.trx");
        MainVerificationShardRunTests.WriteClassOutcomesTrx(trx, [(Red, "Passed"), (Green, "Passed")]);
        var result = MainFullVerificationRunner.ExecuteShard(new(planned, 600),
            _ => new(true, false, 0, null, TestResultPaths: [trx]), _ => new("passed"));

        Assert.Equal("passed", result.Outcome);
        Assert.Equal(new[] { Green, Red }, result.ExecutedClasses!);
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext(planned, result);
        coordinator.Poll();
        Assert.Equal(new[] { Green, Red }, fixture.Interval.CoveredClasses);

        var shard = Assert.Single(fixture.Store.Latest("completed")!.Result!.Shards!);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(shard));
        Assert.All(new[] { nameof(shard.MissingClasses), nameof(shard.MissingClassCount), nameof(shard.UnexpectedClasses),
            nameof(shard.UnexpectedClassCount), nameof(shard.FullyPassingClasses) },
            property => Assert.False(json.RootElement.TryGetProperty(property, out _)));
    }

    [Fact]
    public void RetryRoundThatCoversTheRemainingClassesCompletesTheInterval()
    {
        using var fixture = new Fixture();
        var plans = 0;
        using var coordinator = fixture.Create(_ =>
        {
            plans++;
            return [new([Green], 600), new([Skipped, Red], 600)];
        });

        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext([Green], Passed(Green));
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext([Skipped, Red], new("incomplete", ExecutedClasses: [Skipped, Red]), expectedAttempt: 2);
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext([Skipped, Red], Passed(Skipped, Red), expectedAttempt: 3);
        coordinator.Poll();

        Assert.True(fixture.Interval.IsComplete);
        Assert.False(fixture.Interval.IsExhausted);
        Assert.Equal(NotDue, coordinator.Service(0, () => true));
        Assert.Equal(1, plans);
        Assert.Equal(3, fixture.Launches.Count);
    }

    [Fact]
    public void ExhaustedRetriedIntervalWaitsForTheCadenceBeforeReplanning()
    {
        using var fixture = new Fixture();
        var plans = 0;
        using var coordinator = fixture.Create(_ =>
        {
            plans++;
            return [new([Green, Red], 600)];
        });

        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext([Green, Red], new("incomplete", ExecutedClasses: []));
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext([Green, Red], new("incomplete", ExecutedClasses: []), expectedAttempt: 2);

        // The fixture cadence is 60 s and the interval started at the fixture clock; no time has passed.
        Assert.Equal(NotDue, coordinator.Service(0, () => true));
        Assert.Equal(NotDue, coordinator.Service(0, () => true));
        Assert.Single(fixture.Progress, line => line.Contains("result=interval-incomplete", StringComparison.Ordinal));
        Assert.Equal(1, plans);

        fixture.Tip = Second;
        fixture.Now += TimeSpan.FromSeconds(60);
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        Assert.Equal(2, plans);
    }

    [Fact]
    public void LiveCoordinatorFactoryUsesTheFeedPlanForRollingAdmission()
    {
        using var fixture = new Fixture();
        var feed = new MainVerificationShardPlanFeed(
            _ => (new[] { Green, Skipped, Red }, 1),
            () => new Dictionary<string, double> { [Green] = 1000, [Skipped] = 1250, [Red] = 1500 },
            () => [Red + ".Runs"],
            () => new(First, Landings: [new(1, "goal", First, true) { SkippedClasses = [Skipped] }],
                LandingInstants: [new(1, fixture.Now)]),
            fixture.Progress.Add);

        using var coordinator = fixture.Create(feed.Plan);
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        var shard = fixture.ExecuteNext([Red], Passed(Red));
        Assert.Equal(1500d, shard.EstimatedSeconds);
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        Assert.Equal(2250d, fixture.ExecuteNext([Skipped, Green], Passed(Skipped, Green), expectedAttempt: 2).EstimatedSeconds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingPlanDefersInsteadOfLaunchingTheWholeTree(bool empty)
    {
        using var fixture = new Fixture();
        using var coordinator = fixture.Create(_ => empty ? [] : null);
        Assert.Equal(Deferred, coordinator.Service(0, () => true));
        Assert.Empty(fixture.Launches);
        Assert.Null(fixture.Store.Latest("admitted"));
        Assert.Contains(fixture.Progress, line => line.Contains("reason=shard-plan-unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public void UnavailableOverduePlanReleasesGoalAdmissionDuringBackoffAndRetry()
    {
        using var fixture = new Fixture();
        var plannedTips = new List<string>();
        var planAvailable = true;
        using var coordinator = fixture.Create(commit =>
        {
            plannedTips.Add(commit);
            return planAvailable ? [new([Green], 600)] : null;
        });

        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext([Green], Passed(Green));
        coordinator.Poll();
        fixture.Tip = Second;
        fixture.Now += TimeSpan.FromMinutes(31);
        planAvailable = false;

        var hold = MainFullVerificationCoordinator.GoalAdmissionHold(coordinator, () => false, out var overdue);
        Assert.True(overdue);
        Assert.True(hold());
        Assert.Equal(Deferred, coordinator.Service(2, () => true, overduePriority: overdue));
        Assert.False(coordinator.IsOverdue());
        hold = MainFullVerificationCoordinator.GoalAdmissionHold(coordinator, () => false, out overdue);
        Assert.False(overdue);
        Assert.False(hold());
        Assert.Equal(Deferred, coordinator.Service(0, () => true));
        Assert.Equal(new[] { First, Second }, plannedTips);

        fixture.Now += MainFullVerificationCoordinator.UnavailablePlanRetryDelay;
        hold = MainFullVerificationCoordinator.GoalAdmissionHold(coordinator, () => false, out overdue);
        Assert.False(overdue);
        Assert.False(hold());
        planAvailable = true;
        Assert.Equal(Deferred, coordinator.Service(2, () => true, overduePriority: overdue));
        Assert.Equal(new[] { First, Second, Second }, plannedTips);
        Assert.Single(fixture.Launches);

        hold = MainFullVerificationCoordinator.GoalAdmissionHold(coordinator, () => false, out overdue);
        Assert.True(overdue);
        Assert.True(hold());
        Assert.Equal(Deferred, coordinator.Service(2, () => false, overduePriority: overdue));
        Assert.Single(fixture.Launches);
        Assert.Equal(Admit, coordinator.Service(2, () => true, overduePriority: overdue));
        fixture.ExecuteNext([Green], Passed(Green));
    }

    [Fact]
    public void NewTipCanPlanWhileThePreviousTipIsInBackoff()
    {
        using var fixture = new Fixture();
        using var coordinator = fixture.Create(commit => commit == First ? null : [new([Green], 600)]);
        Assert.Equal(Deferred, coordinator.Service(0, () => true));

        fixture.Tip = Second;
        Assert.Equal(Admit, coordinator.Service(0, () => true));
        fixture.ExecuteNext([Green], Passed(Green));
    }

    [Fact]
    public void RestartDoesNotReplayAnInterruptedPosition()
    {
        using var fixture = new Fixture();
        IReadOnlyList<MainVerificationShard> Plan(string _) => [new([Green], 600), new([Skipped], 600)];
        using (var coordinator = fixture.Create(Plan))
            Assert.Equal(Admit, coordinator.Service(0, () => true));

        // The worker never claimed its launch before the conductor stopped.
        fixture.Now += MainFullVerificationAttemptCoordinator.AttemptTimeout;
        using var resumed = fixture.Create(Plan);
        resumed.Poll();
        Assert.Equal("interrupted", fixture.Store.Latest("completed")?.Result?.Outcome);
        Assert.Equal(Admit, resumed.Service(0, () => true));
        fixture.ExecuteNext([Skipped], Passed(Skipped), expectedAttempt: 2);
        resumed.Poll();

        Assert.Equal(new[] { Skipped }, fixture.Interval.CoveredClasses);
        Assert.Equal(2, fixture.Interval.NextPosition);
        Assert.False(fixture.Interval.IsComplete);
    }

    private static MainFullVerificationResult Passed(params string[] classes) =>
        new("passed", ExecutedClassCount: classes.Length, ExecutedClasses: classes);

    private sealed class Fixture : IDisposable
    {
        private readonly ConductorVerbStartTests.Fixture _root = new();
        private readonly SqliteRunEventStore _events;
        private readonly SpawnProcessIdentity _owner;

        internal Fixture()
        {
            _events = new(_root.Workspace.RunEventStorePath);
            Store = new(_root.Workspace.RunEventStorePath);
            _owner = new(4242, Now, Path.Combine(_root.Workspace.ExecutionDirectory, "dotnet.exe"));
        }

        internal MainFullVerificationStore Store { get; }
        internal string ExecutionDirectory => _root.Workspace.ExecutionDirectory;
        internal List<(string Path, Guid Id)> Launches { get; } = [];
        internal List<string> Executed { get; } = [];
        internal List<string> Progress { get; } = [];
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        internal string Tip { get; set; } = First;
        internal Action? BeforeProbe { get; set; }
        internal MainVerificationRollingAdmission.Interval Interval =>
            Assert.IsType<MainVerificationRollingAdmission.Interval>(new MainVerificationRollingAdmission(_events).ReadInterval());

        internal MainFullVerificationCoordinator Create(Func<string, IReadOnlyList<MainVerificationShard>?> plan)
        {
            var workspace = _root.Workspace;
            var attempts = new MainFullVerificationAttemptCoordinator(workspace, () => Now,
                (path, id) =>
                {
                    Launches.Add((path, id));
                    return _owner.ProcessId;
                },
                _ => throw new InvalidOperationException("The fixture publishes every claimed attempt before polling."));
            return MainFullVerificationCoordinator.CreateWithPlanSource(Store,
                CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory), 60, () => Tip,
                (_, _) =>
                {
                    BeforeProbe?.Invoke();
                    return new((_, _) => throw new InvalidOperationException("Expected an owned shard execution."));
                }, () => Now, Progress.Add, attempts, _events, plan);
        }

        internal MainVerificationShard ExecuteNext(string[] classes, MainFullVerificationResult result, int expectedAttempt = 1)
        {
            var (path, id) = Launches[^1];
            var attempt = Assert.IsType<MainFullVerificationAttempt>(
                MainFullVerificationAttemptCoordinator.Claim(path, id, _owner, () => Now));
            Assert.Equal(Tip, attempt.Commit);
            Assert.Equal(expectedAttempt, attempt.Attempt);
            Assert.Null(attempt.LastPassed);
            var shard = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<MainVerificationShard>>(attempt.ShardPlan));
            Assert.Equal(classes, shard.Classes);

            var lease = new ShardLease();
            var run = new MainFullVerificationRun((_, _) => throw new InvalidOperationException("Expected a shard."), lease,
                [(_, _) =>
                {
                    Assert.False(lease.Disposed);
                    Executed.Add(attempt.Commit);
                    return result;
                }]);
            var completed = MainFullVerificationAttemptCoordinator.ExecuteOwnedRun(path, attempt, run, Store,
                CancellationToken.None, () => throw new InvalidOperationException("Expected exactly one shard."));
            Assert.Equal(result.Outcome, completed.Outcome);
            Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<MainFullVerificationResult>>(completed.Shards));
            Assert.True(lease.Disposed);
            Assert.True(MainFullVerificationAttemptCoordinator.Publish(path, attempt, completed, Now));
            return shard;
        }

        public void Dispose() => _root.Dispose();

        private sealed class ShardLease : IDisposable
        {
            internal bool Disposed { get; private set; }
            public void Dispose() => Disposed = true;
        }
    }
}
