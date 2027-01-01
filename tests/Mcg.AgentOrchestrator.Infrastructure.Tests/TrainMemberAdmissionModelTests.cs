using Mcg.AgentOrchestrator.App.Orchestration;
using static Mcg.AgentOrchestrator.Infrastructure.MergeTrainReceiptTransitions;
using Admission = Mcg.AgentOrchestrator.App.Orchestration.TrainMemberAdmissionTransitions;

[LiveTreeStructural]
public sealed class TrainMemberAdmissionModelTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    internal static readonly GateReadyCandidateRevisionPair Ready = new("candidate", "main");

    internal static Admission.Binding Binding(string train, DecisionKind kind, string reason = "decision") =>
        new(train, train + "-receipt", Start, "candidate", "main",
            new Wait(LastDecision: new PassDecision(Guid.NewGuid(), kind, reason, "owner", "wake")));

    [Fact]
    public void EveryStateHasAnExit()
    {
        var absent = Admission.Decide([], Ready);
        Assert.Equal(Admission.State.NoReceipt, absent.State);
        Assert.True(absent.FreshAdmissionAllowed);

        var green = Binding("green", DecisionKind.LandNow);
        var landable = Admission.Decide([green], Ready);
        Assert.Equal(Admission.State.ReceiptLandable, landable.State);
        Assert.Equal(new Admission.ReceiptFirst("green", "green-receipt", "owner", "wake"), landable.First);
        Assert.Equal(landable.First, Admission.Decide([green], Ready).First);

        var held = Admission.Decide([green], null);
        Assert.Equal(Admission.State.ReceiptHeldRepairable, held.State);
        Assert.False(held.FreshAdmissionAllowed);
        var obsolete = Admission.Decide([green with { MainRevision = "prior" }], Ready);
        Assert.Equal(Admission.State.BindingObsolete, obsolete.State);
        Assert.False(obsolete.FreshAdmissionAllowed);
        var released = Admission.Decide([Binding("green", DecisionKind.Retire)], Ready);
        Assert.Equal(Admission.State.ReleasedToFreshAdmission, released.State);
        Assert.Equal("green", Assert.Single(released.RetiredTrains));
        Assert.True(released.FreshAdmissionAllowed);
        Assert.Equal(Enum.GetValues<Admission.State>().Order(),
            new[] { absent.State, landable.State, held.State, obsolete.State, released.State }.Order());
    }

    [Fact]
    public void HoldExitsUseTheReceiptLedger()
    {
        var generation = new Generation("held-receipt", Start);
        var passed = new State(Stage.Passed, generation);
        var hold = Binding("held", DecisionKind.Defer);
        var state = passed;
        for (var tick = 1; tick <= HoldTickLimit; tick++)
        {
            Assert.False(Admission.Decide([hold with { Wait = state.Wait ?? hold.Wait }], null).FreshAdmissionAllowed);
            state = Apply(state, new Observe(true, false), Start).State;
            if (tick < HoldTickLimit)
                Assert.Equal(Stage.MemberHeld, state.Stage);
            state = Apply(state, new BeginPass(), Start).State;
        }
        Assert.Equal(Stage.Released, state.Stage);
        Assert.True(AfterObservation(state).FreshAdmissionAllowed);

        var waiting = Apply(passed, new MemberHoldStarted(), Start).State;
        var expired = Apply(waiting, new WaitTick(Guid.NewGuid(), true), Start + MemberWaitBudget);
        Assert.Equal(Stage.Invalidated, expired.State.Stage);
        Assert.True(AfterObservation(expired.State).FreshAdmissionAllowed);

        var guarded = Apply(passed, new GuardAdded(), Start).State;
        Assert.NotNull(Apply(guarded, new GuardRead(), Start + GuardExpiry - TimeSpan.FromTicks(1)).State.GuardSince);
        var unguarded = Apply(guarded, new GuardRead(), Start + GuardExpiry).State;
        Assert.Null(unguarded.GuardSince);
        Assert.Equal(Admission.State.ReceiptLandable, Admission.Decide([Binding("held", DecisionKind.LandNow)], Ready).State);

        Admission.Evaluation AfterObservation(State observed) =>
            Admission.Decide(observed.Stage is Stage.Invalidated or Stage.Released ? [] : [hold], Ready);
    }

    [Fact]
    public void M10NamesEveryState()
    {
        var doc = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md"));
        var start = doc.IndexOf("## M10. Train member admission", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = doc.IndexOf("\n## ", start + 1, StringComparison.Ordinal);
        var section = doc[start..(end < 0 ? doc.Length : end)];
        foreach (var name in Enum.GetNames<Admission.State>())
            Assert.Contains(name, section, StringComparison.Ordinal);
    }
}
