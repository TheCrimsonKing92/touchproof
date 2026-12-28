using System.Collections.Immutable;

namespace Mcg.AgentOrchestrator.Core;

/// <summary>All identities and markers are scoped to the same opaque planned selector.</summary>
public sealed record SelectionDispositionEvidence
{
    public SelectionDispositionEvidence(
        string? plannedSelector,
        IEnumerable<string>? expectedIdentities,
        IEnumerable<string>? discoveredIdentities,
        IEnumerable<string>? executedIdentities,
        IEnumerable<string>? failingIdentities,
        IEnumerable<string>? skippedIdentities)
    {
        PlannedSelector = plannedSelector;
        ExpectedIdentities = Snapshot(expectedIdentities);
        DiscoveredIdentities = Snapshot(discoveredIdentities);
        ExecutedIdentities = Snapshot(executedIdentities);
        FailingIdentities = Snapshot(failingIdentities);
        SkippedIdentities = Snapshot(skippedIdentities);
    }

    public string? PlannedSelector { get; }
    public ImmutableHashSet<string>? ExpectedIdentities { get; }
    public ImmutableHashSet<string>? DiscoveredIdentities { get; }
    public ImmutableHashSet<string>? ExecutedIdentities { get; }
    public ImmutableHashSet<string>? FailingIdentities { get; }
    public ImmutableHashSet<string>? SkippedIdentities { get; }
    public bool IsAllSkipped { get; init; }
    public bool IsGateOnlyExecution { get; init; }
    public bool HasCompilerOrBuildDiagnostic { get; init; }
    public bool HasInfrastructureFailure { get; init; }
    public bool ResultFilesPresent { get; init; }

    private static ImmutableHashSet<string>? Snapshot(IEnumerable<string>? identities)
    {
        if (identities is null)
        {
            return null;
        }

        var snapshot = identities.ToImmutableHashSet(StringComparer.Ordinal);
        return snapshot.Any(string.IsNullOrWhiteSpace) ? null : snapshot;
    }
}
