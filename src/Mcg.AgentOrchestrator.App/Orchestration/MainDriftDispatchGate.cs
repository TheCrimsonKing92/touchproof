using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MainDriftDispatchGate
{
    internal sealed record Decision(bool Hold, string Reason)
    {
        internal static Decision Proceed { get; } = new(false, string.Empty);
    }

    internal static bool IsTargetRole(AgentRole role) => role is AgentRole.Tester or AgentRole.Reviewer;

    internal static Decision Evaluate(
        MainDriftReceipt? receipt, string? currentMainRevision, string? goalHeadRevision, AgentRole role)
    {
        if (!IsTargetRole(role) || receipt is not { HasDrift: true } ||
            !string.Equals(receipt.MainRevision, currentMainRevision, StringComparison.Ordinal) ||
            !string.Equals(receipt.GoalRevision, goalHeadRevision, StringComparison.Ordinal))
        {
            return Decision.Proceed;
        }

        var details = receipt.ConflictPaths.Select(path => $"Conflict path {path}")
            .Concat(receipt.Collisions.Select(collision =>
                $"Symbol collision {collision.Identifier} (goal path {collision.GoalPath}, " +
                $"main commit {collision.MainCommit}, main path {collision.MainPath})"));
        return new Decision(true,
            $"{role} dispatch held for unresolved main drift on goal {receipt.GoalId.Value} " +
            $"at main {receipt.MainRevision} and goal head {receipt.GoalRevision}. {string.Join(". ", details)}");
    }
}
