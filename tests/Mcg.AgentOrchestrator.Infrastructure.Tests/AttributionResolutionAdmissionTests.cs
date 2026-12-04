using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Fixture = AttributionResolutionIntentTests.Fixture;

// Parallel-safe: each case owns its state and intent stores.
public sealed class AttributionResolutionAdmissionTests
{
    [Theory]
    [InlineData("inherited", false, SoloHoldReasons.RepairPending)]
    [InlineData("introduced", false, SoloHoldReasons.RepairPending)]
    [InlineData("introduced", true, SoloHoldReasons.RepairPending)]
    [InlineData("retired", false, null)]
    public async Task VerifiedGoal_ResolutionRemovesEscalationDeclineForItsPair(
        string resolution, bool movedAttribution, string? remainingDecline)
    {
        using var fixture = new Fixture(movedAttribution: movedAttribution);
        var current = fixture.LivePair!;
        Assert.Equal(GoalStatus.Verified, fixture.Goal.Status);
        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, fixture.AdmissionDecline(current));

        var intent = await fixture.Enqueue(resolution, Fixture.Explanation, Fixture.Evidence);
        await fixture.ApplyTick(intent, OperatorIntentStatus.Applied);

        Assert.Equal(GoalStatus.Verified, fixture.Goal.Status);
        Assert.Equal(remainingDecline, fixture.AdmissionDecline(current));
        if (resolution == "introduced")
        {
            var finding = Assert.Single(fixture.Store.ReadFindings(fixture.Goal.Id.Value, introduced: true));
            Assert.Equal(current.BranchRevision, finding.ClassifiedCandidate);
            Assert.Equal(current.MainRevision, finding.ClassifiedMain);
            Assert.Null(finding.Reason);
            Assert.IsType<ConductorAdvanceOutcome.Executed>(fixture.TryAdvance()?.Outcome);
            var route = Assert.Single(fixture.DeveloperRoutes);
            Assert.Equal(Assert.Single(fixture.Goal.Tasks, task => task.RequiredRole == AgentRole.Developer).Id,
                route.DeveloperTaskId);
            var failure = Assert.IsType<AttributedFailure>(route.Failure);
            Assert.Equal(current.BranchRevision, failure.CandidateSha);
            Assert.Equal(finding.Identity, Assert.Single(failure.FailingTests));
        }

        var newPair = fixture.EscalatedPair with { Main = new string('2', 40) };
        Assert.Equal(SoloRepairAttributionState.Absent, SoloBaselineRepairTransitions.ReadAttribution(fixture.Store, newPair).State);
        Assert.Null(SoloBaselineRepairTransitions.ReadEscalatedAttribution(
            fixture.Store, newPair.Goal, newPair.Candidate, newPair.Main));
        if (resolution == "introduced")
            Assert.Null(fixture.AdmissionDecline(new(newPair.Candidate, newPair.Main)));
    }
}
