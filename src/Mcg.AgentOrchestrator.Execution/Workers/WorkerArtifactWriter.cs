using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed partial class WorkerArtifactWriter
{
    private const int PriorVerificationMaxChars = 40000;
    private const int CurrentEvidenceMaxChars = 20000;
    private const int DigestTextMaxChars = 700;
    private const int DigestEvidenceMaxChars = 500;
    private const int SummaryFieldMaxChars = 350;

    private readonly WorkerSourceSurvey _sourceSurvey = new();
    private readonly WorkerGitContext _gitContext = new();
    private readonly WorkerSkillSelector _skillSelector;
    private readonly WorkerTargetHome _targetHome;

    internal WorkerArtifactWriter(string? orchestratorSkillDirectory = null, WorkerTargetHome? targetHome = null)
    {
        _targetHome = targetHome ?? WorkerTargetHome.Home;
        _skillSelector = new WorkerSkillSelector(new WorkerSkillResolver(orchestratorSkillDirectory, _targetHome), _targetHome);
    }
    private readonly WorkerResultContractParser _resultContractParser = new();
    private static readonly JsonSerializerOptions RegistryJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    internal string Write(
        Goal goal,
        TaskSpec task,
        string workingDirectory,
        IReadOnlyList<string>? preflightFindings = null,
        string? citedPriorEvidence = null,
        string? providerName = null,
        string? modelName = null,
        string? orchestratorStoreRoot = null,
        IReadOnlyList<string>? answeredEvidenceTexts = null,
        IClock? clock = null,
        string? linkedBacklogRecord = null,
        string? integrationBranch = null,
        ReviewerChangedFileScope? reviewerScope = null,
        bool reviewerScopePrepared = false,
        WorkerTargetRepositoryFacts? repositoryFacts = null)
    {
        var preserveCompleteArtifacts = WorkerContextHelpers.UsesTypedContextPackage(
            task.RequiredRole,
            providerName,
            modelName);
        var scratchRoot = Path.Combine(workingDirectory, ".orchestrator-context");
        var contextDirectory = Path.Combine(scratchRoot, goal.Id.Value);
        Directory.CreateDirectory(contextDirectory);
        // This enrichment is best effort; cleanup also covers prior tasks in a reused directory.
        foreach (var priorTask in goal.Tasks)
        {
            DeleteLinkedBacklogFile(Path.Combine(contextDirectory, "packages", priorTask.Id.Value, LinkedBacklogRecordEvidence.FileName));
            DeleteLinkedBacklogFile(Path.Combine(contextDirectory, "authoritative", priorTask.Id.Value, "typed", "context", LinkedBacklogRecordEvidence.FileName));
        }
        var linkedBacklogPath = Path.Combine(contextDirectory, LinkedBacklogRecordEvidence.FileName);
        DeleteLinkedBacklogFile(linkedBacklogPath);
        try
        {
            if (task.RequiredRole == AgentRole.Planner && linkedBacklogRecord is not null)
                WriteOptionalArtifact(linkedBacklogPath, linkedBacklogRecord);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            DeleteLinkedBacklogFile(linkedBacklogPath);
        }
        WorkerStandingRules.WriteContextArtifact(task.RequiredRole, contextDirectory, ProjectStackResolver.GuidanceStack(
            ProjectStackResolver.Resolve(workingDirectory, _targetHome.ProjectHomeDirectory), _targetHome.IsOrchestratorHome));

        // Self-ignore the scratch tree so it never dirties repositories whose root
        // .gitignore lacks the tracked orchestrator rule.
        // A ".gitignore" containing "*" ignores every file in the directory
        // (including itself), so "git status" stays clean before acceptance.
        var scratchIgnore = Path.Combine(scratchRoot, ".gitignore");
        if (!File.Exists(scratchIgnore))
        {
            File.WriteAllText(scratchIgnore, "*" + Environment.NewLine);
        }

        WriteText(Path.Combine(contextDirectory, WorkerContextFileNames.Objective), BuildObjective(goal));
        WriteOptionalArtifact(Path.Combine(contextDirectory, CriteriaSelfCheckPromptContext.FileName),
            CriteriaSelfCheckPromptContext.BuildArtifact(task.RequiredRole));
        WriteText(
            Path.Combine(contextDirectory, WorkerContextFileNames.CurrentTask),
            BuildCurrentTaskForStack(task, workingDirectory, ProjectStackResolver.GuidanceStack(
                ProjectStackResolver.Resolve(workingDirectory, _targetHome.ProjectHomeDirectory), _targetHome.IsOrchestratorHome), preserveCompleteArtifacts,
                task.RequiredRole == AgentRole.Tester ? WorkerResultSubmission.PathFor(workingDirectory, goal.Id) : null,
                _targetHome) +
            (task.RequiredRole is AgentRole.Tester or AgentRole.Reviewer &&
                preflightFindings?.Any(line => line.StartsWith("GATE_TEST_SELECTOR_DIAGNOSTIC", StringComparison.Ordinal)) == true
                ? Environment.NewLine + $"Selector naming diagnostic: read {WorkerContextFileNames.SubscriptionPreflight} in this context. " +
                    "Findings are advisory; use existing findings/evidence-request and audited obligation-rebind routes."
                : string.Empty));
        var durablePlannerPlans = ResolveDurablePlannerPlans(goal.Tasks, task.Id);
        var durableResearch = ResolveLatestDurableResearch(goal.Tasks, task.Id);
        var durablePlan = durablePlannerPlans.Values.LastOrDefault(resolution => resolution.Succeeded);
        var plannerUsesDurableResearch = task.RequiredRole == AgentRole.Planner && durableResearch.Succeeded;
        WriteOptionalArtifact(
            Path.Combine(contextDirectory, WorkerContextFileNames.ResearchNotes),
            durableResearch.Succeeded ? durableResearch.Research : null);
        WriteOptionalArtifact(
            Path.Combine(contextDirectory, WorkerContextFileNames.PlannerPlan),
            durablePlan?.Succeeded == true ? durablePlan.Plan : null);
        WriteText(
            Path.Combine(contextDirectory, WorkerContextFileNames.PriorTaskSummaries),
            BuildPriorTaskSummaries(goal.Tasks, task.Id, durablePlannerPlans));
        WriteText(
            Path.Combine(contextDirectory, WorkerContextFileNames.PriorTaskEvidence),
            BuildPriorTaskEvidence(
                goal.Tasks,
                task.Id,
                durablePlannerPlans,
                preserveCompleteArtifacts));
        WriteOptionalArtifact(
            Path.Combine(contextDirectory, WorkerContextFileNames.PriorGoalEvidence),
            citedPriorEvidence);
        ReviewerChangedFileScopeException? reviewerScopeError = null;
        IReadOnlyList<string> changedFiles;
        if (task.RequiredRole == AgentRole.Reviewer)
        {
            if (reviewerScopePrepared)
            {
                changedFiles = reviewerScope?.ChangedFiles ?? [];
                if (reviewerScope is null)
                    reviewerScopeError = new ReviewerChangedFileScopeException(WorkerGitContext.ReviewerScopeUnavailableErrorCode,
                        "The Reviewer dispatch has no captured candidate scope.");
            }
            else
            {
                try
                {
                    changedFiles = _gitContext.ReadReviewerChangedFileScope(
                        workingDirectory, TrunkBranchName.Resolve(integrationBranch)).ChangedFiles;
                }
                catch (ReviewerChangedFileScopeException exception)
                {
                    changedFiles = [];
                    reviewerScopeError = exception;
                }
            }
        }
        else
        {
            changedFiles = repositoryFacts?.ChangedFiles ?? _gitContext.ReadChangedFilesForTestImpact(workingDirectory);
        }
        var testImpactPlan = WorkerTestImpactPlanSelection.For(changedFiles, workingDirectory, _targetHome);
        if (task.RequiredRole == AgentRole.Reviewer && (reviewerScopeError is not null || !testImpactPlan.RequiresBuild))
            testImpactPlan = testImpactPlan with
            {
                Summary = reviewerScopeError is not null
                    ? "Committed branch diff and its test-impact assessment are unavailable."
                    : "No test command selected for the listed files; build evidence is reported separately.",
                Checks = []
            };
        var repositoryDiffs = WorkerRepositoryDiffArtifacts.Write(
            goal, contextDirectory, _gitContext, PriorVerificationMaxChars, preserveCompleteArtifacts);
        WriteText(
            Path.Combine(contextDirectory, WorkerContextFileNames.DeterministicVerification),
            BuildDeterministicVerification(goal, task, workingDirectory, changedFiles, testImpactPlan, reviewerScopeError, reviewerScope));
        WriteText(
            Path.Combine(contextDirectory, WorkerContextFileNames.WorkflowBrokers),
            BuildWorkflowBrokers(
                goal,
                task,
                workingDirectory,
                plannerUsesDurableResearch,
                changedFiles,
                testImpactPlan,
                repositoryDiffs));
        WriteText(Path.Combine(contextDirectory, WorkerContextFileNames.ContextBudget), BuildContextBudget(goal, task, workingDirectory, plannerUsesDurableResearch, repositoryDiffs));
        var selectedSkills = _skillSelector.SelectSkillRequirements(goal, task, workingDirectory);
        WriteText(Path.Combine(contextDirectory, WorkerContextFileNames.SelectedSkills), _skillSelector.BuildSelectedSkills(goal, task, workingDirectory, contextDirectory));
        var sourceSurveyPath = Path.Combine(contextDirectory, WorkerContextFileNames.SourceSurvey);
        if (plannerUsesDurableResearch)
        {
            File.Delete(sourceSurveyPath);
        }
        else
        {
            WriteText(sourceSurveyPath, _sourceSurvey.BuildSourceSurvey(goal, task, workingDirectory));
        }
        WriteText(
            Path.Combine(contextDirectory, WorkerContextFileNames.DiffSummary),
            _gitContext.BuildDiffSummary(workingDirectory, preserveCompleteArtifacts, repositoryFacts?.DiffSummary));
        if (preflightFindings is { Count: > 0 })
        {
            WriteText(Path.Combine(contextDirectory, WorkerContextFileNames.SubscriptionPreflight), BuildPreflight(preflightFindings));
        }

        WriteText(
            Path.Combine(contextDirectory, WorkerContextFileNames.Digest),
            BuildDigest(
                goal,
                task,
                workingDirectory,
                preflightFindings,
                plannerUsesDurableResearch,
                !string.IsNullOrEmpty(citedPriorEvidence),
                preserveCompleteArtifacts,
                repositoryDiffs));

        var guidanceFiles = CopyGuidanceFiles(workingDirectory, contextDirectory, preserveCompleteArtifacts, selectedSkills, task.RequiredRole);
        var storeSources = new[] { goal.AuthoritativeBrief.Text }
            .Concat(durablePlannerPlans.Values.Where(plan => plan.Succeeded).Select(plan => plan.Plan!))
            .Concat(answeredEvidenceTexts ?? []);
        var storeReferences = WriteStoreReferences(contextDirectory, storeSources, orchestratorStoreRoot, clock ?? new SystemClock());
        WriteText(
            Path.Combine(contextDirectory, WorkerContextFileNames.Manifest),
            BuildManifest(goal, task, workingDirectory, guidanceFiles, preflightFindings, contextDirectory, plannerUsesDurableResearch, storeReferences, repositoryDiffs));
        WriteText(Path.Combine(contextDirectory, WorkerContextFileNames.ContextPackage), BuildContextPackage(goal, task, contextDirectory, storeReferences));
        WriteArtifactRegistry(contextDirectory, goal, task, workingDirectory, guidanceFiles, preflightFindings, storeReferences, repositoryDiffs);
        SnapshotCurrentPackage(contextDirectory, task.Id, guidanceFiles);
        RolePackageRetention.Retain(orchestratorStoreRoot, goal.Id, task.Id, Path.Combine(contextDirectory, "packages", task.Id.Value), clock ?? new SystemClock());

        WriteAcceptanceCriteriaIfNonEmpty(goal.Objective, workingDirectory);

        return contextDirectory;
    }

    private static string BuildObjective(Goal goal)
    {
        var lines = new List<string>
        {
            "# Goal Objective",
            string.Empty,
            goal.Objective,
            string.Empty,
            $"Goal id: {goal.Id.Value}",
            $"Goal status: {goal.Status}"
        };
        return string.Join(Environment.NewLine, lines);
    }

    private static string BuildPreflight(IReadOnlyList<string> findings)
    {
        var lines = new List<string>
        {
            "# Subscription Preflight",
            string.Empty
        };
        lines.AddRange(findings.Select(finding => $"- {finding}"));
        return string.Join(Environment.NewLine, lines);
    }

    internal static string BuildDigest(
        Goal goal,
        TaskSpec task,
        string workingDirectory,
        IReadOnlyList<string>? preflightFindings,
        bool plannerUsesDurableResearch,
        bool hasCitedPriorEvidence,
        bool preserveCompleteArtifacts,
        IReadOnlyList<string> repositoryDiffs)
    {
        var priorTasks = goal.Tasks
            .TakeWhile(t => t.Id != task.Id)
            .Where(t => t.Status == WorkTaskStatus.Completed)
            .ToList();
        var openRisks = BuildOpenRiskLines(goal, task);
        var lines = new List<string>
        {
            "# Worker Context Digest",
            string.Empty,
            $"Goal id: {goal.Id.Value}",
            $"Current task id: {task.Id.Value}",
            $"Role: {task.RequiredRole}",
            $"Working directory: {workingDirectory}",
            string.Empty,
            "## Objective",
            TrimDigestText(goal.Objective, preserveCompleteArtifacts),
            string.Empty,
            "## Current Task",
            TrimDigestText(task.Description, preserveCompleteArtifacts),
            string.Empty,
            "## Role Focus",
            BuildRoleFocus(task.RequiredRole)
        };

        lines.Add(string.Empty);
        lines.Add("## Role Artifact Priorities");
        lines.AddRange(BuildRoleArtifactPriorities(task.RequiredRole, plannerUsesDurableResearch, ScoutRoundPolicy.IsScoutPlanner(goal, task)));

        if (!string.IsNullOrWhiteSpace(task.VerificationPlan))
        {
            lines.Add(string.Empty);
            lines.Add("## Verification Plan");
            lines.Add(TrimDigestText(task.VerificationPlan, preserveCompleteArtifacts));
        }

        lines.Add(string.Empty);
        lines.Add("## Prior Completed Outcomes");
        if (priorTasks.Count == 0)
        {
            lines.Add("- None.");
        }
        else
        {
            foreach (var priorTask in priorTasks.TakeLast(5))
            {
                lines.Add($"- {priorTask.RequiredRole}: {TrimDigestTitle(priorTask.Description)}");
                if (priorTask.LastVerification is null)
                {
                    lines.Add("  Verification: no verification record.");
                    continue;
                }

                lines.Add($"  Verification: exit {priorTask.LastVerification.ExitCode} from `{priorTask.LastVerification.Command}`.");
                if (!string.IsNullOrWhiteSpace(priorTask.LastVerification.ModelFitNote))
                {
                    lines.Add($"  Model fit: {priorTask.LastVerification.ModelFitNote}");
                }

                var evidence = TrimDigestEvidence(priorTask.LastVerification.StandardOutput, preserveCompleteArtifacts);
                if (!string.IsNullOrWhiteSpace(evidence))
                {
                    lines.Add($"  Outcome: {evidence}");
                }

                AddEvidencePointers(lines, priorTask.LastVerification);
            }
        }

        lines.Add(string.Empty);
        if (task.RequiredRole is AgentRole.Tester or AgentRole.Reviewer)
        {
            AddDeveloperCriteriaSelfCheck(lines, goal.Tasks);
            lines.Add(string.Empty);
        }
        lines.Add("## Evidence Pointers");
        lines.Add($"- {WorkerContextFileNames.CurrentTask}: current task brief and verification plan.");
        lines.Add($"- {WorkerContextFileNames.Objective}: full goal objective.");
        lines.Add($"- {WorkerContextFileNames.DeterministicVerification}: deterministic checklist of manifest presence, verification records, worker result contracts, and generated-path risk.");
        lines.Add($"- {WorkerContextFileNames.SelectedSkills}: deterministic local skill selection with paths, reasons, and usage notes.");
        if (!plannerUsesDurableResearch)
        {
            lines.Add($"- {WorkerContextFileNames.SourceSurvey}: compact repository source inventory and task-term matches.");
        }
        lines.Add($"- {WorkerContextFileNames.DiffSummary}: compact git status and changed-file summary for current workspace state.");
        lines.AddRange(WorkerRepositoryDiffArtifacts.IndexLines(repositoryDiffs));
        if (preflightFindings is { Count: > 0 })
        {
            lines.Add($"- {WorkerContextFileNames.SubscriptionPreflight}: deterministic profile, sandbox, worktree, retry, and capability status for this dispatch.");
        }

        lines.Add($"- {WorkerContextFileNames.PriorTaskSummaries}: compact prior task summaries; read before full evidence.");
        lines.Add($"- {WorkerContextFileNames.PriorTaskEvidence}: fuller prior verification output; read after summaries when needed.");
        if (hasCitedPriorEvidence)
        {
            lines.Add($"- {WorkerContextFileNames.PriorGoalEvidence}: bounded classifier receipts and verification summaries for prior goal/task ids cited by the brief.");
        }
        if (File.Exists(Path.Combine(workingDirectory, ".orchestrator-handoff.md")))
        {
            lines.Add("- .orchestrator-handoff.md: prior task handoff in the working directory.");
        }

        lines.Add(string.Empty);
        lines.Add("## Open Risks And Blockers");
        if (openRisks.Count == 0)
        {
            lines.Add("- None recorded.");
        }
        else
        {
            lines.AddRange(openRisks);
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static void AddDeveloperCriteriaSelfCheck(List<string> lines, IReadOnlyList<TaskSpec> tasks)
    {
        lines.Add("## Developer Criteria Self-Check");
        var developer = tasks.Where(t => t.RequiredRole == AgentRole.Developer && t.Status == WorkTaskStatus.Completed)
            .OrderByDescending(t => t.LastVerification?.CompletedAt)
            .FirstOrDefault();
        var verification = developer?.LastVerification;
        var result = DeveloperCriteriaSelfCheck.ParseWorkerOutput(
            verification?.AuthoritativeStandardOutput ?? verification?.StandardOutput);
        if (result.State == DeveloperSelfCheckFieldState.Missing)
            lines.Add("- criteria_self_check field=missing in the latest completed Developer round.");
        else if (result.State == DeveloperSelfCheckFieldState.Malformed)
            lines.Add($"- criteria_self_check field=malformed in the latest completed Developer round: {result.Reason}");
        else if (result.Entries.Count == 0)
            lines.Add("- criteria_self_check field=present with no entries.");
        else
            foreach (var entry in result.Entries)
                lines.Add($"- criterion_index={entry.CriterionIndex} status={entry.StatusText} evidence={DeveloperCriteriaSelfCheck.OneLine(entry.Evidence)}");
    }

    internal static string BuildCurrentTask(
        TaskSpec task,
        string workingDirectory,
        bool preserveCompleteArtifacts,
        string? submissionPath) =>
        // Preserve the four-argument contract used by the build-guidance reflection check.
        BuildCurrentTaskForStack(task, workingDirectory, ProjectStackResolver.GuidanceStack(
            ProjectStackResolver.Resolve(workingDirectory, null), isOrchestratorHome: true),
            preserveCompleteArtifacts, submissionPath);

    private static string BuildCurrentTaskForStack(
        TaskSpec task,
        string workingDirectory,
        ProjectStack? stack,
        bool preserveCompleteArtifacts,
        string? submissionPath,
        WorkerTargetHome? targetHome = null)
    {
        var lines = new List<string>
        {
            "# Current Task",
            string.Empty,
            $"Task id: {task.Id.Value}",
            $"Role: {task.RequiredRole}",
            $"Status: {task.Status}",
            $"Working directory: {workingDirectory}",
            string.Empty,
            "## Description",
            task.Description
        };

        if (task.RequiredRole is AgentRole.Developer or AgentRole.Tester)
            lines.InsertRange(6, WorkerStackVerificationGuidance.CurrentTaskSection(stack, targetHome?.UsesSelectedBuildTargets ?? false));

        if (!string.IsNullOrWhiteSpace(task.VerificationPlan))
        {
            lines.Add(string.Empty);
            lines.Add("## Verification Plan");
            lines.Add(task.VerificationPlan);
        }

        if (task.CriterionRetryFeedback.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("## Unmet acceptance criteria from the prior attempt - fix these:");
            foreach (var feedback in task.CriterionRetryFeedback)
            {
                lines.Add($"- {feedback}");
            }
        }

        if (task.LastExecution is not null)
        {
            lines.Add(string.Empty);
            lines.Add("## Last Model Output");
            lines.Add(task.LastExecution.AuthoritativeOutput is { } authoritativeOutput
                ? WorkerContextHelpers.TrimArtifactBlock(authoritativeOutput, CurrentEvidenceMaxChars, preserveCompleteArtifacts)
                : "Complete model output is unavailable; the bounded preview is not authoritative context.");
        }

        if (task.LastDispatch is not null)
        {
            lines.Add(string.Empty);
            lines.Add("## Last Dispatch");
            lines.Add($"Worker: {task.LastDispatch.WorkerName}");
            lines.Add($"Command: {task.LastDispatch.Command}");
            lines.Add($"Working directory: {task.LastDispatch.WorkingDirectory}");
        }

        if (task.LastVerification is not null)
        {
            lines.Add(string.Empty);
            lines.Add("## Last Verification");
            lines.Add($"Command: {task.LastVerification.Command}");
            lines.Add($"Working directory: {task.LastVerification.WorkingDirectory}");
            lines.Add($"Exit code: {task.LastVerification.ExitCode}");
            lines.Add($"Verification history count: {task.VerificationHistory.Count}");
            if (!string.IsNullOrWhiteSpace(task.LastVerification.ModelFitNote))
            {
                lines.Add($"Model fit: {task.LastVerification.ModelFitNote}");
            }

            lines.Add(string.Empty);
            lines.Add("### Stdout");
            lines.Add(WorkerVerificationEvidence.ProjectStandardOutputForContext(
                task,
                task.LastVerification,
                new LogicalArtifactIdentity("task/last-verification/stdout")));
            if (!string.IsNullOrWhiteSpace(task.LastVerification.AuthoritativeStandardError))
            {
                lines.Add(string.Empty);
                lines.Add("### Stderr");
                lines.Add(WorkerContextHelpers.TrimArtifactBlock(
                    task.LastVerification.AuthoritativeStandardError,
                    CurrentEvidenceMaxChars,
                    preserveCompleteArtifacts));
            }
        }

        lines.Add(string.Empty);
        lines.Add("## Worker Result Contract");
        lines.Add("End final output with:");
        var directiveStack = task.RequiredRole == AgentRole.Planner
            ? ProjectStackResolver.GuidanceStackFor(workingDirectory, targetHome) : stack;
        lines.AddRange(AgentOutputDirectives.WorkerResultTemplateLinesForRole(task.RequiredRole, stack: directiveStack,
            testCheckCommands: task.RequiredRole == AgentRole.Planner
                ? ProjectStackResolver.TestCheckCommandsFor(workingDirectory, targetHome, directiveStack) : null));
        if (task.RequiredRole == AgentRole.Tester && submissionPath is not null)
            lines.Add($"Write the result fields as one JSON object to a file inside the context folder and submit it with `{WorkerResultSubmission.FormatCommand(WorkerResultSubmission.ResolveScriptPath(), workingDirectory, task.Id, submissionPath)}`; fix every `REJECTED:` line and submit again until it prints `ACCEPTED`; the accepted submission is the result; still end the output with the WORKER_RESULT block.");

        return string.Join(Environment.NewLine, lines);
    }

    private string BuildDeterministicVerification(
        Goal goal,
        TaskSpec task,
        string workingDirectory,
        IReadOnlyList<string> changedFiles,
        RepositoryTestImpactPlan testImpactPlan,
        ReviewerChangedFileScopeException? reviewerScopeError,
        ReviewerChangedFileScope? reviewerScope)
    {
        var priorTasks = goal.Tasks.TakeWhile(t => t.Id != task.Id).ToList();
        var completedPriorTasks = priorTasks.Where(t => t.Status == WorkTaskStatus.Completed).ToList();
        var lines = new List<string>
        {
            "# Deterministic Verification Checklist",
            string.Empty,
            $"Working directory: {workingDirectory}",
            $"Acceptance manifest: {WorkerAcceptanceManifestLine.Render(workingDirectory, WorkerManifestTestProjectReader.ResolvePath(workingDirectory, _targetHome))}",
            $"Current verification plan: {(string.IsNullOrWhiteSpace(task.VerificationPlan) ? "missing" : "present")}",
            $"Prior tasks inspected: {priorTasks.Count}",
            $"Prior completed tasks: {completedPriorTasks.Count}",
            string.Empty,
            "## Findings"
        };

        if (task.RequiredRole is AgentRole.Developer or AgentRole.Tester)
            lines.AddRange(WorkerStackVerificationGuidance.DeterministicVerificationSection(
                ProjectStackResolver.Resolve(workingDirectory, _targetHome.ProjectHomeDirectory), goal.Id, _targetHome.UsesSelectedBuildTargets));

        if (task.RequiredRole == AgentRole.Reviewer)
        {
            lines.Add(string.Empty);
            lines.Add("## Reviewed Branch Diff");
            if (reviewerScopeError is not null)
            {
                lines.Add($"Committed branch diff unavailable: {reviewerScopeError.ErrorCode}: {reviewerScopeError.Message}");
                lines.Add("Test-impact assessment unavailable; the working-tree list is not the reviewed branch scope.");
            }
            else
            {
                if (reviewerScope is not null)
                    lines.Add($"Scope checks: git diff {reviewerScope.ThreeDotRange}");
                lines.Add($"Committed branch-diff files: {changedFiles.Count}");
                foreach (var file in changedFiles.Take(120))
                {
                    var path = ReviewerChangedFileScopeBriefSection.DisplayPath(file);
                    // Markdown code spans close on backticks and strip a space from both ends.
                    if (path.Contains('`') || (path.StartsWith(' ') && path.EndsWith(' ')))
                        path = JsonSerializer.Serialize(file);
                    lines.Add($"- `{path}`");
                }
                if (changedFiles.Count > 120)
                    lines.Add($"- {changedFiles.Count - 120} additional files omitted from this display; all files inform test impact.");
            }
        }

        var verificationPolicy = VerificationPolicyCompiler.Compile(
            task.RequiredRole,
            goal.Objective,
            task.Description,
            task.VerificationPlan,
            changedFiles,
            testImpactPlan);
        lines.Add(string.Empty);
        lines.Add("## Test Impact Plan");
        lines.Add(testImpactPlan.Summary);
        foreach (var check in testImpactPlan.Checks)
        {
            lines.Add($"- {check.Name}: `{check.CommandLine}`");
            lines.Add($"  Reason: {check.Reason}");
        }

        lines.Add(string.Empty);
        lines.Add("## Required Verification Policy");
        lines.Add(task.RequiredRole == AgentRole.Reviewer && !verificationPolicy.RequiresTests
            ? testImpactPlan.Summary : verificationPolicy.Summary);
        lines.Add($"Requires tests: {(reviewerScopeError is not null ? "unknown" : verificationPolicy.RequiresTests ? "yes" : "no")}");
        lines.Add($"Requires human review: {(verificationPolicy.RequiresHumanReview ? "yes" : "no")}");
        foreach (var check in verificationPolicy.Checks)
        {
            lines.Add($"- {(check.Required ? "required" : "optional")}: {check.Name} [{check.Kind}] `{check.CommandLine}`");
            lines.Add($"  Reason: {check.Reason}");
        }

        if (string.IsNullOrWhiteSpace(task.VerificationPlan))
        {
            lines.Add("- fail: current task has no verification plan.");
        }

        if (priorTasks.Count == 0)
        {
            lines.Add("- ok: no prior tasks to verify.");
        }

        foreach (var priorTask in priorTasks)
        {
            if (priorTask.Status != WorkTaskStatus.Completed)
            {
                lines.Add($"- fail: prior {priorTask.RequiredRole} task {priorTask.Id.Value} is {priorTask.Status}.");
                continue;
            }

            if (priorTask.LastVerification is null)
            {
                lines.Add($"- fail: prior {priorTask.RequiredRole} task {priorTask.Id.Value} completed without verification record.");
                continue;
            }

            var verification = priorTask.LastVerification;
            lines.Add(verification.Succeeded
                ? $"- ok: prior {priorTask.RequiredRole} verification passed: `{verification.Command}`."
                : $"- fail: prior {priorTask.RequiredRole} verification failed with exit {verification.ExitCode}: `{verification.Command}`.");

            if (SummarizeModelFit(verification).Equals("Not reported.", StringComparison.Ordinal))
            {
                lines.Add($"- warn: prior {priorTask.RequiredRole} task {priorTask.Id.Value} has no model-fit evidence.");
            }

            if (priorTask.RequiredRole is AgentRole.Developer or AgentRole.Tester)
            {
                _resultContractParser.AddWorkerResultContractFindings(lines, priorTask, verification);
            }
        }

        if (task.LastVerification is { } currentVerification)
        {
            lines.Add(currentVerification.Succeeded
                ? $"- ok: current task latest verification passed: `{currentVerification.Command}`."
                : $"- fail: current task latest verification failed with exit {currentVerification.ExitCode}: `{currentVerification.Command}`.");
        }

        lines.AddRange(ReviewerCompletionBuildEvidenceSection.Build(goal, task, workingDirectory));
        return string.Join(Environment.NewLine, lines);
    }

    private string BuildWorkflowBrokers(
        Goal goal,
        TaskSpec task,
        string workingDirectory,
        bool plannerUsesDurableResearch,
        IReadOnlyList<string> changedFiles,
        RepositoryTestImpactPlan testImpactPlan,
        IReadOnlyList<string> repositoryDiffs)
    {
        var verificationPolicy = VerificationPolicyCompiler.Compile(
            task.RequiredRole,
            goal.Objective,
            task.Description,
            task.VerificationPlan,
            changedFiles,
            testImpactPlan);
        var testImpactCommands = testImpactPlan.Checks
            .Where(check => check.Command.Count > 0)
            .Select(check => check.CommandLine)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var goalPrefix = goal.Id.Value.Length <= 8 ? goal.Id.Value : goal.Id.Value[..8];
        var attemptName = $"{task.RequiredRole.ToString().ToLowerInvariant()}-{task.Id.Value[..8]}";
        var toolchain = ProjectStackResolver.Resolve(workingDirectory, _targetHome.ProjectHomeDirectory);
        var brokerNote = TargetToolchainDetector.GetBrokerBuildTestNote(toolchain);
        var brokerCommandHint = TargetToolchainDetector.GetBrokerCommandHint(toolchain, goalPrefix, attemptName);
        var planningRole = task.RequiredRole is AgentRole.Planner or AgentRole.Researcher;
        var developerBuildOnly = toolchain == Toolchain.Dotnet && task.RequiredRole == AgentRole.Developer &&
            !BuildRoleVisibility(WorkerContextFileNames.DeterministicVerification).Contains(task.RequiredRole.ToString(), StringComparer.Ordinal);
        var lines = new List<string>
        {
            "# Workflow Brokers",
            string.Empty,
            "Use deterministic broker artifacts before rediscovering common workflow steps in the prompt. If a broker artifact is missing, stale, or reports a failure, report that as a blocker in WORKER_RESULT instead of guessing.",
            string.Empty,
            "## Available Broker Actions",
        };
        if (planningRole)
            lines.AddRange(PlanningBrokerGuidance.BuildAndPolicyLines(toolchain, testImpactPlan, verificationPolicy, plannerUsesDurableResearch));
        else if (developerBuildOnly)
            lines.AddRange(WorkerStackVerificationGuidance.DeveloperBuildOnlyBrokerLines(_targetHome.UsesSelectedBuildTargets));
        else if (toolchain == Toolchain.Go && task.RequiredRole == AgentRole.Developer)
            lines.AddRange(WorkerStackVerificationGuidance.GoDeveloperBuildAndPolicyBrokerLines(testImpactPlan, verificationPolicy));
        else if (toolchain == Toolchain.Node && task.RequiredRole == AgentRole.Developer)
            lines.AddRange(WorkerStackVerificationGuidance.NodeDeveloperBuildAndPolicyBrokerLines(testImpactPlan, verificationPolicy));
        else if (toolchain == Toolchain.Python && task.RequiredRole == AgentRole.Developer)
            lines.AddRange(WorkerStackVerificationGuidance.PythonDeveloperBuildAndPolicyBrokerLines(testImpactPlan, verificationPolicy));
        else if (toolchain == Toolchain.Unknown && task.RequiredRole == AgentRole.Developer)
            lines.AddRange(WorkerStackVerificationGuidance.UnknownDeveloperBuildAndPolicyBrokerLines(testImpactPlan, verificationPolicy));
        else
        {
            lines.AddRange([
                "- build-test-selection",
                $"  Artifact: {WorkerContextFileNames.DeterministicVerification}",
                $"  Use for: choosing focused tests, identifying required checks, and {brokerNote}.",
                $"  Suggested command shape: `{brokerCommandHint}`",
                $"  Current recommendation: {testImpactPlan.Summary}",
                $"  Current commands: {(testImpactCommands.Length == 0 ? "(none)" : string.Join(" ; ", testImpactCommands))}",
                "  Failure handling: failing required checks are actionable verification failures; include the command and exit evidence.",
                "- static-policy-checks",
                $"  Artifact: {WorkerContextFileNames.DeterministicVerification}",
                "  Use for: required verification policy, generated-path risk, worker-result contract checks, and manifest presence.",
                $"  Current policy: {verificationPolicy.Summary}",
                "  Failure handling: required policy failures block acceptance until fixed or explicitly explained.",
            ]);
        }
        if (planningRole)
            lines.AddRange(PlanningBrokerGuidance.DiffSummaryLines(plannerUsesDurableResearch));
        else
        {
            lines.AddRange([
                "- diff-summary",
                $"  Artifact: {WorkerContextFileNames.DiffSummary}",
                "  Use for: existing workspace changes, changed files, diff stat, and generated-output noise checks.",
                "  Failure handling: unexpected dirty files are blockers unless they are part of the assigned task.",
            ]);
        }
        lines.AddRange(WorkerRepositoryDiffArtifacts.BrokerLines(repositoryDiffs));
        if (planningRole)
            lines.AddRange(PlanningBrokerGuidance.AcceptanceEvidenceLines());
        else if (toolchain == Toolchain.Go && task.RequiredRole == AgentRole.Developer)
            lines.AddRange(WorkerStackVerificationGuidance.GoDeveloperAcceptanceEvidenceBrokerLines());
        else if (toolchain == Toolchain.Node && task.RequiredRole == AgentRole.Developer)
            lines.AddRange(WorkerStackVerificationGuidance.NodeDeveloperAcceptanceEvidenceBrokerLines());
        else if (toolchain is Toolchain.Python or Toolchain.Unknown && task.RequiredRole == AgentRole.Developer)
            lines.AddRange(WorkerStackVerificationGuidance.NativeDeveloperAcceptanceEvidenceBrokerLines());
        else if (!developerBuildOnly)
        {
            lines.AddRange([
                "- acceptance-evidence",
                $"  Artifact: {WorkerContextFileNames.DeterministicVerification} plus {WorkerContextFileNames.CurrentTask}",
                "  Use for: acceptance manifest status, verification history, model-fit evidence, and WORKER_RESULT completeness.",
                "  Failure handling: missing acceptance evidence should become an explicit blocker or a verify command, not a silent pass.",
            ]);
        }
        if (_targetHome.IsOrchestratorHome)
        {
            if (planningRole)
                lines.AddRange(PlanningBrokerGuidance.BacklogEvidenceLines());
            else
            {
                lines.AddRange([
                    "- backlog-log-evidence",
                    "  Command: `dogfood-log list --limit <n>` / `dogfood-log add <goal-prefix>`",
                    "  Store: `.orchestrator/dogfood-log.db` is the durable dogfood evidence source; DOGFOOD_LOG.md is only an operator pointer when present.",
                    "  Use for: closing backlog items, filing follow-ups, and recording Model fit at goal boundaries.",
                    "  Failure handling: missing backlog/log evidence should be resolved with the SQLite-backed command surface, not file edits.",
                ]);
            }
        }
        lines.AddRange([
            string.Empty,
            "## Broker Output Contract",
            "- Prefer broker artifact paths in your evidence over repeating full artifact contents.",
            "- Include broker failures in WORKER_RESULT blockers.",
            planningRole
                ? "- Report supplied receipts and pending evidence requests in WORKER_RESULT; planning recommendations do not establish executed results."
                : "- Include broker commands and required checks in WORKER_RESULT commands/tests."
        ]);
        if (!plannerUsesDurableResearch)
        {
            lines.InsertRange(
                lines.IndexOf("- diff-summary"),
                [
                    "- source-survey",
                    $"  Artifact: {WorkerContextFileNames.SourceSurvey}",
                    "  Use for: bounded source discovery, likely tests, public symbols, call-site hints, and ownership hints.",
                    $"  Failure handling: if {WorkerContextFileNames.SourceSurvey} is missing or stale, run a narrow `rg --files` scoped to the task path before editing."
                ]);
        }

        return string.Join(Environment.NewLine, lines);
    }

    private string BuildContextBudget(
        Goal goal,
        TaskSpec task,
        string workingDirectory,
        bool plannerUsesDurableResearch,
        IReadOnlyList<string> repositoryDiffs)
    {
        var selected = _skillSelector.SelectSkillRequirements(goal, task, workingDirectory);
        var completedPriorTasks = goal.Tasks.TakeWhile(candidate => candidate.Id != task.Id)
            .Count(candidate => candidate.Status == WorkTaskStatus.Completed);
        var lines = new List<string>
        {
            "# Context Budget Policy",
            string.Empty,
            $"Goal id: {goal.Id.Value}",
            $"Task id: {task.Id.Value}",
            $"Role: {task.RequiredRole}",
            $"Working directory: {workingDirectory}",
            string.Empty,
            "## Budget",
            $"- {WorkerContextFileNames.Digest} inline target: {DigestTextMaxChars} chars per text section, {DigestEvidenceMaxChars} chars per evidence section.",
            $"- {WorkerContextFileNames.PriorTaskEvidence} retrieval budget: {PriorVerificationMaxChars} chars.",
            $"- {WorkerContextFileNames.DiffSummary} retrieval budget: {WorkerGitContext.DiffSummaryRetrievalMaxChars} chars.",
            "- guidance files are copied completely and hash-attested; delivery mode is selected by worker-profile policy capability.",
            "- Large paid prompt risk is evaluated before dispatch; prefer handles below over copying large artifacts into task prose.",
            string.Empty,
            "## Retrieval Handles",
            $"- {WorkerContextFileNames.ArtifactRegistry}: authoritative list of artifacts, byte counts, hashes, freshness, and role visibility.",
            $"- {WorkerContextFileNames.Manifest}: human-readable artifact descriptions and role priorities.",
            $"- {WorkerContextFileNames.ContextPackage}: task package path and missing-artifact fallback guidance.",
            string.Empty,
            "## Decisions",
            $"- embed: {WorkerContextFileNames.Digest}, {WorkerContextFileNames.CurrentTask}, and role artifact priorities because they are compact mandatory orientation.",
            plannerUsesDurableResearch
                ? $"- summarize: {WorkerContextFileNames.PriorTaskSummaries}, {WorkerContextFileNames.DiffSummary}, {WorkerContextFileNames.SelectedSkills}, {WorkerContextFileNames.WorkflowBrokers}, and {WorkerContextFileNames.DeterministicVerification} before opening full content."
                : $"- summarize: {WorkerContextFileNames.PriorTaskSummaries}, {WorkerContextFileNames.SourceSurvey}, {WorkerContextFileNames.DiffSummary}, {WorkerContextFileNames.SelectedSkills}, {WorkerContextFileNames.WorkflowBrokers}, and {WorkerContextFileNames.DeterministicVerification} before opening full content.",
            $"- retrieve by handle: {WorkerContextFileNames.PriorTaskEvidence} and copied guidance files only when their summaries, hashes, or task needs require them.",
            $"- omit from prompt prose: full logs, full diffs, generated artifacts, and unrelated guidance; use {WorkerContextFileNames.ArtifactRegistry} handles instead.",
            string.Empty,
            "## Current Estimate Inputs",
            $"- completed prior tasks before this task: {completedPriorTasks}",
            $"- selected skills: {(selected.Count == 0 ? "none" : string.Join(", ", selected.Select(skill => $"{skill.Name}:{(skill.Available ? "available" : "missing")}")))}"
        };
        if (repositoryDiffs.Count > 0)
            lines.InsertRange(lines.IndexOf("## Retrieval Handles") - 1,
                WorkerRepositoryDiffArtifacts.BudgetLines(repositoryDiffs, PriorVerificationMaxChars));
        return string.Join(Environment.NewLine, lines);
    }

    private string BuildPriorTaskSummaries(
        IReadOnlyList<TaskSpec> goalTasks,
        TaskId taskId,
        IReadOnlyDictionary<TaskId, DurablePlannerPlanResolution> durablePlannerPlans)
    {
        var priorCompletedTasks = goalTasks
            .TakeWhile(t => t.Id != taskId)
            .Where(t => t.Status == WorkTaskStatus.Completed && t.LastVerification is not null)
            .ToList();

        if (priorCompletedTasks.Count == 0)
        {
            return "# Prior Task Summaries" + Environment.NewLine + Environment.NewLine + "No prior completed task summaries.";
        }

        var lines = new List<string> { "# Prior Task Summaries" };
        foreach (var priorTask in priorCompletedTasks)
        {
            var verification = priorTask.LastVerification!;
            lines.Add(string.Empty);
            lines.Add($"## {priorTask.RequiredRole}: {TrimDigestTitle(priorTask.Description)}");
            lines.Add($"Task id: {priorTask.Id.Value}");
            lines.Add($"Changed files: {SummarizeEvidenceField(verification, "changed files", "changed file", "files changed")}");
            lines.Add($"Behavior changes: {SummarizeEvidenceField(verification, "behavior changes", "behavior change", "behavior", "changes")}");
            lines.Add($"Verification: `{verification.Command}` in `{verification.WorkingDirectory}` exited {verification.ExitCode}.");
            lines.Add($"Verification result: {SummarizeVerificationResult(verification)}");
            lines.Add($"Risks: {SummarizeRisks(verification)}");
            lines.Add($"Model fit: {SummarizeModelFit(verification)}");
            if (priorTask.RequiredRole == AgentRole.Planner)
            {
                var resolution = durablePlannerPlans[priorTask.Id];
                lines.Add(resolution.Succeeded
                    ? $"Durable plan: complete Planner plan is in {WorkerContextFileNames.PriorTaskEvidence} and is required implementation input."
                    : $"Durable plan: UNAVAILABLE ({resolution.Diagnostic}); retry Planner before implementation.");
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string BuildPriorTaskEvidence(
        IReadOnlyList<TaskSpec> goalTasks,
        TaskId taskId,
        IReadOnlyDictionary<TaskId, DurablePlannerPlanResolution> durablePlannerPlans,
        bool preserveCompleteArtifacts)
    {
        var priorCompletedTasks = goalTasks
            .TakeWhile(t => t.Id != taskId)
            .Where(t => t.Status == WorkTaskStatus.Completed && t.LastVerification is not null)
            .ToList();

        if (priorCompletedTasks.Count == 0)
        {
            return "# Prior Task Evidence" + Environment.NewLine + Environment.NewLine + "No prior completed task evidence.";
        }

        var lines = new List<string> { "# Prior Task Evidence" };
        foreach (var priorTask in priorCompletedTasks)
        {
            var verification = priorTask.LastVerification!;
            lines.Add(string.Empty);
            lines.Add($"## {priorTask.RequiredRole}: {priorTask.Description}");
            lines.Add($"Task id: {priorTask.Id.Value}");
            lines.Add($"Verification command: {verification.Command}");
            lines.Add($"Verification working directory: {verification.WorkingDirectory}");
            lines.Add($"Verification exit code: {verification.ExitCode}");
            if (!string.IsNullOrWhiteSpace(verification.ModelFitNote))
            {
                lines.Add($"Model fit: {verification.ModelFitNote}");
            }

            lines.Add(string.Empty);
            if (priorTask.RequiredRole == AgentRole.Planner)
            {
                var resolution = durablePlannerPlans[priorTask.Id];
                if (resolution.Succeeded)
                {
                    lines.Add("### Durable Planner Plan");
                    lines.Add(resolution.Plan);
                    lines.Add(string.Empty);
                    lines.Add("### Planner WORKER_RESULT Receipt");
                    lines.Add(WorkerVerificationEvidence.ProjectStandardOutputForContext(priorTask, verification));
                }
                else
                {
                    lines.Add("### Durable Planner Plan Retrieval Failure");
                    lines.Add($"{resolution.Diagnostic}. Retry Planner before implementation; truncated stdout is not a plan substitute.");
                }
            }
            else
            {
                lines.Add("### Stdout");
                lines.Add(WorkerVerificationEvidence.ProjectStandardOutputForContext(priorTask, verification));
            }

            if (!string.IsNullOrWhiteSpace(verification.AuthoritativeStandardError))
            {
                lines.Add(string.Empty);
                lines.Add("### Stderr");
                lines.Add(WorkerContextHelpers.TrimArtifactBlock(
                    verification.AuthoritativeStandardError,
                    PriorVerificationMaxChars,
                    preserveCompleteArtifacts));
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static IReadOnlyDictionary<TaskId, DurablePlannerPlanResolution> ResolveDurablePlannerPlans(
        IReadOnlyList<TaskSpec> goalTasks,
        TaskId taskId)
    {
        var resolutions = new Dictionary<TaskId, DurablePlannerPlanResolution>();
        foreach (var priorTask in goalTasks
            .TakeWhile(candidate => candidate.Id != taskId)
            .Where(candidate =>
                candidate.RequiredRole == AgentRole.Planner &&
                candidate.Status == WorkTaskStatus.Completed &&
                candidate.VerificationHistory.Count > 0))
        {
            var succeeded = TryResolveLatestDurablePlannerPlan(
                priorTask,
                out var plan,
                out var diagnostic);
            resolutions.Add(
                priorTask.Id,
                new DurablePlannerPlanResolution(succeeded, plan, diagnostic));
        }

        return resolutions;
    }

    internal static bool TryResolveLatestDurablePlannerPlan(
        TaskSpec task,
        out string plan,
        out string diagnostic)
    {
        diagnostic = "no complete Planner artifact exists in verification history";
        foreach (var verification in task.VerificationHistory.Reverse())
        {
            if (TryResolveDurablePlannerPlan(verification, out plan, out var candidateDiagnostic))
            {
                return true;
            }

            diagnostic = candidateDiagnostic;
            if (verification.PendingPlannerArtifact is not null)
            {
                break;
            }
        }

        plan = string.Empty;
        return false;
    }

    private static DurableResearchResolution ResolveLatestDurableResearch(
        IReadOnlyList<TaskSpec> goalTasks,
        TaskId taskId)
    {
        foreach (var researchTask in goalTasks
                     .TakeWhile(candidate => candidate.Id != taskId)
                     .Where(candidate => candidate.RequiredRole == AgentRole.Researcher ||
                         ScoutRoundPolicy.IsScoutPlannerForOrderedTasks(goalTasks, candidate))
                     .Reverse())
        {
            foreach (var verification in researchTask.VerificationHistory.Reverse())
            {
                if (TryResolveDurableResearch(verification, out var research, out var diagnostic))
                {
                    return new DurableResearchResolution(true, research, diagnostic);
                }
            }
        }

        return new DurableResearchResolution(
            false,
            string.Empty,
            "no complete research artifact exists before this task");
    }

    internal static bool TryResolveDurableResearch(
        TaskVerificationRecord verification,
        out string research,
        out string diagnostic)
    {
        research = string.Empty;
        diagnostic = verification.FullStandardOutputUnavailableReason ?? "authoritative stdout unavailable";
        if (!string.IsNullOrWhiteSpace(verification.StandardOutputPath) &&
            File.Exists(verification.StandardOutputPath))
        {
            var captured = File.ReadAllText(verification.StandardOutputPath);
            if (ResearcherOutputContract.TryExtractDurableResearch(captured, out research, out diagnostic) &&
                ResearcherOutputContract.TryValidate(research, out research, out diagnostic))
            {
                return true;
            }
        }

        if (verification.AuthoritativeStandardOutput is { } authoritativeOutput &&
            ResearcherOutputContract.TryExtractDurableResearch(
                authoritativeOutput,
                out research,
                out diagnostic) &&
            ResearcherOutputContract.TryValidate(research, out research, out diagnostic))
        {
            return true;
        }

        return false;
    }

    internal static bool TryResolveDurablePlannerPlan(
        TaskVerificationRecord verification,
        out string plan,
        out string diagnostic)
    {
        plan = string.Empty;
        diagnostic = string.Empty;
        if (verification.PendingPlannerArtifact is { } artifact)
        {
            if (!artifact.IsPromoted || !artifact.MatchesRound(verification))
            {
                diagnostic = "recorded Planner artifact is pending or has inconsistent round or digest evidence";
                return false;
            }

            // Citations were resolved against the Planner's checkout at capture. Structural
            // validation here must survive later implementation edits to that checkout.
            if (!PlannerOutputContract.TryValidatePromotedPlan(artifact.Plan, out diagnostic))
            {
                return false;
            }

            plan = artifact.Plan;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(verification.StandardOutputPath) &&
            File.Exists(verification.StandardOutputPath))
        {
            var capturedOutput = File.ReadAllText(verification.StandardOutputPath);
            if (TryExtractAndRevalidateDurablePlannerPlan(
                    capturedOutput,
                    verification.WorkingDirectory,
                    out plan,
                    out diagnostic))
            {
                return true;
            }
        }

        var verificationDiagnostic = verification.FullStandardOutputUnavailableReason ?? "authoritative stdout unavailable";
        if (verification.AuthoritativeStandardOutput is { } authoritativeOutput &&
            TryExtractAndRevalidateDurablePlannerPlan(
                authoritativeOutput,
                verification.WorkingDirectory,
                out plan,
                out verificationDiagnostic))
        {
            return true;
        }

        diagnostic = string.IsNullOrWhiteSpace(diagnostic)
            ? verificationDiagnostic
            : $"{diagnostic}; verification snapshot: {verificationDiagnostic}";
        return false;
    }

    internal static PendingPlannerArtifact? CapturePendingPlannerArtifact(
        Goal goal,
        TaskDispatchRecord dispatch,
        HumanInputDirectiveParseResult batch,
        TaskProcessRecord process,
        string? completedOutput)
    {
        if (batch.IsMalformed || !batch.Directives.Any(PendingPlannerArtifact.IsBlockingDirective) ||
            dispatch.BriefVersion != goal.AuthoritativeBrief.Version)
            return null;

        var output = completedOutput ?? PlannerOutputContract.ReadCapturedOutputTail(process.StandardOutputPath);
        if (!TryExtractAndRevalidateDurablePlannerPlan(output, process.WorkingDirectory, out var plan, out _,
                goal.RefinedSpec?.AcceptanceCriteria))
            return null;

        return new PendingPlannerArtifact(plan, PendingPlannerArtifact.ComputeSha256(plan), dispatch.DispatchedAt, dispatch.BriefVersion);
    }

    private static bool TryExtractAndRevalidateDurablePlannerPlan(
        string text,
        string workingDirectory,
        out string plan,
        out string diagnostic,
        IReadOnlyList<string>? acceptanceCriteria = null)
    {
        if (!PlannerOutputContract.TryExtractDurablePlan(text, out var extractedPlan, out diagnostic))
        {
            plan = string.Empty;
            return false;
        }

        if (PlannerOutputContract.TryValidatePlan(
                extractedPlan,
                workingDirectory,
                out plan,
                out diagnostic,
                acceptanceCriteria,
                revalidateDurablePlan: true))
        {
            return true;
        }

        diagnostic = $"durable Planner plan failed retrieval revalidation: {diagnostic}";
        return false;
    }

    private sealed record DurablePlannerPlanResolution(
        bool Succeeded,
        string Plan,
        string Diagnostic);

    private sealed record DurableResearchResolution(
        bool Succeeded,
        string Research,
        string Diagnostic);

    private static List<string> CopyGuidanceFiles(
        string workingDirectory,
        string contextDirectory,
        bool preserveCompleteArtifacts,
        IReadOnlyList<WorkerSkillRequirement> selectedSkills,
        AgentRole role)
    {
        var copied = new List<string>();
        foreach (var fileName in new[] { "AGENTS.md" })
        {
            var sourcePath = Path.Combine(workingDirectory, fileName);
            if (!File.Exists(sourcePath))
            {
                continue;
            }

            var targetPath = Path.Combine(contextDirectory, fileName);
            WriteText(targetPath, WorkerGuidanceScope.Project(File.ReadAllText(sourcePath), role));
            copied.Add(fileName);
        }

        foreach (var skill in selectedSkills.Where(skill => skill.ResolvedSource == WorkerSkillSource.Orchestrator))
        {
            var targetPath = Path.Combine(contextDirectory, skill.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.Copy(skill.ResolvedPath!, targetPath, overwrite: true);
            copied.Add(skill.RelativePath.Replace('\\', '/'));
        }

        return copied;
    }

    internal static string BuildManifest(
        Goal goal,
        TaskSpec task,
        string workingDirectory,
        IReadOnlyList<string> guidanceFiles,
        IReadOnlyList<string>? preflightFindings,
        string? contextDirectory = null,
        bool plannerUsesDurableResearch = false,
        IReadOnlyList<StoreReferenceOutcome>? storeReferences = null,
        IReadOnlyList<string>? repositoryDiffs = null)
    {
        var lines = new List<string>
        {
            "# Worker Context Manifest",
            string.Empty,
            $"Goal id: {goal.Id.Value}",
            $"Task id: {task.Id.Value}",
            $"Role: {task.RequiredRole}",
            $"Working directory: {workingDirectory}",
            string.Empty,
            "## Artifacts",
            $"- {WorkerContextFileNames.ArtifactRegistry}: machine-readable artifact registry with relative paths, hashes, byte counts, summaries, freshness, and role visibility.",
            $"- {WorkerContextFileNames.Digest}: compact role-aware summary of objective, current task, prior outcomes, verification status, evidence pointers, and open risks/blockers.",
            $"- {WorkerContextFileNames.Objective}: full goal objective and goal status.",
            $"- {WorkerContextFileNames.CurrentTask}: current task description, role, working directory, verification plan, and retry evidence when present.",
            $"- {WorkerContextFileNames.DeterministicVerification}: deterministic checklist of manifest presence, verification records, worker result contracts, and generated-path risk.",
            plannerUsesDurableResearch
                ? $"- {WorkerContextFileNames.WorkflowBrokers}: deterministic broker actions for build/test selection, diff summary, acceptance evidence, and backlog/log evidence."
                : $"- {WorkerContextFileNames.WorkflowBrokers}: deterministic broker actions for build/test selection, source survey, diff summary, acceptance evidence, and backlog/log evidence.",
            $"- {WorkerContextFileNames.ContextBudget}: deterministic prompt budget policy, retrieval handles, and embed/summarize/retrieve/omit decisions.",
            $"- {WorkerContextFileNames.SelectedSkills}: deterministic skill selection with skill paths, availability, reasons, and usage notes.",
            $"- {WorkerContextFileNames.DiffSummary}: compact git status, changed files, and diff stat for the workspace.",
            $"- {WorkerContextFileNames.PriorTaskSummaries}: compact prior task summaries with changed files, behavior changes, verification commands/results, risks, and model fit.",
            $"- {WorkerContextFileNames.PriorTaskEvidence}: prior completed task verification evidence with a larger file budget than inline prompts.",
            $"- {WorkerContextFileNames.ContextPackage}: task-scoped package metadata and fallback guidance for this dispatch."
        };

        lines.AddRange(WorkerRepositoryDiffArtifacts.IndexLines(repositoryDiffs));
        if (!string.IsNullOrWhiteSpace(contextDirectory) &&
            File.Exists(Path.Combine(contextDirectory, WorkerContextFileNames.PriorGoalEvidence)))
        {
            lines.Add($"- {WorkerContextFileNames.PriorGoalEvidence}: bounded stored classifier receipts and verification summaries for prior evidence cited by the brief.");
        }

        if (CriteriaSelfCheckPromptContext.BuildArtifact(task.RequiredRole) is not null)
            lines.Add($"- {CriteriaSelfCheckPromptContext.FileName}: full self-check procedure and role contract additions; read before WORKER_RESULT.");

        if (task.RequiredRole == AgentRole.Planner && contextDirectory is not null &&
            File.Exists(Path.Combine(contextDirectory, LinkedBacklogRecordEvidence.FileName)))
            lines.Add($"- {LinkedBacklogRecordEvidence.FileName}: full linked backlog record; delivery mode OnDemandFile; read before planning.");

        if (!string.IsNullOrWhiteSpace(contextDirectory) &&
            File.Exists(Path.Combine(contextDirectory, WorkerContextFileNames.ResearchNotes)))
        {
            lines.Add($"- {WorkerContextFileNames.ResearchNotes}: complete validated Researcher artifact; pinned and never summarized.");
        }

        if (!string.IsNullOrWhiteSpace(contextDirectory) &&
            File.Exists(Path.Combine(contextDirectory, WorkerContextFileNames.PlannerPlan)))
        {
            lines.Add($"- {WorkerContextFileNames.PlannerPlan}: complete validated Planner artifact; pinned and never summarized.");
        }

        if (string.IsNullOrWhiteSpace(contextDirectory) ||
            File.Exists(Path.Combine(contextDirectory, WorkerContextFileNames.SourceSurvey)))
        {
            lines.Add($"- {WorkerContextFileNames.SourceSurvey}: compact repository source inventory, directory counts, task-term file matches, public API symbols, likely tests, call-site hints, and ownership hints.");
        }

        if (preflightFindings is { Count: > 0 })
        {
            lines.Add($"- {WorkerContextFileNames.SubscriptionPreflight}: deterministic profile, sandbox, worktree, retry, and capability checks evaluated before dispatch.");
        }

        foreach (var guidanceFile in guidanceFiles)
        {
            lines.Add(guidanceFile.StartsWith(".agents/skills/", StringComparison.Ordinal)
                ? $"- {guidanceFile}: selected skill copied completely from the orchestrator."
                : $"- {guidanceFile}: repository-local guidance copied from the working directory.");
        }

        lines.Add(string.Empty);
        lines.Add("## Role Artifact Priorities");
        lines.AddRange(BuildRoleArtifactPriorities(task.RequiredRole, plannerUsesDurableResearch, ScoutRoundPolicy.IsScoutPlanner(goal, task)));
        lines.Add(string.Empty);
        lines.Add("## Missing Artifact Fallback");
        lines.Add($"If an artifact listed here is missing or has a failed hash in {WorkerContextFileNames.ArtifactRegistry}, read {WorkerContextFileNames.Digest} first, then {WorkerContextFileNames.CurrentTask}, {WorkerContextFileNames.PriorTaskSummaries}, and {WorkerContextFileNames.DiffSummary}. Treat missing {WorkerContextFileNames.PriorTaskEvidence} as a verification gap and report it in WORKER_RESULT blockers instead of guessing.");
        AppendStoreReferenceManifest(lines, storeReferences);

        return string.Join(Environment.NewLine, lines);
    }

    private static string BuildContextPackage(Goal goal, TaskSpec task, string contextDirectory, IReadOnlyList<StoreReferenceOutcome> storeReferences)
    {
        var package = new ContextPackageMetadata(
            1,
            goal.Id.Value,
            task.Id.Value,
            Path.Combine(contextDirectory, "packages", task.Id.Value),
            DateTimeOffset.UtcNow,
            $"Read {WorkerContextFileNames.Digest} first, then {WorkerContextFileNames.Manifest} and {WorkerContextFileNames.ArtifactRegistry}. If a referenced artifact is missing or hash verification fails, fall back to {WorkerContextFileNames.CurrentTask}, {WorkerContextFileNames.PriorTaskSummaries}, and {WorkerContextFileNames.DiffSummary}; report the missing artifact as a blocker before using stale or guessed evidence.",
            storeReferences.Any(reference => reference.Resolved)
                ? storeReferences.Where(reference => reference.Resolved).Select(reference => reference.RelativePath!).ToArray() : null);
        return JsonSerializer.Serialize(package, RegistryJsonOptions);
    }

    private static void SnapshotCurrentPackage(string contextDirectory, TaskId taskId,
        IReadOnlyList<string> guidanceFiles)
    {
        var packageDirectory = Path.Combine(contextDirectory, "packages", taskId.Value);
        Directory.CreateDirectory(packageDirectory);
        // Optional artifacts must not survive a refresh after their source disappears.
        File.Delete(Path.Combine(packageDirectory, WorkerContextFileNames.PriorGoalEvidence));
        WorkerRepositoryDiffArtifacts.DeleteStaleArtifacts(packageDirectory);
        DeleteLinkedBacklogFile(Path.Combine(packageDirectory, LinkedBacklogRecordEvidence.FileName));
        SnapshotStoreReferences(contextDirectory, packageDirectory);
        foreach (var file in Directory.EnumerateFiles(contextDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            if (Path.GetFileName(file) == LinkedBacklogRecordEvidence.FileName)
            {
                try { File.Copy(file, Path.Combine(packageDirectory, Path.GetFileName(file)), overwrite: true); }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    DeleteLinkedBacklogFile(Path.Combine(packageDirectory, LinkedBacklogRecordEvidence.FileName));
                }
                continue;
            }
            File.Copy(file, Path.Combine(packageDirectory, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var relativePath in guidanceFiles.Where(path => path.Contains('/')))
        {
            var targetPath = Path.Combine(packageDirectory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.Copy(Path.Combine(contextDirectory, relativePath), targetPath, overwrite: true);
        }
    }

    private static void WriteArtifactRegistry(
        string contextDirectory,
        Goal goal,
        TaskSpec task,
        string workingDirectory,
        IReadOnlyList<string> guidanceFiles,
        IReadOnlyList<string>? preflightFindings,
        IReadOnlyList<StoreReferenceOutcome> storeReferences,
        IReadOnlyList<string> repositoryDiffs)
    {
        var artifactNames = new List<string>
        {
            WorkerContextFileNames.Digest,
            WorkerContextFileNames.Objective,
            WorkerContextFileNames.CurrentTask,
            WorkerContextFileNames.DeterministicVerification,
            WorkerContextFileNames.WorkflowBrokers,
            WorkerContextFileNames.ContextBudget,
            WorkerContextFileNames.SelectedSkills,
            WorkerContextFileNames.DiffSummary,
            WorkerContextFileNames.PriorTaskSummaries,
            WorkerContextFileNames.PriorTaskEvidence,
            WorkerContextFileNames.Manifest,
            WorkerContextFileNames.ContextPackage
        };

        if (WorkerStandingRules.ContextFileNameForRole(task.RequiredRole) is { } standingRulesFile)
        {
            artifactNames.Add(standingRulesFile);
        }

        foreach (var optionalArtifact in new[] { WorkerContextFileNames.ResearchNotes, WorkerContextFileNames.PlannerPlan, WorkerContextFileNames.SourceSurvey, WorkerContextFileNames.PriorGoalEvidence, CriteriaSelfCheckPromptContext.FileName })
        {
            if (File.Exists(Path.Combine(contextDirectory, optionalArtifact)))
            {
                artifactNames.Add(optionalArtifact);
            }
        }

        if (preflightFindings is { Count: > 0 })
        {
            artifactNames.Add(WorkerContextFileNames.SubscriptionPreflight);
        }

        artifactNames.AddRange(repositoryDiffs);
        artifactNames.AddRange(guidanceFiles);
        artifactNames.AddRange(storeReferences.Where(reference => reference.Resolved).Select(reference => reference.RelativePath!));
        var entries = artifactNames
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => BuildRegistryEntry(contextDirectory, name, task.RequiredRole))
            .ToList();
        if (task.RequiredRole == AgentRole.Planner && File.Exists(Path.Combine(contextDirectory, LinkedBacklogRecordEvidence.FileName)))
        {
            try { entries.Add(BuildRegistryEntry(contextDirectory, LinkedBacklogRecordEvidence.FileName, task.RequiredRole)); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                DeleteLinkedBacklogFile(Path.Combine(contextDirectory, LinkedBacklogRecordEvidence.FileName));
            }
        }
        var registry = new ContextArtifactRegistry(
            1,
            goal.Id.Value,
            task.Id.Value,
            task.RequiredRole.ToString(),
            workingDirectory,
            DateTimeOffset.UtcNow,
            entries,
            entries.All(entry => entry.Exists && entry.HashVerified));

        WriteText(Path.Combine(contextDirectory, WorkerContextFileNames.ArtifactRegistry), JsonSerializer.Serialize(registry, RegistryJsonOptions));
    }

    private static ContextArtifactRegistryEntry BuildRegistryEntry(string contextDirectory, string relativePath, AgentRole currentRole)
    {
        var path = Path.Combine(contextDirectory, relativePath);
        if (!File.Exists(path))
        {
            return new ContextArtifactRegistryEntry(
                relativePath,
                false,
                0,
                string.Empty,
                BuildArtifactSummary(relativePath),
                "missing",
                BuildRoleVisibility(relativePath),
                false);
        }

        var bytes = File.ReadAllBytes(path);
        return new ContextArtifactRegistryEntry(
            relativePath,
            true,
            bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            BuildArtifactSummary(relativePath),
            BuildFreshness(relativePath, currentRole),
            BuildRoleVisibility(relativePath),
            true);
    }

    private static string BuildArtifactSummary(string relativePath)
    {
        return relativePath switch
        {
            LinkedBacklogRecordEvidence.FileName => "Full linked backlog record available on demand before planning.",
            WorkerContextFileNames.Digest => "Compact role-aware current context and evidence pointers.",
            WorkerContextFileNames.Objective => "Full goal objective and status.",
            WorkerContextFileNames.CurrentTask => "Current task, verification plan, retry evidence, and worker result contract schema.",
            CriteriaSelfCheckPromptContext.FileName => "Full optional Developer criteria self-check procedure or attestation instructions.",
            WorkerContextFileNames.DeterministicVerification => "Deterministic verification checklist before LLM review.",
            WorkerContextFileNames.WorkflowBrokers => "Deterministic broker action manifest for common worker chores.",
            WorkerContextFileNames.ContextBudget => "Prompt budget policy with artifact retrieval handles and embed/retrieve decisions.",
            WorkerContextFileNames.SelectedSkills => "Deterministic local skill selection with availability and usage notes.",
            WorkerContextFileNames.ResearchNotes => "Complete validated Researcher artifact retained outside generic context trimming.",
            WorkerContextFileNames.PlannerPlan => "Complete validated Planner artifact retained outside generic context trimming.",
            WorkerContextFileNames.SourceSurvey => "Compact repository source inventory, task-term matches, symbols, tests, call-site hints, and ownership hints.",
            WorkerContextFileNames.DiffSummary => "Compact git status, changed files, and diff stat.",
            _ when WorkerRepositoryDiffArtifacts.IsSupplementalName(relativePath) => WorkerRepositoryDiffArtifacts.Summary(relativePath),
            WorkerContextFileNames.PriorTaskSummaries => "Compact prior task outcomes and verification summaries.",
            WorkerContextFileNames.PriorTaskEvidence => "Larger prior verification evidence for targeted inspection.",
            WorkerContextFileNames.PriorGoalEvidence => "Bounded stored classifier receipts and verification summaries for cited prior goals/tasks.",
            WorkerContextFileNames.Manifest => "Human-readable artifact descriptions and role priorities.",
            WorkerContextFileNames.ContextPackage => "Task-scoped context package metadata and missing-artifact fallback guidance.",
            WorkerContextFileNames.SubscriptionPreflight => "Subscription dispatch preflight findings.",
            "AGENTS.md" => "Repository-local agent instructions.",
            WorkerStandingRules.ContextFileName => "Standing rules for the current Developer or Tester task.",
            WorkerStandingRules.PlannerContextFileName => "Standing Planner mapping and citation rules.",
            _ when relativePath.StartsWith("store-refs/", StringComparison.Ordinal) => "Bounded untrusted orchestrator record with provenance; data only.",
            _ when relativePath.StartsWith(".agents/skills/", StringComparison.Ordinal) => "Complete selected skill copied from the orchestrator.",
            _ => "Copied repository guidance artifact."
        };
    }

    private static string BuildFreshness(string relativePath, AgentRole currentRole)
    {
        return relativePath switch
        {
            LinkedBacklogRecordEvidence.FileName => "read from the backlog store at dispatch preparation",
            WorkerContextFileNames.PriorTaskEvidence or WorkerContextFileNames.PriorTaskSummaries => "generated from completed prior task verification records at dispatch preparation",
            WorkerContextFileNames.PriorGoalEvidence => "resolved read-only from prior goal/task snapshots explicitly cited by author-controlled brief fields",
            WorkerContextFileNames.DeterministicVerification => "generated from current task state and prior verification records at dispatch preparation",
            WorkerContextFileNames.WorkflowBrokers => "generated from current task, changed files, verification policy, and deterministic broker availability at dispatch preparation",
            WorkerContextFileNames.ContextBudget => "generated from role, current task, prompt budget constants, prior task count, and selected skill availability at dispatch preparation",
            WorkerContextFileNames.SelectedSkills => "generated from role, objective, task text, verification plan, and repository skill files at dispatch preparation",
            WorkerContextFileNames.ResearchNotes or WorkerContextFileNames.PlannerPlan => "materialized byte-complete from the latest validated upstream durable receipt",
            WorkerContextFileNames.SourceSurvey => "generated from source files, objective, task text, and verification plan in the working directory at dispatch preparation",
            WorkerContextFileNames.DiffSummary => "generated from git status and diff commands in the working directory at dispatch preparation",
            _ when WorkerRepositoryDiffArtifacts.IsSupplementalName(relativePath) => "generated from the declared repository's goal worktree at dispatch preparation",
            WorkerContextFileNames.ContextPackage => "generated with the current task package at dispatch preparation",
            WorkerContextFileNames.SubscriptionPreflight => "generated from subscription preflight immediately before dispatch preparation",
            "AGENTS.md" => "copied from working directory at dispatch preparation",
            _ when relativePath.StartsWith("store-refs/", StringComparison.Ordinal) => "resolved read-only from an explicit store reference at dispatch preparation",
            _ when relativePath.StartsWith(".agents/skills/", StringComparison.Ordinal) => "copied from the orchestrator skill directory at dispatch preparation",
            _ => $"generated for {currentRole} at dispatch preparation"
        };
    }

    private static IReadOnlyList<string> BuildRoleVisibility(string relativePath)
    {
        return relativePath switch
        {
            LinkedBacklogRecordEvidence.FileName => ["Planner"],
            WorkerStandingRules.ContextFileName => ["Developer", "Tester"],
            WorkerStandingRules.PlannerContextFileName => ["Planner"],
            WorkerContextFileNames.DeterministicVerification => ["Tester", "Reviewer"],
            CriteriaSelfCheckPromptContext.FileName => ["Developer", "Tester", "Reviewer"],
            WorkerContextFileNames.DiffSummary => ["Developer", "Tester", "Reviewer"],
            _ when WorkerRepositoryDiffArtifacts.IsSupplementalName(relativePath) => ["Planner", "Researcher", "Developer", "Tester", "Reviewer"],
            WorkerContextFileNames.SubscriptionPreflight => ["Developer", "Tester", "Reviewer"],
            WorkerContextFileNames.PriorTaskEvidence => ["Developer", "Tester", "Reviewer"],
            WorkerContextFileNames.PriorGoalEvidence => ["Planner", "Researcher", "Developer", "Tester", "Reviewer"],
            WorkerContextFileNames.ResearchNotes => ["Planner", "Developer", "Tester", "Reviewer"],
            WorkerContextFileNames.PlannerPlan => ["Developer", "Tester", "Reviewer"],
            "AGENTS.md" => ["Planner", "Researcher", "Developer", "Tester", "Reviewer"],
            _ => ["Planner", "Researcher", "Developer", "Tester", "Reviewer"]
        };
    }

    private static string TrimDigestText(string value, bool preserveCompleteArtifacts)
    {
        return WorkerContextHelpers.TrimArtifactBlock(value, DigestTextMaxChars, preserveCompleteArtifacts).ReplaceLineEndings(" ");
    }

    private static string TrimDigestEvidence(string value, bool preserveCompleteArtifacts)
    {
        return WorkerContextHelpers.TrimArtifactBlock(value, DigestEvidenceMaxChars, preserveCompleteArtifacts).ReplaceLineEndings(" ");
    }

    private static string TrimDigestTitle(string value)
    {
        var trimmed = value.Trim().ReplaceLineEndings(" ");
        while (trimmed.Contains("  ", StringComparison.Ordinal))
        {
            trimmed = trimmed.Replace("  ", " ", StringComparison.Ordinal);
        }

        return trimmed.Length <= 160 ? trimmed : trimmed[..157] + "...";
    }

    private static string BuildRoleFocus(AgentRole role)
    {
        return role switch
        {
            AgentRole.Ideation => "Rank evidence-backed proposals; do not modify repository files.",
            AgentRole.Planner => "Clarify approach, sequencing, risks, and handoff decisions; do not modify repository files.",
            AgentRole.Researcher => "Inspect source and report evidence-backed findings; do not modify repository files.",
            AgentRole.Developer => "Implement scoped source changes and verify them with repository-local commands.",
            AgentRole.Tester => "Strengthen verification and report exact failures or coverage gaps; name test classes for the conductor to run through evidence_request.",
            AgentRole.Reviewer => "Prioritize bugs, regressions, risk, and missing tests before summaries.",
            _ => "Complete the assigned task and report evidence."
        };
    }

    private static IReadOnlyList<string> BuildRoleArtifactPriorities(
        AgentRole role,
        bool plannerUsesDurableResearch = false,
        bool isScoutPlanner = false)
    {
        if (isScoutPlanner)
        {
            return BuildScoutArtifactPriorities();
        }
        if (role == AgentRole.Planner && !plannerUsesDurableResearch)
        {
            return
            [
                $"- 1. {WorkerContextFileNames.ArtifactRegistry}: confirm available artifacts, hashes, and freshness before opening content.",
                $"- 2. {WorkerContextFileNames.SourceSurvey}: inspect the bounded current-source inventory before broader repository reads.",
                $"- 3. {WorkerContextFileNames.SelectedSkills}: read the selected planning skill before producing the criterion-owned plan.",
                $"- 4. {WorkerContextFileNames.ContextBudget}: use retrieval handles before asking for other large evidence in prompts.",
                $"- 5. {WorkerContextFileNames.Objective}: preserve the goal, scope, and acceptance path.",
                $"- 6. {WorkerContextFileNames.Digest}: identify current role focus, blockers, and prior outcomes."
            ];
        }

        return role switch
        {
            AgentRole.Planner =>
            [
                $"- 1. {WorkerContextFileNames.ArtifactRegistry}: confirm available artifacts, hashes, and freshness before opening content.",
                $"- 2. {WorkerContextFileNames.ResearchNotes}: consume the complete validated Researcher artifact; do not repeat a broad source survey.",
                $"- 3. {WorkerContextFileNames.SelectedSkills}: read the selected planning skill before producing the criterion-owned plan.",
                $"- 4. {WorkerContextFileNames.ContextBudget}: use retrieval handles before asking for other large evidence in prompts.",
                $"- 5. {WorkerContextFileNames.Objective}: preserve the goal, scope, and acceptance path.",
                $"- 6. {WorkerContextFileNames.Digest}: identify current role focus, blockers, and prior outcomes."
            ],
            AgentRole.Researcher =>
            [
                $"- 1. {WorkerContextFileNames.ArtifactRegistry}: identify relevant artifacts and guidance before broad file reads.",
                $"- 2. {WorkerContextFileNames.SelectedSkills}: read the selected research skill before gathering evidence.",
                $"- 3. {WorkerContextFileNames.ContextBudget}: choose summaries and handles before opening larger artifacts.",
                $"- 4. {WorkerContextFileNames.Digest}: start with role focus, prior outcomes, and open risks.",
                $"- 5. {WorkerContextFileNames.PriorTaskSummaries}: inspect compact prior findings before full logs."
            ],
            AgentRole.Developer =>
            [
                $"- 1. {WorkerContextFileNames.ArtifactRegistry}: verify current context artifacts and hashes before implementation.",
                $"- 2. {WorkerContextFileNames.PlannerPlan} and {WorkerContextFileNames.ResearchNotes}: use the complete validated upstream handoffs as implementation authority.",
                $"- 3. {WorkerContextFileNames.ContextBudget}: prefer artifact handles over copying other large evidence into prompts.",
                $"- 4. {WorkerContextFileNames.WorkflowBrokers}: use deterministic broker actions for test selection, diff summary, and acceptance evidence.",
                $"- 5. {WorkerContextFileNames.SelectedSkills}: read only the relevant selected skills before editing or testing.",
                $"- 6. {WorkerContextFileNames.DiffSummary}: check existing workspace changes before editing.",
                $"- 7. {WorkerContextFileNames.CurrentTask}: anchor implementation scope and verification plan.",
                $"- 8. {WorkerContextFileNames.PriorTaskSummaries}: read compact prior behavior, file, risk, and model-fit evidence first."
            ],
            AgentRole.Tester =>
            [
                $"- 1. {WorkerContextFileNames.ArtifactRegistry}: verify artifact freshness and locate deterministic evidence.",
                $"- 2. {WorkerContextFileNames.ContextBudget}: retrieve only evidence needed for the verification decision.",
                $"- 3. {WorkerContextFileNames.WorkflowBrokers}: use deterministic broker actions for required checks and failure handling.",
                $"- 4. {WorkerContextFileNames.SelectedSkills}: read selected verification/build hygiene skills before running checks.",
                $"- 5. {WorkerContextFileNames.DiffSummary}: identify changed files before selecting tests.",
                $"- 6. {WorkerContextFileNames.DeterministicVerification}: identify changed files, behavior claims, risks, and verification gaps.",
                $"- 7. {WorkerContextFileNames.CurrentTask}: map the required checks to the task verification plan."
            ],
            AgentRole.Reviewer =>
            [
                $"- 1. {WorkerContextFileNames.ArtifactRegistry}: verify hashes, freshness, and role-visible artifacts before LLM judgment.",
                $"- 2. {WorkerContextFileNames.ContextBudget}: use summaries and handles before opening full prior evidence.",
                $"- 3. {WorkerContextFileNames.WorkflowBrokers}: check deterministic broker failures before judging worker claims.",
                $"- 4. {WorkerContextFileNames.SelectedSkills}: read selected review/verification skills before judging evidence.",
                $"- 5. {WorkerContextFileNames.DiffSummary}: inspect changed files and diff stat before broad review.",
                $"- 6. {WorkerContextFileNames.DeterministicVerification}: check deterministic failures, warnings, manifest status, and worker result contracts.",
                $"- 7. {WorkerContextFileNames.PriorTaskSummaries}: review changed files, behavior changes, verification, risks, and model fit before full logs."
            ],
            _ =>
            [
                $"- 1. {WorkerContextFileNames.Digest}: start with compact context.",
                $"- 2. {WorkerContextFileNames.CurrentTask}: confirm the assigned work.",
                $"- 3. {WorkerContextFileNames.PriorTaskSummaries}: inspect prior completed work before full evidence."
            ]
        };
    }

    private static List<string> BuildOpenRiskLines(Goal goal, TaskSpec task)
    {
        var risks = new List<string>();
        foreach (var priorTask in goal.Tasks.TakeWhile(t => t.Id != task.Id))
        {
            if (priorTask.Status is WorkTaskStatus.Failed or WorkTaskStatus.Cancelled)
            {
                risks.Add($"- Prior {priorTask.RequiredRole} task {priorTask.Id.Value} is {priorTask.Status}.");
            }
            else if (priorTask.LastVerification is { Succeeded: false } verification)
            {
                risks.Add($"- Prior {priorTask.RequiredRole} verification failed with exit {verification.ExitCode}: {TrimDigestTitle(priorTask.Description)}");
            }
        }

        if (task.LastVerification is { Succeeded: false } lastVerification)
        {
            risks.Add($"- Current task last verification failed with exit {lastVerification.ExitCode}: `{lastVerification.Command}`.");
        }

        if (task.Status == WorkTaskStatus.WaitingForHuman)
        {
            risks.Add("- Current task is waiting for human input.");
        }

        return risks;
    }

    private static string SummarizeEvidenceField(TaskVerificationRecord verification, params string[] labels)
    {
        foreach (var line in SplitEvidenceLines(verification))
        {
            foreach (var label in labels)
            {
                if (!TryExtractLabelValue(line, label, out var value))
                {
                    continue;
                }

                return TrimSummaryField(value);
            }
        }

        return "Not reported.";
    }

    private static string SummarizeVerificationResult(TaskVerificationRecord verification)
    {
        var labeledResult = SummarizeEvidenceField(verification, "verification result", "result");
        if (labeledResult != "Not reported.")
        {
            return labeledResult;
        }

        var evidence = SplitEvidenceLines(verification)
            .FirstOrDefault(line => line.Contains("passed", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("warning", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(evidence))
        {
            return TrimSummaryField(evidence);
        }

        return verification.Succeeded
            ? "Verification command succeeded."
            : $"Verification command failed; inspect {WorkerContextFileNames.PriorTaskEvidence} for output.";
    }

    private static string SummarizeRisks(TaskVerificationRecord verification)
    {
        var labelValue = SummarizeEvidenceField(verification, "risks", "risk", "blockers", "blocker");
        if (labelValue != "Not reported.")
        {
            return labelValue;
        }

        if (!verification.Succeeded)
        {
            return "Verification failed.";
        }

        if (!string.IsNullOrWhiteSpace(verification.StandardError))
        {
            return TrimSummaryField(verification.StandardError.ReplaceLineEndings(" "));
        }

        return "None reported.";
    }

    private static string SummarizeModelFit(TaskVerificationRecord verification)
    {
        return verification.ModelFitNote ??
            ModelFitEvidence.TryExtractNote(verification.StandardOutput, verification.StandardError) ??
            "Not reported.";
    }

    private static bool TryExtractLabelValue(string line, string label, out string value)
    {
        var normalizedLine = line.Trim().TrimStart('-', '*', ' ');
        var prefix = label + ":";
        if (normalizedLine.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = normalizedLine[prefix.Length..].Trim();
            return !string.IsNullOrWhiteSpace(value);
        }

        value = string.Empty;
        return false;
    }

    private static string TrimSummaryField(string value)
    {
        var trimmed = value.Trim().ReplaceLineEndings(" ");
        while (trimmed.Contains("  ", StringComparison.Ordinal))
        {
            trimmed = trimmed.Replace("  ", " ", StringComparison.Ordinal);
        }

        return trimmed.Length <= SummaryFieldMaxChars ? trimmed : trimmed[..(SummaryFieldMaxChars - 3)] + "...";
    }

    private static IEnumerable<string> SplitEvidenceLines(TaskVerificationRecord verification)
    {
        return verification.StandardOutput
            .ReplaceLineEndings("\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Concat(verification.StandardError
                .ReplaceLineEndings("\n")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private static void AddEvidencePointers(List<string> lines, TaskVerificationRecord verification)
    {
        if (!string.IsNullOrWhiteSpace(verification.StandardOutputPath))
        {
            lines.Add($"  Stdout path: {verification.StandardOutputPath}");
        }

        if (!string.IsNullOrWhiteSpace(verification.StandardErrorPath))
        {
            lines.Add($"  Stderr path: {verification.StandardErrorPath}");
        }
    }

    private static readonly JsonSerializerOptions CriteriaJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    private static void WriteAcceptanceCriteriaIfNonEmpty(string objective, string workingDirectory)
    {
        var criteria = AcceptanceCriteriaParser.Parse(objective);
        if (criteria.Count == 0)
            return;

        var dir = Path.Combine(workingDirectory, ".orchestrator");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "goal-acceptance-criteria.json");
        File.WriteAllText(path, JsonSerializer.Serialize(criteria, CriteriaJsonOptions));
    }

    private static void WriteText(string path, string content)
    {
        File.WriteAllText(path, content);
    }

    internal static void RequireRegistryArtifactReady(string logicalPath, bool exists, bool hashVerified)
    {
        var identity = new LogicalArtifactIdentity($"context/{logicalPath.Replace('\\', '/')}");
        if (!exists)
        {
            throw new WorkerContextPreparationException(
                identity,
                "registry-artifact-missing",
                "A required registry artifact is marked missing; dispatch cannot omit it.");
        }

        if (!hashVerified)
        {
            throw new WorkerContextPreparationException(
                identity,
                "registry-artifact-hash-unverified",
                "A required registry artifact is not hash-verified; dispatch cannot omit it.");
        }
    }

    internal static void DeleteLinkedBacklogFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is not OperationCanceledException) { }
    }

    private static void WriteOptionalArtifact(string path, string? content)
    {
        if (string.IsNullOrEmpty(content))
        {
            File.Delete(path);
            return;
        }

        File.WriteAllText(path, content, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private sealed record ContextArtifactRegistry(
        int Version,
        string GoalId,
        string TaskId,
        string Role,
        string WorkingDirectory,
        DateTimeOffset GeneratedAt,
        IReadOnlyList<ContextArtifactRegistryEntry> Artifacts,
        bool Verified);

    private sealed record ContextArtifactRegistryEntry(
        string Path,
        bool Exists,
        long ByteCount,
        string Sha256,
        string Summary,
        string Freshness,
        IReadOnlyList<string> RoleVisibility,
        bool HashVerified);

    private sealed record ContextPackageMetadata(
        int Version,
        string GoalId,
        string TaskId,
        string PackagePath,
        DateTimeOffset GeneratedAt,
        string MissingArtifactFallback,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? StoreReferences = null);
}
