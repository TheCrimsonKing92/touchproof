using System.Collections.Frozen;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class WorkerContextFileNames
{
    public const string Objective = "objective.md";
    public const string CurrentTask = "current-task.md";
    public const string ResearchNotes = "research-notes.md";
    public const string PlannerPlan = "planner-plan.md";
    public const string PriorTaskSummaries = "prior-task-summaries.md";
    public const string PriorTaskEvidence = "prior-task-evidence.md";
    public const string PriorGoalEvidence = "prior-goal-evidence.md";
    public const string DeterministicVerification = "deterministic-verification.md";
    public const string WorkflowBrokers = "workflow-brokers.md";
    public const string ContextBudget = "context-budget.md";
    public const string SelectedSkills = "selected-skills.md";
    public const string SourceSurvey = "source-survey.md";
    public const string DiffSummary = "diff-summary.md";
    public const string SubscriptionPreflight = "subscription-preflight.md";
    public const string Digest = "digest.md";
    public const string Manifest = "manifest.md";
    public const string ContextPackage = "context-package.json";
    public const string ArtifactRegistry = "artifact-registry.json";

    public static IReadOnlySet<string> All { get; } = new[]
    {
        Objective, CurrentTask, ResearchNotes,
        PlannerPlan, PriorTaskSummaries, PriorTaskEvidence,
        PriorGoalEvidence, DeterministicVerification, WorkflowBrokers,
        ContextBudget, SelectedSkills, SourceSurvey,
        DiffSummary, SubscriptionPreflight, Digest,
        Manifest, ContextPackage, ArtifactRegistry,
        LinkedBacklogRecordEvidence.FileName,
        OrchestratorWorktreeGitExclude.HandoffFileName,
        CriteriaSelfCheckPromptContext.FileName,
        WorkerStandingRules.ContextFileName,
        WorkerStandingRules.PlannerContextFileName,
        WorkerSandboxPreparer.MarkerFileName,
        WorkerSandboxPreparer.ReceiptFileName,
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
}
