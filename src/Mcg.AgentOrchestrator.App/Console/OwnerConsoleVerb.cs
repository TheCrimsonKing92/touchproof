using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal static class OwnerConsoleVerb
{
    internal static bool IsCommand(IReadOnlyList<string> args) =>
        args.Count > 0 && args[0].Equals("console", StringComparison.OrdinalIgnoreCase);

    internal static Task<int> RunAsync(IReadOnlyList<string> args, OrchestratorWorkspace workspace,
        CancellationToken cancellationToken = default, OwnerConsoleHostRowOwner? owners = null,
        OrchestratorProjectRegistry? registry = null, string? repositoryRoot = null)
    {
        string? inputTracePath;
        try
        {
            inputTracePath = OwnerConsoleInputTraceOptions.Parse(args,
                System.Console.IsInputRedirected, System.Console.IsOutputRedirected);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            System.Console.Error.WriteLine(ex.Message);
            return Task.FromResult(1);
        }
        return OwnerConsoleModeSelector.RunAsync(args, System.Console.IsInputRedirected, System.Console.IsOutputRedirected,
            new(token => RunPlainAsync(workspace, token, owners), token => OwnerConsoleFullScreenHost.RunAsync(workspace, token, inputTracePath, owners,
                registry is null ? null : OwnerConsoleBoardSource.FromRegistry(workspace, repositoryRoot ?? workspace.RootDirectory, registry, TimeProvider.System))), cancellationToken);
    }

    internal static (OwnerQuestionResolutionReader Resolutions, Func<string, OwnerLandingsPage> LoadLandings)
        CreateStandaloneMetadataReaders(IOrchestratorStateQueries state, string goalEventsDirectory,
            string orchestratorDirectory, string logDirectory, TimeProvider clock) =>
        (new OwnerQuestionResolutionReader(state, new GoalEventFileTail(goalEventsDirectory),
            orchestratorDirectory, logDirectory, clock),
            argument => OwnerLandingsPage.Load(state, orchestratorDirectory, clock, argument));

    private static async Task<int> RunPlainAsync(OrchestratorWorkspace workspace, CancellationToken cancellationToken,
        OwnerConsoleHostRowOwner? owners)
    {
        try
        {
            var clock = TimeProvider.System;
            IOrchestratorStateQueries state = File.Exists(workspace.SqliteStatePath)
                ? SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath)
                : new EmptyStateQueries();
            var source = new ConductEventFileSource(workspace.ConductEventsLogPath, clock);
            var liveness = new ConductorLeaseLiveness(workspace.OrchestratorDirectory);
            var changes = new ChangeStreamFileReader(Path.Combine(
                Path.GetDirectoryName(workspace.ConductEventsLogPath) ?? ".", ChangeStreamWriter.FileName));
            using var session = new OwnerConsoleSession(
                state,
                OwnerQuestionReadModelFactory.Create(state, workspace.OrchestratorDirectory),
                new AttentionAnswerHandlerAdapter(workspace),
                liveness,
                new OwnerDigestSummaryAdapter(workspace),
                new GoalEventFileTail(workspace.GoalLifecycleEventsDirectory),
                new SystemConsoleOutput(), clock,
                new CliConductorConsoleAdapter(workspace),
                new CliOwnerDigestConsoleAdapter(workspace), changes,
                fleet: () => OwnerFleetViewModelBuilder.Load(workspace, liveness, owners: owners),
                terminalWidth: () => TerminalWidth(() => System.Console.WindowWidth),
                projectLabel: OwnerConsoleProjectLabel.ForWorkspace(workspace),
                orchestratorDirectory: workspace.OrchestratorDirectory,
                createMetadataListing: () => new OwnerGoalMetadataListing(state));
            await new OwnerConsoleLoop(session, new SystemConsoleInput(), source, clock)
                .RunAsync(cancellationToken);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            System.Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    internal static int? TerminalWidth(Func<int> read)
    {
        try { var width = read(); return width > 0 ? width : null; }
        catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException) { return null; }
    }

    private sealed class EmptyStateQueries : IOrchestratorStateQueries
    {
        public Task<IReadOnlyList<Mcg.AgentOrchestrator.Core.HumanInputRequestSnapshot>> ListOpenHumanInputRequestsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Mcg.AgentOrchestrator.Core.HumanInputRequestSnapshot>>([]);

        public Task<IReadOnlyList<TerminalOwnerQuestionHold>> ListTerminalOwnerQuestionHoldsAsync(
            IReadOnlyCollection<Mcg.AgentOrchestrator.Core.GoalId> goalIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TerminalOwnerQuestionHold>>([]);

        public Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GoalSummary>>([]);

        public Task<Mcg.AgentOrchestrator.Core.AgentOrchestratorKernel> LoadGoalsAsync(
            IReadOnlyCollection<Mcg.AgentOrchestrator.Core.GoalId> ids,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new Mcg.AgentOrchestrator.Core.AgentOrchestratorKernel());
    }
}
