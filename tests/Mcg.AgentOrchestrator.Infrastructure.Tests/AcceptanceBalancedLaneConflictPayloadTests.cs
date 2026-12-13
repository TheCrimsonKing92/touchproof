using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: the partition uses synthetic descriptors and no shared state.
public sealed class AcceptanceBalancedLaneConflictPayloadTests
{
    [Fact]
    public void ConflictPreservesMessageAndCarriesOnlyOffendingClassesInOrdinalOrder()
    {
        var settings = new AcceptanceBalancedLanePoolSettings
        {
            IsolationConstraints = [new() { Name = "ProcessSpawning" }]
        };
        AcceptanceTestClassDescriptor[] classes =
        [
            new("Tests.Zulu", "Shared"),
            new("Tests.Constrained", "Shared", "ProcessSpawning"),
            new("Tests.Alpha", "Shared"),
            new("Tests.Alpha", "Shared")
        ];

        var exception = Assert.Throws<InvalidDataException>(() =>
            AcceptanceBalancedLaneExpander.Partition([], classes, settings));

        Assert.Equal("Collection 'Shared' has conflicting isolation destinations: " +
            "'Tests.Alpha' → 'Balanced', 'Tests.Constrained' → 'ProcessSpawning', 'Tests.Zulu' → 'Balanced'.",
            exception.Message);
        Assert.True(AcceptanceIsolationConflictData.TryRead(exception, out var collection, out var classNames));
        Assert.Equal("Shared", collection);
        Assert.Equal(["Tests.Alpha", "Tests.Zulu"], classNames);
    }
}
