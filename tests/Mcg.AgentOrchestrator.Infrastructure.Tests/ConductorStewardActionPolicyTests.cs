using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using Policy = Mcg.AgentOrchestrator.App.Orchestration.ConductorStewardActionPolicy;

// Parallel-safe: all stores, goals, clocks and model replies are fixture-local.
public sealed class ConductorStewardActionPolicyTests
{
    [Fact]
    public void Entries_EachActionHasDecision_AllowedActionsNameEvidence()
    {
        string[] allowed = ["close D", "close E", "reopen-regate G", "reopen-regate G legacy", "reopen-regate I",
            "route NewTestFinding", "route ContractClarification", "route E ContractClarification",
            "route MainDriftConflict"];
        string[] refused = ["close unlisted", "reopen-regate unlisted", "route unlisted", "verify-manual", "unknown shape"];
        Assert.Equal(allowed, Policy.Entries.Where(entry => entry.Allowed).Select(entry => entry.Action));
        Assert.Equal(refused, Policy.Entries.Where(entry => !entry.Allowed).Select(entry => entry.Action));
        Assert.All(Policy.Entries, entry => Assert.Equal(entry.Allowed, !string.IsNullOrWhiteSpace(entry.EvidenceRule)));
    }

    [Fact]
    public void Evaluate_RouteCausesAndUnlistedShapes_RespectBoundaryAndLiveness()
    {
        using var h = new StewardCaseDHarness();
        h.Seed();
        var route = new AdjudicateOperatorIntentPayload("route", "feedback",
            ["steward-case=H", "steward-trigger=key"], 7, h.Root, nameof(RetryCause.MainDriftConflict),
            Precedent: $"steward-case=H trigger={h.Goal.Id.Value}:{h.Task.Id.Value}:{h.Head}:DeveloperMainDriftConflict");
        string? Evaluate(AdjudicateOperatorIntentPayload payload) =>
            ConductorStewardSubmitAdmission.Evaluate(h.Goal, h.Task, payload, h.Clock.UtcNow, _ => 7);
        Assert.Equal(Policy.Drift, Policy.Classify(h.Goal, h.Task, route, h.Clock.UtcNow));
        Assert.Null(Evaluate(route));
        foreach (var cause in Enum.GetValues<RetryCause>())
        {
            var proposal = route with { Cause = cause.ToString(), EvidenceReferences = ["steward-case=B"],
                Precedent = "steward-case=B trigger=example" };
            var expected = cause switch
            {
                RetryCause.NewTestFinding => Policy.Finding,
                RetryCause.ContractClarification => Policy.Clarification,
                _ => Policy.OtherRoute
            };
            Assert.Equal(expected, Policy.Classify(h.Goal, h.Task, proposal, h.Clock.UtcNow));
            Assert.Equal(expected.Allowed ? null : "steward-capability-boundary", Evaluate(proposal));
        }
        foreach (var shape in new[] { "reopen-regate", "close", "verify-manual", "unknown" })
            Assert.Equal("steward-capability-boundary", Evaluate(route with { Shape = shape }));
        Assert.Equal("goal-not-live", ConductorStewardSubmitAdmission.Evaluate(
            h.Goal, h.Task, route, h.Clock.UtcNow, _ => 7, _ => false));
        Assert.Equal("goal-not-live", ConductorStewardSubmitAdmission.Evaluate(
            h.Goal, h.Task, route, h.Clock.UtcNow, _ => null));
        Assert.Equal("goal-not-live", ConductorStewardSubmitAdmission.Evaluate(
            h.Goal, h.Task, route, h.Clock.UtcNow, _ => throw new IOException()));
        h.Kernel.CancelGoal(h.Goal.Id, "terminal before submit");
        Assert.Equal("goal-not-live", Evaluate(route with { Shape = "verify-manual" }));
    }

    [Fact]
    public async Task Regates_StrandedAndApparatusCases_AdmitBoth()
    {
        using var h = new StewardCaseGHarness();
        h.Host.ServiceTick(h.Kernel);
        var intent = Assert.Single(await h.Intents.ListForGoalAsync(h.Goal.Id.Value));
        var payload = JsonSerializer.Deserialize<AdjudicateOperatorIntentPayload>(intent.PayloadJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(Policy.CaseG, Policy.Classify(h.Goal, h.Target, payload, h.Clock.UtcNow));
        Assert.Equal(Policy.LegacyG, Policy.Classify(h.Goal, h.Target,
            payload with { Precedent = "steward-case=G trigger=legacy" }, h.Clock.UtcNow));
        Assert.True(h.Kernel.ReconcileGoalAcceptanceFailed(h.Goal.Id, ["lane"], "gate failed", h.Head));
        var apparatus = new AdjudicateOperatorIntentPayload("reopen-regate", "gate",
            ["steward-case=I", $"branch-head={h.Head}", "apparatus-gate=regate"], 7, h.Root,
            Precedent: "steward-case=I trigger=gate");
        Assert.Equal(Policy.Apparatus, Policy.Classify(h.Goal, h.Target, apparatus, h.Clock.UtcNow));
        Assert.Null(ConductorStewardSubmitAdmission.Evaluate(h.Goal, h.Target, apparatus, h.Clock.UtcNow, _ => 7));
    }

    [Theory]
    [InlineData("B", "live")]
    [InlineData("B", "terminal")]
    [InlineData("B", "absent")]
    [InlineData("B", "missing")]
    [InlineData("D", "live")]
    [InlineData("D", "terminal")]
    [InlineData("D", "absent")]
    [InlineData("E", "live")]
    [InlineData("E", "terminal")]
    [InlineData("E", "absent")]
    [InlineData("E", "retry-missing")]
    public async Task Harvest_AdmissionChecksCurrentGoal_SubmitsOrRecordsOneSkip(string producer, string state)
    {
        var reads = 0;
        AgentOrchestratorKernel kernel;
        Goal goal;
        ConductorStewardHost host;
        SqliteOperatorIntentStore intents;
        string log;
        using IDisposable fixture = producer switch
        {
            "D" or "E" => new StewardCaseDHarness(),
            _ => new StewardHarness("B")
        };
        switch (fixture)
        {
            case StewardCaseDHarness d when producer == "D":
                d.Seed(rejection: false);
                ConductorBatchLoopTestsStewardCaseDClose.ReplyClose(d);
                (kernel, goal, intents, log) = (d.Kernel, d.Goal, d.Intents, d.ConductPath);
                host = CreateHost(d.Root, d.Triggers, d.Detector, d.Model, d.Sources, () => d.Clock.UtcNow);
                break;
            case StewardCaseDHarness e:
                // The case-E harness lives in the separate Conductor test assembly.
                // Reuse the shared close stores with a Reviewer retry in a fresh kernel.
                kernel = new AgentOrchestratorKernel(e.Clock);
                goal = SeedReviewerFinding(kernel, e);
                e.Model.Reply(JsonSerializer.Serialize(new
                {
                    kind = "close", targetTaskId = goal.Tasks[0].Id.Value, text = "Explanation addresses the finding.",
                    evidenceReferences = new[] { "finding=format" }
                }));
                (intents, log) = (e.Intents, e.ConductPath);
                host = CreateHost(e.Root, e.Triggers, e.Detector, e.Model, e.Sources, () => e.Clock.UtcNow);
                break;
            default:
                var b = (StewardHarness)fixture;
                StewardHarvestFixture.SeedPlannerFailure(b);
                b.Model.Reply(StewardHarvestFixture.Route(b));
                (kernel, goal, intents, log) = (b.Kernel, b.Goal, b.Intents, b.ConductPath);
                host = StewardHarvestFixture.CreateHost(b, Version);
                break;
        }
        host.ServiceTick(kernel);
        await host.CurrentRound!.WaitAsync(TimeSpan.FromSeconds(30));
        host.ServiceTick(kernel);
        var queued = await intents.ListForGoalAsync(goal.Id.Value);
        var skips = File.ReadLines(log).Where(line => line.Contains("kind=skip", StringComparison.Ordinal)).ToArray();
        if (state == "live")
        {
            Assert.Empty(skips);
            Assert.Equal(producer == "E" ? 2 : 1, queued.Count);
            var actions = queued.OrderBy(intent => intent.CreatedAt).Select(intent =>
            {
                var payload = JsonSerializer.Deserialize<AdjudicateOperatorIntentPayload>(intent.PayloadJson,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                var task = goal.Tasks.Single(item => item.Id.Value == intent.TaskId);
                Assert.Contains($"steward-case={producer}", payload.EvidenceReferences);
                Assert.Contains(payload.EvidenceReferences, reference => reference.StartsWith("steward-trigger=", StringComparison.Ordinal));
                return Policy.Classify(goal, task, payload, intent.CreatedAt);
            });
            Policy.Entry[] expected = producer switch
            {
                "D" => [Policy.CloseD],
                "E" => [Policy.CloseE, Policy.ReviewerRetry],
                _ => [Policy.Clarification]
            };
            Assert.Equal(expected, actions);
        }
        else
        {
            Assert.Empty(queued);
            Assert.Contains("reason=goal-not-live", Assert.Single(skips));
            Assert.Equal(state == "retry-missing" ? 4 : 3, reads);
        }

        long? Version(GoalId id)
        {
            reads++;
            // Claim and harvest each read once before the submit-time read.
            if (reads == 3)
            {
                if (state == "missing") return null;
                if (state is "terminal" or "absent") kernel.CancelGoal(id, "cancel at submit");
                if (state == "absent") Assert.Equal(1, kernel.EvictTerminalGoalAggregates([id]));
            }
            return reads == 4 && state == "retry-missing" ? null : 7;
        }

        ConductorStewardHost CreateHost(string root, ConductorStewardTriggerStore triggers,
            ConductorStewardTriggerDetector detector, StewardFakeModel model, ConductorStewardCaseDSources sources,
            Func<DateTimeOffset> clock) =>
            new(triggers, detector, model, intents, new AdjudicationEvidenceResolver(root), Version, _ => root,
                new GoalLifecycleEventWriter(Path.Combine(root, "lifecycle")),
                new ConductEventLogWriter(log), utcNow: clock, caseDSources: sources);
    }

    private static Goal SeedReviewerFinding(AgentOrchestratorKernel kernel, StewardCaseDHarness fixture)
    {
        var developer = new TaskSpec(TaskId.New(), "Address finding", AgentRole.Developer);
        var reviewer = new TaskSpec(TaskId.New(), "Review candidate", AgentRole.Reviewer);
        var goal = kernel.CreateGoal("Reviewer retry", [developer, reviewer]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec("Explain unchanged candidate",
            ["Reviewer checks the explanation."], VerificationClass.TestVerifiable, [], []));
        var clock = fixture.Clock;
        kernel.ReportTaskProgress(goal.Id, developer.Id, WorkTaskStatus.Completed, "candidate ready");
        kernel.RecordTaskVerification(goal.Id, developer.Id,
            new TaskVerificationRecord("focused", fixture.Root, 0, "passed", "", clock.UtcNow));
        kernel.ReportTaskProgress(goal.Id, reviewer.Id, WorkTaskStatus.Completed, "verdict=needs-work");
        kernel.RecordTaskVerification(goal.Id, reviewer.Id,
            new TaskVerificationRecord("review", fixture.Root, 1,
                "WORKER_RESULT:\nverdict: needs-work\nblockers: WORKER_RESULT format is incomplete\nEND_WORKER_RESULT",
                "", clock.UtcNow, WorkerResultPresent: true, CandidateIdentity: new CandidateIdentity("patch", "base", "manifest")));
        clock.Advance();
        kernel.RetryTaskAutomatically(goal.Id, developer.Id,
            $"auto-review-retry round 1 convergence brief: Reviewer task {reviewer.Id.Value[..8]} verdict=needs-work; " +
            "retry upstream Developer task.\nFinding: WORKER_RESULT format is incomplete.", RetryCause.NewSourceFinding);
        clock.Advance();
        kernel.RecordTaskDispatch(goal.Id, developer.Id,
            new TaskDispatchRecord("worker", "test.exe", fixture.Root, clock.UtcNow, BaseCommit: fixture.Head));
        clock.Advance();
        kernel.RecordTaskVerification(goal.Id, developer.Id, new TaskVerificationRecord("test.exe", fixture.Root, 1,
            StewardCaseDHarness.WorkerResult,
            "DISPATCH_REJECTED reason=no-change-evidence", clock.UtcNow,
            WorkerResultPresent: true, OrchestratorFailureReason: "no-change-evidence"));
        kernel.ReportTaskProgress(goal.Id, developer.Id, WorkTaskStatus.Failed, "no commit");
        return goal;
    }
}
