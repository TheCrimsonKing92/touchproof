using Mcg.AgentOrchestrator.App.Rendering;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class PortfolioTextView
{
    public static void PrintEpicRollups(IReadOnlyList<EpicProgressRollup> rollups, DateTimeOffset? since = null,
        IReadOnlyDictionary<string, string>? summaries = null, bool includeOutcome = false)
    {
        if (since is not null)
            Console.WriteLine($"Window since {since.Value.UtcDateTime:O} (UTC)");
        if (rollups.Count == 0)
        {
            Console.WriteLine("No epics.");
            return;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var row in rollups)
        {
            Console.WriteLine(FormatEpicRollupLine(row));
            if (row.ProgramCoverageLine(now) is { } coverage)
                Console.WriteLine("  " + coverage);
            if (since is not null && row.UnknownLandingDateCount > 0)
                Console.WriteLine($"  Unknown landing dates: {row.UnknownLandingDateCount} (excluded from dated windows)");
            if (summaries?.TryGetValue(row.Epic.Id, out var summary) == true)
                Console.WriteLine($"  {summary}");
            if (includeOutcome) PrintOutcome(row.Outcome, row.Plan);
        }
    }

    internal static string FormatEpicRollupLine(EpicProgressRollup row)
    {
        var project = row.Project is null ? "unassigned" : $"{row.Project.Title} ({CliIdentifierText.ShortId(row.Project.Id)})";
        var window = row.WindowCreatedCount is null ? string.Empty
            : $" window-created={row.WindowCreatedCount} window-transitioned={row.WindowTransitionedCount} window-failed={row.WindowFailedCount} window-landed={row.WindowLandedCount}";
        return $"{row.Epic.Title} ({CliIdentifierText.ShortId(row.Epic.Id)}) project={project} goals={row.GoalCount} backlog={row.BacklogItemCount} active={row.ActiveCount} verified={row.VerifiedCount} parked={row.ParkedCount} landed={row.LandedCount} newest={FormatTimestamp(row.NewestUpdatedAt)} verifying={row.VerifyingCount} failed={row.FailedCount} closed={row.ClosedCount} missing={row.MissingCount} backlog-open={row.BacklogOpenCount} backlog-done={row.BacklogDoneCount}{window}";
    }

    public static void PrintEpicShow(EpicProgressRollup row, string? summary = null, bool includeOutcome = false)
    {
        Console.WriteLine($"Epic: {row.Epic.Title}");
        Console.WriteLine($"Id: {row.Epic.Id}");
        Console.WriteLine(row.Project is null ? "Project: unassigned" : $"Project: {row.Project.Title} ({CliIdentifierText.ShortId(row.Project.Id)})");
        if (row.Epic.Description is null)
            Console.WriteLine("Description: (no description)");
        else
        {
            Console.WriteLine("Description:");
            using var reader = new StringReader(row.Epic.Description);
            while (reader.ReadLine() is { } line)
                Console.WriteLine($"  {line}");
        }
        PrintEpicMembers(row.Epic, row.Members);
        Console.WriteLine(FormatEpicRollupLine(row));
        if (summary is not null) Console.WriteLine($"  {summary}");
        if (includeOutcome) PrintOutcome(row.Outcome, row.Plan);
        Console.WriteLine("Member goals:");
        foreach (var member in row.MemberGoals)
        {
            Console.WriteLine($"  - {CliIdentifierText.ShortId(member.Id)} {member.Status} updated={FormatTimestamp(member.UpdatedAt)} {member.Title}");
            if (member.Bucket == EpicProgressBucket.Landed)
                Console.WriteLine($"    {member.PromotionExplanation}");
        }
    }

    public static void PrintEpicMembers(PortfolioEpic epic, IReadOnlyList<PortfolioEpicMember> members)
    {
        if (members.Count == 0)
        {
            Console.WriteLine($"Epic {epic.Title} ({CliIdentifierText.ShortId(epic.Id)}) has no members.");
            return;
        }

        Console.WriteLine($"Epic {epic.Title} ({CliIdentifierText.ShortId(epic.Id)}) members:");
        foreach (var member in members)
            Console.WriteLine($"  {member.Kind}: {member.MemberId}");
    }

    public static void PrintPortfolio(IReadOnlyList<PortfolioEpicRollup> rollups, IReadOnlyList<PortfolioGoalRow> rows,
        IReadOnlyDictionary<string, EpicProgressRollup>? progress = null)
    {
        if (rollups.Count == 0)
        {
            Console.WriteLine("Portfolio: no epics.");
            return;
        }

        foreach (var projectGroup in rollups.GroupBy(row => row.Project?.Id ?? "", StringComparer.Ordinal))
        {
            var project = projectGroup.First().Project;
            Console.WriteLine(project is null ? "Project: unassigned" : $"Project: {project.Title} ({CliIdentifierText.ShortId(project.Id)})");
            foreach (var epic in projectGroup.OrderBy(row => row.Epic.Title, StringComparer.OrdinalIgnoreCase))
            {
                Console.WriteLine($"  Epic: {epic.Epic.Title} ({CliIdentifierText.ShortId(epic.Epic.Id)}) goals={epic.GoalCount} active={epic.ActiveCount} verified={epic.VerifiedCount} parked={epic.ParkedCount} landed={epic.LandedCount} newest={FormatTimestamp(epic.NewestTransitionAt)}");
                if (progress?.TryGetValue(epic.Epic.Id, out var projected) == true) PrintOutcome(projected.Outcome, projected.Plan);
                foreach (var goalRow in rows.Where(row => row.Epic.Id == epic.Epic.Id))
                {
                    Console.WriteLine($"    - {CliIdentifierText.ShortId(goalRow.Goal.Id.Value)} [{goalRow.Goal.Status}] newest={FormatTimestamp(goalRow.NewestTransitionAt)} {OutputTextPreview.CreateSummary(goalRow.Goal.Objective).Text}");
                }
            }
        }
    }

    public static void PrintClusterSuggestions(IReadOnlyList<PortfolioClusterSuggestion> suggestions)
    {
        if (suggestions.Count == 0)
        {
            Console.WriteLine("No cluster suggestions.");
            return;
        }

        foreach (var suggestion in suggestions)
        {
            var goals = suggestion.GoalIds.Count == 0 ? "none" : string.Join(",", suggestion.GoalIds.Select(CliIdentifierText.ShortId));
            var backlog = suggestion.BacklogItemIds.Count == 0 ? "none" : string.Join(",", suggestion.BacklogItemIds.Select(CliIdentifierText.ShortId));
            Console.WriteLine($"{CliIdentifierText.ShortId(suggestion.Id)} signal={suggestion.Signal} goals={goals} backlog={backlog} title={suggestion.Title}");
            Console.WriteLine($"  evidence: {suggestion.Evidence}");
        }
    }

    internal static void PrintOutcome(EpicOutcomeProjection outcome, EpicPlanView? plan)
    {
        Console.WriteLine($"  {outcome.Render()}");
        if (plan is not null) Console.WriteLine($"  Outcome next step: {EpicPlanNextStep.Compute(plan).Text}");
    }

    private static string FormatTimestamp(DateTimeOffset? value) =>
        value is null ? "none" : value.Value.ToString("O");
}
