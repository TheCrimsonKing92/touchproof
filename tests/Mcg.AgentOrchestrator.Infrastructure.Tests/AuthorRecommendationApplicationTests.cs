using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Assert = Xunit.Assert;

// Parallel-safe: in-memory goals, private temp stores, a fake clock and preserved fake Author output.
// No worker, gate, build or git process is started.
public sealed class AuthorRecommendationApplicationTests
{
    private const string Question = "Which runtime should be used?";
    private const string Recommendation = "Use Windows.\nKeep the current runtime version.";
    private const string IncidentRecommendation =
        "The conductor should run the nine classes with the recorder at a detached checkout, " +
        "then hand the Developer the resulting TSV as a file path.";
    private const string PlainRecommendation = "Use Windows. Keep the current runtime version.";
    private const string ProhibitedRecommendation = "The operator should under no circumstances run the gate.";
    private const string DeferredRecommendation = "The owner picks the runtime tomorrow.";
    private const string ArchiveRecommendation = "The operator archives the test results tomorrow.";
    private const string BareArchiveRecommendation = "The operator archives test results tomorrow.";
    private const string ConductorRunsFirstRecommendation =
        "The conductor first runs the nine classes with the recorder at a detached checkout, " +
        "then hands the Developer the resulting TSV as a file path.";
    private const string OwnerDecidesLaterRecommendation = "The owner later decides the runtime.";
    private const string ArchiveMentionRecommendation = "The operator archives contain the reports. Use the cached copy.";
    private const string ArchiveRecordsRecommendation = "The operator archive records all changes. Use the cached copy.";
    private const string DeadlineRecommendation = "The operator must publish no later than Friday.";
    private const string ExpectationRecommendation = "The owner expects the audit report tomorrow.";
    private static readonly TimeSpan Wait = TimeSpan.FromMinutes(5);

    [Xunit.Fact]
    public async Task MissingEvidence_AtDeadline_AppliesAuditedAnswerAndClearsHold()
    {
        using var fixture = new Fixture();
        await fixture.EscalateFromAuthor();
        var started = fixture.Goal.CurrentHold!.StartedAt;
        fixture.Now = started + Wait - TimeSpan.FromSeconds(1);
        fixture.Tick();
        Assert.Empty(await fixture.Answers());
        Assert.Empty(fixture.ApplicationEvents());
        Assert.Equal(started, fixture.Goal.CurrentHold.StartedAt);

        fixture.Now = started + Wait;
        fixture.Tick();
        var intent = Assert.Single(await fixture.Answers());
        var answer = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options)!;
        Assert.Equal(OperatorActorKind.Agent, intent.ActorKind);
        Assert.Equal("author", intent.Actor);
        Assert.Equal("conductor-author", intent.Channel);
        Assert.Equal("author", intent.AuthenticationAssurance);
        Assert.Equal(OperatorActorKind.Agent, answer.ActorKind);
        Assert.Equal(OperatorAnswerTargetKind.Clarification, answer.TargetKind);
        Assert.Equal(fixture.Item.Id, answer.TargetId);
        Assert.Equal($"AUTHOR_RECOMMENDATION_APPLIED\nquestion={Question}\nreason=missing-evidence\n" +
            $"class=reversible\nwait-seconds=300\n{Recommendation}", answer.Text);
        Assert.Contains($"author-item={fixture.Identity}", answer.EvidenceReferences!);

        var applied = fixture.ApplyPending();
        Assert.True(applied.MutatedGoalState);
        Assert.False(applied.PreserveGoalHold);
        Assert.Null(fixture.Goal.CurrentHold);
        Assert.Equal(CollaborationItemStatus.Resolved, (await fixture.Reload()).Status);
        var detail = Assert.Single(fixture.ApplicationEvents());
        Assert.Equal($"item={fixture.Identity} kind=recommendation-applied reason=missing-evidence " +
            $"class=reversible wait-seconds=300 intent={intent.Id}", detail);
    }

    [Xunit.Theory]
    [Xunit.InlineData(299, false)]
    [Xunit.InlineData(300, false)]
    [Xunit.InlineData(3000, false)]
    [Xunit.InlineData(299, true)]
    [Xunit.InlineData(300, true)]
    [Xunit.InlineData(3000, true)]
    public async Task RecordedHumanAnswer_AtAnyDeadline_PreventsApplication(int seconds, bool applied)
    {
        using var fixture = new Fixture();
        await fixture.EscalateFromAuthor();
        var hold = fixture.Goal.CurrentHold;
        fixture.Now = hold!.StartedAt + TimeSpan.FromSeconds(seconds);
        await fixture.EnqueueHumanAnswer();
        if (applied) fixture.ApplyPending();
        fixture.Tick();
        Assert.Equal(OperatorActorKind.Human, Assert.Single(await fixture.Answers()).ActorKind);
        Assert.Empty(fixture.ApplicationEvents());
        Assert.Equal(applied ? null : hold, fixture.Goal.CurrentHold);
    }

    [Xunit.Theory]
    [Xunit.InlineData("acceptance-weakening", Recommendation)]
    [Xunit.InlineData("frozen-fact-ruling-unsupported-target", Recommendation)]
    [Xunit.InlineData("irreversible-action", Recommendation)]
    [Xunit.InlineData("missing-evidence", "")]
    [Xunit.InlineData("model-ask-owner", "   ")]
    public async Task IneligibleQuestion_AfterTenWaits_RemainsHeld(string reason, string recommendation)
    {
        using var fixture = new Fixture();
        await fixture.RaiseQuestion(reason, recommendation);
        var hold = fixture.Goal.CurrentHold;
        fixture.Now += Wait * 10;
        fixture.Tick();
        Assert.Empty(await fixture.Answers());
        Assert.Empty(fixture.ApplicationEvents());
        Assert.Equal(hold, fixture.Goal.CurrentHold);
        Assert.Equal(CollaborationItemStatus.Raised, (await fixture.Reload()).Status);
    }

    [Xunit.Fact]
    public void WhitespaceRecommendation_IsIneligible()
    {
        var now = DateTimeOffset.UnixEpoch;
        var question = new AuthorOwnerQuestionHold("Clarification", "id", "missing-evidence",
            Question, " \n ", OwnerQuestionReversibility.Reversible);
        Assert.False(AuthorRecommendationApplication.IsEligible(question, now, now + Wait * 10, Wait));
    }

    [Xunit.Fact]
    public async Task LaterTicksAndHostRestart_WriteOneAnswerAndOneEvent()
    {
        using var fixture = new Fixture();
        await fixture.EscalateFromAuthor();
        fixture.Now += Wait;
        fixture.RestartHost(); // Original persisted hold time, with no in-memory timer.
        fixture.Tick();
        Assert.Single(await fixture.Answers());
        Assert.Single(fixture.ApplicationEvents());
        for (var i = 0; i < 3; i++)
        {
            fixture.Now += Wait;
            fixture.Tick();
        }
        fixture.ApplyPending();
        fixture.RestartHost();
        fixture.Tick();
        Assert.Single(await fixture.Answers());
        Assert.Single(fixture.ApplicationEvents());

        await fixture.EnqueueHumanAnswer();
        var later = (await fixture.Answers()).Single(record => record.ActorKind == OperatorActorKind.Human);
        var laterAnswer = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(later.PayloadJson, OperatorIntentJson.Options)!;
        Assert.Equal(fixture.Item.Id, laterAnswer.TargetId);
        Assert.Equal("Use Linux instead.", laterAnswer.Text);
        Assert.Equal(2, (await fixture.Answers()).Count);
        Assert.Single(fixture.ApplicationEvents());
    }

    [Xunit.Fact]
    public async Task EffectivePolicyWait_IsUsedAndRecorded()
    {
        using var fixture = new Fixture();
        await fixture.RaiseQuestion("model-ask-owner", Recommendation);
        fixture.EffectiveWait = TimeSpan.FromSeconds(30);
        fixture.Now += TimeSpan.FromSeconds(30);
        fixture.Tick();
        var intent = Assert.Single(await fixture.Answers());
        Assert.Contains("wait-seconds=30", intent.PayloadJson);
        Assert.Contains("wait-seconds=30", Assert.Single(fixture.ApplicationEvents()));
    }

    [Xunit.Theory]
    [Xunit.InlineData("disabled")]
    [Xunit.InlineData("cleared")]
    [Xunit.InlineData("different-hold")]
    [Xunit.InlineData("unavailable-policy")]
    [Xunit.InlineData("other-goal")]
    [Xunit.InlineData("cancelled")]
    [Xunit.InlineData("parked")]
    public async Task InactiveOrChangedContext_DoesNotApply(string context)
    {
        using var fixture = new Fixture();
        await fixture.EscalateFromAuthor();
        fixture.Now += Wait * 10;
        switch (context)
        {
            case "disabled": fixture.Host.Enabled = false; break;
            case "cleared": fixture.Kernel.ClearGoalHold(fixture.Goal.Id); break;
            case "different-hold": fixture.Kernel.ObserveGoalHold(fixture.Goal.Id, "other", "Other hold",
                fixture.Now, TimeSpan.MaxValue, "other"); break;
            case "unavailable-policy": fixture.EffectiveWait = null; break;
            case "cancelled": fixture.Kernel.CancelGoal(fixture.Goal.Id, "Cancelled by owner."); break;
            case "parked": fixture.Kernel.ParkGoal(fixture.Goal.Id, "Parked by owner."); break;
        }
        fixture.Host.ServiceTick(fixture.Kernel, context == "other-goal" ? "another-goal" : null);
        Assert.Empty(await fixture.Answers());
        Assert.Empty(fixture.ApplicationEvents());
    }

    [Xunit.Fact]
    public void PolicyFile_DefaultAndOverride_LoadEffectiveWait()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"author-policy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            Assert.Equal(Wait, AuthorRecommendationApplication.LoadWait(directory));
            var path = Path.Combine(directory, "conductor-policy.json");
            File.WriteAllText(path, (Mcg.AgentOrchestrator.Core.Conductor.ConductorAutonomyPolicy.Permissive with
                { AuthorRecommendationWaitSeconds = 19 }).ToJson());
            Assert.Equal(TimeSpan.FromSeconds(19), AuthorRecommendationApplication.LoadWait(directory));
            File.WriteAllText(path, "malformed");
            Assert.Null(AuthorRecommendationApplication.LoadWait(directory));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Xunit.Fact]
    public async Task PlannerBriefAmendmentTarget_PastDeadline_LeavesRequestOpenForOperator()
    {
        using var fixture = new Fixture();
        var request = fixture.RaiseAmendmentQuestion("missing-evidence");
        var hold = Assert.IsType<GoalHoldState>(fixture.Goal.CurrentHold);
        var question = Assert.IsType<AuthorOwnerQuestionHold>(AuthorOwnerQuestionHold.TryParse(hold));
        fixture.Now = hold.StartedAt + Wait * 10;
        Assert.True(AuthorRecommendationApplication.IsEligible(question, hold.StartedAt, fixture.Now, Wait));

        fixture.Tick();

        Assert.Empty(await fixture.Answers());
        Assert.Empty(fixture.ApplicationEvents());
        Assert.False(request.IsCompleted);
        Assert.Equal(hold, fixture.Goal.CurrentHold);
    }

    [Xunit.Fact]
    public async Task AgentAndHumanPlainAnswers_ToPlannerBriefAmendment_AreRejected()
    {
        using var fixture = new Fixture();
        var request = fixture.RaiseAmendmentQuestion("missing-evidence");
        var agent = await fixture.EnqueueAmendmentAnswer(request.Id, OperatorActorKind.Agent);

        Assert.False(fixture.ApplyPending().MutatedGoalState);

        var rejected = await fixture.Intents.GetAsync(agent.Id);
        Assert.NotNull(rejected);
        Assert.Equal(OperatorIntentStatus.Rejected, rejected.Status);
        Assert.Contains("--amendment accept", rejected.Outcome);
        Assert.Contains("--amendment decline", rejected.Outcome);
        Assert.False(request.IsCompleted);
        Assert.Empty(request.AnswerHistory);

        var human = await fixture.EnqueueAmendmentAnswer(request.Id, OperatorActorKind.Human);
        Assert.False(fixture.ApplyPending().MutatedGoalState);

        var rejectedHuman = await fixture.Intents.GetAsync(human.Id);
        Assert.NotNull(rejectedHuman);
        Assert.Equal(OperatorIntentStatus.Rejected, rejectedHuman.Status);
        Assert.Contains("--amendment accept", rejectedHuman.Outcome);
        Assert.Contains("--amendment decline", rejectedHuman.Outcome);
        Assert.False(request.IsCompleted);
        Assert.Empty(request.AnswerHistory);
        Assert.Null(fixture.Kernel.GetPlannerBriefAmendmentRevisionPending(fixture.Goal.Id));
    }

    [Xunit.Fact]
    public async Task FrozenFactRulingOnAmendment_RemainsHeld_WhileClarificationIsApplied()
    {
        using var amendment = new Fixture();
        var request = amendment.RaiseAmendmentQuestion("frozen-fact-ruling-unsupported-target");
        var hold = Assert.IsType<GoalHoldState>(amendment.Goal.CurrentHold);
        var question = Assert.IsType<AuthorOwnerQuestionHold>(AuthorOwnerQuestionHold.TryParse(hold));
        Assert.Equal(OwnerQuestionReversibility.CriterionWeakening, question.Reversibility);
        amendment.Now = hold.StartedAt + Wait * 10;
        amendment.Tick();

        Assert.Empty(await amendment.Answers());
        Assert.Empty(amendment.ApplicationEvents());
        Assert.False(request.IsCompleted);
        Assert.Equal(hold, amendment.Goal.CurrentHold);

        using var clarification = new Fixture();
        await clarification.EscalateFromAuthor();
        clarification.Now = clarification.Goal.CurrentHold!.StartedAt + Wait * 10;
        clarification.Tick();

        Assert.Single(await clarification.Answers());
        Assert.Single(clarification.ApplicationEvents());
        Assert.True(clarification.ApplyPending().MutatedGoalState);
        Assert.Null(clarification.Goal.CurrentHold);
        Assert.Equal(CollaborationItemStatus.Resolved, (await clarification.Reload()).Status);
    }

    private const string BrokerQuestion =
        """The brief makes profiling Developer work: "This profiling step is Developer work reported in that summary." It also says to "Run the class once and read its MERGE_TRAIN_FIXTURE_COUNTS line, then take an in-process CPU profile of the run." The Developer brief and build-only broker reportedly restrict the Developer to build-only execution, so it cannot run tests. The recommendation below would widen agent authority (Developer test execution under a build-only broker), which is an owner boundary I cannot cross myself. The brief does not settle it. Only the owner can lift the broker restriction or supply the baseline.""";
    private const string BrokerRecommendation =
        """Authorize the Developer to run the managed test runner from docs/operator-runbook.md for AcceptanceCohortWorkflowTestsMergeTrain only. Allow one ordinary baseline run and one separate profiled baseline run before any edit, then one ordinary run after the change. The Developer would read the MERGE_TRAIN_FIXTURE_COUNTS line and class CPU from each run and report them in the final summary. Keep the criteria unchanged and add no count, bound or budget test. If the owner prefers not to widen the broker, the owner or conductor should instead supply the baseline counts and CPU profile for 408a5e1d23694a670ce28ad5afe560a08bbc6fc6 and run the post-change measurement. The historical profile in docs/triage/merge-train-test-cpu-profile-2026-12-23.md covers an earlier revision, so it cannot stand in for the baseline.""";

    [Xunit.Theory]
    [Xunit.InlineData(BrokerQuestion, BrokerRecommendation)]
    [Xunit.InlineData(BrokerQuestion, PlainRecommendation)]
    [Xunit.InlineData(Question, "Authorize the Developer to run the managed test runner for one class")]
    [Xunit.InlineData("Should we widen agent authority?", "Skip the acceptance gate.")]
    public async Task AuthorityWidening_AfterTenWaits_RemainsHeld(string question, string recommendation)
    {
        using var fixture = new Fixture();
        await fixture.RaiseQuestion("model-ask-owner", recommendation, question);
        var hold = Assert.IsType<GoalHoldState>(fixture.Goal.CurrentHold);
        fixture.Now = hold.StartedAt + Wait * 10;

        fixture.Tick();

        Assert.Empty(await fixture.Answers());
        Assert.Empty(fixture.ApplicationEvents());
        Assert.Equal(hold, fixture.Goal.CurrentHold);
        var parsed = Assert.IsType<AuthorOwnerQuestionHold>(AuthorOwnerQuestionHold.TryParse(fixture.Goal.CurrentHold));
        Assert.Equal("authority-widening", parsed.Reason);
        Assert.Equal(OwnerQuestionReversibility.Irreversible, parsed.Reversibility);
    }

    [Xunit.Theory]
    [Xunit.InlineData("missing-evidence", PlainRecommendation)]
    [Xunit.InlineData("model-ask-owner", Recommendation)]
    public async Task InBounds_AtDeadline_AppliesReversibleRecommendation(string reason, string recommendation)
    {
        using var fixture = new Fixture();
        await fixture.RaiseQuestion(reason, recommendation);
        var hold = Assert.IsType<GoalHoldState>(fixture.Goal.CurrentHold);
        var parsed = Assert.IsType<AuthorOwnerQuestionHold>(AuthorOwnerQuestionHold.TryParse(hold));
        Assert.Equal(OwnerQuestionReversibility.Reversible, parsed.Reversibility);
        fixture.Now = hold.StartedAt + Wait;

        fixture.Tick();

        var intent = Assert.Single(await fixture.Answers());
        var answer = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options)!;
        Assert.Equal($"AUTHOR_RECOMMENDATION_APPLIED\nquestion={Question}\nreason={reason}\n" +
            $"class=reversible\nwait-seconds=300\n{recommendation}", answer.Text);
        Assert.Contains($"kind=recommendation-applied reason={reason} class=reversible", Assert.Single(fixture.ApplicationEvents()));
    }

    [Xunit.Fact]
    public async Task ConductorAssignedRecommendation_AfterTenWaits_RemainsHeld()
    {
        using var fixture = new Fixture();
        await fixture.RaiseQuestion("missing-evidence", IncidentRecommendation);
        var hold = Assert.IsType<GoalHoldState>(fixture.Goal.CurrentHold);
        Assert.Contains($" reason=missing-evidence question={Question} recommendation={IncidentRecommendation}", hold.Blocker);
        fixture.Now = hold.StartedAt + Wait * 10;

        fixture.Tick();

        Assert.Empty(await fixture.Answers());
        Assert.Empty(fixture.ApplicationEvents());
        Assert.Equal(hold, fixture.Goal.CurrentHold);
        Assert.Equal(CollaborationItemStatus.Raised, (await fixture.Reload()).Status);
        var parsed = Assert.IsType<AuthorOwnerQuestionHold>(AuthorOwnerQuestionHold.TryParse(fixture.Goal.CurrentHold));
        Assert.Equal("recommendation-assigns-unowned-action", parsed.Reason);
        Assert.Equal(OwnerQuestionReversibility.Irreversible, parsed.Reversibility);
        Assert.Equal(IncidentRecommendation, parsed.Recommendation);
    }

    [Xunit.Fact]
    public async Task ConductorAssignedRecommendation_OwnerQuestion_ShowsUnownedActionReasonAndRecommendation()
    {
        using var fixture = new Fixture();
        await fixture.RaiseQuestion("missing-evidence", IncidentRecommendation);
        var model = new OwnerQuestionReadModel(new OwnerConsoleHarness.FakeState(fixture.Kernel), fixture.OrchestratorDirectory);

        var snapshot = await model.ReadAsync(CancellationToken.None);

        var question = Assert.Single(snapshot.Live, question => question.ItemId == fixture.Item.Id);
        Assert.Equal("recommendation-assigns-unowned-action", question.AuthorReason);
        Assert.Equal(IncidentRecommendation, question.ProposedDefault);
        Assert.Equal("irreversible (Author reason: recommendation-assigns-unowned-action)", question.BlastRadius);
    }

    [Xunit.Theory]
    [Xunit.InlineData(IncidentRecommendation, true)]
    [Xunit.InlineData("The operator will supply the baseline file.", true)]
    [Xunit.InlineData(DeadlineRecommendation, true)]
    [Xunit.InlineData("The operator publishes no earlier than Friday.", true)]
    [Xunit.InlineData("The owner decides later which runtime to use.", true)]
    [Xunit.InlineData(DeferredRecommendation, true)]
    [Xunit.InlineData(ConductorRunsFirstRecommendation, true)]
    [Xunit.InlineData(OwnerDecidesLaterRecommendation, true)]
    [Xunit.InlineData(ArchiveRecommendation, true)]
    [Xunit.InlineData(BareArchiveRecommendation, true)]
    [Xunit.InlineData("The operator then archives test results.", true)]
    [Xunit.InlineData("The operators archive records tomorrow.", true)]
    [Xunit.InlineData("The owner archives deployment evidence.", true)]
    [Xunit.InlineData("The operator archives them tomorrow.", true)]
    [Xunit.InlineData("Operator, archive test results.", true)]
    [Xunit.InlineData("The owner settles the runtime choice after the build.", true)]
    [Xunit.InlineData("The orchestrator must run the gate first.", true)]
    [Xunit.InlineData("Use the cached file, but the OWNER should then reconcile the results.", true)]
    [Xunit.InlineData("\"Operator: please review the report.\"", true)]
    [Xunit.InlineData("Orchestrator, publish the report.", true)]
    [Xunit.InlineData(PlainRecommendation, false)]
    [Xunit.InlineData(Recommendation, false)]
    [Xunit.InlineData("The operator need not act; use the cached file.", false)]
    [Xunit.InlineData("The conductor should probably not run the gate.", false)]
    [Xunit.InlineData(ProhibitedRecommendation, false)]
    [Xunit.InlineData("The operator must by no means publish the artifact.", false)]
    [Xunit.InlineData("The operator must publish no files.", false)]
    [Xunit.InlineData(ProhibitedRecommendation + " The owner must review the report.", true)]
    [Xunit.InlineData("Operator, do not run the gate.", false)]
    [Xunit.InlineData("The owner will be notified.", false)]
    [Xunit.InlineData("The owner has the runtime file tomorrow.", false)]
    [Xunit.InlineData(ExpectationRecommendation, false)]
    [Xunit.InlineData(ArchiveMentionRecommendation, false)]
    [Xunit.InlineData(ArchiveRecordsRecommendation, false)]
    [Xunit.InlineData("The operator archives contain test results. Use the cached copy.", false)]
    [Xunit.InlineData("The operator archive contains the reports. Use the cached copy.", false)]
    [Xunit.InlineData("The owner anticipates the audit report tomorrow.", false)]
    [Xunit.InlineData("Use the operator's existing config.", false)]
    [Xunit.InlineData("The co-owner will upload the files.", false)]
    [Xunit.InlineData("They should supply the file.", false)]
    [Xunit.InlineData(null, false)]
    [Xunit.InlineData("", false)]
    [Xunit.InlineData("   ", false)]
    public void AssignsUnownedAction_ClassifiesRecommendation(string? recommendation, bool expected) =>
        Assert.Equal(expected, AuthorRecommendationActionClassifier.AssignsUnownedAction(recommendation));

    [Xunit.Theory]
    [Xunit.InlineData("missing-evidence", "The operator will supply the baseline file.")]
    [Xunit.InlineData("missing-evidence", DeadlineRecommendation)]
    [Xunit.InlineData("model-ask-owner", "The owner decides later which runtime to use.")]
    [Xunit.InlineData("missing-evidence", DeferredRecommendation)]
    [Xunit.InlineData("missing-evidence", ConductorRunsFirstRecommendation)]
    [Xunit.InlineData("model-ask-owner", OwnerDecidesLaterRecommendation)]
    [Xunit.InlineData("missing-evidence", ArchiveRecommendation)]
    [Xunit.InlineData("missing-evidence", BareArchiveRecommendation)]
    [Xunit.InlineData("missing-evidence", "The orchestrator must run the gate first.")]
    public async Task RoleAssignedRecommendation_AfterTenWaits_RemainsHeld(string reason, string recommendation)
    {
        using var fixture = new Fixture();
        await fixture.RaiseQuestion(reason, recommendation);
        var hold = Assert.IsType<GoalHoldState>(fixture.Goal.CurrentHold);
        fixture.Now = hold.StartedAt + Wait * 10;

        fixture.Tick();

        Assert.Empty(await fixture.Answers());
        Assert.Empty(fixture.ApplicationEvents());
        Assert.Equal(hold, fixture.Goal.CurrentHold);
        Assert.Equal(CollaborationItemStatus.Raised, (await fixture.Reload()).Status);
    }

    [Xunit.Fact]
    public async Task PlainWorkerInstruction_AtDeadline_IsApplied()
    {
        using var fixture = new Fixture();
        await fixture.RaiseQuestion("missing-evidence", PlainRecommendation);
        fixture.Now = fixture.Goal.CurrentHold!.StartedAt + Wait;

        fixture.Tick();

        var intent = Assert.Single(await fixture.Answers());
        var answer = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options)!;
        Assert.Equal($"AUTHOR_RECOMMENDATION_APPLIED\nquestion={Question}\nreason=missing-evidence\n" +
            $"class=reversible\nwait-seconds=300\n{PlainRecommendation}", answer.Text);
        Assert.Contains("class=reversible", Assert.Single(fixture.ApplicationEvents()));
    }

    [Xunit.Fact]
    public async Task ProhibitedRoleAction_AtDeadline_IsApplied()
    {
        using var fixture = new Fixture();
        await fixture.RaiseQuestion("missing-evidence", ProhibitedRecommendation);
        fixture.Now = fixture.Goal.CurrentHold!.StartedAt + Wait;

        fixture.Tick();

        var intent = Assert.Single(await fixture.Answers());
        var answer = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options)!;
        Assert.Equal($"AUTHOR_RECOMMENDATION_APPLIED\nquestion={Question}\nreason=missing-evidence\n" +
            $"class=reversible\nwait-seconds=300\n{ProhibitedRecommendation}", answer.Text);
        Assert.Contains("class=reversible", Assert.Single(fixture.ApplicationEvents()));
    }

    [Xunit.Fact]
    public async Task RoleExpectation_AtDeadline_IsApplied()
    {
        using var fixture = new Fixture();
        await fixture.RaiseQuestion("missing-evidence", ExpectationRecommendation);
        fixture.Now = fixture.Goal.CurrentHold!.StartedAt + Wait;

        fixture.Tick();

        var intent = Assert.Single(await fixture.Answers());
        var answer = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options)!;
        Assert.Equal($"AUTHOR_RECOMMENDATION_APPLIED\nquestion={Question}\nreason=missing-evidence\n" +
            $"class=reversible\nwait-seconds=300\n{ExpectationRecommendation}", answer.Text);
        Assert.Contains("class=reversible", Assert.Single(fixture.ApplicationEvents()));
    }

    [Xunit.Fact]
    public async Task RoleArchiveMention_AtDeadline_IsApplied()
    {
        using var fixture = new Fixture();
        await fixture.RaiseQuestion("missing-evidence", ArchiveMentionRecommendation);
        fixture.Now = fixture.Goal.CurrentHold!.StartedAt + Wait;

        fixture.Tick();

        var intent = Assert.Single(await fixture.Answers());
        var answer = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options)!;
        Assert.Equal($"AUTHOR_RECOMMENDATION_APPLIED\nquestion={Question}\nreason=missing-evidence\n" +
            $"class=reversible\nwait-seconds=300\n{ArchiveMentionRecommendation}", answer.Text);
        Assert.Contains("class=reversible", Assert.Single(fixture.ApplicationEvents()));
    }

    [Xunit.Fact]
    public async Task SingularRoleArchiveMention_AtDeadline_IsApplied()
    {
        using var fixture = new Fixture();
        await fixture.RaiseQuestion("missing-evidence", ArchiveRecordsRecommendation);
        fixture.Now = fixture.Goal.CurrentHold!.StartedAt + Wait;

        fixture.Tick();

        var intent = Assert.Single(await fixture.Answers());
        var answer = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options)!;
        Assert.Equal(fixture.Item.Id, answer.TargetId);
        Assert.Equal($"AUTHOR_RECOMMENDATION_APPLIED\nquestion={Question}\nreason=missing-evidence\n" +
            $"class=reversible\nwait-seconds=300\n{ArchiveRecordsRecommendation}", answer.Text);
        Assert.Contains("kind=recommendation-applied reason=missing-evidence class=reversible",
            Assert.Single(fixture.ApplicationEvents()));
    }

    [Xunit.Theory]
    [Xunit.InlineData("acceptance-weakening", nameof(OwnerQuestionReversibility.CriterionWeakening))]
    [Xunit.InlineData("irreversible-action", nameof(OwnerQuestionReversibility.Irreversible))]
    public async Task AssignedRecommendation_PreservesExistingNonReversibleReason(
        string reason, string reversibility)
    {
        using var fixture = new Fixture();
        await fixture.RaiseQuestion(reason, IncidentRecommendation);

        var parsed = Assert.IsType<AuthorOwnerQuestionHold>(AuthorOwnerQuestionHold.TryParse(fixture.Goal.CurrentHold));
        Assert.Equal(reason, parsed.Reason);
        Assert.Equal(reversibility, parsed.Reversibility.ToString());
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"author-recommendation-{Guid.NewGuid():N}");
        private readonly OrchestratorWorkspace _workspace;
        private readonly CollaborationItemStore _collaboration;
        private readonly ConductorAuthorClaimStore _claims;
        private readonly SpecRefinerPrecedentStore _precedents;
        private readonly GoalRefinementService _refinement;
        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal DateTimeOffset Now { get; set; } = new(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
        internal TimeSpan? EffectiveWait { get; set; } = Wait;
        internal Goal Goal { get; }
        internal CollaborationItem Item { get; private set; } = null!;
        internal SqliteOperatorIntentStore Intents { get; }
        internal ConductorAuthorHost Host { get; private set; }
        internal string Identity => $"{Goal.Id.Value}:Clarification:{Item.Id}";
        internal string OrchestratorDirectory => _workspace.OrchestratorDirectory;

        internal Fixture()
        {
            Directory.CreateDirectory(_root);
            _workspace = OrchestratorWorkspace.ForDirectory(_root);
            _collaboration = CollaborationItemStore.ForDirectory(_workspace.OrchestratorDirectory);
            _claims = new ConductorAuthorClaimStore(Path.Combine(_workspace.OrchestratorDirectory, "author-claims.db"));
            _precedents = new SpecRefinerPrecedentStore(_workspace.SpecRefinerPrecedentsPath);
            Intents = SqliteOperatorIntentStore.ForDirectories(_workspace.OrchestratorDirectory, _workspace.LogDirectory);
            _refinement = new GoalRefinementService(new InMemoryModelProviderRegistry([]),
                ModelFunctionCatalog.Empty, _collaboration, _precedents);
            Goal = Kernel.CreateGoal("Choose a runtime.", [new TaskSpec(TaskId.New(), "Plan runtime", AgentRole.Planner)]);
            Kernel.ActivateGoal(Goal.Id, AgentCatalog.Default().Agents);
            Host = CreateHost();
        }

        private ConductorAuthorHost CreateHost() => new(_claims, _collaboration, new UnexpectedModel(),
            Intents, _precedents, _ => _root, new GoalLifecycleEventWriter(_workspace.GoalLifecycleEventsDirectory),
            new ConductEventLogWriter(_workspace.ConductEventsLogPath, utcNow: () => Now),
            utcNow: () => Now, recommendationWait: () => EffectiveWait);

        internal void RestartHost() { Host.Stop(); Host = CreateHost(); }
        internal void Tick() => Host.ServiceTick(Kernel);

        private async Task CreateQuestion()
        {
            Item = await _collaboration.RaiseAsync(CollaborationItemType.Clarification, Goal.Id.Value,
                "runtime", $"Question: {Question}\nFork kind: runtime", $"spec-clarification:{Goal.Id.Value}:runtime");
            Kernel.SetGoalRefinedSpec(Goal.Id, new RefinedSpec(Goal.Objective, ["Choose a runtime."],
                VerificationClass.TestVerifiable, [],
                [new RefinedSpecOpenQuestion(Item.CorrelationKey!, Question, "runtime", "Open")]));
        }

        internal async Task EscalateFromAuthor()
        {
            await CreateQuestion();
            var item = new ConductorAuthorItem(OperatorAnswerTargetKind.Clarification,
                Item.Id, Goal.Id.Value, Question, "runtime");
            Assert.True(_claims.TryClaim(item, Now));
            _claims.Preserve(item, JsonSerializer.Serialize(new { kind = "answer", text = Recommendation,
                evidenceReferences = Array.Empty<string>() }));
            Tick();
            Assert.Equal("missing-evidence", AuthorOwnerQuestionHold.TryParse(Goal.CurrentHold)!.Reason);
            Assert.Empty(await Answers());
        }

        internal async Task RaiseQuestion(string reason, string recommendation, string question = Question)
        {
            await CreateQuestion();
            new ConductorAuthorOwnerQuestion(Goal.Id.Value, OperatorAnswerTargetKind.Clarification,
                Item.Id, question, recommendation, reason).Raise(Kernel, Goal,
                new GoalLifecycleEventWriter(_workspace.GoalLifecycleEventsDirectory),
                new ConductEventLogWriter(_workspace.ConductEventsLogPath), Now, new HashSet<GoalId>());
        }

        internal HumanInputRequest RaiseAmendmentQuestion(string reason)
        {
            var request = Kernel.RequestHumanInputDeduplicated(Goal.Id, Goal.Tasks.Single().Id, Question,
                kind: HumanWaitKind.PlannerBriefAmendment, amendmentCriterionIndex: 1,
                amendmentProposedText: "Use the supported runtime version.").Request;
            Assert.Equal(HumanWaitKind.PlannerBriefAmendment, request.Kind);
            Assert.NotNull(request.Amendment);
            new ConductorAuthorOwnerQuestion(Goal.Id.Value, OperatorAnswerTargetKind.HumanInput,
                request.Id.Value, Question, Recommendation, reason).Raise(Kernel, Goal,
                new GoalLifecycleEventWriter(_workspace.GoalLifecycleEventsDirectory),
                new ConductEventLogWriter(_workspace.ConductEventsLogPath), Now, new HashSet<GoalId>());
            return request;
        }

        internal async Task<IReadOnlyList<OperatorIntentRecord>> Answers() =>
            (await Intents.ListForGoalAsync(Goal.Id.Value, int.MaxValue)).Where(i => i.Verb == OperatorIntentVerbs.Answer).ToArray();
        internal async Task<CollaborationItem> Reload() =>
            (await _collaboration.ListAsync(Goal.Id.Value)).Single(item => item.Id == Item.Id);

        internal OperatorIntentExecutionResult ApplyPending()
        {
            var coordinator = new OperatorIntentCoordinator(Intents, decisions: _collaboration,
                goalStateVersionResolver: _ => 0,
                clarificationAnswers: (correlation, text, version) =>
                    _refinement.TryResolveOpenClarificationAsync(correlation, text, version));
            var applied = OperatorIntentGoalApplication.ApplyPending(Kernel, Goal, coordinator,
                new ConductorParallelAcceptanceAttemptCoordinator(
                    Path.Combine(_workspace.OrchestratorDirectory, "acceptance-gate-attempts"),
                    TrunkBranchName.Default, _workspace.ExecutionDirectory)).Result;
            coordinator.CompletePersisted([Goal.Id]);
            return applied;
        }

        internal Task<OperatorIntentRecord> EnqueueHumanAnswer()
        {
            var payload = new AnswerOperatorIntentPayload(OperatorAnswerTargetKind.Clarification,
                Item.Id, Goal.Id.Value, "Use Linux instead.", OperatorActorKind.Human, [], null);
            return Intents.EnqueueAsync(new OperatorIntentRecord(Guid.NewGuid().ToString("N"),
                Guid.NewGuid().ToString("N"), OperatorIntentVerbs.Answer, Goal.Id.Value, null,
                JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [], "owner", "cli", "local-process", Now));
        }

        internal Task<OperatorIntentRecord> EnqueueAmendmentAnswer(HumanInputRequestId requestId, OperatorActorKind actorKind)
        {
            var payload = new AnswerOperatorIntentPayload(OperatorAnswerTargetKind.HumanInput,
                requestId.Value, Goal.Id.Value, Recommendation, actorKind);
            var id = Guid.NewGuid().ToString("N");
            return Intents.EnqueueAsync(new OperatorIntentRecord(id, id, OperatorIntentVerbs.Answer, Goal.Id.Value, null,
                JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [],
                actorKind == OperatorActorKind.Agent ? "author" : "operator", "cli", "local-process", Now,
                ActorKind: actorKind));
        }

        internal string[] ApplicationEvents() => !File.Exists(_workspace.ConductEventsLogPath) ? [] :
            File.ReadAllLines(_workspace.ConductEventsLogPath).Select(line =>
            {
                using var document = JsonDocument.Parse(line);
                return document.RootElement.GetProperty("detail").GetString()!;
            }).Where(detail => detail.Contains("kind=recommendation-applied", StringComparison.Ordinal)).ToArray();

        public void Dispose() { Host.Stop(); Directory.Delete(_root, recursive: true); }
    }

    private sealed class UnexpectedModel : IConductorAuthorModelRound
    {
        public Task<string> DispatchAsync(ConductorAuthorRoundInput input, string workingDirectory,
            CancellationToken cancellationToken) => throw new InvalidOperationException("Unexpected model dispatch.");
    }
}
