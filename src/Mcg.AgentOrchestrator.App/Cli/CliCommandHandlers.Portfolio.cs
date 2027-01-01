using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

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
            var (store, epicId) = PortfolioAssignmentLookup.OpenPortfolio(context.Workspace.PortfolioStorePath, parts[2]);
            using var backlog = PortfolioAssignmentLookup.OpenBacklog(context.Workspace.BacklogStorePath);
            var assignment = PortfolioAssignmentLookup.ResolveTarget(PortfolioAssignmentLookup.LoadGoalIds(context), backlog, parts[1]);
            var isGoal = assignment.Kind == PortfolioMemberKind.Goal;
            if (planAt.HasValue && isGoal)
                throw new ArgumentException("--plan-at applies only to backlog items.");
            var assignedId = assignment.MemberId!;
            if (isGoal)
                store.AssignGoalToEpicAsync(assignedId, epicId).GetAwaiter().GetResult();
            else
                store.AssignBacklogItemToEpicAsync(assignedId, epicId, planAt: planAt).GetAwaiter().GetResult();
            var kind = isGoal ? "goal" : "backlog";
            Console.WriteLine($"Assigned {kind} {assignedId[..8]} to epic {epicId[..8]}");
            return false;
        }

        case "epic-assign-many":
        {
            var (epicReference, ids, idsFile, dryRun) = CliCommandHelp.ParseEpicAssignMany(parts);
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

            var (store, epicId) = PortfolioAssignmentLookup.OpenPortfolio(context.Workspace.PortfolioStorePath, epicReference, dryRun);
            var goalIds = PortfolioAssignmentLookup.LoadGoalIds(context);
            using var backlog = PortfolioAssignmentLookup.OpenBacklog(context.Workspace.BacklogStorePath);
            var members = new List<PortfolioAssignmentRequest>();
            var ambiguities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
            {
                try
                {
                    members.Add(PortfolioAssignmentLookup.ResolveTarget(goalIds, backlog, id));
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
            var results = store.AssignManyAsync(epicId, members, dryRun).GetAwaiter().GetResult();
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
            Console.WriteLine($"epic-assign-many {epicId[..8]}: "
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

        case "epic-plan" or "epic-plan-add" or "epic-plan-move" or "epic-plan-remove" or
             "epic-plan-done" or "epic-decide" or "epic-bar":
            return EpicPlanCommands.Execute(command, parts, context);

        case "epic-rename":
        case "epic-describe":
        {
            var rename = command == "epic-rename";
            CliArgumentParser.RequirePartCount(parts, 3, rename ? "epic-rename <epic> <new-title>" : CliCommandHelp.EpicDescribeSyntax);
            var program = CliCommandHelp.ParseEpicProgram(parts, rename);
            var text = program.HasValue ? null : ResolveTextArgumentOrDefault(parts, 2, null, rename ? [] : ["--text-file"])
                ?? throw new ArgumentException(rename ? CliCommandHelp.EpicRenameUsage : CliCommandHelp.EpicDescribeUsage);
            var store = new PortfolioStore(context.Workspace.PortfolioStorePath);
            var epic = store.ResolveEpicAsync(parts[1]).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException($"Epic '{parts[1]}' was not found.");
            var updated = store.UpdateEpicAsync(epic.Id, title: rename ? text : null, description: rename ? null : text, program: program)
                .GetAwaiter().GetResult();
            if (program.HasValue)
                Console.WriteLine($"Updated epic program: [{updated.Id}] {updated.Title} program={(updated.Program ? "on" : "off")}");
            else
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
}

internal static class PortfolioAssignmentLookup
{
    internal static (PortfolioStore Store, string EpicId) OpenPortfolio(
        string path, string reference, bool readOnly = false)
    {
        var store = PortfolioStore.OpenForMembershipAssignment(path, readOnly);
        var epicId = File.Exists(path) ? store.ResolveMembershipEpicIdAsync(reference).GetAwaiter().GetResult() : null;
        return (store, epicId ?? throw new InvalidOperationException($"Epic '{reference}' was not found."));
    }

    internal static SqliteConnection? OpenBacklog(string path) => File.Exists(path)
        ? SqliteStoreConnectionPolicy.Open(path, readOnly: true, SqliteStoreDurability.Strict, foreignKeys: false,
            operationTag: nameof(OpenBacklog))
        : null;

    internal static IReadOnlyList<string> LoadGoalIds(CliExecutionContext context)
    {
        if (!File.Exists(context.Workspace.SqliteStatePath))
            return [];
        var repository = SqliteOrchestratorStateRepository.OpenReadOnly(context.Workspace.SqliteStatePath);
        return repository.ListGoalMetadataAsync().GetAwaiter().GetResult().Select(goal => goal.Id).ToArray();
    }

    internal static PortfolioAssignmentRequest ResolveTarget(
        IReadOnlyList<string> goalIds, SqliteConnection? backlog, string idOrPrefix)
    {
        var goalMatches = goalIds
            .Where(id => id.StartsWith(idOrPrefix, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var backlogId = backlog is null ? null : FindBacklogId(backlog, idOrPrefix);

        if (goalMatches.Length > 1)
            throw new InvalidOperationException($"Goal prefix '{idOrPrefix}' is ambiguous.");
        if (goalMatches.Length == 1 && backlogId is not null)
            throw new InvalidOperationException($"Portfolio assignment target '{idOrPrefix}' matches both a goal and a backlog item.");
        if (goalMatches.Length == 1)
            return new(idOrPrefix, PortfolioMemberKind.Goal, goalMatches[0]);
        if (backlogId is not null)
            return new(idOrPrefix, PortfolioMemberKind.BacklogItem, backlogId);
        throw new KeyNotFoundException($"Goal or backlog item '{idOrPrefix}' was not found.");
    }

    private static string? FindBacklogId(SqliteConnection connection, string prefix)
    {
        // The membership command needs only the ID, which is available before backlog schema upgrades.
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM backlog WHERE id LIKE $prefix ORDER BY created_at ASC LIMIT 2";
        command.Parameters.AddWithValue("$prefix", prefix + "%");
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        var id = reader.GetString(0);
        if (reader.Read())
            throw new InvalidOperationException($"Ambiguous id prefix '{prefix}' matches multiple items.");
        return id;
    }
}
