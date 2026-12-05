using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: creates no workspace state and reads only the registered writer source.
[LiveTreeStructural]
public sealed class StandingRulingWorkspaceRegistrationTests
{
    [Fact]
    public void WorkspacePath_UsesRegisteredArtifactWithExistingWriter()
    {
        var root = VerifiedRepositoryRoot.Find();
        var workspace = OrchestratorWorkspace.ForDirectory(root);

        Assert.Equal(Path.Combine(workspace.OrchestratorDirectory, "standing-rulings.json"), workspace.StandingRulingsPath);
        var entry = Assert.IsType<OrchestratorArtifactRegistry.Entry>(
            OrchestratorArtifactRegistry.Classify(Path.GetFileName(workspace.StandingRulingsPath)));
        Assert.Equal("standing-rulings.json", entry.Pattern);
        Assert.Equal(OrchestratorArtifactRegistry.WriterKind.Source, entry.Writer);
        Assert.Equal("src/Mcg.AgentOrchestrator.App/Orchestration/OrchestratorWorkspace.cs", entry.WriterPath);
        var writer = Path.Combine(root, entry.WriterPath!);
        Assert.True(File.Exists(writer), writer);
        Assert.Contains(entry.WriterLiteral, File.ReadAllText(writer), StringComparison.Ordinal);
    }
}
