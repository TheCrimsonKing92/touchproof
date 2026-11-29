using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: injected clock, per-test kernel and private temporary stores.
public sealed class ConductorStewardCaseGTriggerTests
{
    [Xunit.Fact]
    public async Task Queued_behind_other_live_occupants_at_width_emits_nothing()
    {
        using var h = new StewardCaseGHarness(queuedBehindOtherOccupants: _ => true);
        Assert.True(ConductorStewardCaseG.IsStranded(h.Goal, h.Target, h.Clock.UtcNow));
        Assert.Empty(h.CaseG.Detect(h.Goal, h.Clock.UtcNow));

        h.Host.ServiceTick(h.Kernel);

        Assert.Empty(await h.Intents.ListForGoalAsync(h.Goal.Id.Value));
        Assert.Equal(0, CountStoredTriggers(h));
    }

    [Xunit.Theory]
    [Xunit.InlineData("solo", 1)]
    [Xunit.InlineData("solo", 2)]
    [Xunit.InlineData("cohort-root", 1)]
    [Xunit.InlineData("main-full-verification", 1)]
    [Xunit.InlineData("live-gate-process", 1)]
    public async Task Capacity_held_queued_goal_emits_no_trigger(string scenario, int configuredWidth)
    {
        using var h = new StewardCaseGHarness();
        Assert.Single(h.CaseG.Detect(h.Goal, h.Clock.UtcNow));
        var census = BuildCensus(scenario, "other-goal");
        Assert.False(ConductorBatchLoop.DecideLiveAcceptanceAdmission(census, width: 1).IsAdmitted);
        h.Host.UseAcceptanceOccupants(() => (census, configuredWidth), _ => 1);

        h.Host.ServiceTick(h.Kernel);

        Assert.Empty(await h.Intents.ListForGoalAsync(h.Goal.Id.Value));
        Assert.Equal(0, CountStoredTriggers(h));
        Assert.False(File.Exists(h.ConductPath));
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public async Task Unavailable_process_probe_preserves_a_confirmed_capacity_hold(bool hasOpenTrigger)
    {
        using var h = new StewardCaseGHarness();
        var trigger = Assert.Single(h.CaseG.Detect(h.Goal, h.Clock.UtcNow));
        if (hasOpenTrigger) h.Triggers.Observe(trigger);
        h.Host.UseAcceptanceOccupants(() => (LiveAcceptanceOccupantListing.CaptureStewardAcceptanceOccupants(
            () => [SoloAttempt("other-goal")], () => new([]),
            probe: () => throw new GateLoadContextProbe.LoadProbeUnavailableException("test-probe-unavailable")), 1));

        h.Host.ServiceTick(h.Kernel);

        Assert.Equal(hasOpenTrigger ? 1 : 0, CountStoredTriggers(h));
        if (hasOpenTrigger) AssertNoAction(h, trigger);
        Assert.Empty(h.Triggers.SubmittedRoutes());
        Assert.Empty(await h.Intents.ListForGoalAsync(h.Goal.Id.Value));
        var conduct = File.ReadAllText(h.ConductPath);
        Assert.Contains("case=G reason=live-census-unavailable error=test-probe-unavailable", conduct);
        Assert.DoesNotContain("steward-owner-question", conduct);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public async Task Unavailable_census_leaves_trigger_pending_until_capture_recovers(bool attemptReadFails)
    {
        using var h = new StewardCaseGHarness();
        var trigger = Assert.Single(h.CaseG.Detect(h.Goal, h.Clock.UtcNow));
        h.Triggers.Observe(trigger);
        h.Host.UseAcceptanceOccupants(() => (LiveAcceptanceOccupantListing.CaptureStewardAcceptanceOccupants(
            () => attemptReadFails ? throw new InvalidDataException("test-attempt-read-failed") : [],
            () => new([]), probe: () => throw new IOException("test-probe-read-failed")), 1));

        h.Host.ServiceTick(h.Kernel);

        Assert.Equal("pending", h.Triggers.Observe(trigger).Status);
        Assert.Empty(h.Triggers.SubmittedRoutes());
        Assert.Empty(await h.Intents.ListForGoalAsync(h.Goal.Id.Value));
        var diagnostic = Assert.Single(File.ReadAllLines(h.ConductPath));
        var error = attemptReadFails ? "test-attempt-read-failed" : "test-probe-read-failed";
        Assert.Contains($"case=G reason=live-census-unavailable error={error}", diagnostic);

        h.Host.UseAcceptanceOccupants(() => (BuildCensus("empty", "other-goal"), 1));
        h.Host.ServiceTick(h.Kernel);

        var route = Assert.Single(h.Triggers.SubmittedRoutes());
        Assert.Equal("route-submitted", route.Outcome);
        Assert.Equal(Assert.Single(await h.Intents.ListForGoalAsync(h.Goal.Id.Value)).Id, route.IntentId);
        Assert.Equal(1, CountStoredTriggers(h));
    }

    [Xunit.Theory]
    [Xunit.InlineData("empty", false, 1)]
    [Xunit.InlineData("pending", false, 1)]
    [Xunit.InlineData("solo", true, 1)]
    [Xunit.InlineData("cohort-root", true, 1)]
    [Xunit.InlineData("live-gate-process", true, 1)]
    [Xunit.InlineData("main-full-verification", false, 2)]
    public async Task Verifying_goal_without_live_or_admissible_gate_emits_one_trigger(string scenario, bool own, int width)
    {
        using var h = new StewardCaseGHarness();
        var census = BuildCensus(scenario, own ? h.Goal.Id.Value.ToUpperInvariant() : "other-goal");
        h.Host.UseAcceptanceOccupants(() => (census, width));
        if (scenario == "pending")
            h.Triggers.Observe(Assert.Single(h.CaseG.Detect(h.Goal, h.Clock.UtcNow)));

        h.Host.ServiceTick(h.Kernel);
        h.Host.ServiceTick(h.Kernel);

        var intent = Assert.Single(await h.Intents.ListForGoalAsync(h.Goal.Id.Value));
        var stored = Assert.Single(h.Triggers.SubmittedRoutes());
        Assert.Equal(1, CountStoredTriggers(h));
        Assert.Equal(h.Target.Id.Value, stored.Trigger.TaskId);
        Assert.Equal("serviced", stored.Status);
        Assert.Equal("route-submitted", stored.Outcome);
        Assert.Equal(intent.Id, stored.IntentId);
        Assert.DoesNotContain("steward-owner-question", File.ReadAllText(h.ConductPath));
    }

    [Xunit.Theory]
    [Xunit.InlineData("live-solo-gate", "live-gate-started")]
    [Xunit.InlineData("grouped-gate", "live-gate-started")]
    [Xunit.InlineData("capacity-hold", "queued-behind-occupants")]
    public async Task Stored_trigger_closes_as_no_action_when_gate_starts_or_capacity_holds(string scenario, string reason)
    {
        using var h = new StewardCaseGHarness();
        var trigger = Assert.Single(h.CaseG.Detect(h.Goal, h.Clock.UtcNow));
        Assert.Equal("pending", h.Triggers.Observe(trigger).Status);
        var earlier = trigger with { TaskId = h.Goal.Tasks[0].Id.Value };
        Assert.Equal("pending", h.Triggers.Observe(earlier).Status);
        h.HasLiveGate = scenario == "live-solo-gate";
        h.InGroupedGate = scenario == "grouped-gate";
        if (scenario == "capacity-hold")
            h.Host.UseAcceptanceOccupants(() => (BuildCensus("main-full-verification", "other-goal"), 1));
        if (h.HasLiveGate)
            h.Kernel.RecordGoalPolicyDecision(h.Goal.Id, "Acceptance gate started");

        h.Host.ServiceTick(h.Kernel);
        AssertNoAction(h, trigger);
        AssertNoAction(h, earlier);
        Assert.Empty(h.Triggers.SubmittedRoutes());
        Assert.Empty(await h.Intents.ListForGoalAsync(h.Goal.Id.Value));

        var firstTick = File.ReadAllLines(h.ConductPath);
        Assert.Equal(2, firstTick.Length);
        Assert.All(firstTick, line => Assert.Contains($"kind=no-action case=G reason={reason}", line));
        Assert.DoesNotContain(firstTick, line => line.Contains("steward-owner-question", StringComparison.Ordinal));

        h.Host.ServiceTick(h.Kernel);

        AssertNoAction(h, trigger);
        AssertNoAction(h, earlier);
        Assert.Empty(h.Triggers.SubmittedRoutes());
        Assert.Empty(await h.Intents.ListForGoalAsync(h.Goal.Id.Value));
        Assert.Equal(0, h.Model.Calls);
        Assert.Equal(firstTick, File.ReadAllLines(h.ConductPath));
    }

    [Xunit.Fact]
    public async Task Applied_route_trigger_raises_no_owner_question_while_capacity_held()
    {
        using var h = new StewardCaseGHarness();
        var trigger = Assert.Single(h.CaseG.Detect(h.Goal, h.Clock.UtcNow));
        var applied = h.Triggers.Observe(trigger with { OccurredAt = trigger.OccurredAt.AddMinutes(-1) });
        h.Triggers.MarkServiced(applied.Key, "route-submitted", "previous-intent");
        h.Triggers.MarkRouteApplied(applied.Key);
        var open = trigger with { TaskId = h.Goal.Tasks[0].Id.Value };
        h.Triggers.Observe(open);
        h.Host.UseAcceptanceOccupants(() => (BuildCensus("cohort-root", "other-goal"), 1));

        h.Host.ServiceTick(h.Kernel);

        var stored = h.Triggers.Observe(trigger);
        Assert.Equal("serviced", stored.Status);
        Assert.Equal("route-applied", stored.Outcome);
        Assert.False(stored.RepeatQuestionRaised);
        AssertNoAction(h, open);
        Assert.Empty(await h.Intents.ListForGoalAsync(h.Goal.Id.Value));
        Assert.DoesNotContain("steward-owner-question", File.ReadAllText(h.ConductPath));
    }

    [Xunit.Fact]
    public async Task Recent_progress_alone_leaves_an_open_trigger_pending()
    {
        using var h = new StewardCaseGHarness();
        var trigger = Assert.Single(h.CaseG.Detect(h.Goal, h.Clock.UtcNow));
        h.Triggers.Observe(trigger);
        h.Kernel.RecordGoalPolicyDecision(h.Goal.Id, "Acceptance observation changed");

        h.Host.ServiceTick(h.Kernel);

        Assert.Equal("pending", h.Triggers.Observe(trigger).Status);
        Assert.Empty(await h.Intents.ListForGoalAsync(h.Goal.Id.Value));
        Assert.False(File.Exists(h.ConductPath));
    }

    [Xunit.Fact]
    public void Admission_and_case_G_share_one_occupant_listing()
    {
        var attempt = SoloAttempt("other-goal");
        var attempts = new[] { attempt };
        var attemptIds = new HashSet<string>([attempt.AttemptId]);
        var cohorts = new ConductorAcceptanceCapacitySnapshot([CohortRoot("also-other")]);
        GateLoadContextProbe.LiveGateOccupant[] gates =
        [
            LiveGate(4201, "other-goal", attempt.AttemptId),
            LiveGate(4202, null, "main-run"),
            LiveGate(4203, "third-goal")
        ];
        var listed = LiveAcceptanceOccupantListing.ListLiveAcceptanceOccupants(attempts, attemptIds, cohorts, gates, "main-run");
        var census = ConductorBatchLoop.BuildLiveAcceptanceCensus(attempts, attemptIds, cohorts, gates, "main-run");
        var waitingGoal = new GoalId("waiting");

        Assert.Equal(4, listed.Count);
        Assert.Equal(listed.Select(entry => entry.Label), census.Occupants);
        Assert.Equal(listed.Count, census.OccupiedCount);
        Assert.False(ConductorBatchLoop.DecideLiveAcceptanceAdmission(census, width: 4).IsAdmitted);
        Assert.True(ConductorStewardCaseG.IsQueuedBehindOtherOccupants(waitingGoal, census, acceptanceWidth: 4));
        Assert.True(ConductorBatchLoop.DecideLiveAcceptanceAdmission(census, width: 5).IsAdmitted);
        Assert.False(ConductorStewardCaseG.IsQueuedBehindOtherOccupants(waitingGoal, census, acceptanceWidth: 5));
    }

    private static ConductorBatchLoop.LiveAcceptanceCensus BuildCensus(string scenario, string goalId)
    {
        ConductorParallelAcceptanceAttempt[] attempts = scenario == "solo" ? [SoloAttempt(goalId)] : [];
        return ConductorBatchLoop.BuildLiveAcceptanceCensus(attempts,
            attempts.Select(attempt => attempt.AttemptId).ToHashSet(StringComparer.Ordinal),
            new ConductorAcceptanceCapacitySnapshot(scenario == "cohort-root" ? [CohortRoot(goalId)] : []),
            scenario == "live-gate-process" ? [LiveGate(4201, goalId)] : [],
            scenario == "main-full-verification" ? "main-run" : null);
    }

    private static ConductorParallelAcceptanceAttempt SoloAttempt(string goalId) => new(
        "attempt-1", goalId, "test", 0, "branch", "main", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
        4200, ConductorParallelAcceptanceAttemptOutcome.Running,
        "stdout", "stderr", "exit", "heartbeat", "result", "metadata");

    private static ConductorAcceptanceCapacityRoot CohortRoot(string goalId) =>
        new("cohort-1", new HashSet<string>([goalId, "cohort-peer"], StringComparer.Ordinal));

    private static GateLoadContextProbe.LiveGateOccupant LiveGate(int pid, string? goalId, string? runId = null) =>
        new(pid, goalId, 0, TimeSpan.Zero, RunClass: GateHeartbeatRunClass.Acceptance, RunId: runId);

    private static long CountStoredTriggers(StewardCaseGHarness h)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = h.TriggerPath,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM steward_triggers WHERE goal_id = $goal AND kind = $kind";
        command.Parameters.AddWithValue("$goal", h.Goal.Id.Value);
        command.Parameters.AddWithValue("$kind", nameof(ConductorStewardTriggerKind.VerifyingWithoutLiveGate));
        return (long)command.ExecuteScalar()!;
    }

    private static void AssertNoAction(StewardCaseGHarness h, ConductorStewardTrigger trigger)
    {
        var stored = h.Triggers.Observe(trigger);
        Assert.Equal("serviced", stored.Status);
        Assert.Equal("no-action", stored.Outcome);
        Assert.Null(stored.IntentId);
    }

    [Xunit.Fact]
    public void Fifth_source_false_null_or_throwing_keeps_today_behaviour()
    {
        Func<GoalId, bool>?[] availableSources = [_ => false, null];
        foreach (var source in availableSources)
        {
            using var h = new StewardCaseGHarness(queuedBehindOtherOccupants: source);
            var trigger = Assert.Single(h.CaseG.Detect(h.Goal, h.Clock.UtcNow));
            Assert.Equal(ConductorStewardTriggerKind.VerifyingWithoutLiveGate, trigger.Kind);
        }

        using var unavailable = new StewardCaseGHarness(
            queuedBehindOtherOccupants: _ => throw new IOException("unreadable acceptance occupants"));
        Assert.Empty(unavailable.CaseG.Detect(unavailable.Goal, unavailable.Clock.UtcNow));
    }

    [Xunit.Fact]
    public void Quiet_verifying_goal_emits_G_for_last_completed_task()
    {
        using var h = new StewardCaseGHarness();
        var trigger = Assert.Single(h.CaseG.Detect(h.Goal, h.Clock.UtcNow));
        Assert.Equal(ConductorStewardTriggerKind.VerifyingWithoutLiveGate, trigger.Kind);
        Assert.Equal("G", trigger.CaseLetter);
        Assert.Equal(h.Target.Id.Value, trigger.TaskId);
        Assert.Equal(StewardCaseGHarness.Sha, trigger.CandidateSha);
        Assert.Equal(h.QuietSince, trigger.OccurredAt);
        Assert.Contains("steward-case=G", trigger.EvidenceReferences);
        Assert.Contains($"quiet-since={h.QuietSince:O}", trigger.EvidenceReferences);
        Assert.Contains($"branch-head={StewardCaseGHarness.Sha}", trigger.EvidenceReferences);
        Assert.Equal(StewardCaseGHarness.WorkerResult, trigger.WorkerResult);
        var note = ConductorStewardCaseG.ComposeNote(trigger, trigger.WorkerResult);
        Assert.Contains(h.Goal.Id.Value, note);
        Assert.Contains("minutes quiet=31", note);
        Assert.Contains("threshold=30 minutes", note);
        Assert.Contains("Completed=3", note);
        Assert.Contains("no live acceptance attempt", note);
        Assert.Contains("no landing evidence", note);
        Assert.EndsWith("\n\n--- Developer WORKER_RESULT (verbatim) ---\n" +
            StewardCaseGHarness.WorkerResult, note);
    }

    [Xunit.Theory]
    [Xunit.InlineData("live")]
    [Xunit.InlineData("grouped")]
    [Xunit.InlineData("29-minutes")]
    [Xunit.InlineData("recent-event")]
    [Xunit.InlineData("assigned")]
    [Xunit.InlineData("running")]
    [Xunit.InlineData("verified")]
    [Xunit.InlineData("landed")]
    [Xunit.InlineData("null-head")]
    [Xunit.InlineData("null-live")]
    [Xunit.InlineData("throw-live")]
    [Xunit.InlineData("null-grouped")]
    [Xunit.InlineData("throw-grouped")]
    [Xunit.InlineData("null-landing")]
    [Xunit.InlineData("throw-landing")]
    [Xunit.InlineData("null-head-source")]
    [Xunit.InlineData("throw-head")]
    [Xunit.InlineData("empty-timeline")]
    [Xunit.InlineData("no-completed")]
    public void Ineligible_state_or_unavailable_source_emits_nothing(string scenario)
    {
        using var h = new StewardCaseGHarness();
        Assert.Single(h.CaseG.Detect(h.Goal, h.Clock.UtcNow));
        Func<GoalId, bool>? live = _ => scenario == "live";
        Func<GoalId, bool>? grouped = _ => scenario == "grouped";
        Func<Goal, bool>? landing = _ => scenario == "landed";
        Func<Goal, string?>? head = _ => scenario == "null-head" ? null : StewardCaseGHarness.Sha;
        if (scenario == "null-live") live = null;
        if (scenario == "throw-live") live = _ => throw new IOException("unreadable live attempt");
        if (scenario == "null-grouped") grouped = null;
        if (scenario == "throw-grouped") grouped = _ => throw new IOException("unreadable grouped attempt");
        if (scenario == "null-landing") landing = null;
        if (scenario == "throw-landing") landing = _ => throw new IOException("unreadable landing journal");
        if (scenario == "null-head-source") head = null;
        if (scenario == "throw-head") head = _ => throw new IOException("unreadable head");
        var snapshot = h.Kernel.ExportSnapshot();
        var goal = Assert.Single(snapshot.Goals);
        if (scenario == "verified") goal = goal with { Status = GoalStatus.Verified };
        if (scenario == "empty-timeline") goal = goal with { Timeline = [] };
        goal = goal with
        {
            Tasks = goal.Tasks.Select((task, index) => scenario == "no-completed"
                ? task with { Status = WorkTaskStatus.Cancelled }
                : index != 0 ? task : scenario switch
                {
                    "assigned" => task with { Status = WorkTaskStatus.Assigned },
                    "running" => task with { Status = WorkTaskStatus.Running },
                    _ => task
                }).ToArray()
        };
        var kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with { Goals = [goal] }, h.Clock);
        var candidate = Assert.Single(kernel.Goals);
        if (scenario == "recent-event")
            kernel.RecordGoalPolicyDecision(candidate.Id, "Acceptance observation changed");
        var now = scenario == "29-minutes" ? h.QuietSince.AddMinutes(29) :
            scenario == "recent-event" ? h.Clock.UtcNow.AddMinutes(5) : h.Clock.UtcNow;
        Assert.Empty(new ConductorStewardCaseG(live, grouped, landing, head).Detect(candidate, now));
    }

    [Xunit.Fact]
    public void Exactly_thirty_minutes_is_stranded_and_earlier_tasks_are_not_targets()
    {
        using var h = new StewardCaseGHarness();
        var now = h.QuietSince.Add(ConductorStewardCaseG.QuietThreshold);
        Assert.Single(h.CaseG.Detect(h.Goal, now));
        Assert.True(ConductorStewardCaseG.IsStranded(h.Goal, h.Target, now));
        Assert.False(ConductorStewardCaseG.IsStranded(h.Goal, h.Goal.Tasks[0], now));
    }

    [Xunit.Theory]
    [Xunit.InlineData("latest-time")]
    [Xunit.InlineData("tie")]
    [Xunit.InlineData("no-time")]
    public void Detection_and_admission_share_completion_order(string scenario)
    {
        using var h = new StewardCaseGHarness();
        var snapshot = h.Kernel.ExportSnapshot();
        var goal = Assert.Single(snapshot.Goals);
        goal = goal with
        {
            Tasks = goal.Tasks.Select((task, index) => task with
            {
                VerificationHistory = null,
                LastVerification = scenario == "no-time" ? null : task.LastVerification! with
                {
                    CompletedAt = h.QuietSince.AddSeconds(scenario == "latest-time" && index == 0 ? 1 : 0)
                }
            }).ToArray()
        };
        var candidate = Assert.Single(AgentOrchestratorKernel.FromSnapshot(
            snapshot with { Goals = [goal] }, h.Clock).Goals);
        var target = scenario == "latest-time" ? candidate.Tasks[0] : candidate.Tasks[^1];
        var trigger = Assert.Single(h.CaseG.Detect(candidate, h.Clock.UtcNow));
        Assert.Equal(target.Id.Value, trigger.TaskId);
        var payload = new AdjudicateOperatorIntentPayload("reopen-regate", "Recovery", trigger.EvidenceReferences,
            7, h.Root, Precedent: $"steward-case=G trigger={trigger.Identity}");
        Assert.True(ConductorStewardCaseG.Admits(candidate, target, payload, h.Clock.UtcNow));
        Assert.All(candidate.Tasks.Where(task => task.Id != target.Id), task =>
            Assert.False(ConductorStewardCaseG.Admits(candidate, task, payload, h.Clock.UtcNow)));
    }
}

internal sealed class StewardCaseGHarness : IDisposable
{
    internal const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    internal const string WorkerResult = "WORKER_RESULT:\nfiles: none\ntests: deferred - ExampleTests\ncommit: none\nblockers: none\nEND_WORKER_RESULT";

    internal StewardCaseGHarness(int quietMinutes = 31, Func<GoalId, long?>? version = null,
        Action? beforeConductAppendCommit = null, Func<GoalId, bool>? queuedBehindOtherOccupants = null)
    {
        Directory.CreateDirectory(Root);
        Kernel = new AgentOrchestratorKernel(Clock);
        Goal = Kernel.CreateGoal("Recover stranded acceptance", Enumerable.Range(1, 3)
            .Select(index => new TaskSpec(TaskId.New(), $"Implementation {index}", AgentRole.Developer)).ToArray());
        Kernel.ActivateGoal(Goal.Id, AgentCatalog.Default().Agents);
        foreach (var task in Goal.Tasks)
        {
            Clock.Advance(TimeSpan.FromSeconds(1));
            Kernel.RecordTaskVerification(Goal.Id, task.Id, new TaskVerificationRecord(
                "worker", Root, 0, $"preamble\n{WorkerResult}\ntrailer", "", Clock.UtcNow, WorkerResultPresent: true));
            Kernel.ReportTaskProgress(Goal.Id, task.Id, WorkTaskStatus.Completed, "done");
        }
        Assert.Equal(GoalStatus.Verified, Goal.Status);
        Assert.True(Kernel.BeginGoalAcceptanceVerification(Goal.Id, "gate started"));
        QuietSince = Goal.Timeline.Max(item => item.OccurredAt);
        Clock.Advance(TimeSpan.FromMinutes(quietMinutes));
        CaseG = new ConductorStewardCaseG(_ => HasLiveGate, _ => InGroupedGate, _ => false, _ => Sha,
            queuedBehindOtherOccupants);
        Intents = new SqliteOperatorIntentStore(Path.Combine(Root, "intents.db"), Path.Combine(Root, "logs"));
        Triggers = new ConductorStewardTriggerStore(TriggerPath);
        Host = new ConductorStewardHost(Triggers, new ConductorStewardTriggerDetector(), Model, Intents,
            new AdjudicationEvidenceResolver(Root), version ?? (_ => 7), _ => Root,
            new GoalLifecycleEventWriter(Path.Combine(Root, "lifecycle")),
            new ConductEventLogWriter(ConductPath, utcNow: () => Clock.UtcNow,
                beforeAppendCommit: beforeConductAppendCommit),
            utcNow: () => Clock.UtcNow, caseG: CaseG);
    }

    internal string Root { get; } = Path.Combine(Path.GetTempPath(), $"mcg-steward-g-{Guid.NewGuid():N}");
    internal string ConductPath => Path.Combine(Root, "conduct-events.log");
    internal string TriggerPath => Path.Combine(Root, "triggers.db");
    internal bool HasLiveGate { get; set; }
    internal bool InGroupedGate { get; set; }
    internal StewardCaseGClock Clock { get; } = new();
    internal AgentOrchestratorKernel Kernel { get; }
    internal Goal Goal { get; }
    internal TaskSpec Target => Goal.Tasks[^1];
    internal DateTimeOffset QuietSince { get; }
    internal ConductorStewardCaseG CaseG { get; }
    internal SqliteOperatorIntentStore Intents { get; }
    internal ConductorStewardTriggerStore Triggers { get; }
    internal StewardFakeModel Model { get; } = new();
    internal ConductorStewardHost Host { get; }

    public void Dispose()
    {
        Host.Stop();
        Directory.Delete(Root, recursive: true);
    }

    internal sealed class StewardCaseGClock : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = new(2026, 10, 15, 0, 0, 0, TimeSpan.Zero);
        internal void Advance(TimeSpan by) => UtcNow += by;
    }
}
