using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static partial class CliCommandHandlers
{
private static bool? TryExecutePortfolioCommand(string command, IReadOnlyList<string> parts, CliExecutionContext context)
{
    switch (command)
    {
        case "project-add":
        {
            CliArgumentParser.RequirePartCount(parts, 2, "project-add <title> | project-add --text-file <path>");
            var title = ResolveTextArgumentOrDefault(parts, inlineIndex: 1, defaultValue: null, "--text-file")
                ?? throw new ArgumentException("Usage: project-add <title> | project-add --text-file <path>");
            var store = new PortfolioStore(context.Workspace.PortfolioStorePath);
            var project = store.AddProjectAsync(title).GetAwaiter().GetResult();
            Console.WriteLine($"Added project: [{project.Id}] {project.Title}");
            return false;
        }

        case "epic-add":
        {
            var titleFlagCount = parts.Count(part => part.Equals("--title", StringComparison.OrdinalIgnoreCase));
            var hasPositionalTitle = parts.Count > 1 && !parts[1].StartsWith("--", StringComparison.Ordinal);
            if (titleFlagCount > 1)
                throw new ArgumentException("Provide --title only once.");
            if (titleFlagCount == 1 && hasPositionalTitle)
                throw new ArgumentException("Provide the epic title either positionally or with --title, not both.");

            var flaggedTitle = titleFlagCount == 1 ? GetFlagValue(parts, "--title") : null;
            if (titleFlagCount == 1 &&
                (string.IsNullOrWhiteSpace(flaggedTitle) || flaggedTitle.StartsWith("--", StringComparison.Ordinal)))
                throw new ArgumentException("--title requires a non-empty title.");

            string title;
            string? description = null;
            if (titleFlagCount == 0 && !hasPositionalTitle)
            {
                title = ResolveTextArgumentOrDefault(parts, 1, null, "--text-file")?.Trim()
                    ?? throw new ArgumentException(CliCommandHelp.EpicAddUsage);
                if (title.Length > 200 || title.Contains('\r') || title.Contains('\n'))
                    throw new ArgumentException("For a multi-line or long epic description, provide --title <title> with --text-file <path>.");
            }
            else
            {
                var bodyParts = titleFlagCount == 1 ? RemoveFlagWithValue(parts, "--title") : parts;
                if (titleFlagCount == 1 && bodyParts.Count > 1 && !bodyParts[1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException("When using --title, provide the description with --text-file or --body-file.");
                title = flaggedTitle ?? parts[1];
                description = ResolveTextArgumentOrDefault(bodyParts, titleFlagCount == 1 ? 1 : 2, null, "--body-file", "--text-file");
            }
            var store = new PortfolioStore(context.Workspace.PortfolioStorePath);
            var epic = store.AddEpicAsync(title, description: description).GetAwaiter().GetResult();
            Console.WriteLine($"Added epic: [{epic.Id}] {epic.Title}");
            return false;
        }

        case "project-assign":
        {
            CliArgumentParser.RequirePartCount(parts, 3, "project-assign <epic> <project>");
            var store = new PortfolioStore(context.Workspace.PortfolioStorePath);
            var epic = store.ResolveEpicAsync(parts[1]).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException($"Epic '{parts[1]}' was not found.");
            var project = store.ResolveProjectAsync(parts[2]).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException($"Project '{parts[2]}' was not found.");
            store.AssignEpicToProjectAsync(epic.Id, project.Id).GetAwaiter().GetResult();
            Console.WriteLine($"Assigned epic {epic.Id[..8]} to project {project.Id[..8]}");
            return false;
        }

        case "epic-assign":
        {
            var planAt = CliCommandHelp.ParseEpicAssignPlanAt(parts);
            var store = new PortfolioStore(context.Workspace.PortfolioStorePath);
            var epic = store.ResolveEpicAsync(parts[2]).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException($"Epic '{parts[2]}' was not found.");
            var assignment = ResolvePortfolioAssignmentTarget(LoadPortfolioGoalIds(context),
                new BacklogStore(context.Workspace.BacklogStorePath), parts[1]);
            if (planAt.HasValue && assignment.GoalId is not null)
                throw new ArgumentException("--plan-at applies only to backlog items.");
            if (assignment.GoalId is string goalId)
                store.AssignGoalToEpicAsync(goalId, epic.Id).GetAwaiter().GetResult();
            else
                store.AssignBacklogItemToEpicAsync(assignment.BacklogItem!.Id, epic.Id, planAt: planAt).GetAwaiter().GetResult();
            var kind = assignment.GoalId is null ? "backlog" : "goal";
            var assignedId = assignment.GoalId ?? assignment.BacklogItem!.Id;
            Console.WriteLine($"Assigned {kind} {assignedId[..8]} to epic {epic.Id[..8]}");
            return false;
        }

        case "epic-assign-many":
        {
            var positional = new List<string>();
            string? idsFile = null;
            var dryRun = false;
            for (var index = 1; index < parts.Count; index++)
            {
                var part = parts[index];
                if (part.Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
                    dryRun = true;
                else if (part.Equals("--ids-file", StringComparison.OrdinalIgnoreCase)
                    || part.StartsWith("--ids-file=", StringComparison.OrdinalIgnoreCase))
                {
                    if (idsFile is not null)
                        throw new ArgumentException("--ids-file may be supplied only once.");
                    idsFile = part.Contains('=') ? part[(part.IndexOf('=') + 1)..]
                        : ++index < parts.Count ? parts[index] : null;
                    if (string.IsNullOrWhiteSpace(idsFile) || idsFile.StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentException("--ids-file requires a path.");
                }
                else
                    positional.Add(part);
            }
            if (positional.Count == 0)
                throw new ArgumentException(CliCommandHelp.EpicAssignManyUsage);
            var ids = positional.Skip(1).ToList();
            if (idsFile is not null)
            {
                try
                {
                    ids.AddRange(File.ReadAllLines(idsFile).Select(line => line.Trim())
                        .Where(line => line.Length > 0));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new ArgumentException($"Could not read ids file '{idsFile}': {ex.Message}", ex);
                }
            }
            ids = ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (ids.Count == 0)
                throw new ArgumentException(CliCommandHelp.EpicAssignManyUsage);

            var store = new PortfolioStore(context.Workspace.PortfolioStorePath);
            var epic = store.ResolveEpicAsync(positional[0]).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException($"Epic '{positional[0]}' was not found.");
            var goalIds = LoadPortfolioGoalIds(context);
            var backlogStore = new BacklogStore(context.Workspace.BacklogStorePath);
            var members = new List<PortfolioAssignmentRequest>();
            var ambiguities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
            {
                try
                {
                    var target = ResolvePortfolioAssignmentTarget(goalIds, backlogStore, id);
                    members.Add(target.GoalId is not null
                        ? new(id, PortfolioMemberKind.Goal, target.GoalId)
                        : new(id, PortfolioMemberKind.BacklogItem, target.BacklogItem!.Id));
                }
                catch (KeyNotFoundException)
                {
                    members.Add(new(id, null, null));
                }
                catch (InvalidOperationException ex)
                {
                    ambiguities.Add(id, ex.Message);
                }
            }
            var results = store.AssignManyAsync(epic.Id, members, dryRun).GetAwaiter().GetResult();
            var byInput = results.ToDictionary(result => result.Request.RequestedId, StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
            {
                if (ambiguities.TryGetValue(id, out var message))
                    Console.WriteLine($"{id}: ambiguous - {message}");
                else
                {
                    var result = byInput[id];
                    var memberId = result.Request.MemberId;
                    var label = result.Request.Kind switch
                    {
                        PortfolioMemberKind.Goal => $"goal {memberId![..Math.Min(8, memberId.Length)]}",
                        PortfolioMemberKind.BacklogItem => $"backlog {memberId![..Math.Min(8, memberId.Length)]}",
                        _ => id
                    };
                    Console.WriteLine($"{label}: {result.Token}");
                }
            }
            Console.WriteLine($"epic-assign-many {epic.Id[..8]}: "
                + $"assigned={results.Count(r => r.Outcome == PortfolioAssignmentOutcome.Assigned)} "
                + $"already-member={results.Count(r => r.Outcome == PortfolioAssignmentOutcome.AlreadyMember)} "
                + $"moved={results.Count(r => r.Outcome == PortfolioAssignmentOutcome.MovedFrom)} "
                + $"unknown={results.Count(r => r.Outcome == PortfolioAssignmentOutcome.Unknown)} "
                + $"ambiguous={ambiguities.Count}"
                + (dryRun ? " (dry-run; no memberships changed)" : string.Empty));
            return false;
        }

        case "epic-list":
            return EpicProgressCommands.ExecuteList(context.Workspace, parts, GetFlagValue(parts, "--since"));

        case "epic-members":
        {
            CliArgumentParser.RequirePartCount(parts, 2, "epic-members <epic>");
            var store = new PortfolioStore(context.Workspace.PortfolioStorePath);
            var epic = store.ResolveEpicAsync(parts[1]).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException($"Epic '{parts[1]}' was not found.");
            var members = store.ListEpicMembersAsync(epic.Id).GetAwaiter().GetResult();
            PortfolioTextView.PrintEpicMembers(epic, members);
            return false;
        }

        case "epic-show":
            return EpicProgressCommands.ExecuteShow(context.Workspace, parts);
        case "epic-outcome-define":
        case "epic-outcome-record":
            return CliEpicOutcomeCommands.Submit(parts, context.Workspace);
        case "epic-outcome-proposals":
            return EpicOutcomeMigrationProposals.Execute(parts, context.Workspace);

        case "epic-plan":
        case "epic-plan-add":
        case "epic-plan-move":
        case "epic-plan-remove":
        case "epic-plan-done":
        case "epic-decide":
        case "epic-bar":
            return EpicPlanCommands.Execute(command, parts, context);

        case "epic-rename":
        case "epic-describe":
        {
            var rename = command == "epic-rename";
            CliArgumentParser.RequirePartCount(parts, 3, rename ? "epic-rename <epic> <new-title>" : "epic-describe <epic> <text> | epic-describe <epic> --text-file <path>");
            var text = ResolveTextArgumentOrDefault(parts, 2, null, rename ? [] : ["--text-file"])
                ?? throw new ArgumentException(rename ? CliCommandHelp.EpicRenameUsage : CliCommandHelp.EpicDescribeUsage);
            var store = new PortfolioStore(context.Workspace.PortfolioStorePath);
            var epic = store.ResolveEpicAsync(parts[1]).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException($"Epic '{parts[1]}' was not found.");
            var updated = store.UpdateEpicAsync(epic.Id, title: rename ? text : null, description: rename ? null : text)
                .GetAwaiter().GetResult();
            Console.WriteLine(rename ? $"Renamed epic: [{updated.Id}] {updated.Title}" : $"Updated epic description: [{updated.Id}] {updated.Title}");
            return false;
        }

        case "portfolio":
        case "portfolio-view":
            return EpicProgressCommands.ExecutePortfolio(context);

        case "epic-suggest":
        {
            var store = new PortfolioStore(context.Workspace.PortfolioStorePath);
            var backlog = new BacklogStore(context.Workspace.BacklogStorePath).ListAsync(includeAll: true).GetAwaiter().GetResult();
            var suggestions = PortfolioClusterer.BuildSuggestions(context.Kernel.Goals, backlog);
            store.ReplaceSuggestionsAsync(suggestions).GetAwaiter().GetResult();
            PortfolioTextView.PrintClusterSuggestions(suggestions);
            return false;
        }

        case "epic-suggestions":
        {
            var store = new PortfolioStore(context.Workspace.PortfolioStorePath);
            PortfolioTextView.PrintClusterSuggestions(store.ListSuggestionsAsync().GetAwaiter().GetResult());
            return false;
        }

        default:
            return null;
    }
}

private static IReadOnlyList<string> LoadPortfolioGoalIds(CliExecutionContext context)
{
    if (!File.Exists(context.Workspace.SqliteStatePath))
        return [];
    var repository = SqliteOrchestratorStateRepository.OpenReadOnly(context.Workspace.SqliteStatePath);
    return repository.ListGoalMetadataAsync().GetAwaiter().GetResult().Select(goal => goal.Id).ToArray();
}

private static PortfolioAssignmentTarget ResolvePortfolioAssignmentTarget(
    IReadOnlyList<string> goalIds, BacklogStore backlogStore, string idOrPrefix)
{
    var goalMatches = goalIds
        .Where(id => id.StartsWith(idOrPrefix, StringComparison.OrdinalIgnoreCase))
        .ToArray();
    var backlog = backlogStore.GetByIdPrefixAsync(idOrPrefix).GetAwaiter().GetResult();

    if (goalMatches.Length > 1)
        throw new InvalidOperationException($"Goal prefix '{idOrPrefix}' is ambiguous.");
    if (goalMatches.Length == 1 && backlog is not null)
        throw new InvalidOperationException($"Portfolio assignment target '{idOrPrefix}' matches both a goal and a backlog item.");
    if (goalMatches.Length == 1)
        return new PortfolioAssignmentTarget(goalMatches[0], null);
    if (backlog is not null)
        return new PortfolioAssignmentTarget(null, backlog);
    throw new KeyNotFoundException($"Goal or backlog item '{idOrPrefix}' was not found.");
}

private sealed record PortfolioAssignmentTarget(string? GoalId, BacklogItem? BacklogItem);
}
