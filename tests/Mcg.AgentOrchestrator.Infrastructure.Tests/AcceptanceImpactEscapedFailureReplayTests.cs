using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: the replay only reads the checkout.
public sealed class AcceptanceImpactEscapedFailureReplayTests
{
    [Fact]
    public void Replay3581c568SelectsBothEscapedClasses()
    {
        var selection = AcceptanceImpactSelectionReader.ReadLive(LocateReplayCheckout(),
        [
            "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorParallelAcceptanceAttempts.cs",
            "src/Mcg.AgentOrchestrator.App/Orchestration/IdenticalEvidenceRelaunchGuard.cs"
        ]).Selection;

        Assert.True(selection.Outcome == ReverseDependencySelectionOutcome.Resolved,
            $"Live selection returned {selection.Outcome}: {selection.Reason}");
        Assert.NotNull(selection.TestClassesByProject);
        var infrastructure = selection.TestClassesByProject[DeclaredTestProjectCatalog.InfrastructurePath];
        Assert.Contains("ConductorDriverTestsFindingRoundNextPendingRequest", infrastructure);
        Assert.Contains("PartialNegativeControlResumeTests", infrastructure);
    }

    private static string LocateReplayCheckout()
    {
        const string manifest = "config/acceptance-manifest.json";
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, manifest)))
                return directory.FullName;
        }

        if (VerifiedRepositoryRoot.TryGetVerifiedRoot(out var root) && File.Exists(Path.Combine(root, manifest)))
            return root;

        throw new DirectoryNotFoundException(
            $"Could not find {manifest} walking up from {AppContext.BaseDirectory} or under " +
            $"{VerifiedRepositoryRoot.VariableName} (verified root: '{root}').");
    }
}
