using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.Rendering;
using Mcg.AgentOrchestrator.App.SubscriptionPlanning;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static partial class CliCommandHandlers
{
private static bool HandleOperatorIntentTemplate(CliExecutionContext context, IReadOnlyList<string> parts)
{
    var createGoal = HasCliConfirmation(parts, "--create-goal");
    var createSimpleGoal = HasCliConfirmation(parts, "--create-simple-goal");
    if (createGoal && createSimpleGoal)
    {
        throw new ArgumentException("Use either --create-goal or --create-simple-goal, not both.");
    }

    if (!TryParseIntentTemplateRequest(parts, out var templateName, out var request))
    {
        OperatorIntentTextView.PrintOperatorIntentTemplates(OperatorIntentTemplates.All);
        return false;
    }

    var plan = OperatorIntentTemplates.Build(templateName, request);
    OperatorIntentTextView.PrintOperatorIntentPlan(plan);
    if (!createGoal && !createSimpleGoal)
    {
        return false;
    }

    var epicId = EpicAtCreation.RequireGoalEpic(context.Workspace,
        EpicAtCreation.ResolveGoalArgument(context.Workspace, parts),
        ResolveSourceBacklogItem(context.Workspace, parts, plan.ReadyObjective)?.Id);
    GoalObjectivePlan? goalObjectivePlan = null;
    if (createGoal)
    {
        goalObjectivePlan = BuildGoalObjectivePlan(context, plan.ReadyObjective, simple: false);
        GoalObjectivePlanner.ThrowIfBlocked(goalObjectivePlan);
    }

    context.CurrentGoal = createSimpleGoal
        ? GoalLifecycleCommands.CreateAndActivateSimpleGoal(context.Kernel, context.Agents, plan.ReadyObjective, context.Workspace, context.Providers, context.EventWriter)
        : GoalLifecycleCommands.CreateAndActivateGoal(context.Kernel, context.Agents, goalObjectivePlan!, context.Workspace, context.Providers, context.EventWriter);
    EpicAtCreation.RecordPlannedGoal(context, context.CurrentGoal, epicId);
    context.RunAfterCommit(() => Console.WriteLine(
        createSimpleGoal ? "Created simple goal from intent template." : "Created goal from intent template."));
    if (goalObjectivePlan is not null)
    {
        GoalObjectivePlanTextView.PrintGoalObjectivePlan(goalObjectivePlan);
    }
    GoalTextView.PrintGoal(context.CurrentGoal);
    return true;
}

internal static bool TryParseIntentTemplateRequest(
    IReadOnlyList<string> parts,
    out string templateName,
    out string request)
{
    templateName = string.Empty;
    request = string.Empty;
    var values = parts.Skip(1)
        .Where((part, index) => !IsCliValueFlag(parts[index]) && !part.StartsWith("--", StringComparison.Ordinal))
        .ToArray();
    if (values.Length == 0 ||
        values[0].Equals("list", StringComparison.OrdinalIgnoreCase) ||
        values[0].Equals("templates", StringComparison.OrdinalIgnoreCase))
    {
        return false;
    }

    templateName = values[0];
    request = string.Join(' ', values.Skip(1)).Trim();
    if (!string.IsNullOrWhiteSpace(request))
    {
        return true;
    }

    var split = values[0].Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (split.Length < 2)
    {
        throw new ArgumentException("Usage: intent-template <template> <request> [--create-goal|--create-simple-goal]");
    }

    templateName = split[0];
    request = split[1];
    return true;
}

internal static BacklogIntakePlan BuildGoalPlanIntake(OrchestratorWorkspace workspace, IReadOnlyList<string> parts) =>
    BacklogIntakePlanner.Build(workspace.BacklogStorePath, GetFirstNonFlagArgument(parts, 1), maxItems: 10);

private static bool HandleGoalPlan(CliExecutionContext context, IReadOnlyList<string> parts)
{
    var createGoals = HasCliConfirmation(parts, "--create-goals");
    var createSimpleGoals = HasCliConfirmation(parts, "--create-simple-goals");
    if (createGoals && createSimpleGoals)
    {
        throw new ArgumentException("Use either --create-goals or --create-simple-goals, not both.");
    }

    var sourceBacklogCoverage = ResolveSourceBacklogCoverage(
        parts,
        sourceLinkDeclared: createGoals || createSimpleGoals);

    var intake = BuildGoalPlanIntake(context.Workspace, parts);
    if (intake.Items.Count == 0)
    {
        throw new InvalidOperationException("No backlog items matched the requested filter.");
    }

    var plan = GoalDependencyPlanner.Build(intake);
    GoalDependencyPlanTextView.Print(plan);
    var lifecycleCandidates = plan.Nodes
        .SelectMany(node => GoalScopeCollisionAdvisor.SelectComparisonCandidates(
            context.Kernel.Goals,
            node.Intake.Id))
        .DistinctBy(goal => goal.Id)
        .ToArray();
    var lifecycleObservations = GoalMonitoringSubscriptionCommand.ReadScopeCollisionLifecycleObservations(
        context.Workspace,
        lifecycleCandidates);
    foreach (var node in plan.Nodes)
    {
        GoalScopeCollisionAdvisory.Print(
            context,
            node.ReadyObjective,
            node.Intake.Id,
            node.Heading,
            lifecycleObservations);
    }

    if (!createGoals && !createSimpleGoals)
    {
        return false;
    }

    if (!plan.CompiledGraph.IsRunnable)
    {
        throw new InvalidOperationException("goal-plan compiled graph has validation errors; inspect the printed findings before creating goals.");
    }

    var requestedEpic = EpicAtCreation.ResolveGoalArgument(context.Workspace, parts);
    var epicIds = plan.Nodes.ToDictionary(node => node.Id,
        node => EpicAtCreation.RequireGoalEpic(context.Workspace, requestedEpic, node.Intake.Id));
    var goalObjectivePlans = createGoals
        ? plan.Nodes.ToDictionary(
            node => node.Id,
            node => BuildGoalObjectivePlan(context, node.ReadyObjective, simple: false))
        : [];
    foreach (var objectivePlan in goalObjectivePlans.Values)
    {
        GoalObjectivePlanner.ThrowIfBlocked(objectivePlan);
    }

    foreach (var node in plan.Nodes)
    {
        var nodeObjectivePlan = createGoals ? goalObjectivePlans[node.Id] : null;
        context.CurrentGoal = createSimpleGoals
            ? GoalLifecycleCommands.CreateAndActivateSimpleGoal(context.Kernel, context.Agents, node.ReadyObjective, context.Workspace, context.Providers, context.EventWriter)
            : GoalLifecycleCommands.CreateAndActivateGoal(context.Kernel, context.Agents, nodeObjectivePlan!, context.Workspace, context.Providers, context.EventWriter);
        context.Kernel.SetGoalSourceBacklogItemLink(context.CurrentGoal.Id, node.Intake.Id, sourceBacklogCoverage!.Value);
        var goalId = context.CurrentGoal.Id.Value;
        EpicAtCreation.RecordPlannedGoal(context, context.CurrentGoal, epicIds[node.Id]);
        context.RunAfterCommit(() => Console.WriteLine(createSimpleGoals
            ? $"Created simple goal {goalId[..8]} from plan node {node.Id}."
            : $"Created goal {goalId[..8]} from plan node {node.Id}."));
        if (nodeObjectivePlan is not null)
        {
            GoalObjectivePlanTextView.PrintGoalObjectivePlan(nodeObjectivePlan);
        }
    }

    return true;
}

private const int IdeationSampleCount = 3;

private static bool HandleIdeate(CliExecutionContext context, IReadOnlyList<string> parts)
{
    var appendBacklog = HasCliConfirmation(parts, "--append-backlog");

    Console.WriteLine("Gathering evidence context...");
    var evidenceContext = IdeationProposalPlanner.BuildEvidenceContext(context.Kernel, context.Workspace);

    // Use Ideation role when a matching agent is configured; fall back to Planner for LLM-reasoning lane.
    var ideationRole = context.Agents.Any(a => a.Status == AgentStatus.Available && a.Role == AgentRole.Ideation)
        ? AgentRole.Ideation
        : AgentRole.Planner;

    var prompt = IdeationProposalPlanner.BuildPrompt(evidenceContext);
    Console.WriteLine($"Running ideation worker ({IdeationSampleCount} samples)...");
    var sampleTasks = Enumerable.Range(0, IdeationSampleCount).Select(_ =>
    {
        var sampleKernel = new AgentOrchestratorKernel();
        var sampleTaskSpec = new TaskSpec(
            TaskId.New(),
            prompt,
            ideationRole,
            "Output only a fenced JSON array of ranked idea objects with title, rationale, scope, value, effort, and risk fields.");
        var sampleGoal = sampleKernel.CreateGoal("Propose improvement ideas", [sampleTaskSpec]);
        sampleKernel.ActivateGoal(sampleGoal.Id, context.Agents);
        var sampleRunner = new AgentTaskRunner(sampleKernel, context.Agents, context.Providers);
        return sampleRunner.RunAsync(sampleGoal.Id, sampleTaskSpec.Id)
            .ContinueWith(__ => IdeationProposalPlanner.Parse(
                sampleTaskSpec.LastExecution?.Output ?? string.Empty),
                TaskScheduler.Default);
    }).ToArray();

    var candidates = Task.WhenAll(sampleTasks).GetAwaiter().GetResult();
    var plan = IdeationProposalPlanner.SelectBestOfN(candidates);
    IdeationPlanTextView.PrintIdeationPlan(plan);

    if (appendBacklog && plan.IsValid && plan.Ideas.Count > 0)
    {
        var store = new BacklogStore(context.Workspace.BacklogStorePath);
        foreach (var idea in plan.Ideas)
        {
            var body = $"{idea.Rationale} Scope: {idea.Scope}. Value: {idea.Value}. Effort: {idea.Effort}. Risk: {idea.Risk}.";
            store.AddAsync(idea.Title, body).GetAwaiter().GetResult();
        }
        Console.WriteLine($"Appended {plan.Ideas.Count} idea(s) to the backlog store.");
    }
    else if (appendBacklog && !plan.IsValid)
    {
        throw new InvalidOperationException(
            $"ideate --append-backlog blocked: plan has {plan.ValidationErrors.Count} validation error(s). Fix hand-wavy ideas before appending.");
    }

    return plan.IsValid;
}

private const int PlanSampleCount = 3;

internal static (string Direction, string Prompt) BuildPlanDecompositionInput(
    CliExecutionContext context, IReadOnlyList<string> parts)
{
    var direction = ReadPlanDirection(parts, context);
    return (direction, GoalDagDecompositionPlanner.BuildPrompt(
        direction, HasCliConfirmation(parts, "--slice-batch")));
}

internal static string ReadPlanDirection(IReadOnlyList<string> parts, CliExecutionContext? context = null)
{
    const string usage = "plan <direction> [--slice-batch] [--confirm-plan] | plan --text-file <path|-> [--slice-batch] [--confirm-plan] (--brief-file is an alias; - reads stdin)";
    return ResolveTextArgumentAllowStandardInput(context, parts, inlineIndex: 1, usage, "--brief-file", "--text-file");
}

private static bool HandlePlan(CliExecutionContext context, IReadOnlyList<string> parts)
{
    var (direction, decompositionPrompt) = BuildPlanDecompositionInput(context, parts);
    var confirmPlan = HasCliConfirmation(parts, "--confirm-plan");
    var epicId = confirmPlan
        ? EpicAtCreation.RequireGoalEpic(context.Workspace, EpicAtCreation.ResolveGoalArgument(context.Workspace, parts),
            ResolveSourceBacklogItem(context.Workspace, parts, direction)?.Id)
        : null;
    var sliceBatch = HasCliConfirmation(parts, "--slice-batch");

    var objPlan = sliceBatch
        ? GoalObjectivePlanner.Build(
            direction,
            GoalIntakePipeline.WholeGoalReview,
            context.Kernel.BuildTaskDurationStats(), GoalIntakeTargetStack.For(context.Workspace))
        : BuildGoalObjectivePlan(context, direction, simple: true);
    GoalObjectivePlanner.ThrowIfBlocked(objPlan);
    GoalObjectivePlanTextView.PrintGoalObjectivePlan(objPlan);

    Console.WriteLine($"Running planner decomposition ({PlanSampleCount} samples)...");
    var catalog = ModelFunctionCatalogStore.Load(context.Workspace.ModelFunctionCatalogPath);
    var processRunner = PlanDecompositionSampleRound.ProcessRunner;
    var standardInput = PlanDecompositionSampleRound.StandardInput(direction, decompositionPrompt);
    var runStamp = DateTimeOffset.UtcNow;
    var rawDirectory = Path.Combine(context.Workspace.OrchestratorDirectory, "plan-samples");
    var candidates = new List<GoalDagPlan>();
    for (var sampleNumber = 1; sampleNumber <= PlanSampleCount; sampleNumber++)
    {
        var sample = PlanDecompositionSampleRound.RunAsync(
            standardInput, context.Workspace.ExecutionDirectory, catalog, processRunner).GetAwaiter().GetResult();
        var output = sample is PlanDecompositionSampleResult.Succeeded success ? success.StandardOutput : string.Empty;
        var candidate = GoalDagDecompositionPlanner.Parse(direction, output);
        var noFence = candidate.ValidationErrors.Count == 1 &&
            candidate.ValidationErrors[0] == "Worker output did not contain a fenced JSON block.";
        if (sample is PlanDecompositionSampleResult.Failed || noFence)
        {
            var failure = sample as PlanDecompositionSampleResult.Failed;
            var raw = PlanDecompositionSampleRound.SaveRawOutput(
                rawDirectory, runStamp, sampleNumber, failure?.RawOutput ?? output);
            var reason = failure is null
                ? "no fenced JSON block"
                : $"exit {failure.ExitCode?.ToString() ?? "none"}: {failure.StandardErrorTail}";
            Console.WriteLine($"Sample {sampleNumber}: {reason} (raw output: {raw.Path ?? $"unsaved ({raw.Error})"})");
        }
        candidates.Add(sliceBatch ? GoalDagDecompositionPlanner.ValidateSliceBatch(candidate) : candidate);
    }

    var dagPlan = GoalDagDecompositionPlanner.SelectBestOfN(candidates);
    GoalDagPlanTextView.PrintGoalDagPlan(dagPlan, sliceBatch);

    if (!confirmPlan)
        return false;

    if (!dagPlan.IsValid)
        throw new InvalidOperationException(sliceBatch
            ? $"Slice-batch plan rejected before goal creation: {string.Join(" | ", dagPlan.ValidationErrors)}"
            : $"Plan has {dagPlan.ValidationErrors.Count} validation error(s); inspect the preview and fix the direction before confirming.");

    if (sliceBatch)
    {
        if (!context.Agents.Any(agent =>
                agent.Role == AgentRole.Developer &&
                agent.Status == AgentStatus.Available))
        {
            throw new InvalidOperationException(
                "Slice-batch execution requires an available Developer agent. No goal was created.");
        }

        var parent = GoalLifecycleCommands.CreateDormantGoal(
            context.Kernel,
            direction,
            GoalIntakePipeline.WholeGoalReview,
            context.Workspace,
            context.Providers,
            context.EventWriter);
        context.CurrentGoal = parent;
        EpicAtCreation.RecordPlannedGoal(context, parent, epicId!);
        context.RunAfterCommit(() => Console.WriteLine($"Created dormant slice-batch parent {parent.Id.Value}."));

        var childIds = new Dictionary<string, GoalId>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in dagPlan.Nodes)
        {
            var child = GoalLifecycleCommands.CreateDormantGoal(
                context.Kernel,
                node.Objective,
                GoalIntakePipeline.DeveloperStreamReviewer,
                context.Workspace,
                context.Providers,
                context.EventWriter,
                parent.Id);
            childIds[node.Id] = child.Id;
            EpicAtCreation.RecordPlannedGoal(context, child, epicId!);
        }

        foreach (var node in dagPlan.Nodes)
            foreach (var depId in node.DependsOn)
                context.Kernel.SetGoalDependency(childIds[node.Id], childIds[depId]);

        foreach (var node in dagPlan.Nodes)
        {
            var child = context.Kernel.GetGoal(childIds[node.Id]);
            GoalLifecycleCommands.ActivateSliceBatchChild(context.Kernel, context.Agents, child);
            context.RunAfterCommit(() => Console.WriteLine(
                $"Created and assigned slice-batch child {child.Id.Value} for plan node {node.Id}; it is dispatch-eligible."));
        }

        Console.WriteLine(
            "Slice-batch child execution is enabled; child merging and shared-gate consolidation remain deferred.");
        Console.WriteLine(
            "Each child currently runs its own acceptance gate until shared-gate consolidation is enabled.");
        return true;
    }

    var goalIds = new Dictionary<string, GoalId>(StringComparer.OrdinalIgnoreCase);
    foreach (var node in dagPlan.Nodes)
    {
        context.CurrentGoal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(
            context.Kernel, context.Agents, node.Objective);
        goalIds[node.Id] = context.CurrentGoal.Id;
        var goalId = context.CurrentGoal.Id.Value;
        EpicAtCreation.RecordPlannedGoal(context, context.CurrentGoal, epicId!);
        context.RunAfterCommit(() => Console.WriteLine($"Created goal {goalId[..8]} for plan node {node.Id}."));
    }

    foreach (var node in dagPlan.Nodes)
        foreach (var depId in node.DependsOn)
            context.Kernel.SetGoalDependency(goalIds[node.Id], goalIds[depId]);

    return true;
}
}
