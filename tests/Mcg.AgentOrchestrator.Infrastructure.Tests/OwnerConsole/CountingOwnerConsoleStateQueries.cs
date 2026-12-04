using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

internal sealed class CountingOwnerConsoleStateQueries(string path) : IOrchestratorStateQueries
{
    private readonly EmptyOwnerConsoleStateQueries _state = new(path);

    internal int ReaderRequests { get; private set; }
    internal int MetadataReads { get; private set; }
    internal int BoardReads { get; private set; }
    internal int GoalReads { get; private set; }

    internal IOrchestratorStateQueries CreateReader()
    {
        ReaderRequests++;
        return this;
    }

    public Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(CancellationToken cancellationToken = default)
    {
        MetadataReads++;
        return _state.ListGoalMetadataAsync(cancellationToken);
    }

    public Task<IReadOnlyList<GoalSummary>> ListGoalBoardRowsAsync(GoalBoardRowQuery query,
        CancellationToken cancellationToken = default)
    {
        BoardReads++;
        return _state.ListGoalBoardRowsAsync(query, cancellationToken);
    }

    public Task<AgentOrchestratorKernel> LoadGoalsAsync(IReadOnlyCollection<GoalId> goalIds,
        CancellationToken cancellationToken = default)
    {
        GoalReads++;
        return _state.LoadGoalsAsync(goalIds, cancellationToken);
    }
}
