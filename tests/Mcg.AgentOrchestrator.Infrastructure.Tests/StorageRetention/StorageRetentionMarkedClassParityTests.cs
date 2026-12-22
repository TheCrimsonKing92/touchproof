using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Xunit;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: reads repository test sources and this assembly only; no process launches.
// The Infrastructure.Tests parity test skips this nested project, so this project checks its own marked classes.
public sealed class StorageRetentionMarkedClassParityTests
{
    [Fact]
    public void MarkedClassDiscoveryMatchesThisAssemblysAttributeHolders()
    {
        var root = VerifiedRepositoryRoot.Find();
        var assembly = typeof(StorageRetentionMarkedClassParityTests).Assembly;
        var name = assembly.GetName().Name!;
        var reflected = assembly.GetTypes().Where(type => type.CustomAttributes.Any(attribute =>
                attribute.AttributeType.FullName == typeof(LiveTreeStructuralAttribute).FullName))
            .Select(type => ConductorDriver.FormatFindingEvidenceSelection(new FindingEvidenceSelection(name, type.Name)))
            .Order().ToArray();

        Assert.NotEmpty(reflected);
        Assert.Equal(reflected, PreTesterLiveTreeStructuralSelections.DiscoverMarkedClasses(root)
            .Where(item => item.TestProject == name)
            .Select(ConductorDriver.FormatFindingEvidenceSelection).Order().ToArray());
    }
}
