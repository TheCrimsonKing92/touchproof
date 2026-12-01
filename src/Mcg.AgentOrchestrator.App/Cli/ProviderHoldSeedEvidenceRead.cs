using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class ProviderHoldSeedEvidenceRead
{
    internal static IReadOnlyList<ProviderUsageGoalEvidence>? TryRead(
        IOrchestratorStateRepository repository, IReadOnlyCollection<GoalId> candidates)
    {
        try
        {
            return repository.ReadProviderHoldSeedEvidenceAsync(candidates).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A failed optimization cannot prove any candidate safe to skip.
            // The full read owns snapshot quarantine and can still seed the remaining goals.
            return null;
        }
    }

    internal static ProviderHoldIndexRead? TryReadIndexed(
        IOrchestratorStateRepository repository, IReadOnlyCollection<GoalId> candidates, bool waitForIndex)
    {
        if (repository is not SqliteOrchestratorStateRepository sqlite)
            return candidates.Count == 0 ? new([]) : TryRead(repository, candidates) is { } evidence ? new(evidence) : null;

        try
        {
            return sqlite.ReadProviderHoldSeedEvidenceAsync(candidates, waitForIndex).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (!waitForIndex && exception is not OperationCanceledException)
        {
            // Let the existing full-read fallback handle any missing candidates.
            return null;
        }
    }
}
