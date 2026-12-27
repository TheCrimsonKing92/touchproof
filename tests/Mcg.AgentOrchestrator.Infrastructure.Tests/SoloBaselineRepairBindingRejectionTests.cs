using Mcg.AgentOrchestrator.Infrastructure;
using Binding = Mcg.AgentOrchestrator.Infrastructure.SoloRepairBindingEvent;
using BindingModel = SoloBaselineRepairBindingLifecycleModelTests.BindingModel;
using GroupState = Mcg.AgentOrchestrator.Infrastructure.SoloRepairGroupState;
using LinkState = Mcg.AgentOrchestrator.Infrastructure.SoloRepairLinkState;
using Transition = Mcg.AgentOrchestrator.Infrastructure.SoloRepairCheckTransitionKind;

// Parallel-safe: each scenario uses its own database and proof directory.
public sealed class SoloBaselineRepairBindingRejectionTests
{
    [Fact]
    public void Tenth_tick_acknowledgment_expires_the_reservation_before_creating_a_binding()
    {
        using var model = new BindingModel();
        model.Apply(new Binding.Reserve("group", "payload", Guid.NewGuid()));
        for (var i = 0; i < 9; i++) model.Apply(model.Observation());
        model.Reopen();
        var acknowledgment = new Binding.Acknowledge("group", "repair", Guid.NewGuid());
        var late = model.Apply(acknowledgment);
        Assert.Equal(Transition.Rejected, late.Kind);
        Assert.Equal(GroupState.IntakeEscalated, late.Group);
        var group = Assert.IsType<SoloRepairGroup>(model.Store.ReadGroup("group"));
        Assert.Null(group.RepairGoal);
        Assert.False(group.SuppliesLandingEvidence);
        model.AssertReplay(acknowledgment);
        model.AssertReplay(model.Observation(validated: true));
        model.AssertReplay(new Binding.Link("group", "dependent"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_disposed_binding_rejects_late_evidence_and_same_intake_recovery(bool retire)
    {
        using var model = new BindingModel();
        var finding = SoloRepairReplaySupport.Finding();
        model.Apply(new Binding.Reserve(finding.GroupKey, "payload", Guid.NewGuid()));
        var acknowledgment = new Binding.Acknowledge(finding.GroupKey, "repair", Guid.NewGuid());
        model.Apply(acknowledgment);
        Assert.Equal(LinkState.Linked, model.Apply(new Binding.Link(finding.GroupKey, "dependent")).Link);
        var expected = retire ? GroupState.Retired : GroupState.RepairEscalated;
        if (retire)
        {
            var invalid = new Binding.RepairGoalInvalid(finding.GroupKey, "repair", finding.GroupKey, SoloRepairGoalFault.Abandoned);
            Assert.Equal(expected, model.Apply(invalid).Group);
        }
        else
        {
            model.Clock.Advance(TimeSpan.FromDays(7));
            var lateValidation = new Binding.DeadlineObserved(finding.GroupKey, Guid.NewGuid(), model.Clock.GetUtcNow().UtcTicks,
                GroupState.Bound, finding.GroupKey, Dependent: null, LinkGeneration: null, Validated: true);
            Assert.Equal(expected, model.Apply(lateValidation).Group);
            model.AssertReplay(lateValidation);
        }

        model.Reopen();
        var group = Assert.IsType<SoloRepairGroup>(model.Store.ReadGroup(finding.GroupKey));
        Assert.Equal("repair", group.RepairGoal);
        Assert.False(group.SuppliesLandingEvidence);
        Assert.Equal("passed", SoloRepairWorkflowTests.RecordPassedValidation(model.Store, finding, finding.Main).Outcome);
        Assert.False(model.Store.IsEvidenceCurrent("dependent", [finding], finding.Candidate, finding.Main));
        model.AssertReplay(acknowledgment);
        model.AssertReplay(new Binding.DeadlineObserved(finding.GroupKey, Guid.NewGuid(), model.Clock.GetUtcNow().UtcTicks,
            expected, finding.GroupKey, Dependent: null, LinkGeneration: null, Validated: true));
        model.AssertReplay(new Binding.Rebind(finding.GroupKey, finding.GroupKey, finding.GroupKey, "successor"));
        Assert.Equal(expected, model.Store.ReadGroup(finding.GroupKey)?.State);
    }

    [Fact]
    public void An_escalated_link_rejects_relinking_or_late_validation_after_a_successor_is_bound()
    {
        using var model = new BindingModel();
        var link = new Binding.Link("group", "dependent");
        model.Apply(link);
        var missing = model.Observation(identity: null);
        Assert.Equal(LinkState.Linked, model.Apply(missing).Link);
        Assert.Equal(LinkState.Escalated, model.Apply(missing with { Tick = Guid.NewGuid() }).Link);
        model.Reopen();
        model.Bind();
        Assert.Equal(Transition.Rejected, model.Apply(link).Kind);
        var validated = model.Observation(validated: true);
        var late = model.Apply(validated);
        Assert.Equal(GroupState.Bound, late.Group);
        Assert.Equal(LinkState.Escalated, late.Link);
        Assert.False(late.Satisfied);
        model.AssertReplay(validated);
    }
}
