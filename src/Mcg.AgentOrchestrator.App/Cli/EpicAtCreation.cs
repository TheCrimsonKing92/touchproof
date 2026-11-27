using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal sealed class GoalEpicRequiredException(string reason, Exception? inner = null)
    : InvalidOperationException(
        $"GOAL_EPIC_REQUIRED {reason} Supply --epic <id-or-title> or assign the source backlog item with epic-assign <backlog-id> <epic>.",
        inner);

internal static class EpicAtCreation
{
    public static bool IsCreationCommand(IReadOnlyList<string> args) =>
        args.Count > 0 && !CliCommandHelp.IsCommandSpecificHelp(args) &&
        (CliPersistentStateRunner.IsGoalCreateCommand(args) ||
         CliPersistentStateRunner.IsBacklogIntakeGoalCreationCommand(args) ||
         CliPersistentStateRunner.IsGoalReplacementCommand(args) ||
         CliLifecycleGoalExecution.IsCommand(args) ||
         (args[0].ToLowerInvariant() switch
         {
             "goal-plan" => CliCommandHandlers.HasCliConfirmation(args, "--create-goals") ||
                            CliCommandHandlers.HasCliConfirmation(args, "--create-simple-goals"),
             "plan" => CliCommandHandlers.HasCliConfirmation(args, "--confirm-plan"),
             "intent-template" => CliCommandHandlers.HasCliConfirmation(args, "--create-goal") ||
                                  CliCommandHandlers.HasCliConfirmation(args, "--create-simple-goal"),
             _ => false
         }));

    public static IReadOnlyList<string> ValidateCreationBeforeStartup(IReadOnlyList<string> args, OrchestratorWorkspace workspace)
    {
        if (!IsCreationCommand(args))
            return args;

        var lifecycle = CliLifecycleGoalExecution.IsCommand(args);
        if (!lifecycle && !CliPersistentStateRunner.IsGoalCreateCommand(args))
            return ValidateOtherCreationBeforeStateSetup(args, workspace);

        if (ResolveGoalArgument(workspace, args) is not null)
            return args;

        // An existing keyed request may replay without consulting current backlog membership.
        // Its submission path owns the receipt lookup and validates new reservations before writing.
        if (!lifecycle && CliPersistentStateRunner.HasRequestKey(args) && File.Exists(workspace.SqliteStatePath))
            return args;

        var objective = lifecycle
            ? CliLifecycleGoalExecution.ResolveObjective(args, args[0])
            : CliCommandHandlers.ResolveBriefObjective(args, $"{args[0]} <objective> | {args[0]} --brief-file <path> | {args[0]} --text-file <path>");
        if (lifecycle && File.Exists(workspace.SqliteStatePath) &&
            GoalOperationJournal.TryFindLifecycleGoal(workspace.ExecutionDirectory, args[0], objective) is { } replayId &&
            SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath)
                .LoadGoalAsync(replayId).GetAwaiter().GetResult() is not null)
            return args;

        var backlogItem = CliCommandHandlers.ResolveSourceBacklogItem(workspace, args, objective);
        _ = RequireGoalEpic(workspace, null, backlogItem?.Id);
        return args;
    }

    private static IReadOnlyList<string> ValidateOtherCreationBeforeStateSetup(
        IReadOnlyList<string> args, OrchestratorWorkspace workspace)
    {
        var command = args[0].ToLowerInvariant();
        var backlogIntake = CliPersistentStateRunner.IsBacklogIntakeCommand(args);
        if (backlogIntake && !CliPersistentStateRunner.HasRequestKey(args) &&
            !CliCommandHandlers.HasCliConfirmation(args, "--create-goal") &&
            !CliCommandHandlers.HasCliConfirmation(args, "--create-simple-goal"))
            return args;

        var requested = ResolveGoalArgument(workspace, args);
        if (CliPersistentStateRunner.IsGoalReplacementCommand(args))
        {
            ValidateReplacementBeforeStateSetup(args, workspace, requested);
            return args;
        }
        // Intake uses existing state to distinguish reuse from creation.
        if (backlogIntake && File.Exists(workspace.SqliteStatePath))
            return args;
        if (requested is not null)
            return args;

        if (backlogIntake || command == "goal-plan")
        {
            if (!File.Exists(workspace.BacklogStorePath))
                _ = RequireGoalEpic(workspace, null, null);
            var items = backlogIntake
                ? ResolveStartupIntakeItems(workspace, args)
                : CliCommandHandlers.BuildGoalPlanIntake(workspace, args).Items;
            foreach (var item in items)
                _ = RequireGoalEpic(workspace, null, item.Id);
            return args;
        }

        if (command == "intent-template")
        {
            if (CliCommandHandlers.TryParseIntentTemplateRequest(args, out var template, out var request))
            {
                var objective = OperatorIntentTemplates.Build(template, request).ReadyObjective;
                _ = RequireGoalEpic(workspace, null, CliCommandHandlers.ResolveSourceBacklogItem(workspace, args, objective)?.Id);
            }
            return args;
        }

        if (CliCommandHandlers.ResolveSourceBacklogItem(workspace, args, "") is { } explicitBacklog)
        {
            _ = RequireGoalEpic(workspace, null, explicitBacklog.Id);
            return args;
        }

        var direction = CliCommandHandlers.ReadPlanDirection(args);
        _ = RequireGoalEpic(workspace, null, CliCommandHandlers.ResolveSourceBacklogItem(workspace, args, direction)?.Id);
        // The regular plan handler must see the direction already read from stdin.
        var textOption = Enumerable.Range(1, args.Count - 1).FirstOrDefault(index =>
            args[index].Equals("--text-file", StringComparison.OrdinalIgnoreCase) ||
            args[index].Equals("--brief-file", StringComparison.OrdinalIgnoreCase));
        return textOption > 0 && args[textOption + 1] == "-"
            ? [args[0], direction, .. args.Skip(1).Take(textOption - 1), .. args.Skip(textOption + 2)]
            : args;
    }

    private static void ValidateReplacementBeforeStateSetup(
        IReadOnlyList<string> args, OrchestratorWorkspace workspace, PortfolioEpic? requested)
    {
        if (!File.Exists(workspace.SqliteStatePath))
        {
            _ = RequireGoalEpic(workspace, requested, null);
            throw new InvalidOperationException("GOAL_REPLACE_VALIDATION_REJECTED reason=predecessor-missing");
        }

        if (requested is not null || args.Count < 2 || string.IsNullOrWhiteSpace(args[1]) ||
            !CliCommandHandlers.HasCliConfirmation(args, "--confirm-goal-replace") ||
            !Guid.TryParse(CliCommandHandlers.GetFlagValue(args, "--request-id"), out _))
            return;

        var replayRequestId = Guid.TryParse(
            CliGoalReplacementExecution.TryGetGoalReplacementFlag(args, "--request-id"), out var requestId)
            ? requestId : (Guid?)null;
        var claims = new SourceBacklogClaimStore(workspace.SqliteStatePath);
        if (claims.FindNewReplacementSource(args[1], replayRequestId) is { } source)
            _ = RequireGoalEpic(workspace, null, source.BacklogItemId, source.PredecessorGoalId);
    }

    private static IEnumerable<BacklogIntakeItem> ResolveStartupIntakeItems(
        OrchestratorWorkspace workspace, IReadOnlyList<string> parts)
    {
        if (CliPersistentStateRunner.HasRequestKey(parts))
            return [GoalIntakeRequestMapper.ResolveBacklogItem(parts, workspace)];

        var batchFilters = CliCommandHandlers.GetBacklogIntakeFilters(workspace, parts);
        IEnumerable<string?> filters = parts[0].Equals("goal", StringComparison.OrdinalIgnoreCase)
            ? [CliCommandHandlers.ResolveBacklogIntakeFilter(workspace, parts, "--from-backlog")]
            : batchFilters.Count > 1 ? batchFilters : [CliCommandHandlers.ResolveBacklogIntakeFilter(workspace, parts)];
        return filters.SelectMany(filter =>
        {
            var plan = BacklogIntakePlanner.Build(workspace.BacklogStorePath, filter, 2);
            CliCommandHandlers.ThrowIfAmbiguousBacklogIntakeMatch(filter, plan);
            return plan.Items;
        });
    }

    public static bool HasArgument(IReadOnlyList<string> parts) => parts.Skip(1).Any(IsArgument);

    private static bool IsArgument(string part) =>
        part.Equals("--epic", StringComparison.OrdinalIgnoreCase) ||
        part.StartsWith("--epic=", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<string> UseResolvedArgument(IReadOnlyList<string> parts, string epicId)
    {
        // Dispatch creation with the same epic identity used to reserve the request.
        var resolvedParts = parts.ToArray();
        var index = Array.FindIndex(resolvedParts, 1, IsArgument);
        if (index < 0)
            return [..parts, "--epic", epicId];
        if (resolvedParts[index].Equals("--epic", StringComparison.OrdinalIgnoreCase))
            resolvedParts[index + 1] = epicId;
        else
            resolvedParts[index] = $"--epic={epicId}";
        return resolvedParts;
    }

    public static PortfolioEpic? ResolveRequested(OrchestratorWorkspace workspace, string? argument)
    {
        if (argument is null)
            return null;
        if (string.IsNullOrWhiteSpace(argument) || argument.StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException("--epic requires an epic id or title.");

        try
        {
            return new PortfolioStore(workspace.PortfolioStorePath)
                .ResolveEpicAsync(argument).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException("No epic matched; nothing was created.");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"--epic '{argument}': {ex.Message}", ex);
        }
    }

    public static PortfolioEpic? ResolveGoalArgument(OrchestratorWorkspace workspace, IReadOnlyList<string> parts)
    {
        if (!HasArgument(parts))
            return null;

        var reference = CliCommandHandlers.GetFlagValue(parts, "--epic");
        if (string.IsNullOrWhiteSpace(reference) || reference.StartsWith("--", StringComparison.Ordinal))
            throw new GoalEpicRequiredException("--epic requires an epic id or title.");

        PortfolioEpic? epic;
        try
        {
            epic = OpenExisting(workspace)?.ResolveEpicAsync(reference).GetAwaiter().GetResult();
        }
        catch (InvalidOperationException ex)
        {
            throw new GoalEpicRequiredException($"--epic '{reference}': {ex.Message}", ex);
        }
        return epic ?? throw new GoalEpicRequiredException($"The epic '{reference}' was not found.");
    }

    public static string RequireGoalEpic(
        OrchestratorWorkspace workspace, PortfolioEpic? requested, string? backlogItemId,
        string? parentGoalId = null)
    {
        if (requested is not null && backlogItemId is null)
            return requested.Id;

        var store = OpenExisting(workspace);
        if (requested is null && parentGoalId is not null &&
            store?.GetGoalMembershipAsync(parentGoalId).GetAwaiter().GetResult() is { } parent)
            return parent.EpicId;

        var backlog = backlogItemId is null
            ? null
            : store?.GetBacklogMembershipAsync(backlogItemId).GetAwaiter().GetResult();
        if (requested is not null && backlog is not null && requested.Id != backlog.EpicId)
            Console.WriteLine($"Explicit epic {requested.Id[..8]} overrides backlog item {backlogItemId} epic {backlog.EpicId[..8]}.");

        return requested?.Id ?? backlog?.EpicId
            ?? throw new GoalEpicRequiredException(backlogItemId is null
                ? "This goal has no epic."
                : $"Source backlog item '{backlogItemId}' has no epic.");
    }

    private static PortfolioStore? OpenExisting(OrchestratorWorkspace workspace) =>
        File.Exists(workspace.PortfolioStorePath) ? PortfolioStore.OpenReadOnly(workspace.PortfolioStorePath) : null;

    public static void AssignGoalAfterCommit(CliExecutionContext context, Goal goal, string epicId) =>
        context.RunAfterCommit(() => AssignAfterCommit(
            context.Workspace, PortfolioMemberKind.Goal, goal.Id.Value, epicId));

    public static void RecordPlannedGoal(CliExecutionContext context, Goal goal, string epicId)
    {
        if (AssignInStateTransaction(context.Workspace, goal.Id.Value, epicId))
            context.RunAfterCommit(() => PrintGoalAssignment(goal.Id.Value, epicId));
        else
            AssignGoalAfterCommit(context, goal, epicId);
    }

    public static void PrintGoalAssignment(string goalId, string epicId) =>
        Console.WriteLine($"Assigned goal {goalId[..8]} to epic {epicId[..8]}");

    public static void AssignGoalIfMissing(OrchestratorWorkspace workspace, string goalId, string epicId, bool reportExisting = false)
    {
        var membership = OpenExisting(workspace)?.GetGoalMembershipAsync(goalId).GetAwaiter().GetResult();
        if (membership is null)
            AssignAfterCommit(workspace, PortfolioMemberKind.Goal, goalId, epicId);
        else if (reportExisting && membership.EpicId == epicId)
            PrintGoalAssignment(goalId, epicId);
    }

    public static bool AssignInStateTransaction(OrchestratorWorkspace workspace, string goalId, string epicId)
    {
        try
        {
            // Non-SQLite repositories still use the durable-delivery contract supplied by their adapter.
            return PortfolioStore.TryAssignNewGoalInStateTransaction(workspace.SqliteStatePath, workspace.PortfolioStorePath, goalId, epicId);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            throw AssignmentFailure("goal", goalId, epicId, ex);
        }
    }

    public static void AssignAfterCommit(
        OrchestratorWorkspace workspace, PortfolioMemberKind kind, string memberId, string? epicId)
    {
        if (epicId is null)
            return;
        var memberKind = kind == PortfolioMemberKind.Goal ? "goal" : "backlog";
        try
        {
            var store = new PortfolioStore(workspace.PortfolioStorePath);
            if (kind == PortfolioMemberKind.Goal)
                store.AssignGoalToEpicAsync(memberId, epicId).GetAwaiter().GetResult();
            else
                store.AssignBacklogItemToEpicAsync(memberId, epicId).GetAwaiter().GetResult();
            var label = kind == PortfolioMemberKind.Goal ? "goal" : "backlog item";
            Console.WriteLine($"Assigned {label} {memberId[..8]} to epic {epicId[..8]}");
        }
        catch (Exception ex)
        {
            var failure = AssignmentFailure(memberKind, memberId, epicId, ex);
            if (kind == PortfolioMemberKind.Goal)
                throw failure;
            Console.WriteLine($"{failure.Message} recover: epic-assign {memberId} {epicId}");
        }
    }

    private static InvalidOperationException AssignmentFailure(string kind, string memberId, string epicId, Exception failure)
    {
        var reason = failure.Message.Replace('\r', ' ').Replace('\n', ' ');
        return new InvalidOperationException($"EPIC_ASSIGN_FAILED {kind} {memberId} epic={epicId} reason={reason}", failure);
    }
}
