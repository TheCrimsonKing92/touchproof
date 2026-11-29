using Xunit;

namespace Mcg.AgentOrchestrator.Core.Tests;

public sealed class GoalWorkStatusDerivationTests
{
    [Theory]
    [InlineData(GoalStatus.Completed, true, true, true, true, true, GoalStatus.Completed)]
    [InlineData(GoalStatus.Failed, true, true, true, true, true, GoalStatus.Failed)]
    [InlineData(GoalStatus.Cancelled, true, true, true, true, true, GoalStatus.Cancelled)]
    [InlineData(GoalStatus.Superseded, true, true, true, true, true, GoalStatus.Superseded)]
    [InlineData(GoalStatus.Completed, true, false, true, true, true, GoalStatus.Completed)]
    [InlineData(GoalStatus.Failed, true, false, true, true, true, GoalStatus.Failed)]
    [InlineData(GoalStatus.Cancelled, true, false, true, true, false, GoalStatus.Cancelled)]
    [InlineData(GoalStatus.Superseded, true, false, true, true, false, GoalStatus.Superseded)]
    [InlineData(GoalStatus.Parked, false, true, true, true, true, GoalStatus.Parked)]
    [InlineData(GoalStatus.Parked, false, true, true, true, false, GoalStatus.Parked)]
    [InlineData(GoalStatus.Active, false, false, true, true, true, GoalStatus.WaitingForHuman)]
    [InlineData(GoalStatus.Active, false, false, true, false, false, GoalStatus.WaitingForHuman)]
    [InlineData(GoalStatus.Active, false, false, false, true, true, GoalStatus.Verified)]
    [InlineData(GoalStatus.Active, false, false, false, true, false, GoalStatus.Verified)]
    [InlineData(GoalStatus.Active, false, false, false, false, true, GoalStatus.Active)]
    [InlineData(GoalStatus.Active, false, false, false, false, false, GoalStatus.Active)]
    [InlineData(GoalStatus.WaitingForHuman, false, false, false, false, true, GoalStatus.Active)]
    [InlineData(GoalStatus.WaitingForHuman, false, false, false, false, false, GoalStatus.Active)]
    [InlineData(GoalStatus.Verifying, false, false, false, false, true, GoalStatus.Active)]
    [InlineData(GoalStatus.Verifying, false, false, false, false, false, GoalStatus.Active)]
    [InlineData(GoalStatus.Failed, false, false, false, false, true, GoalStatus.Active)]
    [InlineData(GoalStatus.Failed, false, false, false, false, false, GoalStatus.Active)]
    public void DeriveUsesProtectionThenParkingThenWaitAndGates(
        GoalStatus current, bool isProtected, bool isParked, bool hasBlockingHumanWait,
        bool allTaskGatesPassed, bool workOccurred, GoalStatus expected)
    {
        var facts = new GoalWorkStatusFacts(isProtected, isParked, hasBlockingHumanWait, allTaskGatesPassed, workOccurred);

        Assert.Equal(expected, GoalWorkStatusDerivation.Derive(current, facts));
    }
}
