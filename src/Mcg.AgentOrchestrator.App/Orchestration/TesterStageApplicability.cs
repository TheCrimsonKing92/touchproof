using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record TesterStageApplicability(
    RepositoryChangeSummary Changes, IReadOnlyList<string> TesterCriteria)
{
    private bool NotApplicable => Changes.IsDocsOnly && TesterCriteria.Count == 0;

    internal static (TaskSpec Tester, TaskSpec Developer)? FindPreflightTasks(Goal goal)
    {
        var tester = goal.Tasks.FirstOrDefault(task =>
            task.RequiredRole == AgentRole.Tester && task.Status == WorkTaskStatus.Assigned &&
            !goal.Tasks.Any(candidate =>
                DispatchReadinessRules.IsEarlierSdlcStageOf(candidate.RequiredRole, task.RequiredRole) &&
                candidate.Status != WorkTaskStatus.Completed));
        if (tester is null)
            return null;

        var developer = goal.Tasks.TakeWhile(task => task.Id != tester.Id)
            .LastOrDefault(task => task.RequiredRole == AgentRole.Developer && task.Status == WorkTaskStatus.Completed);
        return developer is null ? null : (tester, developer);
    }

    internal static bool TryCompleteNotApplicable(
        AgentOrchestratorKernel? kernel, Goal goal, TaskSpec tester, string worktreePath,
        string integrationBranch, string? candidateSha, Func<DateTimeOffset> utcNow)
    {
        if (kernel is null || candidateSha is null ||
            HumanInputAnswerRouting.HasOpenBlockingRequest(goal, tester, kernel.HumanInputRequests) ||
            ConductorTickStepLedger.MeasureWalkSubstep("candidate-tester-applicability",
                () => Read(worktreePath, integrationBranch, candidateSha, goal)) is not { NotApplicable: true } decision)
            return false;

        var verification = ManualVerificationRecorder.Create(true, decision.FormatVerdict(candidateSha), worktreePath, utcNow())
            with { ReviewedCommit = candidateSha };
        kernel.RecordTaskVerification(goal.Id, tester.Id, verification);
        var completed = kernel.GetTask(goal.Id, tester.Id);
        if (completed.Status != WorkTaskStatus.Completed)
        {
            kernel.RecordTaskNote(goal.Id, tester.Id, "Tester not-applicable completion declined by the existing verification completion rules.");
            return false;
        }

        completed.RecordCompletionVerdict(true, TaskOutcomeRules.TesterNotApplicable.Token);
        return true;
    }

    internal static IReadOnlyList<string> ReadDocsOnlyTesterCriteria(Goal goal, string? executionDirectory, string integrationBranch)
    {
        if (executionDirectory is null || goal.RefinedSpec is null || !goal.Tasks.Any(task =>
            task.RequiredRole == AgentRole.Tester && task.Status == WorkTaskStatus.Failed))
            return [];

        var worktreePath = GoalWorktrees.TryResolve(executionDirectory, goal.Id);
        return worktreePath is null ? [] :
            Read(worktreePath, integrationBranch, ConductorDriver.TryResolveGitHead(worktreePath), goal)?.TesterCriteria ?? [];
    }

    private static TesterStageApplicability? Read(
        string worktreePath, string integrationBranch, string? candidateSha, Goal goal)
    {
        if (string.IsNullOrWhiteSpace(integrationBranch) || string.IsNullOrWhiteSpace(candidateSha) ||
            !Directory.Exists(worktreePath))
            return null;

        // Include both sides of renames so moving source into documentation cannot hide a source deletion.
        var diff = GitCli.RunWithRawUtf8Output(worktreePath, "diff", "--name-only", "--no-renames",
            "--ignore-submodules=none", "--no-relative", "-z", $"{integrationBranch}...{candidateSha}", "--");
        if (!diff.ProcessStarted || !diff.Succeeded || diff.DrainTimedOut)
            return null;

        var changes = RepositoryChangeClassifier.Classify(diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries));
        return new(changes, changes.IsDocsOnly ? ReadTesterCriteria(goal) : []);
    }

    private static string[] ReadTesterCriteria(Goal goal)
    {
        if (goal.RefinedSpec is not { } spec)
            return [];

        var criteria = EffectiveAcceptanceCriteriaVersion.BuildSnapshot(spec, goal.EffectiveAcceptanceCriteriaCorrections);
        return criteria.Where(criterion =>
            string.Equals(AcceptanceCriterionOwnershipMarker.ReadExecutor(criterion), nameof(AgentRole.Tester), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(AcceptanceCriterionOwnershipMarker.Classify(criterion).ConflictingDeclaredOwner,
                nameof(AgentRole.Tester), StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private string FormatVerdict(string candidateSha) =>
        $"Tester stage not applicable for documentation-only candidate {candidateSha}. " +
        $"Changed paths: {string.Join(", ", Changes.Files.Select(file => file.Path))}. No acceptance criterion names the Tester.";
}
