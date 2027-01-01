using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class WhyCommand
{
    internal static bool IsCommand(IReadOnlyList<string> args) =>
        args.Count > 0 && args[0].Equals("why", StringComparison.OrdinalIgnoreCase) &&
        !CliCommandHelp.IsCommandSpecificHelp(args);

    internal static void Execute(IReadOnlyList<string> args, IOrchestratorStateQueries queries,
        OrchestratorWorkspace workspace, DateTimeOffset? now = null)
    {
        var listJson = args.Count == 2 && args[1].Equals("--json", StringComparison.OrdinalIgnoreCase);
        if (args.Count == 1 || listJson)
        {
            var entries = GoalWhyOverdueList.Read(queries, workspace, now ?? DateTimeOffset.UtcNow);
            if (listJson)
                Console.WriteLine(JsonSerializer.Serialize(entries, JsonSerializerOptions.Web));
            else
                GoalWhyOverdueList.WriteTo(entries, Console.Out);
            return;
        }

        if (args.Count is < 2 or > 3 || string.IsNullOrWhiteSpace(args[1]) || args[1].StartsWith('-') ||
            args.Count == 3 && !args[2].Equals("--json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Usage: why [<goal-prefix>] [--json]");

        var prefix = args[1];
        var ids = queries.ListGoalMetadataAsync().GetAwaiter().GetResult()
            .Where(item => item.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(item => new GoalId(item.Id)).ToArray();
        if (ids.Length > 1)
            throw new InvalidOperationException($"Goal prefix '{prefix}' is ambiguous.");
        if (ids.Length == 0)
            throw new KeyNotFoundException($"Goal '{prefix}' was not found.");

        var kernel = queries.LoadGoalsAsync(ids).GetAwaiter().GetResult();
        var report = GoalWhyReport.Read(kernel.GetGoal(ids[0]), kernel.HumanInputRequests,
            workspace, now ?? DateTimeOffset.UtcNow);
        if (args.Count == 3)
            Console.WriteLine(JsonSerializer.Serialize(report, JsonSerializerOptions.Web));
        else
            report.WriteTo(Console.Out);
    }
}
