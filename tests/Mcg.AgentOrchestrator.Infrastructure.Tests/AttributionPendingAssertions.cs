using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

internal static class AttributionPendingAssertions
{
    internal const string TimeoutMessage = "Child 'C:\\TestFixture\\AppData\\Local\\Programs\\PowerShell\\7\\pwsh.exe' -NoProfile -NonInteractive -ExecutionPolicy Bypass -File C:\\TestFixture\\AppData\\Local\\Temp\\mcg-hvp\\AppData\\Local\\Temp\\mcg-bridge-641060c312a14d8f98bdc3ccb80a926c\\repo\\repair.ps1 exceeded 120 s while capturing stdout/stderr or exit; stdout=0 bytes; stderr=0 bytes; retention limit=4194304 bytes.";
    internal const string BaselineUnavailable = "focused baseline execution failed: DotnetBuildSlotsBusyException";

    internal static ConductorAdvanceOutcome.Held AssertPending(ConductorAdvanceResult result, Goal goal)
    {
        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.Equal(GoalStatus.AcceptanceFailed, goal.Status);
        Assert.Equal(GoalLifecycleState.AcceptanceFailed, held.State);
        Assert.NotNull(goal.LatestAcceptanceFailure!.AttributionPending);
        var facts = AcceptanceApparatusDispositionFacts.FromRecordedFacts(held.Decision!.Facts);
        Assert.Equal(AcceptanceApparatusDisposition.AttributionPending, facts.Disposition);
        Assert.Equal(AcceptanceAttributionPending.EvidenceKind, held.Decision.DiscriminatingEvidence);
        Assert.Equal("Hold", held.Decision.Action);
        Assert.Equal(held.Reason, facts.Reason);
        Assert.Null(facts.RegateOrdinal);
        Assert.Null(facts.RegateCount);
        Assert.Null(facts.RegateCap);
        return held;
    }
}
