using Snapshot = Mcg.AgentOrchestrator.App.Orchestration.PostAdoptionBaselineSnapshot;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using GoalDecision = Mcg.AgentOrchestrator.App.Orchestration.PostAdoptionRegressionEvaluator.GoalDecision;
using HandleStatus = Mcg.AgentOrchestrator.App.Orchestration.PostAdoptionRegressionReverter.HandleStatus;

public sealed class PostAdoptionRegressionGuardTests
{
    private const string Landing = "landing-one";
    private static readonly DateTimeOffset AdoptedAt = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TwoEligibleGoalsHeldWithOneNewReasonRevertTheAdoptedLandingOnce()
    {
        var fixture = new Incident();
        var guard = fixture.CreateGuard(Landing, Eligible("one", "two"));
        var hold = Hold("shared blocker");

        guard.ObserveGoalResult(1, AdoptedAt.AddMinutes(1), "one", hold, false, false, 2);
        guard.ObserveGoalResult(1, AdoptedAt.AddMinutes(1), "two", hold, false, false, 2);
        Assert.Empty(fixture.Reverts);
        Assert.Empty(fixture.Events);

        guard.ObserveGoalResult(2, AdoptedAt.AddMinutes(2), "one", hold, false, false, 2);
        guard.ObserveGoalResult(2, AdoptedAt.AddMinutes(2), "two", hold, false, false, 2);
        guard.ObserveGoalResult(3, AdoptedAt.AddMinutes(3), "one", hold, false, false, 2);

        Assert.Equal(Landing, Assert.Single(fixture.Reverts));
        var conductEvent = Assert.Single(fixture.Events);
        Assert.StartsWith($"POST_ADOPTION_REGRESSION_REVERTED landing={Landing} ", conductEvent);
        Assert.Contains("trigger=shared-blocker ", conductEvent);
        Assert.Contains("\"GoalId\":\"one\"", conductEvent);
        Assert.Contains("\"GoalId\":\"two\"", conductEvent);
    }

    [Fact]
    public void SingleGoalSpecificHoldWithBusyGateSlotDoesNotRevert()
    {
        var fixture = new Incident();
        var guard = fixture.CreateGuard(Landing, Eligible("one", "two"));

        var status = guard.ObserveTick([Held("one", "goal-specific blocker")],
            gateRunning: false, gateSlotFree: false, verifiedGoalCount: 1, AdoptedAt.AddMinutes(1));

        Assert.Equal(HandleStatus.NotRegression, status);
        Assert.Empty(fixture.Reverts);
        Assert.Empty(fixture.Events);
    }

    [Fact]
    public void SecondRegressingLandingInTheSameIncidentIsSuppressed()
    {
        var fixture = new Incident();
        var guard = fixture.CreateGuard(Landing, Eligible("one", "two"));

        Assert.Equal(HandleStatus.Reverted, guard.ObserveTick(SharedHolds(), false, false, 2, AdoptedAt.AddMinutes(1)));
        var secondAdoption = AdoptedAt.AddHours(1);
        guard.Adopt("landing-two", Eligible("one", "two"), secondAdoption);
        Assert.Equal(HandleStatus.Suppressed, guard.ObserveTick(SharedHolds(), false, false, 2, secondAdoption.AddMinutes(1)));

        Assert.Equal(Landing, Assert.Single(fixture.Reverts));
        Assert.Single(fixture.Events);
    }

    [Theory]
    [InlineData(true, 1, 1)]
    [InlineData(false, 11, 1)]
    [InlineData(false, 1, 31)]
    public void RunningGateOrElapsedTickWindowDoesNotRevert(bool gateRunning, int tick, int elapsedMinutes)
    {
        var fixture = new Incident();
        var guard = fixture.CreateGuard(Landing, Eligible("one", "two"));
        var now = AdoptedAt.AddMinutes(elapsedMinutes);
        for (var priorTick = 1; priorTick < tick; priorTick++)
            guard.ObserveTick([], false, false, 0, now);

        Assert.Equal(HandleStatus.NotRegression, guard.ObserveTick(SharedHolds(), gateRunning, true, 2, now));
        Assert.Empty(fixture.Reverts);
        Assert.Empty(fixture.Events);
    }

    [Fact]
    public void HeldRevertAppendsHeldEventAndIsNeverRetried()
    {
        var fixture = new Incident(new(ActivationFailedMainRevert.Outcome.Held, Reason: "merge conflict"));
        var guard = fixture.CreateGuard(Landing, Eligible("one", "two"));

        Assert.Equal(HandleStatus.Held, guard.ObserveTick(SharedHolds(), false, false, 2, AdoptedAt.AddMinutes(1)));
        Assert.Equal(HandleStatus.Suppressed, guard.ObserveTick(SharedHolds(), false, false, 2, AdoptedAt.AddMinutes(2)));
        Assert.Equal(HandleStatus.Suppressed, guard.ObserveTick(SharedHolds(), false, false, 2, AdoptedAt.AddMinutes(3)));

        Assert.Equal(Landing, Assert.Single(fixture.Reverts));
        var conductEvent = Assert.Single(fixture.Events);
        Assert.StartsWith($"POST_ADOPTION_REGRESSION_REVERT_HELD landing={Landing} ", conductEvent);
        Assert.Contains("reason=\"merge conflict\"", conductEvent);
    }

    [Theory]
    [InlineData(null, true, "no-landing-commit")]
    [InlineData(Landing, false, "no-adoption-baseline")]
    public void UnknownLandingCommitOrMissingBaselineRecordsInactiveAndNeverReverts(
        string? landing, bool hasBaseline, string reason)
    {
        var fixture = new Incident();
        var guard = fixture.CreateGuard(landing, hasBaseline ? Eligible("one", "two") : null);

        Assert.Null(guard.ObserveTick(SharedHolds(), false, true, 2, AdoptedAt.AddMinutes(1)));
        Assert.Null(guard.ObserveTick(SharedHolds(), false, true, 2, AdoptedAt.AddMinutes(2)));
        Assert.Equal($"POST_ADOPTION_GUARD_INACTIVE reason={reason} landing={landing ?? "unknown"}",
            Assert.Single(fixture.Diagnostics));
        Assert.Empty(fixture.Reverts);
        Assert.Empty(fixture.Events);
    }

    [Fact]
    public void ConductorTickPassesHoldDecisionsGateStateAndVerifiedCountToTheGuardSeam()
    {
        var (kernel, goal) = ConductorDriverTests.SimpleGoal();
        ConductorDriverTests.PassVerification(kernel, goal, goal.Tasks.Single());
        var otherVerified = GoalLifecycleCommands.CreateAndActivateSimpleGoal(
            kernel, ConductorDriverTests.DefaultAgents(), "Second verified goal");
        ConductorDriverTests.PassVerification(kernel, otherVerified, otherVerified.Tasks.Single());
        var gateGoal = kernel.CreateGoal("Goal occupying a gate slot");
        var root = Directory.CreateTempSubdirectory("mcg-regression-guard-");
        try
        {
            var coordinator = ConductorDriverTestHelpers.SeedLiveAcceptanceAttempt(root.FullName, gateGoal);
            Assert.Single(coordinator.GetAllCapacityReservingAttempts());
            var lifecycleReads = 0;
            var driver = new ConductorDriver(
                _ => ++lifecycleReads == 1 ? GoalLifecycleFacts.None : new(IsBlocked: true),
                () => 0, _ => root.FullName, _ => DispatchStartOutcome.Started(), null, null,
                _ => throw new InvalidOperationException("A blocked goal must not run inline acceptance."),
                null, null, null, (_, _, _) => 0, null,
                _ => throw new InvalidOperationException("A blocked goal must not rebase."),
                (_, _) => throw new InvalidOperationException("A blocked goal must not land."),
                null, _ => { }, _ => throw new InvalidOperationException("A blocked goal must not be cleaned up."),
                (_, _, _) => { }, _ => null,
                runAcceptanceVerificationWithSlot: (_, _) =>
                    throw new InvalidOperationException("A blocked goal must not run parallel acceptance."),
                getAcceptanceSlotCount: _ => 2, parallelAcceptanceAttemptCoordinator: coordinator,
                utcNow: () => AdoptedAt);
            var observer = new RecordingObserver();
            PostAdoptionRegressionGuard.Attach(driver, observer);
            driver.BeginTick(kernel, 7);

            var result = driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Conservative);

            var held = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
            var decision = Assert.IsType<PolicyDecisionRecord>(held.Decision);
            Assert.Equal("Hold", decision.Action);
            Assert.Equal("no-parallel-acceptance-candidate", decision.DiscriminatingEvidence);
            var seen = Assert.Single(observer.Results);
            Assert.Equal(7, seen.Tick);
            Assert.Equal(AdoptedAt, seen.At);
            Assert.Equal(goal.Id.Value, seen.GoalId);
            Assert.Same(decision, seen.Decision);
            Assert.True(seen.GateRunning);
            Assert.True(seen.GateSlotFree);
            Assert.Equal(2, seen.VerifiedGoalCount);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void BaselineSnapshotRoundTripsEligibleAndHeldEntriesAndRejectsMissingOrMalformedFiles()
    {
        using var fixture = new Registration();
        Assert.Null(Snapshot.Read(fixture.DirectoryPath));
        var hold = Hold("existing") with { Facts = [new("first", "1"), new("second", "2")] };
        fixture.Seed(Prior, new("one", true, null), new("two", false, hold));

        var doc = Assert.IsType<Snapshot.Document>(Snapshot.Read(fixture.DirectoryPath));
        Assert.Equal(1, doc.Version);
        Assert.Equal(Prior, doc.BuildCommit);
        Assert.Equal(AdoptedAt.AddMinutes(-1), doc.TickAt);
        Assert.Collection(doc.Goals,
            entry => Assert.Equal(new GoalDecision("one", true, null), entry),
            entry =>
            {
                Assert.Equal("two", entry.GoalId);
                Assert.False(entry.EligibleBeforeAdoption);
                var decision = Assert.IsType<PolicyDecisionRecord>(entry.Decision);
                Assert.Equal(hold with { Facts = decision.Facts }, decision);
                Assert.Equal(hold.Facts.ToArray(), decision.Facts.ToArray());
            });

        File.WriteAllText(fixture.PathName, "{");
        Assert.Null(Snapshot.Read(fixture.DirectoryPath));
        foreach (var invalid in new[]
        {
            doc with { Version = 2 },
            doc with { Goals = [doc.Goals[0], doc.Goals[0]] },
            doc with { Goals = [doc.Goals[1] with { EligibleBeforeAdoption = true }] }
        })
        {
            File.WriteAllText(fixture.PathName, System.Text.Json.JsonSerializer.Serialize(invalid));
            Assert.Null(Snapshot.Read(fixture.DirectoryPath));
        }
    }

    [Fact]
    public void RegistrationWithSnapshotFromPriorBuildRevertsRunningBuildOnceForSharedNewHold()
    {
        using var fixture = new Registration();
        fixture.Seed(Prior, Eligible("one", "two"));
        var observer = fixture.Register();
        SharedTicks(observer);
        Assert.Equal(Running, Assert.Single(fixture.Reverts));
        Assert.Single(fixture.Details, d =>
            d.StartsWith($"POST_ADOPTION_REGRESSION_REVERTED landing={Running} ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("same-build")]
    [InlineData("missing")]
    [InlineData("empty")]
    public void RegistrationWithSameBuildMissingOrEmptySnapshotRecordsNoAdoptionBaseline(string scenario)
    {
        using var fixture = new Registration();
        if (scenario == "same-build") fixture.Seed(Running.ToUpperInvariant(), Eligible("one", "two"));
        if (scenario == "empty") fixture.Seed(Prior);
        SharedTicks(fixture.Register());
        Assert.Equal($"POST_ADOPTION_GUARD_INACTIVE reason=no-adoption-baseline landing={Running}",
            Assert.Single(fixture.Details, d => d.StartsWith("POST_ADOPTION_GUARD_INACTIVE ", StringComparison.Ordinal)));
        Assert.Empty(fixture.Reverts);
        if (scenario == "missing") Assert.False(File.Exists(fixture.PathName));
    }

    [Fact]
    public void RegistrationDoesNotRevertGoalSpecificOrPreexistingSharedHold()
    {
        using var fixture = new Registration();
        fixture.Seed(Prior, new("one", true, null), new("two", true, null), Held("three", "shared blocker"));
        var observer = fixture.Register();
        observer.ObserveGoalResult(1, AdoptedAt.AddMinutes(1), "one", Hold("specific"), false, false, 0);
        SharedTicks(observer, 2);
        Assert.DoesNotContain(fixture.Details, d => d.StartsWith("POST_ADOPTION_GUARD_INACTIVE ", StringComparison.Ordinal));
        Assert.Empty(fixture.Reverts);
    }

    [Fact]
    public void SnapshotIsPreservedDuringOpenAdoptionWindowAndReplacedAfterItCloses()
    {
        using var fixture = new Registration();
        fixture.Seed(Prior, Eligible("previous"));
        var original = File.ReadAllBytes(fixture.PathName);
        var observer = fixture.Register();
        observer.ObserveGoalResult(1, AdoptedAt, "early", null, false, false, 0);
        observer.ObserveGoalResult(2, AdoptedAt.AddMinutes(1), "later", null, false, false, 0);
        Assert.Equal(original, File.ReadAllBytes(fixture.PathName));

        var at = AdoptedAt.AddMinutes(31);
        observer.ObserveGoalResult(3, at, "latest", Hold("temporary"), false, false, 0);
        observer.ObserveGoalResult(3, at, "latest", null, false, false, 0);
        observer.ObserveGoalResult(4, at.AddMinutes(1), "pending", null, false, false, 0);
        var doc = Assert.IsType<Snapshot.Document>(Snapshot.Read(fixture.DirectoryPath));
        Assert.Equal(Running, doc.BuildCommit);
        Assert.Equal(at, doc.TickAt);
        Assert.Equal(new GoalDecision("latest", true, null), Assert.Single(doc.Goals));
        observer.ObserveGoalResult(6, at.AddMinutes(2), "after-gap", null, false, false, 0);
        Assert.Empty(Assert.IsType<Snapshot.Document>(Snapshot.Read(fixture.DirectoryPath)).Goals);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RegistrationBeforeAdoptionWaitsForSuccessorBuildAndPreservesBaseline(bool sameBuild)
    {
        using var fixture = new Registration();
        fixture.Seed(sameBuild ? Running : Prior, Eligible("one", "two"));
        var original = File.ReadAllBytes(fixture.PathName);
        var successor = new string('c', 40);
        fixture.Append("LOOP_RELAUNCH_SCHEDULED tick=1 goal=one");
        fixture.Append("LOOP_HANDOFF attempt=2");
        var observer = fixture.Register();
        SharedTicks(observer);
        Assert.Equal(original, File.ReadAllBytes(fixture.PathName));

        fixture.Append($"ACTIVATION_ADOPTED adoptedCommit={successor}");
        SharedTicks(observer, 4);
        Assert.Empty(fixture.Reverts);
        Assert.Equal(original, File.ReadAllBytes(fixture.PathName));

        fixture.Append($"SUPERVISOR_BUILD {{\"commitSha\":\"{successor}\"}}");
        SharedTicks(observer, 7);
        Assert.Equal(successor, Assert.Single(fixture.Reverts));
        Assert.Equal(original, File.ReadAllBytes(fixture.PathName));

        observer.ObserveGoalResult(10, AdoptedAt.AddMinutes(34), "latest", null, false, false, 0);
        observer.ObserveGoalResult(11, AdoptedAt.AddMinutes(35), "pending", null, false, false, 0);
        var saved = Assert.IsType<Snapshot.Document>(Snapshot.Read(fixture.DirectoryPath));
        Assert.Equal(successor, saved.BuildCommit);
        Assert.Equal("latest", Assert.Single(saved.Goals).GoalId);
    }

    [Fact]
    public void BuildAfterUnrelatedAdoptionPublishesItsOwnSnapshotWithoutReverting()
    {
        using var fixture = new Registration();
        fixture.Seed(Prior, Eligible("one", "two"));
        var restart = new string('c', 40);
        fixture.Append($"SUPERVISOR_BUILD {{\"commitSha\":\"{restart}\"}}");

        SharedTicks(fixture.Register(), 4);

        Assert.Empty(fixture.Reverts);
        var saved = Assert.IsType<Snapshot.Document>(Snapshot.Read(fixture.DirectoryPath));
        Assert.Equal(restart, saved.BuildCommit);
        Assert.Equal(AdoptedAt.AddMinutes(5), saved.TickAt);
    }

    [Fact]
    public void ExpiredHandoffResumesPublicationAndNextAdoptionUsesLatestSnapshot()
    {
        using var fixture = new Registration();
        fixture.Seed(Prior, Eligible("one", "two"));
        var observer = fixture.Register();
        fixture.Append($"ACTIVATION_ADOPTED adoptedCommit={new string('c', 40)}");
        SharedTicks(observer, 4);
        Assert.Equal(Prior, Assert.IsType<Snapshot.Document>(Snapshot.Read(fixture.DirectoryPath)).BuildCommit);

        SharedTicks(observer, 34);
        Assert.Empty(fixture.Reverts);
        var saved = Assert.IsType<Snapshot.Document>(Snapshot.Read(fixture.DirectoryPath));
        Assert.Equal(Running, saved.BuildCommit);
        Assert.Equal(AdoptedAt.AddMinutes(35), saved.TickAt);
        Assert.Equal(2, saved.Goals.Length);
        Assert.All(saved.Goals, goal => Assert.False(goal.EligibleBeforeAdoption));

        var successor = new string('d', 40);
        fixture.Append($"ACTIVATION_ADOPTED adoptedCommit={successor}", 37);
        fixture.Append($"SUPERVISOR_BUILD {{\"commitSha\":\"{successor}\"}}", 37);
        SharedTicks(observer, 38);
        Assert.Empty(fixture.Reverts);
        Assert.DoesNotContain(fixture.Details, detail => detail.Contains($"landing={successor}") &&
            detail.Contains("POST_ADOPTION_GUARD_INACTIVE"));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(10)]
    [InlineData(17)]
    public void HeldRelaunchExpiresAfterLastActivityAndNextAdoptionUsesLatestSnapshot(int lastActivity)
    {
        using var fixture = new Registration();
        fixture.Seed(Prior, Eligible("one", "two"));
        var observer = fixture.Register();
        fixture.Append("LOOP_RELAUNCH_SCHEDULED tick=1 goal=one");
        fixture.Append("LOOP_RELAUNCH_HELD reason=busy");
        if (lastActivity >= 10) fixture.Append("LOOP_HANDOFF attempt=2", 10);
        if (lastActivity == 17) fixture.Append("PHASE_PROGRESS goal=one", 17);

        SharedTicks(observer, lastActivity + 28);
        Assert.Equal(Prior, Assert.IsType<Snapshot.Document>(Snapshot.Read(fixture.DirectoryPath)).BuildCommit);
        SharedTicks(observer, lastActivity + 31);
        Assert.Empty(fixture.Reverts);
        var saved = Assert.IsType<Snapshot.Document>(Snapshot.Read(fixture.DirectoryPath));
        Assert.Equal(Running, saved.BuildCommit);
        Assert.Equal(AdoptedAt.AddMinutes(lastActivity + 32), saved.TickAt);
        Assert.Equal(2, saved.Goals.Length);
        Assert.All(saved.Goals, goal => Assert.False(goal.EligibleBeforeAdoption));

        var successor = new string('d', 40);
        fixture.Append($"ACTIVATION_ADOPTED adoptedCommit={successor}", lastActivity + 34);
        fixture.Append($"SUPERVISOR_BUILD {{\"commitSha\":\"{successor}\"}}", lastActivity + 34);
        SharedTicks(observer, lastActivity + 35);
        Assert.Empty(fixture.Reverts);
        Assert.DoesNotContain(fixture.Details, detail => detail.Contains($"landing={successor}") &&
            detail.Contains("POST_ADOPTION_GUARD_INACTIVE"));
    }

    [Fact]
    public void RotationDuringAdoptionStillRevertsOnceAfterArchiveExpires()
    {
        using var fixture = new Registration();
        fixture.Seed(Prior, Eligible("one", "two"));
        var observer = fixture.Register();
        var archive = fixture.RotateLog();
        SharedTicks(observer);
        File.Delete(archive);
        SharedTicks(observer, 4);

        Assert.Equal(Running, Assert.Single(fixture.Reverts));
        Assert.Equal(Prior, Assert.IsType<Snapshot.Document>(Snapshot.Read(fixture.DirectoryPath)).BuildCommit);
        Assert.DoesNotContain(fixture.Details, detail => detail.Contains("no-landing-commit"));
    }

    [Fact]
    public void RotationAfterAdoptionKeepsPublishingEvenAfterArchiveExpires()
    {
        using var fixture = new Registration();
        fixture.Seed(Prior, Eligible("one", "two"));
        var observer = fixture.Register();
        SharedTicks(observer, 31);
        var archive = fixture.RotateLog();
        var restarted = fixture.Register();
        SharedTicks(restarted, 34);
        var rotated = Assert.IsType<Snapshot.Document>(Snapshot.Read(fixture.DirectoryPath));
        Assert.Equal(Running, rotated.BuildCommit);
        Assert.Equal(AdoptedAt.AddMinutes(35), rotated.TickAt);

        File.Delete(archive);
        SharedTicks(restarted, 37);
        var latest = Assert.IsType<Snapshot.Document>(Snapshot.Read(fixture.DirectoryPath));
        Assert.Equal(Running, latest.BuildCommit);
        Assert.Equal(AdoptedAt.AddMinutes(38), latest.TickAt);
        Assert.DoesNotContain(fixture.Details, detail => detail.Contains("no-landing-commit"));
        Assert.Empty(fixture.Reverts);
    }

    private static readonly string Prior = new('a', 40);
    private static readonly string Running = new('b', 40);

    private static void SharedTicks(IPostAdoptionRegressionTickObserver observer, int first = 1)
    {
        for (var tick = first; tick <= first + 2; tick++)
        {
            observer.ObserveGoalResult(tick, AdoptedAt.AddMinutes(tick), "one", Hold("shared blocker"), false, false, 0);
            observer.ObserveGoalResult(tick, AdoptedAt.AddMinutes(tick), "two", Hold("shared blocker"), false, false, 0);
        }
    }

    private sealed class Registration : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mcg-adoption-");
        private readonly OrchestratorWorkspace _workspace;
        internal string DirectoryPath => _workspace.OrchestratorDirectory;
        internal string PathName => Path.Combine(DirectoryPath, Snapshot.FileName);
        internal List<string?> Reverts { get; } = [];
        internal IEnumerable<string> Details => File.ReadLines(_workspace.ConductEventsLogPath)
            .Select(line => System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(line)
                .GetProperty("detail").GetString() ?? "");

        internal Registration()
        {
            _workspace = OrchestratorWorkspace.ForDirectory(_root.FullName);
            var writer = new ConductEventLogWriter(_workspace.ConductEventsLogPath);
            writer.Append("build", null, $"SUPERVISOR_BUILD {{\"commitSha\":\"{Running}\"}}", AdoptedAt);
            writer.Append("activation", null, $"ACTIVATION_ADOPTED adoptedCommit={Running}", AdoptedAt);
        }

        internal string RotateLog()
        {
            var active = _workspace.ConductEventsLogPath;
            var archive = Path.Combine(Path.GetDirectoryName(active)!,
                Path.GetFileNameWithoutExtension(active) + "-20261121123100" + Path.GetExtension(active));
            File.Move(active, archive);
            File.WriteAllText(active, "");
            return archive;
        }

        internal void Append(string detail, int minute = 3) =>
            new ConductEventLogWriter(_workspace.ConductEventsLogPath).Append("activation", null, detail, AdoptedAt.AddMinutes(minute));

        internal void Seed(string commit, params GoalDecision[] goals) =>
            Assert.True(Snapshot.TryWrite(DirectoryPath, new(1, commit, AdoptedAt.AddMinutes(-1), goals)));

        internal IPostAdoptionRegressionTickObserver Register() =>
            Assert.IsAssignableFrom<IPostAdoptionRegressionTickObserver>(
                PostAdoptionRegressionGuard.Register(_workspace, (_, _, commit) =>
                {
                    Reverts.Add(commit);
                    return new(ActivationFailedMainRevert.Outcome.Reverted, RevertCommit: "revert-sha");
                }));

        public void Dispose() => _root.Delete(recursive: true);
    }

    private static GoalDecision[] Eligible(params string[] ids) =>
        ids.Select(id => new GoalDecision(id, EligibleBeforeAdoption: true, Decision: null)).ToArray();

    private static GoalDecision[] SharedHolds() =>
        [Held("one", "shared blocker"), Held("two", "shared blocker")];

    private static GoalDecision Held(string id, string reason) => new(id, false, Hold(reason));

    private static PolicyDecisionRecord Hold(string reason) =>
        new("solo-landing-admission", "Hold", 1, "no-parallel-acceptance-candidate", reason, []);

    private sealed class Incident(ActivationFailedMainRevert.Result? result = null)
    {
        internal List<string?> Reverts { get; } = [];
        internal List<string> Events { get; } = [];
        internal List<string> Diagnostics { get; } = [];

        internal PostAdoptionRegressionGuard CreateGuard(string? landing, IReadOnlyList<GoalDecision>? baseline) =>
            new(landing, baseline, AdoptedAt, new PostAdoptionRegressionReverter(null, null, Events.Add, (_, _, commit) =>
            {
                Reverts.Add(commit);
                return result ?? new(ActivationFailedMainRevert.Outcome.Reverted, RevertCommit: "revert-sha");
            }), Diagnostics.Add);
    }

    private sealed class RecordingObserver : IPostAdoptionRegressionTickObserver
    {
        internal sealed record Observation(int Tick, DateTimeOffset At, string GoalId, PolicyDecisionRecord? Decision,
            bool GateRunning, bool GateSlotFree, int VerifiedGoalCount);

        internal List<Observation> Results { get; } = [];

        public void ObserveGoalResult(int tick, DateTimeOffset now, string goalId, PolicyDecisionRecord? decision,
            bool gateRunning, bool gateSlotFree, int verifiedGoalCount) =>
            Results.Add(new(tick, now, goalId, decision, gateRunning, gateSlotFree, verifiedGoalCount));
    }
}
