using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class UnchangedCandidateAutomaticRetryTests
{
    [Fact]
    public void IncompleteScopeRecoveryRetryDispatchesDeveloperWithinOneAdvance()
    {
        var scenario = new Scenario();
        var result = scenario.Driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.Equal(RetryCause.ContractClarification, scenario.Developer.PendingRetryCause);
        Assert.Equal(scenario.Clock.UtcNow, scenario.Developer.LatestRetryAt);
        Assert.IsType<ConductorAdvanceOutcome.Executed>(result.Outcome);
        Assert.Equal(scenario.Developer.Id, Assert.Single(scenario.Starts));
        Assert.Contains(scenario.Developer.CriterionRetryFeedback,
            entry => entry.Contains("exact-blocker - failing candidate fixture", StringComparison.Ordinal));
        Assert.Empty(scenario.Escalations);
        var decision = Assert.Single(scenario.Goal.Timeline.Select(evt => evt.TickOutcome?.Decision)
            .OfType<PolicyDecisionRecord>().Where(item => item.Stage == UnchangedCandidatePolicy.StageName));
        Assert.Equal("Route", decision.Action);
        Assert.Equal("developer-automatic-retry", decision.DiscriminatingEvidence);
        Assert.Contains("exit=developer-retry", decision.Reason, StringComparison.Ordinal);
        Assert.Contains(scenario.Developer.Id.Value, decision.Reason, StringComparison.Ordinal);
        Assert.Contains(scenario.Identity.Canonical, decision.Reason, StringComparison.Ordinal);
        Assert.Contains("ContractClarification", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void RecoveryRetryNotAdmittedEscalatesAtOnceNamingFailedStep()
    {
        var scenario = new Scenario(recordDecision: false);
        var result = scenario.Driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Permissive);

        var escalation = Assert.IsType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
        Assert.Contains("decision-record-unavailable", Assert.Single(scenario.Escalations), StringComparison.Ordinal);
        Assert.Empty(scenario.Starts);
        var decision = Assert.IsType<PolicyDecisionRecord>(escalation.Decision);
        Assert.Equal(UnchangedCandidatePolicy.StageName, decision.Stage);
        Assert.Equal("Escalate", decision.Action);
        Assert.Equal("developer-automatic-retry-failed", decision.DiscriminatingEvidence);
        Assert.Contains("decision-record-unavailable", decision.Reason, StringComparison.Ordinal);
        Assert.Contains(scenario.Developer.Id.Value, decision.Reason, StringComparison.Ordinal);
        Assert.Contains(scenario.Identity.Canonical, decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void RecoveryRetryIssuanceFailureNamesTheFailedStep()
    {
        var scenario = new Scenario(rejectRetry: true);
        var result = scenario.Driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Permissive);

        var escalation = Assert.IsType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
        Assert.Contains("unchanged-candidate-recovery-retry-not-issued", Assert.Single(scenario.Escalations), StringComparison.Ordinal);
        Assert.Empty(scenario.Starts);
        var decision = Assert.IsType<PolicyDecisionRecord>(escalation.Decision);
        Assert.Equal(UnchangedCandidatePolicy.StageName, decision.Stage);
        Assert.Equal("Escalate", decision.Action);
        Assert.Equal("developer-automatic-retry-failed", decision.DiscriminatingEvidence);
        Assert.Contains("retry refused by fixture", decision.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("candidate")]
    [InlineData("verdict")]
    [InlineData("later-retry")]
    public void RecoveryReceiptMustMatchLatestVerdictCandidateAndRetry(string mismatch)
    {
        var scenario = new Scenario();
        var task = scenario.Developer;
        var verdict = Assert.IsType<TaskVerificationRecord>(task.LastVerification);
        scenario.Kernel.RetryTaskAutomatically(scenario.Goal.Id, task.Id,
            "recovery", RetryCause.ContractClarification);
        var bound = mismatch switch
        {
            "candidate" => verdict with { CandidateIdentity = new CandidateIdentity("other", "base", "manifest") },
            "verdict" => verdict with { CompletedAt = verdict.CompletedAt.AddTicks(-1) },
            _ => verdict
        };
        var receipt = UnchangedCandidateRule.RecoveryReceipt(task, bound);
        scenario.Kernel.RecordGoalPolicyDecision(scenario.Goal.Id, receipt.Reason,
            new ConductorTickOutcomePayload("Executed", "Failed", null, receipt));

        if (mismatch == "later-retry")
        {
            Assert.NotNull(UnchangedCandidateRule.RecoveryFacts(scenario.Goal, task, scenario.Identity));
            scenario.Kernel.RetryTask(scenario.Goal.Id, task.Id, "operator repeat", RetryCause.UnchangedContextRepeat);
        }

        Assert.Null(UnchangedCandidateRule.RecoveryFacts(scenario.Goal, task, scenario.Identity));
        Assert.NotNull(UnchangedCandidateRule.Evaluate(scenario.Goal, task, scenario.Identity));
    }

    [Fact]
    public void AdmissionFailureAfterVerificationResetUsesCapturedVerdict()
    {
        var scenario = new Scenario(failAdmission: true);
        var result = scenario.Driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.Null(scenario.Developer.LastVerification);
        Assert.Empty(scenario.Starts);
        var escalation = Assert.IsType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
        var decision = Assert.IsType<PolicyDecisionRecord>(escalation.Decision);
        Assert.Equal(UnchangedCandidatePolicy.StageName, decision.Stage);
        Assert.Equal("Escalate", decision.Action);
        Assert.Contains("retry admission failed", Assert.Single(scenario.Escalations), StringComparison.Ordinal);
        Assert.Contains(scenario.Identity.Canonical, decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void DeveloperVerdictWithoutRecoveryRetryHoldsAndEscalatesAfterConsecutiveHolds()
    {
        var scenario = new Scenario();
        var goal = scenario.Goal;
        var developer = scenario.Developer;
        scenario.Kernel.RetryTask(goal.Id, developer.Id, "repeat without new input", RetryCause.UnchangedContextRepeat);
        scenario.Driver.UnchangedCandidateHoldEscalationTicks = 3;
        for (var tick = 1; tick <= 3; tick++)
        {
            var result = scenario.Driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Conservative);
            var held = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
            Assert.Contains("UNCHANGED_CANDIDATE role=Developer verdict=revision-requested", held.Reason, StringComparison.Ordinal);
            Assert.Equal(tick < 3 ? 0 : 1, scenario.Escalations.Count);
        }
        var reason = Assert.Single(scenario.Escalations);
        Assert.Contains("consecutive_holds=3", reason, StringComparison.Ordinal);
        Assert.Contains($"heldTask={developer.Id.Value}", reason, StringComparison.Ordinal);
        Assert.Single(goal.Timeline, evt => evt.TaskId == developer.Id && evt.Kind == ProgressKind.TaskNote &&
            evt.Message.StartsWith("UNCHANGED_CANDIDATE_ESCALATED key=", StringComparison.Ordinal));
        Assert.Empty(scenario.Starts);
    }

    // Recovery and verification share an instant, so a strictly later role input cannot mask the guard.
    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2026, 12, 2, 16, 29, 38, TimeSpan.Zero);
    }

    private sealed class Scenario
    {
        internal IClock Clock { get; } = new FixedClock();
        internal AgentOrchestratorKernel Kernel { get; }
        internal Goal Goal { get; }
        internal TaskSpec Developer { get; } = new(TaskId.New(), "Implement", AgentRole.Developer);
        internal CandidateIdentity Identity { get; } = new("patch", "base", "manifest");
        internal ConductorDriver Driver { get; }
        internal List<TaskId> Starts { get; } = [];
        internal List<string> Escalations { get; } = [];

        internal Scenario(bool recordDecision = true, bool rejectRetry = false, bool failAdmission = false)
        {
            Kernel = new AgentOrchestratorKernel(Clock);
            Goal = Kernel.CreateGoal("Recover incomplete scope", [Developer]);
            Kernel.ActivateGoal(Goal.Id, ConductorDriverFixture.DefaultAgents());
            Kernel.RecordTaskDispatch(Goal.Id, Developer.Id,
                new TaskDispatchRecord("fixture", "test.exe", @"C:\tmp", Clock.UtcNow, CandidateIdentity: Identity));
            var host = new TaskProcessRecord(4201, "test.exe", @"C:\tmp", "stdout", "stderr", "exit",
                Clock.UtcNow, null, null);
            Kernel.RecordTaskProcessStarted(Goal.Id, Developer.Id, host);
            Kernel.RecordTaskProcessRefreshed(Goal.Id, Developer.Id,
                host with { CompletedAt = Clock.UtcNow, ExitCode = 1, ChildProcessId = 4202 },
                new TaskVerificationRecord(
                    "test.exe", @"C:\tmp", 1, IncompleteScopeRetryRecovery.ClosingAccount + "\n" +
                    IncompleteScopeRetryRecovery.ResultBlock, "", Clock.UtcNow,
                    WorkerResultPresent: true, AssignedScopeComplete: false, CandidateIdentity: Identity,
                    DispatchStartedAt: Clock.UtcNow, ChildProcessId: 4202));
            Assert.Equal(WorkTaskStatus.Failed, Developer.Status);
            Assert.Equal(RetryCause.ContractClarification, AutomaticWorkerRetryCause.Resolve(Developer));

            Driver = ConductorDriverFixture.MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                recordCriterionRetryFeedback: Kernel.RecordCriterionRetryFeedback,
                retryTaskWithCause: (goalId, taskId, message, round, cause) =>
                {
                    if (rejectRetry) throw new InvalidOperationException("retry refused by fixture");
                    var issued = Kernel.RetryTaskAutomatically(goalId, taskId, message, cause, retryRoundKind: round);
                    return failAdmission ? new TaskSpec(TaskId.New(), "Wrong target", AgentRole.Developer) : issued;
                },
                dispatchAndStart: goal =>
                {
                    Starts.Add(Assert.Single(ConductorDriver.ReadyCandidateTasks(goal)).Id);
                    return DispatchStartOutcome.Started();
                },
                recordTaskNote: (goalId, taskId, note) => Kernel.RecordTaskNote(goalId, taskId, note),
                writeEscalation: (_, _, reason) => Escalations.Add(reason));
            if (recordDecision)
                Driver.OverrideCandidateIdentityResolverForTests(_ => Identity, Kernel);
            else
                Driver.OverrideCandidateIdentityResolverForTests(_ => Identity);
        }
    }
}
