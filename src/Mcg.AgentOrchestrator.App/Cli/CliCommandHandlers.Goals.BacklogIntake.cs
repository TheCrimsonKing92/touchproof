using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.Rendering;
using Mcg.AgentOrchestrator.App.SubscriptionPlanning;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal enum SourceBacklogSiblingAdmission
{
    Admit,
    RefuseActiveOwnerFullCoverage
}

internal readonly record struct SourceBacklogSiblingFacts(
    SourceBacklogCoverage Coverage,
    GoalStatus OwnerStatus,
    GoalLifecycleState OwnerLifecycleState);

internal static class SourceBacklogSiblingAdmissionPolicy
{
    internal const string ActiveOwnerFullCoverageReason = "source-backlog-active-owner-full-coverage";

    internal static SourceBacklogSiblingAdmission Evaluate(SourceBacklogSiblingFacts facts)
    {
        if (facts.Coverage == SourceBacklogCoverage.Slice ||
            facts.OwnerStatus is GoalStatus.Failed or GoalStatus.Cancelled or GoalStatus.Superseded ||
            facts.OwnerLifecycleState is GoalLifecycleState.Merged or GoalLifecycleState.Recorded or GoalLifecycleState.CleanedUp)
        {
            return SourceBacklogSiblingAdmission.Admit;
        }

        return SourceBacklogSiblingAdmission.RefuseActiveOwnerFullCoverage;
    }
}

internal static partial class CliCommandHandlers
{
private static void AppendGoalAliasFlags(
    IReadOnlyList<string> parts,
    List<string> target,
    bool includeRoleAgentFlags,
    params string[] excludedFlags)
{
    for (var i = 1; i < parts.Count; i++)
    {
        var part = parts[i];
        if (!part.StartsWith("--", StringComparison.Ordinal))
        {
            continue;
        }

        if (excludedFlags.Any(flag =>
                part.Equals(flag, StringComparison.OrdinalIgnoreCase) ||
                part.StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase)) ||
            (!includeRoleAgentFlags && GoalRoleAgentFlags.ContainsKey(part)))
        {
            if (IsCliValueFlag(part))
            {
                i++;
            }
            continue;
        }

        target.Add(part);
        if (IsCliValueFlag(part) && i + 1 < parts.Count)
        {
            target.Add(parts[++i]);
        }
    }
}

private static SourceBacklogItemLink? ResolveSourceBacklogItemLink(
    CliExecutionContext context,
    IReadOnlyList<string> parts,
    string objective)
{
    var item = ResolveSourceBacklogItem(context.Workspace, parts, objective);
    var coverage = ResolveSourceBacklogCoverage(parts, sourceLinkDeclared: item is not null);
    if (item is null)
        return null;

    ValidateBacklogPromotionPrerequisites(context, item);
    ValidateSourceBacklogItemAvailable(context, item);
    return new SourceBacklogItemLink(item, FromExplicitFlag: !string.IsNullOrWhiteSpace(GetFlagValue(parts, "--backlog-item")),
        coverage!.Value);
}

internal static BacklogItem? ResolveSourceBacklogItem(
    OrchestratorWorkspace workspace, IReadOnlyList<string> parts, string objective)
{
    var explicitPrefix = GetFlagValue(parts, "--backlog-item");
    if (explicitPrefix is null && HasCliConfirmation(parts, "--backlog-item"))
        throw new ArgumentException("--backlog-item requires an id prefix.");

    if (!string.IsNullOrWhiteSpace(explicitPrefix))
        return ResolveBacklogItemIdPrefix(workspace.BacklogStorePath, explicitPrefix, explicitFlag: true);

    var match = OpeningBacklogObjectiveReferenceRegex.Match(objective);
    return match.Success ? ResolveBacklogItemIdPrefix(workspace.BacklogStorePath, match.Groups[1].Value, explicitFlag: false) : null;
}

private static void ValidateSourceBacklogItemAvailable(CliExecutionContext context, BacklogItem item)
{
    if (FindAuthoritativeSourceClaim(context, item.Id) is not { Owner: { } competingGoal } ownership)
    {
        return;
    }

    if (!context.HasGoalCreationFinalizer)
    {
        throw new InvalidOperationException(
            $"GOAL_CREATE_PRECONDITION_CHANGED reason=source-backlog-consumed backlogItem={item.Id} competingGoal={competingGoal.Id.Value}");
    }

    var facts = BuildSourceBacklogSiblingFacts(
        context.Workspace.ExecutionDirectory,
        competingGoal,
        ownership.Claim.Coverage,
        context.Worktrees.TryResolve(context.Workspace.ExecutionDirectory, competingGoal.Id) is not null);
    if (SourceBacklogSiblingAdmissionPolicy.Evaluate(facts) == SourceBacklogSiblingAdmission.RefuseActiveOwnerFullCoverage)
    {
        throw SourceBacklogSiblingRefused(item.Id, ownership.Claim, facts);
    }
}

private static SourceBacklogCoverage? ResolveSourceBacklogCoverage(
    IReadOnlyList<string> parts,
    bool sourceLinkDeclared)
{
    const string flag = "--backlog-coverage";
    var flagPresent = HasCliConfirmation(parts, flag);
    var value = GetFlagValue(parts, flag);
    if (flagPresent && (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal)))
        throw new ArgumentException("--backlog-coverage requires full or slice.");

    if (!sourceLinkDeclared)
    {
        if (flagPresent)
            throw new ArgumentException("--backlog-coverage requires a source backlog item link.");
        return null;
    }

    if (!flagPresent)
        throw new ArgumentException("A source backlog item link requires --backlog-coverage full or slice.");

    return value!.Trim().ToLowerInvariant() switch
    {
        "full" => SourceBacklogCoverage.Full,
        "slice" => SourceBacklogCoverage.Slice,
        _ => throw new ArgumentException("--backlog-coverage must be full or slice.")
    };
}

private static BacklogItem? ResolveBacklogItemIdPrefix(string backlogStorePath, string idPrefix, bool explicitFlag)
    => BacklogItemIdPrefixResolver.Resolve(backlogStorePath, idPrefix, explicitFlag);

private static void ApplySourceBacklogItemLink(CliExecutionContext context, Goal goal, SourceBacklogItemLink? link)
{
    if (link is null)
    {
        return;
    }

    if (FindAuthoritativeSourceClaim(context, link.Item.Id) is { Owner: { } competingGoal } ownership &&
        competingGoal.Id != goal.Id)
    {
        if (!context.HasGoalCreationFinalizer)
        {
            throw new InvalidOperationException(
                $"GOAL_CREATE_PRECONDITION_CHANGED reason=source-backlog-consumed backlogItem={link.Item.Id} competingGoal={competingGoal.Id.Value}");
        }

        var facts = BuildSourceBacklogSiblingFacts(
            context.Workspace.ExecutionDirectory,
            competingGoal,
            ownership.Claim.Coverage,
            context.Worktrees.TryResolve(context.Workspace.ExecutionDirectory, competingGoal.Id) is not null);
        if (SourceBacklogSiblingAdmissionPolicy.Evaluate(facts) == SourceBacklogSiblingAdmission.RefuseActiveOwnerFullCoverage)
        {
            throw SourceBacklogSiblingRefused(link.Item.Id, ownership.Claim, facts);
        }
    }

    if (!string.IsNullOrWhiteSpace(goal.SourceBacklogItemId) &&
        !string.Equals(goal.SourceBacklogItemId, link.Item.Id, StringComparison.Ordinal))
    {
        Console.WriteLine($"Warning: goal {goal.Id.Value[..8]} is already linked to backlog item {goal.SourceBacklogItemId}; requested link {link.Item.Id} ignored.");
        return;
    }

    var newlyLinked = string.IsNullOrWhiteSpace(goal.SourceBacklogItemId);
    context.Kernel.SetGoalSourceBacklogItemLink(goal.Id, link.Item.Id, link.Coverage);
    ApplyBacklogPromotionDependencies(context, goal, link.Item);
    if (newlyLinked)
        BacklogPinConsumption.ConsumeForNewLink(context.Workspace, goal, link.Item.Id);
}

internal static void ValidateBacklogPromotionPrerequisites(CliExecutionContext context, BacklogItem item)
{
    foreach (var dependency in item.Dependencies)
        ResolvePromotedDependencyGoal(context, dependency);
}

internal static void ApplyBacklogPromotionDependencies(
    CliExecutionContext context,
    Goal goal,
    BacklogItem item)
{
    foreach (var prerequisiteGoal in item.Dependencies.Select(dependency => ResolvePromotedDependencyGoal(context, dependency)).OfType<Goal>())
        context.Kernel.SetGoalDependency(goal.Id, prerequisiteGoal.Id);
}

private static Goal? ResolvePromotedDependencyGoal(
    CliExecutionContext context,
    BacklogDependency dependency)
{
    var goal = dependency.TargetKind == BacklogDependencyTargetKind.Goal
        ? context.Kernel.Goals.FirstOrDefault(candidate => candidate.Id.Value == dependency.PrerequisiteId)
        : FindAuthoritativeSourceGoal(context, dependency.PrerequisiteId);
    if (goal is not null || dependency.TargetKind == BacklogDependencyTargetKind.Backlog && BacklogDependencyReadiness.IsSatisfiedWithoutGoal(new BacklogStore(context.Workspace.BacklogStorePath).GetByExactIdAsync(dependency.PrerequisiteId).GetAwaiter().GetResult(), new(null)))
        return goal;

    var reason = dependency.TargetKind == BacklogDependencyTargetKind.Backlog
        ? $"waiting on open prerequisite {dependency.PrerequisiteId}; promote that backlog item first"
        : $"dependency goal {dependency.PrerequisiteId} is unavailable";
    throw new InvalidOperationException($"Cannot promote dependent backlog item: {reason}.");
}

private static void PrintClosedSourceBacklogWarning(SourceBacklogItemLink? link)
{
    if (link?.Item.Status == BacklogItemStatus.Done)
    {
        Console.WriteLine($"Warning: linked backlog item {link.Item.Id} is already Done; goal creation will continue but may recreate landed work.");
    }
}

internal static List<string> GetBacklogIntakeFilters(OrchestratorWorkspace workspace, IReadOnlyList<string> parts)
{
    if (ResolveBacklogIntakeExplicitItemId(workspace, parts) is { } explicitItemId)
    {
        return [explicitItemId];
    }

    var filters = new List<string>();
    for (var i = 1; i < parts.Count; i++)
    {
        var part = parts[i];
        if (IsCliValueFlag(part))
        {
            i++;
            continue;
        }

        if (!part.StartsWith("--", StringComparison.Ordinal))
        {
            filters.Add(part);
        }
    }

    return filters;
}

internal static string? ResolveBacklogIntakeFilter(OrchestratorWorkspace workspace, IReadOnlyList<string> parts, params string[] ignoredFlags)
{
    return ResolveBacklogIntakeExplicitItemId(workspace, parts) ?? GetOptionalArgument(parts, ignoredFlags);
}

private static string? ResolveBacklogIntakeExplicitItemId(OrchestratorWorkspace workspace, IReadOnlyList<string> parts)
{
    var explicitPrefix = GetFlagValue(parts, "--backlog-item");
    if (explicitPrefix is null)
    {
        if (HasCliConfirmation(parts, "--backlog-item"))
        {
            throw new ArgumentException("--backlog-item requires an id prefix.");
        }

        return null;
    }

    return ResolveBacklogItemIdPrefix(workspace.BacklogStorePath, explicitPrefix, explicitFlag: true)!.Id;
}

private static bool HandleBacklogIntake(CliExecutionContext context, IReadOnlyList<string> parts)
{
    var createGoal = HasCliConfirmation(parts, "--create-goal");
    var createSimpleGoal = HasCliConfirmation(parts, "--create-simple-goal");
    var forceReclaim = HasCliConfirmation(parts, "--force-reclaim");
    var requestedEpic = createGoal || createSimpleGoal ? EpicAtCreation.ResolveGoalArgument(context.Workspace, parts) : null;
    var pipelineRequest = ResolveGoalIntakePipelineRequest(parts);
    if (createGoal && createSimpleGoal)
    {
        throw new ArgumentException("Use either --create-goal or --create-simple-goal, not both.");
    }
    if (createSimpleGoal)
    {
        RejectPipelineForSimpleGoal(pipelineRequest);
    }
    if (pipelineRequest is not null && !createGoal)
    {
        throw new ArgumentException("--pipeline requires --create-goal for backlog intake.");
    }

    var sourceBacklogCoverage = createGoal && forceReclaim && !HasCliConfirmation(parts, "--backlog-coverage")
        ? null
        : ResolveSourceBacklogCoverage(parts, sourceLinkDeclared: createGoal || createSimpleGoal);

    // Batch submission (a3f6b536): multiple positional filters each create one goal in a single command.
    // Single-filter behaviour below is unchanged; batch only engages with 2+ filters and a create flag.
    var batchFilters = GetBacklogIntakeFilters(context.Workspace, parts);
    if (batchFilters.Count > 1 && (createGoal || createSimpleGoal))
    {
        var batchPlans = new List<(string Filter, BacklogIntakeItem? Item, BacklogItem? BacklogItem, GoalObjectivePlan? GoalPlan, string? EpicId)>();
        foreach (var filter in batchFilters)
        {
            var itemPlan = BacklogIntakePlanner.Build(context.Workspace.BacklogStorePath, filter, 2);
            ThrowIfAmbiguousBacklogIntakeMatch(filter, itemPlan);
            var plannedItem = itemPlan.Items.SingleOrDefault();
            GoalObjectivePlan? goalPlan = null;
            if (createGoal && plannedItem is not null)
            {
                goalPlan = BuildGoalObjectivePlan(
                    context,
                    plannedItem.SuggestedObjective,
                    simple: false,
                    pipelineRequest);
                GoalObjectivePlanner.ThrowIfBlocked(goalPlan);
                GoalLifecycleCommands.EnsureRequestedPipelineCanBeSatisfied(goalPlan, context.Agents);
            }

            var backlogItem = plannedItem is null ? null : ReadIntakeBacklogItem(context.Workspace, plannedItem.Id);
            var epicId = plannedItem is null ? null : BacklogIntakeGoalReuse.SelectBatchEpic(context, plannedItem, backlogItem!, goalPlan,
                pipelineRequest, sourceBacklogCoverage, forceReclaim, requestedEpic);
            batchPlans.Add((filter, plannedItem, backlogItem, goalPlan, epicId));
        }

        var created = 0;
        var matched = 0;
        foreach (var (filter, batchItem, batchBacklogItem, batchGoalPlan, plannedEpicId) in batchPlans)
        {
            if (batchItem is null || batchBacklogItem is null)
            {
                Console.WriteLine($"No backlog item matched '{filter}'; skipping.");
                continue;
            }

            matched++;
            if (createGoal && BacklogIntakeContinuation.TryExecute(context, batchItem, batchBacklogItem, batchGoalPlan!,
                    pipelineRequest, sourceBacklogCoverage, forceReclaim, out var createdSuccessor,
                    () => BuildGoalObjectivePlan(context, batchItem.SuggestedObjective, simple: false, GoalIntakePipelineRequest.Scout), requestedEpic, plannedEpicId))
            {
                if (createdSuccessor)
                    created++;
                continue;
            }
            RequireOrdinaryIntakeCoverage(sourceBacklogCoverage);
            if (BacklogIntakeGoalReuse.TryResolveClaimOwner(context, batchItem, out var reusedBatchGoal) ||
                BacklogIntakeGoalReuse.TryResolveIntakeOwner(context, batchItem, out reusedBatchGoal))
            {
                if (reusedBatchGoal is not null && BacklogIntakeGoalReuse.Execute(
                        context, batchItem, batchBacklogItem, reusedBatchGoal, batchGoalPlan,
                        pipelineRequest, forceReclaim, batch: true, requestedEpic, plannedEpicId,
                        backlog => ValidateBacklogPromotionPrerequisites(context, backlog),
                        (goal, backlog) => ApplyBacklogPromotionDependencies(context, goal, backlog)))
                    created++;
                continue;
            }
            ValidateBacklogPromotionPrerequisites(context, batchBacklogItem);
            var batchEpicId = plannedEpicId ?? EpicAtCreation.RequireGoalEpic(context.Workspace, requestedEpic, batchBacklogItem.Id);

            var batchReservation = ReserveBacklogIntake(context, batchItem, forceReclaim);
            if (batchReservation.Kind != BacklogIntakeReservationKind.Acquired)
            {
                PrintBacklogIntakeRecord(batchReservation.Record, context.Kernel);
                continue;
            }

            var batchGoal = createSimpleGoal
                ? GoalLifecycleCommands.CreateAndActivateSimpleGoal(context.Kernel, context.Agents, batchItem.SuggestedObjective, context.Workspace, context.Providers, context.EventWriter)
                : GoalLifecycleCommands.CreateAndActivateGoal(context.Kernel, context.Agents, batchGoalPlan!, context.Workspace, context.Providers, context.EventWriter);

            if (!string.IsNullOrEmpty(batchItem.Id))
            {
                context.Kernel.SetGoalSourceBacklogItemLink(batchGoal.Id, batchItem.Id, sourceBacklogCoverage!.Value);
                ApplyBacklogPromotionDependencies(context, batchGoal, batchBacklogItem);
            }

            context.CurrentGoal = batchGoal;
            PersistBacklogIntakeGoal(context, batchItem, batchGoal, batchEpicId);
            created++;
            Console.WriteLine(createSimpleGoal
                ? $"Created simple goal from backlog slice '{batchItem.Heading}'."
                : $"Created goal from backlog slice '{batchItem.Heading}'.");
            if (batchGoalPlan is not null)
            {
                GoalObjectivePlanTextView.PrintGoalObjectivePlan(batchGoalPlan);
            }
        }

        if (matched == 0)
        {
            throw new InvalidOperationException("No backlog items matched the requested filters.");
        }

        Console.WriteLine($"Created {created} goal(s) from {batchFilters.Count} requested backlog slice(s).");
        return created > 0;
    }

    var headingFilter = ResolveBacklogIntakeFilter(context.Workspace, parts);
    var plan = BacklogIntakePlanner.Build(
        context.Workspace.BacklogStorePath,
        string.IsNullOrWhiteSpace(headingFilter) ? null : headingFilter,
        createGoal || createSimpleGoal ? 2 : 5);
    if (createGoal || createSimpleGoal)
    {
        ThrowIfAmbiguousBacklogIntakeMatch(headingFilter, plan);
    }

    if (plan.Items.Count == 0)
    {
        if (!string.IsNullOrWhiteSpace(headingFilter))
        {
            var doneItem = new BacklogStore(context.Workspace.BacklogStorePath)
                .GetByExactIdAsync(BacklogStore.SlugId(headingFilter)).GetAwaiter().GetResult();
            if (doneItem is { Status: BacklogItemStatus.Done })
            {
                Console.WriteLine($"Backlog item '{doneItem.Title}' is already Done; no goal created.");
                return false;
            }
        }

        throw new InvalidOperationException("No backlog items matched the requested filter.");
    }

    BacklogIntakePlanTextView.Print(plan);
    if (!createGoal && !createSimpleGoal)
    {
        return false;
    }

    var item = plan.Items.Single();
    GoalObjectivePlan? goalObjectivePlan = null;
    if (createGoal)
    {
        goalObjectivePlan = BuildGoalObjectivePlan(
            context,
            item.SuggestedObjective,
            simple: false,
            pipelineRequest);
        GoalObjectivePlanner.ThrowIfBlocked(goalObjectivePlan);
        GoalLifecycleCommands.EnsureRequestedPipelineCanBeSatisfied(goalObjectivePlan, context.Agents);
    }
    var sourceBacklogItem = ReadIntakeBacklogItem(context.Workspace, item.Id);
    if (createGoal && BacklogIntakeContinuation.TryExecute(context, item, sourceBacklogItem, goalObjectivePlan!,
            pipelineRequest, sourceBacklogCoverage, forceReclaim, out _,
            () => BuildGoalObjectivePlan(context, item.SuggestedObjective, simple: false, GoalIntakePipelineRequest.Scout), requestedEpic))
        return false;
    RequireOrdinaryIntakeCoverage(sourceBacklogCoverage);
    if (BacklogIntakeGoalReuse.TryResolveClaimOwner(context, item, out var existingGoal) ||
        BacklogIntakeGoalReuse.TryResolveIntakeOwner(context, item, out existingGoal))
    {
        if (existingGoal is not null && BacklogIntakeGoalReuse.Execute(
                context, item, sourceBacklogItem, existingGoal, goalObjectivePlan,
                pipelineRequest, forceReclaim, batch: false, requestedEpic, plannedEpicId: null,
                backlog => ValidateBacklogPromotionPrerequisites(context, backlog),
                (goal, backlog) => ApplyBacklogPromotionDependencies(context, goal, backlog)))
            return false; // The replacement transaction already committed the correction.
        if (context.HasGoalCreationFinalizer)
        {
            throw new InvalidOperationException(
                $"GOAL_INTAKE_BACKLOG_ALREADY_HAS_GOAL goalId={existingGoal?.Id.Value ?? "unknown"}");
        }
        return false;
    }
    ValidateBacklogPromotionPrerequisites(context, sourceBacklogItem);
    var sourceEpicId = EpicAtCreation.RequireGoalEpic(context.Workspace, requestedEpic, sourceBacklogItem.Id);

    var reservation = ReserveBacklogIntake(context, item, forceReclaim);
    if (reservation.Kind != BacklogIntakeReservationKind.Acquired)
    {
        PrintBacklogIntakeRecord(reservation.Record, context.Kernel);
        if (context.HasGoalCreationFinalizer)
        {
            var outcome = reservation.Kind == BacklogIntakeReservationKind.ExistingGoal
                ? $"GOAL_INTAKE_BACKLOG_ALREADY_HAS_GOAL goalId={reservation.Record.GoalId ?? "unknown"}"
                : $"GOAL_INTAKE_BACKLOG_RESERVATION_NOT_ACQUIRED state={reservation.Record.Status}";
            throw new InvalidOperationException(outcome);
        }
        return false;
    }

    context.ReportGoalCreationProgress();
    context.CurrentGoal = createSimpleGoal
        ? GoalLifecycleCommands.CreateAndActivateSimpleGoal(context.Kernel, context.Agents, item.SuggestedObjective, context.Workspace, context.Providers, context.EventWriter)
        : GoalLifecycleCommands.CreateAndActivateGoal(context.Kernel, context.Agents, goalObjectivePlan!, context.Workspace, context.Providers, context.EventWriter);

    if (!string.IsNullOrEmpty(item.Id))
    {
        context.Kernel.SetGoalSourceBacklogItemLink(context.CurrentGoal.Id, item.Id, sourceBacklogCoverage!.Value);
        ApplyBacklogPromotionDependencies(context, context.CurrentGoal, sourceBacklogItem);
    }

    PersistBacklogIntakeGoal(context, item, context.CurrentGoal, sourceEpicId);
    Console.WriteLine(createSimpleGoal ? "Created simple goal from backlog slice." : "Created goal from backlog slice.");
    if (goalObjectivePlan is not null)
    {
        GoalObjectivePlanTextView.PrintGoalObjectivePlan(goalObjectivePlan);
    }
    GoalTextView.PrintGoal(context.CurrentGoal);
    return true;
}

private static BacklogItem ReadIntakeBacklogItem(OrchestratorWorkspace workspace, string itemId) =>
    BacklogStore.OpenReadOnly(workspace.BacklogStorePath).GetByExactIdAsync(itemId).GetAwaiter().GetResult()
    ?? throw new InvalidOperationException($"Backlog item '{itemId}' disappeared during intake.");

private static void RequireOrdinaryIntakeCoverage(SourceBacklogCoverage? coverage)
{
    if (coverage is null)
        throw new ArgumentException("A source backlog item link requires --backlog-coverage full or slice.");
}

internal static void ThrowIfAmbiguousBacklogIntakeMatch(string? filter, BacklogIntakePlan plan)
{
    if (plan.Items.Count <= 1)
    {
        return;
    }

    var label = string.IsNullOrWhiteSpace(filter) ? "<empty>" : filter;
    var matches = string.Join(Environment.NewLine, plan.Items.Select(item => $"  {item.Id} - {item.Heading}"));
    throw new InvalidOperationException($"Backlog filter '{label}' matched multiple items; narrow the filter or use an exact id:{Environment.NewLine}{matches}");
}

private static SourceBacklogClaimOwner? FindAuthoritativeSourceClaim(CliExecutionContext context, string backlogItemId)
{
    SourceBacklogClaimSnapshot? claim;
    try
    {
        claim = new SourceBacklogClaimStore(context.Workspace.SqliteStatePath)
            .ResolveClaim(context.Kernel, backlogItemId);
    }
    catch (LegacySourceBacklogOwnerAmbiguousException ex)
    {
        throw new InvalidOperationException(
            $"GOAL_CREATE_PRECONDITION_CHANGED reason=legacy-owner-ambiguous backlogItem={ex.BacklogItemId} linkedGoals={string.Join(',', ex.LinkedGoalIds)}",
            ex);
    }
    if (claim is null)
        return null;

    return new SourceBacklogClaimOwner(
        claim,
        context.Kernel.Goals.FirstOrDefault(goal => goal.Id.Value == claim.OwnerGoalId));
}

internal static Goal? FindAuthoritativeSourceGoal(CliExecutionContext context, string backlogItemId) =>
    FindAuthoritativeSourceClaim(context, backlogItemId)?.Owner;

internal static SourceBacklogSiblingFacts BuildSourceBacklogSiblingFacts(
    string executionDirectory,
    Goal owner,
    SourceBacklogCoverage coverage,
    bool workspaceExists)
{
    var journal = GoalOperationJournal.Read(executionDirectory, owner.Id);
    var isMerged = GoalOperationJournal.HasCompletedLandingEvidence(journal);
    var isRecorded = journal.LatestByOperation.Any(entry =>
        entry.Operation.Equals("conductor:record", StringComparison.OrdinalIgnoreCase) &&
        entry.Status == GoalOperationStatus.Completed);
    var isCleanedUp = journal.LatestByOperation.Any(entry =>
        entry.Operation.Equals("workspace:remove", StringComparison.OrdinalIgnoreCase) &&
        entry.Status == GoalOperationStatus.Completed);
    var lifecycleState = GoalLifecycle.ResolveState(
        owner,
        new GoalLifecycleFacts(workspaceExists, IsMerged: isMerged, IsRecorded: isRecorded, IsCleanedUp: isCleanedUp));
    return new SourceBacklogSiblingFacts(coverage, owner.Status, lifecycleState);
}

private static InvalidOperationException SourceBacklogSiblingRefused(
    string backlogItemId,
    SourceBacklogClaimSnapshot claim,
    SourceBacklogSiblingFacts facts) =>
    new(
        $"GOAL_CREATE_PRECONDITION_CHANGED reason={SourceBacklogSiblingAdmissionPolicy.ActiveOwnerFullCoverageReason} " +
        $"backlogItem={backlogItemId} competingGoal={claim.OwnerGoalId} claimVersion={claim.Version} " +
        $"ownerStatus={facts.OwnerStatus} ownerState={facts.OwnerLifecycleState} coverage={facts.Coverage.ToString().ToLowerInvariant()}");

private sealed record SourceBacklogClaimOwner(SourceBacklogClaimSnapshot Claim, Goal? Owner);

private static BacklogIntakeReservation ReserveBacklogIntake(
    CliExecutionContext context,
    BacklogIntakeItem item,
    bool forceReclaim)
{
    return new BacklogIntakeRecordStore(context.Workspace.SqliteStatePath)
        .Reserve(item.Id, item.Heading, forceReclaim);
}

private static void PersistBacklogIntakeGoal(CliExecutionContext context, BacklogIntakeItem item, Goal goal, string epicId)
{
    if (string.IsNullOrWhiteSpace(item.Id))
        return;

    if (context.HasGoalCreationFinalizer)
        context.FinalizeGoalCreation(goal, epicId);
    else if (context.CommitBacklogIntakeGoal is { } commit)
        commit(goal, epicId);
    else
    {
        context.PersistCheckpoint(context.Kernel);
        new BacklogIntakeRecordStore(context.Workspace.SqliteStatePath).MarkGoalCreated(item.Id, goal.Id.Value);
        EpicAtCreation.AssignGoalAfterCommit(context, goal, epicId);
    }

    BacklogPinConsumption.ConsumeForNewLink(context.Workspace, goal, item.Id);
}

private static void PrintBacklogIntakeRecord(BacklogIntakeRecord record, AgentOrchestratorKernel kernel)
{
    Console.WriteLine($"Backlog intake for source {record.SourceBacklogItemId} is {record.Status}; no new goal created.");
    if (!string.IsNullOrWhiteSpace(record.GoalId))
    {
        Console.WriteLine($"Goal: {record.GoalId[..Math.Min(8, record.GoalId.Length)]}");
        var goal = kernel.Goals.FirstOrDefault(candidate => candidate.Id.Value.Equals(record.GoalId, StringComparison.Ordinal));
        if (goal is not null)
            GoalTextView.PrintGoal(goal);
        Console.WriteLine($"Recommended next command: next {record.GoalId[..Math.Min(8, record.GoalId.Length)]} --full");
        return;
    }

    Console.WriteLine($"Started: {record.StartedAt:O}");
    Console.WriteLine($"Last heartbeat: {record.LastHeartbeatAt:O}");
    if (record.OwnerProcessId is int ownerPid)
        Console.WriteLine($"Owner PID: {ownerPid}");
    if (!string.IsNullOrWhiteSpace(record.StdoutPath))
        Console.WriteLine($"Log: {record.StdoutPath}");
    if (!string.IsNullOrWhiteSpace(record.StderrPath))
        Console.WriteLine($"Error log: {record.StderrPath}");
    Console.WriteLine($"Recommended next command: retry after the owner exits, or rerun backlog-intake \"{record.Heading}\" --force-reclaim after confirming it is stale.");
}
}
