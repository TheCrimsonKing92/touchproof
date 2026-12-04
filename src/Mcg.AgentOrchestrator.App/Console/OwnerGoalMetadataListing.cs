using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

// One refresh or standalone read owns this listing, including its load outcome.
internal sealed class OwnerGoalMetadataListing(IOrchestratorStateQueries state)
{
    private readonly IOrchestratorStateQueries _state = state;
    private readonly object _gate = new();
    private Task<IReadOnlyList<GoalSummary>>? _load;

    internal static OwnerGoalMetadataListing ForStore(IOrchestratorStateQueries state, OwnerGoalMetadataListing? listing)
    {
        if (listing is null) return new(state);
        if (!ReferenceEquals(state, listing._state))
            throw new ArgumentException("The metadata listing belongs to a different state store.", nameof(listing));
        return listing;
    }

    internal Task<IReadOnlyList<GoalSummary>> ListAsync(CancellationToken token)
    {
        lock (_gate)
            return _load ??= LoadAsync(token);
    }

    private async Task<IReadOnlyList<GoalSummary>> LoadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var rows = await _state.ListGoalMetadataAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return rows;
    }
}
