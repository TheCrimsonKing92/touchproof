using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class CliGoalsActiveFilterTests : CliTaskQueryTestSupport, IDisposable
{
    private readonly string _root = CreateTempDirectory();

    [Fact]
    public async Task ActiveTextAndJsonPreserveOrderAndKeepEveryNonTerminalStatus()
    {
        string[] terminalStatuses = ["Completed", "Failed", "Cancelled", "Superseded", "Retired", "CleanedUp"];
        string[] activeStatuses = ["Draft", "Active", "WaitingForHuman", "Parked", "Verifying", "Verified", "AcceptanceFailed"];
        var statuses = Enum.GetNames<GoalStatus>().Concat(["Retired", "CleanedUp"]);
        var rows = statuses.Select((status, index) => new GoalSummary(
            $"{index + 1:x8}{new string('a', 24)}", status, $"{status} goal", "2026-01-01T00:00:00Z")).ToArray();
        var activeRows = rows.Where(row => activeStatuses.Contains(row.Status)).ToArray();
        Assert.Equal(activeStatuses, activeRows.Select(row => row.Status));
        Assert.Equal(terminalStatuses, rows.Except(activeRows).Select(row => row.Status));

        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        var repository = new GoalMetadataQueries(rows);
        Assert.Equal(RenderText(rows), ExecuteReadOnly(repository, workspace, "goals"));
        Assert.Equal(RenderText(activeRows), ExecuteReadOnly(repository, workspace, "goals", "--active"));

        using var allJson = JsonDocument.Parse(ExecuteReadOnly(repository, workspace, "goals", "--json"));
        using var activeJson = JsonDocument.Parse(ExecuteReadOnly(repository, workspace, "goals", "--active", "--json"));
        Assert.Equal(rows.Select(row => row.Id), GoalIds(allJson));
        Assert.Equal(activeRows.Select(row => row.Id), GoalIds(activeJson));

        var portfolio = new PortfolioStore(workspace.PortfolioStorePath);
        var epic = await portfolio.AddEpicAsync("Current work");
        await portfolio.AssignGoalToEpicAsync(activeRows[0].Id, epic.Id);
        Assert.Equal(RenderText(activeRows[1..]), ExecuteReadOnly(repository, workspace, "goals", "--no-epic", "--active"));
    }

    [Theory]
    [InlineData("goals", "--active", "--active")]
    [InlineData("goals", "--epic", "Epic", "--active")]
    public void InvalidActiveCombinationsFailWithUsage(params string[] args)
    {
        var error = Assert.Throws<ArgumentException>(() => ExecuteReadOnly(
            new GoalMetadataQueries([]), OrchestratorWorkspace.ForDirectory(_root), args));
        Assert.StartsWith("Usage: goals ", error.Message);
    }

    private static string RenderText(IEnumerable<GoalSummary> rows) =>
        string.Concat(rows.Select(row => $"{row.Id[..8]} {row.Status}: epic=none {row.Objective}{Environment.NewLine}"));

    private static string?[] GoalIds(JsonDocument json) => json.RootElement.GetProperty("payload").GetProperty("goals")
        .EnumerateArray().Select(goal => goal.GetProperty("id").GetString()).ToArray();

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class GoalMetadataQueries(IReadOnlyList<GoalSummary> rows) : IOrchestratorStateQueries
    {
        public Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(rows);

        public Task<AgentOrchestratorKernel> LoadGoalsAsync(
            IReadOnlyCollection<GoalId> goalIds, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The goals list must use metadata only.");
    }
}
