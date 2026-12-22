namespace Mcg.AgentOrchestrator.Core;

public sealed record MainDriftReceipt(
    GoalId GoalId,
    string MainRevision,
    string GoalRevision,
    string MergeBase,
    IReadOnlyList<string> ConflictPaths,
    IReadOnlyList<MainDriftSymbolCollision> Collisions)
{
    public bool HasDrift => ConflictPaths.Count > 0 || Collisions.Count > 0;
}

public sealed record MainDriftSymbolCollision(
    string Identifier,
    string GoalPath,
    string MainCommit,
    string MainPath);
