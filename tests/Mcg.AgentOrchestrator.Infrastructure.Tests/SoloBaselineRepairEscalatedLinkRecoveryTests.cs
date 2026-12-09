using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each scenario uses a private repository and stores.
public sealed class SoloBaselineRepairEscalatedLinkRecoveryTests
{
    [Fact]
    public async Task Moved_main_with_passing_exact_case_retires_the_finding_and_releases_the_hold()
    {
        using var scenario = new Scenario();
        await scenario.ArrangeEscalatedLink();
        var group = scenario.Store.ReadGroup(scenario.Finding.GroupKey);
        var otherDependent = GoalId.New().Value;
        scenario.Store.Retain(otherDependent, [scenario.Finding]);
        var main = scenario.AdvanceMain();
        var validationKey = SoloBaselineRepairStore.ValidationKey(scenario.Finding, main);

        Assert.True(scenario.DeclinesAdmission());
        Assert.Empty(scenario.CheckRequests);
        Assert.Null(scenario.Tick());

        Assert.Equal(validationKey, Assert.Single(scenario.CheckRequests));
        var run = Assert.Single(scenario.Verifier.FocusedRuns);
        Assert.Equal(scenario.Finding.Request, run.Request);
        Assert.Equal(main, run.Sha);
        var reopened = new SoloBaselineRepairStore(scenario.StorePath);
        var retirement = Assert.Single(reopened.ReadRetiredFindings(scenario.Goal.Id.Value));
        Assert.Equal(scenario.Finding.Key, retirement.Finding.Key);
        Assert.Equal($"fixed-on-main:{main}:{validationKey}", retirement.SupersedingAttempt);
        var validation = Assert.IsType<SoloRepairCheckReceipt>(reopened.ReadRepairValidation(scenario.Finding, main));
        Assert.Equal("passed", validation.Outcome);
        Assert.NotNull(validation.Proof);
        Assert.Equal(SoloRepairLinkState.Withdrawn, scenario.LinkState);
        Assert.Equal($"FixedOnMain after Escalated (GroupUnavailable): fixed-on-main:{main}:{validationKey}",
            scenario.LinkDisposition());
        Assert.Equal(group, reopened.ReadGroup(scenario.Finding.GroupKey));
        Assert.Single(reopened.ReadFindings(otherDependent));
        Assert.Empty(reopened.ReadRetiredFindings(otherDependent));
        Assert.False(scenario.DeclinesAdmission());
        Assert.Equal(GoalStatus.Verified, scenario.Goal.Status);
    }

    [Theory]
    [InlineData("unmoved")]
    [InlineData("failed")]
    [InlineData("pending")]
    public async Task Escalated_link_retains_the_hold_without_passing_moved_main_evidence(string outcome)
    {
        using var scenario = new Scenario(validationPasses: false, unavailable: outcome == "pending");
        await scenario.ArrangeEscalatedLink();
        var main = outcome == "unmoved" ? scenario.Main : scenario.AdvanceMain();

        scenario.AssertEscalatedHold(scenario.Tick());

        Assert.Equal(SoloRepairLinkState.Escalated, scenario.LinkState);
        Assert.Single(scenario.Store.ReadFindings(scenario.Goal.Id.Value));
        Assert.Empty(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));
        Assert.True(scenario.DeclinesAdmission());
        if (outcome == "unmoved")
            Assert.Empty(scenario.CheckRequests);
        else
            Assert.Equal(SoloBaselineRepairStore.ValidationKey(scenario.Finding, main), Assert.Single(scenario.CheckRequests));
        Assert.Equal(outcome == "failed" ? "failed" : null,
            scenario.Store.ReadRepairValidation(scenario.Finding, main)?.Outcome);
    }

    internal sealed class Scenario(bool validationPasses = true, bool unavailable = false) : IDisposable
    {
        private readonly SoloAttributedFailureRouteFixture _fixture = new();
        private SoloBaselineRepairCoordinator _coordinator = null!;
        internal AgentOrchestratorKernel Kernel { get; private set; } = null!;
        internal Goal Goal => Kernel.GetGoal(_fixture.Goal.Id);
        internal string Main { get; private set; } = null!;
        internal GateReadyCandidateRevisionPair CurrentPair => new(Finding.Candidate, Main);
        internal OrchestratorWorkspace Workspace { get; private set; } = null!;
        internal string StorePath => Path.Combine(Workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        internal SoloBaselineRepairStore Store { get; private set; } = null!;
        internal SoloRepairFinding Finding { get; private set; } = null!;
        internal SoloRepairWorkflowTests.ControlledVerifier Verifier { get; private set; } = null!;
        internal List<string> CheckRequests { get; } = [];
        internal SoloRepairLinkState LinkState => Store.ReadDependencies(Goal.Id.Value)[Finding.GroupKey].State;

        internal async Task ArrangeEscalatedLink()
        {
            await _fixture.Produce(baselineFails: true, singleRow: true);
            _fixture.Record(_fixture.Summary);
            Finding = Assert.Single(SoloRepairEvidenceTests.Read(_fixture).Findings);
            Assert.True(Finding.Inherited, Finding.Reason);
            Main = _fixture.Context.MainSha;
            Assert.Equal(Finding.Baseline, Main);
            Workspace = SoloRepairWorkflowTests.Workspace(_fixture);
            var snapshot = _fixture.Kernel.ExportSnapshot();
            Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
            {
                Goals = snapshot.Goals.Select(goal => goal with { Status = GoalStatus.Verified }).ToArray()
            });
            Store = new(StorePath);
            Store.Retain(Goal.Id.Value, [Finding]);
            var repair = Kernel.CreateGoal("Cancelled canonical repair");
            Kernel.CancelGoal(repair.Id, "Fixture cancelled repair");
            Store.ReserveGroup(Finding.GroupKey, "{}");
            Store.AcknowledgeRepair(Finding.GroupKey, repair.Id.Value);

            Verifier = new(_fixture.Root) { Finding = Finding, RefreshedBaselinePass = validationPasses };
            _coordinator = new(Workspace, Kernel, Verifier, _ => CurrentPair, _ => _fixture.Context,
                () => throw new InvalidOperationException("The fixture has inherited proof only."),
                _ => GoalLifecycleFacts.None,
                (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
                (request, _) =>
                {
                    CheckRequests.Add(request);
                    if (unavailable) throw new DotnetBuildSlotsBusyException(new("fixture-stable-slot", []));
                    return AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(Workspace.OrchestratorDirectory);
                });
            Assert.Equal(GoalStatus.Verified, Goal.Status);
            Tick();
            Assert.Equal(SoloRepairGroupState.Retired, Store.ReadGroup(Finding.GroupKey)?.State);
            Assert.Equal(SoloRepairLinkState.Linked, LinkState);
            AssertEscalatedHold(Tick());
            Assert.Equal(SoloRepairLinkState.Escalated, LinkState);
        }

        internal string AdvanceMain()
        {
            _fixture.Git("checkout", "main");
            _fixture.Git("commit", "--allow-empty", "-m", "Advance main independently of the repair");
            Main = _fixture.Git("rev-parse", "HEAD");
            Assert.NotEqual(Finding.Baseline, Main);
            return Main;
        }

        internal ConductorAdvanceResult? Tick() =>
            _coordinator.TryAdvance(Goal, Goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive, pass: Guid.NewGuid());

        internal bool DeclinesAdmission() =>
            _coordinator.TryDeclineAdmission(Goal, Finding.Candidate, Main, out _);

        internal void AssertEscalatedHold(ConductorAdvanceResult? result)
        {
            var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result?.Outcome);
            Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, hold.Decision?.DiscriminatingEvidence);
            Assert.Equal($"Escalated repair link for group {Finding.GroupKey}. Restore a usable repair group or obtain a recovery decision for the dependent.",
                hold.Decision?.Reason);
        }

        internal string? LinkDisposition()
        {
            using var db = Store.Open();
            using var command = SoloBaselineRepairStore.Command(db, """
                SELECT disposition_detail FROM solo_repair_dependency WHERE goal = $goal AND group_key = $key
                """, ("$goal", Goal.Id.Value), ("$key", Finding.GroupKey));
            return command.ExecuteScalar() as string;
        }

        public void Dispose() => _fixture.Dispose();
    }
}
