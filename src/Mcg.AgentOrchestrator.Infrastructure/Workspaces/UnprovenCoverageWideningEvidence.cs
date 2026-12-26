namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record UnprovenCoverageWideningEvidence(
    IReadOnlyList<string> BoundaryTypeNames, IReadOnlyList<string> AddedClassNames)
{
    internal static UnprovenCoverageWideningEvidence Empty { get; } = new([], []);

    public int AddedClassCount => AddedClassNames.Count;
}
