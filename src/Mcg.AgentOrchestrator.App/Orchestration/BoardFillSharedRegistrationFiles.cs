using System.Collections.Frozen;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class BoardFillSharedRegistrationFiles
{
    internal static IReadOnlyList<string> Paths { get; } = Array.AsReadOnly<string>(
    [
        "config/acceptance-manifest.json",
        "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/AcceptanceExecutedLaneCoverageTests.cs",
        "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/SourceSizeRatchet.cs"
    ]);

    private static readonly FrozenSet<string> NormalizedPaths = Paths
        .Select(RepositoryPathOverlap.Normalize)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static bool Contains(string path) =>
        NormalizedPaths.Contains(RepositoryPathOverlap.Normalize(path));
}
