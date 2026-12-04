using Mcg.AgentOrchestrator.Infrastructure;

public sealed class StateSchemaCompatibilityQuiescenceTests
{
    [Xunit.Fact]
    public void EmptyAndExpandPlansPermitAnOrdinaryRelaunch()
    {
        Assert.False(StateSchemaCompatibility.RequiresQuiescence([]));
        Assert.False(StateSchemaCompatibility.RequiresQuiescence([StateSchemaCompatibilityKind.Expand, StateSchemaCompatibilityKind.Expand]));
    }

    [Xunit.Fact]
    public void BreakingUnknownAndUnavailablePlansRequireQuiescence()
    {
        Assert.True(StateSchemaCompatibility.RequiresQuiescence(
            [StateSchemaCompatibilityKind.Expand, StateSchemaCompatibilityKind.Breaking]));
        Assert.True(StateSchemaCompatibility.RequiresQuiescence([StateSchemaCompatibilityKind.Expand, null]));
        Assert.True(StateSchemaCompatibility.RequiresQuiescence([StateSchemaCompatibilityKind.Undeclared]));
        Assert.True(StateSchemaCompatibility.RequiresQuiescence(null));
    }
}
