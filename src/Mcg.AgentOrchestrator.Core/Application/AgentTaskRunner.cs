namespace Mcg.AgentOrchestrator.Core;

public sealed class AgentTaskRunner
{
    private readonly AgentOrchestratorKernel _kernel;
    private readonly IReadOnlyList<AgentDefinition> _agents;
    private readonly IModelProviderRegistry _providers;
    private readonly IClock _clock;
    private readonly Func<GoalId, string?>? _goalDiffProvider;
    private readonly bool _preservePrimaryContext;

    public AgentTaskRunner(
        AgentOrchestratorKernel kernel,
        IReadOnlyList<AgentDefinition> agents,
        IModelProviderRegistry providers,
        IClock? clock = null,
        Func<GoalId, string?>? goalDiffProvider = null,
        bool preservePrimaryContext = false)
    {
        _kernel = kernel;
        _agents = agents;
        _providers = providers;
        _clock = clock ?? new SystemClock();
        _goalDiffProvider = goalDiffProvider;
        _preservePrimaryContext = preservePrimaryContext;
    }

    public async Task<AgentTaskRunResult> RunAsync(GoalId goalId, TaskId taskId, CancellationToken cancellationToken = default)
    {
        var goal = _kernel.GetGoal(goalId);
        var task = goal.FindTask(taskId);

        _kernel.EnsurePlannerOperatorEvidenceReady(goalId, taskId);

        if (task.Status == WorkTaskStatus.WaitingForHuman)
        {
            throw new InvalidOperationException($"Task '{taskId}' is waiting for human input.");
        }

        if (task.LastVerification?.Succeeded is true)
        {
            throw new InvalidOperationException($"Task '{taskId}' already has passing verification; retry the task before running it again.");
        }

        if (task.LastExecution is not null)
        {
            throw new InvalidOperationException($"Task '{taskId}' already has model output; verify it or retry the task before running it again.");
        }

        if (task.Status != WorkTaskStatus.Assigned)
        {
            throw new InvalidOperationException($"Task '{taskId}' status is {task.Status}; retry or assign it before running it again.");
        }

        if (task.LastDispatch is not null || task.LastProcess is not null)
        {
            throw new InvalidOperationException($"Task '{taskId}' already has dispatch evidence; retry the task before running it with a model provider.");
        }

        if (task.AssignedAgentId is null)
        {
            throw new InvalidOperationException($"Task '{taskId}' is not assigned to an agent.");
        }

        var agent = ResolveAgent(task, _agents);
        if (!AgentExecutionPolicies.AllowsApi(agent.ExecutionPolicy))
        {
            throw new InvalidOperationException($"Agent '{agent.Name}' is configured for subscription execution only.");
        }

        var complexity = TaskComplexityEstimator.Estimate(task.Description, goal.Objective, agent.Role);
        var resolvedModel = TaskComplexityEstimator.ResolveModel(
            agent,
            complexity,
            task.Description,
            goal.Objective,
            BuildModelFitSummary(goal));
        var provider = _providers.GetRequired(resolvedModel.ProviderName);
        var startMessage = BuildStartMessage(agent, resolvedModel);
        var workspaceDiff = _goalDiffProvider?.Invoke(goalId);
        var matchedPractices = _kernel.MatchEngineeringPractices(goal, task, extraScopeText: workspaceDiff);
        var request = BuildRequest(
            goal,
            task,
            agent,
            resolvedModel,
            complexity,
            [new ProgressEvent(goal.Id, task.Id, ProgressKind.TaskStarted, startMessage, _clock.UtcNow)],
            workspaceDiff,
            matchedPractices,
            preservePrimaryContext: _preservePrimaryContext);
        _kernel.ReportWorkerTaskProgress(goal.Id, task.Id, WorkTaskStatus.Running, startMessage);

        var executionBriefVersion = goal.AuthoritativeBrief.Version;
        var executionCriteriaVersion = EffectiveAcceptanceCriteriaVersion.ComputeForGoal(goal);
        ModelResponse response;
        try
        {
            response = await provider.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _kernel.ReportWorkerTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, $"Model execution failed: {ex.Message}");
            throw;
        }

        var output = response.Text.Trim();
        _kernel.RecordWorkerResultCriteriaCorrection(goal.Id, task.Id, output);
        var humanInputDirective = AgentOutputDirectives.ParseHumanInputRequest(output, task.RequiredRole);
        var humanInputQuestion = humanInputDirective.Directive?.Question;
        var execution = new TaskExecutionRecord(
            agent.Id,
            agent.Name,
            resolvedModel.ProviderName,
            resolvedModel.ModelName,
            output,
            response.StopReason,
            response.Usage,
            _clock.UtcNow,
            complexity,
            request.Options.MaxOutputTokens,
            CountPromptCharacters(request));

        if (task.RequiredRole == AgentRole.Planner)
            execution = execution with { PlannerEvidenceBriefVersion = executionBriefVersion,
                PlannerEvidenceCriteriaVersionHash = executionCriteriaVersion };
        task.RecordExecution(execution);
        goal.Append(new ProgressEvent(goal.Id, task.Id, ProgressKind.TaskOutputRecorded, TrimForTimeline(execution.Output), execution.CompletedAt));

        if (humanInputDirective.IsMalformed)
        {
            _kernel.ReportWorkerTaskProgress(
                goal.Id,
                task.Id,
                WorkTaskStatus.Failed,
                $"Planner output contract failed: {humanInputDirective.Diagnostic}");
            return new AgentTaskRunResult(goal, task, execution);
        }

        if (humanInputDirective.Directives.Any(item => item.PlannerEvidence is not null))
        {
            var diagnostic = _kernel.RecordPlannerEvidenceBatch(goal, task, humanInputDirective, executionBriefVersion, out var blocked);
            if (diagnostic is not null)
            {
                lock (_kernel.PlannerEvidenceRequestLock)
                {
                    if (PlannerRoundRecovery.TryRequeueObsoleteBriefCompletion(_kernel, goal, task, executionBriefVersion))
                        return new AgentTaskRunResult(goal, task, execution);

                    var ownerMismatch = PlannerEvidenceRecorder.ResolveWorkerOwnedOperatorRefusal(goal, humanInputDirective, executionBriefVersion, diagnostic);
                    _kernel.ReportWorkerTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, diagnostic);
                    if (ownerMismatch is not null)
                        PlannerEvidenceCompletionOwnerMismatchRetry.Route(_kernel, goal, task.Id, ownerMismatch);
                }
                return new AgentTaskRunResult(goal, task, execution);
            }
            if (blocked) return new AgentTaskRunResult(goal, task, execution);
            humanInputQuestion = null;
        }
        var hasCompleteWorkerResult = WorkerResultBlockers.HasCompleteWorkerResult(output);
        var completedRound = goal.Timeline.Count(evt =>
            evt.TaskId == task.Id && evt.Kind == ProgressKind.TaskOutputRecorded);
        var workerResultReference =
            $"api-run:{resolvedModel.ProviderName}/{resolvedModel.ModelName}:completed-at={execution.CompletedAt:O}";
        if (humanInputDirective.Directives.Count > 1 &&
            humanInputDirective.Directives.All(item => item.Kind == HumanWaitKind.PlannerBriefAmendment) &&
            PlannerAmendmentBatchRecorder.Record(_kernel, goal, task, humanInputDirective.Directives,
                output, hasCompleteWorkerResult, completedRound, workerResultReference))
            return new AgentTaskRunResult(goal, task, execution);
        if (humanInputQuestion is not null)
        {
            var rawQuestion = humanInputQuestion;
            string? accompanyingBlocker = null;
            if (hasCompleteWorkerResult &&
                WorkerResultBlockers.TryFindBlocker(output, out accompanyingBlocker))
            {
                humanInputQuestion += $"{Environment.NewLine}Accompanying WORKER_RESULT blocker evidence: {accompanyingBlocker}";
            }

            var requestResult = _kernel.CreateHumanInputRegistrar().Request(
                goal,
                task.Id,
                humanInputQuestion,
                isAnswerRequired: true,
                kind: humanInputDirective.Directive!.Kind,
                questionFingerprint: humanInputDirective.Directive.QuestionFingerprint,
                blockerFingerprint: humanInputDirective.Directive.BlockerFingerprint ??
                    HumanInputRequest.BuildWorkerResultBlockerFingerprint(
                        task.Id,
                        task.RequiredRole,
                        rawQuestion,
                        accompanyingBlocker),
                completedRound: hasCompleteWorkerResult ? completedRound : null,
                workerResultLogReference: workerResultReference,
                recordDuplicateSuppression: hasCompleteWorkerResult,
                amendmentCriterionIndex: humanInputDirective.Directive.AmendmentCriterionIndex,
                amendmentProposedText: humanInputDirective.Directive.AmendmentProposedText,
                amendmentKind: humanInputDirective.Directive.AmendmentKind);
            if (hasCompleteWorkerResult &&
                requestResult.WasSuppressedByAnswer &&
                WorkerResultBlockers.TryGetBlockersStatus(output, out var blockersStatus) &&
                blockersStatus == WorkerResultBlockers.BlockersStatus.None)
            {
                _kernel.RecordHumanInputWorkerResultContradiction(
                    goal.Id,
                    task.Id,
                    requestResult.Request.Id,
                    completedRound,
                    workerResultReference);
            }
            if (hasCompleteWorkerResult || !requestResult.WasSuppressedByAnswer ||
                humanInputDirective.Directive.Kind == HumanWaitKind.PlannerBriefAmendment)
            {
                return new AgentTaskRunResult(goal, task, execution);
            }
        }

        var implementationPremiseRefuted = task.RequiredRole is AgentRole.Developer or AgentRole.Tester &&
            DispatchFailureClassifier.Classify(task, new TaskVerificationRecord(
                "api-run", string.Empty, 0, output, string.Empty, execution.CompletedAt,
                WorkerResultPresent: hasCompleteWorkerResult)).OutcomeClass == TaskOutcomeClass.Finding;
        if (hasCompleteWorkerResult &&
            PremiseInvalidClarification.CanRoute(task.RequiredRole, implementationPremiseRefuted) &&
            WorkerResultBlockers.TryFindPremiseInvalidEvidence(output, out var premiseEvidence))
        {
            var clarification = PremiseInvalidClarification.Create(task, premiseEvidence);
            _kernel.RequestHumanInputDeduplicated(
                goal.Id,
                task.Id,
                clarification.Question,
                blockerFingerprint: clarification.BlockerFingerprint,
                completedRound: completedRound,
                workerResultLogReference: workerResultReference);
            return new AgentTaskRunResult(goal, task, execution);
        }

        if (hasCompleteWorkerResult)
        {
            _kernel.ResetAnsweredHumanInputSuppressionStreaks(goal.Id, task.Id);
        }

        if (hasCompleteWorkerResult &&
            task.RequiredRole == AgentRole.Tester &&
            WorkerResultBlockers.TryGetTestsStatus(output, out var testsStatus) &&
            testsStatus == WorkerResultBlockers.TestsStatus.Inconclusive)
        {
            _kernel.RecordTaskVerification(
                goal.Id,
                task.Id,
                new TaskVerificationRecord(
                    $"api-run {resolvedModel.ProviderName}/{resolvedModel.ModelName}",
                    string.Empty,
                    0,
                    output,
                    string.Empty,
                    execution.CompletedAt,
                    WorkerResultPresent: true,
                    FullStandardOutput: output,
                    FullStandardError: string.Empty));
            return new AgentTaskRunResult(goal, task, execution);
        }

        if (hasCompleteWorkerResult &&
            WorkerResultBlockers.TryFindMalformedEvidenceBoundOutcome(output, out var outcomeDiagnostic))
        {
            _kernel.ReportWorkerTaskProgress(
                goal.Id,
                task.Id,
                WorkTaskStatus.Failed,
                $"Malformed WORKER_RESULT structured outcome: {outcomeDiagnostic}");
            return new AgentTaskRunResult(goal, task, execution);
        }

        if (HasOutputTokenLimitHit(execution))
        {
            _kernel.ReportWorkerTaskProgress(
                goal.Id,
                task.Id,
                WorkTaskStatus.Failed,
                $"{agent.Name} output may be truncated at {execution.MaxOutputTokens} token(s); retry with narrower scope or stronger model before accepting.");
            return new AgentTaskRunResult(goal, task, execution);
        }

        if (hasCompleteWorkerResult &&
            task.RequiredRole == AgentRole.Developer &&
            WorkerResultBlockers.TryGetAssignedScopeComplete(output, out var assignedScopeComplete, out _))
        {
            _kernel.RecordTaskVerification(
                goal.Id,
                task.Id,
                new TaskVerificationRecord(
                    $"api-run {resolvedModel.ProviderName}/{resolvedModel.ModelName}",
                    string.Empty,
                    0,
                    output,
                    string.Empty,
                    execution.CompletedAt,
                    WorkerResultPresent: true,
                    FullStandardOutput: output,
                    FullStandardError: string.Empty,
                    AssignedScopeComplete: assignedScopeComplete));

            if (!assignedScopeComplete)
            {
                _kernel.ReportWorkerTaskProgress(
                    goal.Id,
                    task.Id,
                    WorkTaskStatus.Failed,
                    "Developer declared the assigned implementation scope incomplete; bounded revision or clarification is required before completion.");
            }

            return new AgentTaskRunResult(goal, task, execution);
        }

        if (task.RequiredRole == AgentRole.Planner && hasCompleteWorkerResult &&
            !WorkerResultBlockers.TryFindBlocker(output, out _) &&
            humanInputDirective.Directives.Any(item => item.PlannerEvidence is not null))
        {
            var diagnostic = _kernel.ProjectAcceptedPlannerOwnership(goal, task, humanInputDirective,
                executionBriefVersion, execution.CompletedAt);
            if (diagnostic is not null)
            {
                _kernel.ReportWorkerTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, diagnostic);
                return new AgentTaskRunResult(goal, task, execution);
            }
        }
        _kernel.ReportWorkerTaskProgress(goal.Id, task.Id, WorkTaskStatus.Completed, $"{agent.Name} completed task.");

        return new AgentTaskRunResult(goal, task, execution);
    }

    public static AgentTaskRunPreview PreviewRun(Goal goal, TaskSpec task, IReadOnlyList<AgentDefinition> agents)
    {
        var agent = ResolveAgent(task, agents);
        if (!AgentExecutionPolicies.AllowsApi(agent.ExecutionPolicy))
        {
            throw new InvalidOperationException($"Agent '{agent.Name}' is configured for subscription execution only.");
        }

        var complexity = TaskComplexityEstimator.Estimate(task.Description, goal.Objective, agent.Role);
        var resolvedModel = TaskComplexityEstimator.ResolveModel(
            agent,
            complexity,
            task.Description,
            goal.Objective,
            BuildModelFitSummary(goal));
        var request = BuildRequest(
            goal,
            task,
            agent,
            resolvedModel,
            complexity,
            [new ProgressEvent(goal.Id, task.Id, ProgressKind.TaskStarted, BuildStartMessage(agent, resolvedModel), DateTimeOffset.MaxValue)],
            matchedPractices: EngineeringPracticeRegistryMatcher.Match(EngineeringPracticeDefaults.SeedEntries, goal, task));
        return new AgentTaskRunPreview(
            agent.Id,
            agent.Name,
            resolvedModel.ProviderName,
            resolvedModel.ModelName,
            complexity,
            request.Options.MaxOutputTokens,
            resolvedModel.ReasoningEffort,
            CountPromptCharacters(request),
            UsesComplexModel(agent, resolvedModel));
    }

    private static AgentDefinition ResolveAgent(TaskSpec task, IReadOnlyList<AgentDefinition> agents)
    {
        return agents.FirstOrDefault(candidate => candidate.Id == task.AssignedAgentId)
            ?? agents.FirstOrDefault(candidate => candidate.Status == AgentStatus.Available && candidate.Role == task.RequiredRole)
            ?? throw new KeyNotFoundException($"Assigned agent '{task.AssignedAgentId}' was not found.");
    }

    private static string BuildStartMessage(AgentDefinition agent, ModelProfile resolvedModel)
    {
        return $"{agent.Name} started task (model: {resolvedModel.ModelName}).";
    }

    private static ModelRequest BuildRequest(
        Goal goal,
        TaskSpec task,
        AgentDefinition agent,
        ModelProfile resolvedModel,
        TaskComplexity complexity,
        IReadOnlyList<ProgressEvent>? pendingTimelineEvents = null,
        string? workspaceDiff = null,
        IReadOnlyList<EngineeringPracticeMatch>? matchedPractices = null,
        bool preservePrimaryContext = false)
    {
        var isLocal = LocalModelPromptOptimizer.IsLocalProvider(resolvedModel);

        var baseSystemPrompt = BuildSystemPrompt(agent.Role, complexity);

        var systemPrompt = isLocal
            ? LocalModelPromptOptimizer.OptimizeSystemPrompt(baseSystemPrompt, agent.Role)
            : baseSystemPrompt;

        var timeline = string.Join(
            Environment.NewLine,
            PromptContextFormatter.SelectPromptTimelineEvents(
                    goal.Timeline
                        .Concat(pendingTimelineEvents ?? [])
                        .Where(evt => evt.TaskId == task.Id || evt.TaskId is null),
                    maxEvents: TimelineEventBudget(complexity),
                    complexity)
                .Select(evt => PromptContextFormatter.FormatTimelineEvent(evt, includeTimestamp: false, complexity)));
        var responseBudgetGuidance = PromptContextFormatter.BuildResponseBudgetGuidance(complexity);
        var responseGuidance = string.IsNullOrWhiteSpace(responseBudgetGuidance)
            ? string.Empty
            : $"Response guidance: {responseBudgetGuidance}{Environment.NewLine}";
        var modelFitGuidance = BuildModelFitGuidance(resolvedModel);
        var timelineSection = string.IsNullOrWhiteSpace(timeline)
            ? string.Empty
            : $"{Environment.NewLine}Recent timeline:{Environment.NewLine}{timeline}";

        var priorTaskEvidenceLines = PromptContextFormatter.BuildPriorTaskEvidenceLines(goal.Tasks, task.Id, complexity);
        var priorTaskEvidenceSection = priorTaskEvidenceLines.Count > 0
            ? $"{Environment.NewLine}{string.Join(Environment.NewLine, priorTaskEvidenceLines)}"
            : string.Empty;

        var workspaceDiffSection = !string.IsNullOrWhiteSpace(workspaceDiff)
            ? $"{Environment.NewLine}{PromptContextFormatter.BuildWorkspaceDiffSection(workspaceDiff)}"
            : string.Empty;
        var practiceSection = EngineeringPracticePromptRenderer.RenderPlainTextSection(agent.Role, matchedPractices ?? []);
        var practicesPromptSection = string.IsNullOrWhiteSpace(practiceSection)
            ? string.Empty
            : $"{Environment.NewLine}{practiceSection}";

        var userPrompt =
            $"Goal: {(preservePrimaryContext ? goal.Objective : PromptContextFormatter.TrimPrimaryContextBlock(goal.Objective, complexity))}{Environment.NewLine}" +
            $"Task: {(preservePrimaryContext ? task.Description : PromptContextFormatter.TrimPrimaryContextBlock(task.Description, complexity))}{Environment.NewLine}" +
            $"Task role: {task.RequiredRole}{Environment.NewLine}" +
            $"Current task status: {task.Status}{Environment.NewLine}" +
            $"Verification plan: {FormatVerificationPlan(task.VerificationPlan, complexity)}{Environment.NewLine}" +
            responseGuidance +
            modelFitGuidance +
            $"Role requirements:{Environment.NewLine}{SdlcRolePromptRequirements.BuildPlainText(agent.Role, complexity, SdlcRolePromptRequirements.HasHighRiskOrComplexIntakeRiskLabel(goal))}" +
            practicesPromptSection +
            priorTaskEvidenceSection +
            workspaceDiffSection +
            timelineSection;

        if (isLocal)
        {
            userPrompt = LocalModelPromptOptimizer.AppendThinkingGuidance(userPrompt, agent.Role);
        }

        return new ModelRequest(
            systemPrompt,
            [new ModelMessage("user", userPrompt)],
            new ModelOptions(
                Temperature: 0.2,
                MaxOutputTokens: ResolveMaxOutputTokens(resolvedModel, complexity),
                ReasoningEffort: resolvedModel.ReasoningEffort,
                ModelName: resolvedModel.ModelName));
    }

    private static int ResolveMaxOutputTokens(ModelProfile resolvedModel, TaskComplexity complexity)
    {
        if (resolvedModel.MaxOutputTokens is { } maxOutputTokens)
        {
            return maxOutputTokens;
        }

        if (LocalModelPromptOptimizer.IsLocalProvider(resolvedModel))
        {
            return complexity == TaskComplexity.Complex
                ? OutputTokenPolicy.ComplexLocalMaxOutputTokens
                : OutputTokenPolicy.RoutineLocalMaxOutputTokens;
        }

        return complexity == TaskComplexity.Complex
            ? OutputTokenPolicy.ComplexPaidMaxOutputTokens
            : OutputTokenPolicy.RoutinePaidMaxOutputTokens;
    }

    private static List<ModelFitSummary> BuildModelFitSummary(Goal goal)
    {
        return ModelFitEvidence.BuildSummary(goal.Tasks.SelectMany(ModelFitEvidence.FindNotes));
    }

    private static bool UsesComplexModel(AgentDefinition agent, ModelProfile resolvedModel)
    {
        return agent.ComplexModel is not null &&
            SameModel(agent.ComplexModel, resolvedModel);
    }

    private static bool SameModel(ModelProfile left, ModelProfile right)
    {
        return left.ProviderName.Equals(right.ProviderName, StringComparison.OrdinalIgnoreCase) &&
            left.ModelName.Equals(right.ModelName, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildModelFitGuidance(ModelProfile resolvedModel)
    {
        return $"Model fit reporting: Include a final line exactly like `{ModelFitEvidence.BuildNoteTemplate($"{resolvedModel.ProviderName}/{resolvedModel.ModelName}")}`.{Environment.NewLine}";
    }

    private static string BuildSystemPrompt(AgentRole role, TaskComplexity complexity)
    {
        if (complexity == TaskComplexity.Simple)
        {
            return $"You are the {role} agent. Complete the assigned task. " +
                "Report only changed files, verification evidence, blockers, or HUMAN_INPUT: <question>; " +
                "ground claims in files or command output.";
        }

        return $"You are the {role} agent in a software-development orchestrator. " +
            "Complete the assigned SDLC task, state concrete results, verification evidence, blockers, and any human input needed. " +
            "If you cannot proceed without operator input, include a line that starts with HUMAN_INPUT: followed by the exact question. " +
            "Avoid generic status summaries; ground conclusions in files, command output, or cited source material.";
    }

    private static string FormatVerificationPlan(string? verificationPlan, TaskComplexity complexity)
    {
        return string.IsNullOrWhiteSpace(verificationPlan)
            ? "none"
            : PromptContextFormatter.TrimVerificationPlanBlock(verificationPlan, complexity);
    }

    private static int TimelineEventBudget(TaskComplexity complexity)
    {
        return complexity == TaskComplexity.Complex ? 12 : 6;
    }

    private static int CountPromptCharacters(ModelRequest request)
    {
        return request.SystemPrompt.Length + request.Messages.Sum(message => message.Content.Length);
    }

    private static string TrimForTimeline(string value)
    {
        const int maxLength = 240;
        return value.Length <= maxLength ? value : value[..maxLength] + "...";
    }

    private static bool HasOutputTokenLimitHit(TaskExecutionRecord execution)
    {
        return OutputTokenLimit.IsHit(execution);
    }
}
