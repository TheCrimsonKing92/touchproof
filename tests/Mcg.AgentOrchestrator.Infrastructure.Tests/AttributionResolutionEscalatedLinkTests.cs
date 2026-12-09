using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Scenario = SoloBaselineRepairEscalatedLinkRecoveryTests.Scenario;

// Parallel-safe: each case uses a private repository and intent database.
public sealed class AttributionResolutionEscalatedLinkTests
{
    private const string Explanation = "Reviewed the failing result and approved retirement.";
    private static readonly string[] Evidence = ["receipt:reviewed-result"];

    [Fact]
    public async Task Retired_intent_records_its_evidence_and_releases_the_hold_on_the_next_owning_tick()
    {
        using var scenario = new Scenario();
        await scenario.ArrangeEscalatedLink();
        var repository = InfrastructureTestSupport.CreateMigratedStateRepository(scenario.Workspace.SqliteStatePath);
        await repository.SaveAsync(scenario.Kernel);
        var intents = IntentStore(scenario);
        var textPath = Path.Combine(scenario.Workspace.OrchestratorDirectory, "resolution.txt");
        File.WriteAllText(textPath, Explanation);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var goalId = scenario.Goal.Id;
        Assert.Equal(0, CliResolveAttributionCommand.Run(
            ["resolve-attribution", goalId.Value[..8], "retired", "--text-file", textPath, "--evidence", Evidence[0]],
            scenario.Workspace, output, error));
        var intent = Assert.Single(await intents.ListForGoalAsync(goalId.Value));
        Assert.Equal(OperatorIntentStatus.Pending, intent.Status);
        Assert.True(scenario.DeclinesAdmission());

        var coordinator = new OperatorIntentCoordinator(intents)
        {
            AttributionResolution = new(scenario.StorePath, _ => scenario.CurrentPair)
        };
        var attempts = new ConductorParallelAcceptanceAttemptCoordinator(
            Path.Combine(scenario.Workspace.OrchestratorDirectory, "acceptance-gate-attempts"),
            scenario.Workspace.IntegrationBranch, scenario.Workspace.ExecutionDirectory);
        var application = OperatorIntentGoalApplication.ApplyPending(scenario.Kernel, scenario.Goal, coordinator, attempts);
        Assert.True(application.Result.MutatedGoalState, string.Join(Environment.NewLine, application.Lines));
        Assert.True(application.Result.PreserveGoalHold);
        await repository.SaveAsync(scenario.Kernel);
        coordinator.CompletePersisted([goalId]);

        var completed = Assert.IsType<OperatorIntentRecord>(await intents.GetAsync(intent.Id));
        Assert.Equal(OperatorIntentStatus.Applied, completed.Status);
        var key = SoloBaselineRepairStore.AttributionFindingKey(scenario.Finding);
        var detail = $"Retired escalated-link finding {key}. 0 escalated-link findings remain.";
        Assert.Contains(detail, completed.Outcome);
        Assert.Contains(scenario.Goal.Timeline, entry => entry.Message.Contains(detail, StringComparison.Ordinal));
        Assert.Equal($"operator-resolution:{intent.Id}", Assert.Single(scenario.Store.ReadRetiredFindings(goalId.Value)).SupersedingAttempt);
        Assert.Equal(SoloRepairLinkState.Withdrawn, scenario.LinkState);
        Assert.Equal($"OperatorRetired after Escalated (GroupUnavailable): operator-resolution:{intent.Id}", scenario.LinkDisposition());

        var reopened = new SoloBaselineRepairStore(scenario.StorePath);
        var audit = Assert.IsType<SoloRepairEscalatedLinkRetirement>(reopened.ReadEscalatedLinkRetirement(goalId.Value, intent.Id));
        Assert.Equal(key, audit.FindingKey);
        Assert.Equal(0, audit.Remaining);
        Assert.Equal(Explanation, audit.Resolution.Explanation);
        Assert.Equal(Evidence, audit.Resolution.Evidence);
        Assert.Equal(intent.Id, audit.Resolution.IntentId);
        Assert.Equal(SoloRepairOperatorResolutionOutcome.Replayed, Resolve(scenario, intent.Id, out var replay));
        Assert.Equal(audit.Resolution.IntentId, replay?.Resolution.IntentId);
        Assert.Equal(audit.FindingKey, replay?.FindingKey);
        Assert.Single(reopened.ReadRetiredFindings(goalId.Value));
        Assert.Null(scenario.Tick());
        Assert.False(scenario.DeclinesAdmission());
        Assert.Empty(scenario.CheckRequests);
        Assert.Equal(GoalStatus.Verified, scenario.Goal.Status);
    }

    [Theory]
    [InlineData("retired", "evidence-missing")]
    [InlineData("inherited", "no-unresolved-attribution-at-current-pair")]
    [InlineData("introduced", "no-unresolved-attribution-at-current-pair")]
    public async Task An_escalated_link_requires_evidence_and_the_retired_verb(string resolution, string reason)
    {
        using var scenario = new Scenario();
        await scenario.ArrangeEscalatedLink();
        var applier = new OperatorIntentAttributionResolutionApplier(scenario.StorePath, _ => scenario.CurrentPair);
        var payload = new AttributionResolutionOperatorIntentPayload(resolution, Explanation,
            resolution == "retired" ? [] : Evidence);
        var intent = new OperatorIntentRecord("intent", "intent", OperatorIntentVerbs.AttributionResolve,
            scenario.Goal.Id.Value, null, JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [],
            "operator", "cli", "local", DateTimeOffset.UnixEpoch);

        var error = Assert.Throws<InvalidOperationException>(() =>
            applier.Apply(scenario.Kernel, scenario.Goal, intent, DateTimeOffset.UnixEpoch));
        Assert.Equal(reason, error.Message);
        Assert.Empty(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));
        scenario.AssertEscalatedHold(scenario.Tick());
    }

    [Fact]
    public async Task Current_pair_takes_precedence_then_oldest_escalation_is_retired_one_per_intent()
    {
        using var scenario = new Scenario();
        await scenario.ArrangeEscalatedLink();
        var goal = scenario.Goal.Id.Value;
        var current = scenario.Finding with
        {
            Identity = SoloAttributedFailureRouteFixture.Unknown, Inherited = false, Reason = "Unresolved verifier evidence"
        };
        var later = scenario.Finding with { Identity = SoloAttributedFailureRouteFixture.Long, FailureSignature = null };
        scenario.Store.Retain(goal, [current, later]);
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        clock.Advance(DateTimeOffset.UtcNow.AddMinutes(1) - clock.GetUtcNow());
        for (var observation = 0; observation < 2; observation++)
        {
            var link = scenario.Store.ReadDependencies(goal)[later.GroupKey];
            SoloBaselineRepairTransitions.Apply(scenario.Store,
                new SoloRepairBindingEvent.DeadlineObserved(later.GroupKey, Guid.NewGuid(), clock.GetUtcNow().UtcTicks,
                    SoloRepairGroupState.Absent, null, goal, link.LinkedGeneration), clock);
        }
        Assert.Equal(SoloRepairLinkState.Escalated, scenario.Store.ReadDependencies(goal)[later.GroupKey].State);
        var pair = new SoloRepairAttributionPair(goal, SoloBaselineRepairStore.AttributionFindingKey(current),
            scenario.Finding.Candidate, scenario.Main);
        Assert.Equal(SoloRepairAttributionState.AttributionWaiting, SoloBaselineRepairTransitions.Apply(scenario.Store,
            new SoloRepairAttributionEvent.WaitObserved(pair, Guid.NewGuid(), current.Reason!), clock).State);

        Assert.Equal(SoloRepairOperatorResolutionOutcome.Applied, Resolve(scenario, "current-pair", out var retirement));
        Assert.Null(retirement);
        Assert.Equal(current.Key, Assert.Single(scenario.Store.ReadRetiredFindings(goal)).Finding.Key);
        Assert.Equal(SoloRepairLinkState.Escalated, scenario.LinkState);

        Assert.Equal(SoloRepairOperatorResolutionOutcome.Applied, Resolve(scenario, "oldest", out retirement));
        Assert.Equal(SoloBaselineRepairStore.AttributionFindingKey(scenario.Finding), retirement?.FindingKey);
        Assert.Equal(1, retirement?.Remaining);
        Assert.Equal(SoloRepairLinkState.Withdrawn, scenario.LinkState);
        Assert.Equal(SoloRepairLinkState.Escalated, scenario.Store.ReadDependencies(goal)[later.GroupKey].State);
        Assert.Equal(SoloRepairOperatorResolutionOutcome.Replayed, Resolve(scenario, "oldest", out _));
        Assert.Equal(later.Key, Assert.Single(scenario.Store.ReadFindings(goal)).Key);

        Assert.Equal(SoloRepairOperatorResolutionOutcome.Applied, Resolve(scenario, "later", out retirement));
        Assert.Equal(SoloBaselineRepairStore.AttributionFindingKey(later), retirement?.FindingKey);
        Assert.Equal(0, retirement?.Remaining);
        Assert.Empty(scenario.Store.ReadFindings(goal));
        Assert.Null(scenario.Tick());
    }

    [Fact]
    public async Task Shared_escalated_link_stays_held_until_its_last_finding_is_retired()
    {
        using var scenario = new Scenario();
        await scenario.ArrangeEscalatedLink();
        var goal = scenario.Goal.Id.Value;
        var sibling = scenario.Finding with { Candidate = new string('1', 40) };
        scenario.Store.Retain(goal, [sibling]);
        Assert.Equal(2, scenario.Store.ReadFindings(goal).Count);

        Assert.Equal(SoloRepairOperatorResolutionOutcome.Applied, Resolve(scenario, "first", out var first));
        Assert.Equal(1, first?.Remaining);
        Assert.Equal(SoloRepairLinkState.Escalated, scenario.LinkState);
        Assert.True(scenario.DeclinesAdmission());
        Assert.Equal(SoloRepairOperatorResolutionOutcome.Replayed, Resolve(scenario, "first", out _));
        Assert.Single(scenario.Store.ReadFindings(goal));

        Assert.Equal(SoloRepairOperatorResolutionOutcome.Applied, Resolve(scenario, "second", out var second));
        Assert.Equal(0, second?.Remaining);
        Assert.NotEqual(first?.FindingKey, second?.FindingKey);
        Assert.Equal(SoloRepairLinkState.Withdrawn, scenario.LinkState);
        Assert.Equal(2, scenario.Store.ReadRetiredFindings(goal).Count);
        Assert.Null(scenario.Tick());
    }

    private static SqliteOperatorIntentStore IntentStore(Scenario scenario) =>
        SqliteOperatorIntentStore.ForDirectories(scenario.Workspace.OrchestratorDirectory, scenario.Workspace.LogDirectory);

    private static SoloRepairOperatorResolutionOutcome Resolve(Scenario scenario, string intentId,
        out SoloRepairEscalatedLinkRetirement? retirement) => scenario.Store.ResolveUnresolvedAttribution(
        scenario.Goal.Id.Value, scenario.Finding.Candidate, scenario.Main,
        new("retired", Explanation, Evidence), intentId, DateTimeOffset.UnixEpoch, out retirement);
}
