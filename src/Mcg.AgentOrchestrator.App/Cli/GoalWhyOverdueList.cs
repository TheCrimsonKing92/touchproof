using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class GoalWhyOverdueList
{
    internal sealed record Entry(string GoalId, string? GoalName, string Status, string Mechanism,
        string? Owner, string? Exit, double? Wait, DateTimeOffset Deadline);

    internal static IReadOnlyList<Entry> Read(IOrchestratorStateQueries queries,
        OrchestratorWorkspace workspace, DateTimeOffset observed)
    {
        var ids = queries.ListGoalMetadataAsync().GetAwaiter().GetResult()
            .Where(item => !ConductLoopGoalStatus.IsTerminal(item.Status))
            .Select(item => new GoalId(item.Id)).ToArray();
        if (ids.Length == 0)
            return [];

        var kernel = queries.LoadGoalsAsync(ids).GetAwaiter().GetResult();
        var entries = new List<Entry>();
        foreach (var goal in kernel.Goals)
        {
            if (goal.IsTerminal)
                continue;

            var report = GoalWhyReport.Read(goal, kernel.HumanInputRequests, workspace, observed);
            var blocker = report.Blockers.Where(item => item.Deadline < observed)
                .OrderBy(item => item.Deadline)
                .ThenBy(item => item.Mechanism, StringComparer.Ordinal)
                .FirstOrDefault();
            if (blocker?.Deadline is not { } deadline)
                continue;

            entries.Add(new(report.GoalId, null, report.Status, blocker.Mechanism,
                blocker.Owner == "owner unknown" ? null : blocker.Owner,
                blocker.BoundedExit == "no recorded exit" ? null : blocker.BoundedExit,
                (observed - blocker.Since)?.TotalSeconds, deadline.ToUniversalTime()));
        }
        return entries.OrderBy(entry => entry.Deadline)
            .ThenBy(entry => entry.GoalId, StringComparer.Ordinal).ToArray();
    }

    internal static void WriteTo(IReadOnlyList<Entry> entries, TextWriter output)
    {
        if (entries.Count == 0)
            output.WriteLine("No goal is past a declared bound.");
        foreach (var entry in entries)
        {
            var name = entry.GoalName is null ? "" : $" name={entry.GoalName}";
            var wait = entry.Wait is { } seconds ? TimeSpan.FromSeconds(seconds).ToString("c") : "unknown";
            var line = $"goal={entry.GoalId}{name} status={entry.Status} mechanism={entry.Mechanism} " +
                $"owner={entry.Owner ?? "undeclared"} exit={entry.Exit ?? "undeclared"} " +
                $"wait={wait} deadline={entry.Deadline:O}";
            output.WriteLine(line.ReplaceLineEndings(" "));
        }
    }
}
