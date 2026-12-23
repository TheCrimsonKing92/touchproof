using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class MainDriftBuildProof(
    string executionDirectory, string? projectHomeDirectory = null, string? statePath = null,
    Func<string, string, string, OrchestratorBuildCheckResult>? build = null)
{
    private const string RestorationOperation = "conductor:main-drift-proof-restoration";
    private const string RestoredMessage = "Main-drift build proof failed. Restored the pre-merge head for the Developer retry.";
    private const string KeptMessage = "Main-drift build proof failed on compilation. Kept the merged candidate for the Developer to fix in place.";

    private enum ProofOutcome { Passed, CompileFailed, NotRun }

    private readonly record struct ProofResult(ProofOutcome Outcome, string? Diagnostics);

    internal DeveloperBranchIntegrationResult Integrate(
        Goal goal, Func<Goal, DeveloperBranchIntegrationResult> inner,
        (MainDriftReceipt? Receipt, string? MainRevision, string? GoalRevision) observation,
        Func<GoalId, TaskId, string, RetryRoundKind?, RetryCause, RetryCorrectionObligation?, TaskSpec> retry)
    {
        var (receipt, main, head) = observation;
        if (receipt is null || !MainDriftDeveloperRoute.IsCurrent(receipt, goal.Id, main, head) ||
            (!receipt.HasDrift && receipt.Overlaps.Count == 0))
            return inner(goal);

        if (MainDriftDeveloperRoute.SelectDeveloper(goal) is
                { PendingRetryCause: RetryCause.MainDriftConflict, LatestRetryAt: { } retryAt } developer &&
            GoalOperationJournal.Read(executionDirectory, goal.Id).LatestByOperation.Any(entry =>
                entry.Operation == RestorationOperation && entry.Status == GoalOperationStatus.Completed &&
                entry.MainHeadSha == receipt.MainRevision &&
                entry.OperationInstanceId == RestorationInstance(developer.Id, retryAt, receipt.GoalRevision)))
        {
            var restoredWorktree = GoalWorktrees.TryResolve(executionDirectory, goal.Id);
            if (restoredWorktree is not null && IsAttachedAt(restoredWorktree, goal.Id, receipt.GoalRevision) &&
                !GitCli.IsWorktreeDirty(restoredWorktree))
                return DeferredProof();

            return Failed("The restored main-drift candidate changed before Developer dispatch.");
        }

        var result = inner(goal);
        if (result.Status != DeveloperBranchIntegrationStatus.Integrated ||
            result.OriginalCandidateSha != receipt.GoalRevision || result.IntegratedMainSha != receipt.MainRevision ||
            result.ResultingCandidateSha is not { } merged)
            return result;

        var worktree = GoalWorktrees.TryResolve(executionDirectory, goal.Id);
        if (worktree is null || !IsAttachedAt(worktree, goal.Id, merged))
            return Failed("The integrated candidate changed before main-drift proof or routing.");

        string? buildDiagnostics = null;
        if (receipt.Overlaps.Count > 0)
        {
            // The ratchet integration validates its resolved conflict before returning Integrated.
            ProofResult proof = result.ConflictPaths.Count == 0
                ? Prove(goal.Id, worktree, receipt.GoalRevision, merged)
                : new(ProofOutcome.Passed, null);
            var checkoutIsSound = proof.Outcome != ProofOutcome.NotRun &&
                IsAttachedAt(worktree, goal.Id, merged) && !GitCli.IsWorktreeDirty(worktree);
            if (!checkoutIsSound)
            {
                if (proof.Outcome == ProofOutcome.Passed)
                    return Failed("The built main-drift candidate changed or became dirty before Developer dispatch.");

                var restored = RatchetConflictDispatchIntegration.TryRestore(worktree, goal.Id, receipt.GoalRevision, merged);
                const string restoreFailure = "Compare-and-swap reset did not restore the original head; operator recovery required.";
                var diagnostics = (restored ? RestoredMessage : restoreFailure) + "\n" + proof.Diagnostics;
                var retried = MainDriftDeveloperRoute.TryRoute(goal, receipt, retry, diagnostics);
                if (restored && retried?.LatestRetryAt is { } restoredRetryAt)
                    GoalOperationJournal.Completed(executionDirectory, goal, RestorationOperation, RestoredMessage,
                        receipt.MainRevision, RestorationInstance(retried.Id, restoredRetryAt, receipt.GoalRevision));
                return restored ? DeferredProof() : Failed(diagnostics);
            }

            if (proof.Outcome == ProofOutcome.CompileFailed)
                buildDiagnostics = KeptMessage + "\n" + proof.Diagnostics;
        }

        MainDriftDeveloperRoute.TryRoute(goal, receipt, retry, buildDiagnostics);
        return result;
    }

    private static string RestorationInstance(TaskId taskId, DateTimeOffset retryAt, string originalHead) =>
        FormattableString.Invariant($"{taskId.Value}:{retryAt.UtcTicks}:{originalHead}");

    private ProofResult Prove(GoalId goalId, string worktree, string original, string merged)
    {
        OrchestratorBuildCheckResult check;
        try
        {
            using var qos = statePath is null ? null : HostedVerifierRunQos.Begin(statePath);
            check = build is null
                ? RatchetConflictDispatchIntegration.BuildChangedProjects(worktree, original, merged, projectHomeDirectory)
                : build(worktree, original, merged);
        }
        catch (OperationCanceledException)
        {
            RatchetConflictDispatchIntegration.TryRestore(worktree, goalId, original, merged);
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            check = new(false, -1, "Build check failed: " + exception.Message);
        }

        if ((check.Ran && check.ExitCode == 0) || ManifestCommandBuildCheck.IsNoBuildDeclared(check))
            return new(ProofOutcome.Passed, null);

        var diagnostics = VerificationTextBounds.BoundText(check.Output, path: null);
        return check.Ran
            ? new(ProofOutcome.CompileFailed, $"Compile diagnostics (exit {check.ExitCode})\n" + diagnostics)
            : new(ProofOutcome.NotRun, "Build check did not run\n" + diagnostics);
    }

    private static bool IsAttachedAt(string worktree, GoalId goalId, string expected)
    {
        var branch = GitCli.Run(worktree, "symbolic-ref", "--quiet", "HEAD");
        return branch.Succeeded && !branch.DrainTimedOut && branch.Output.Trim() == "refs/heads/" + GoalWorktrees.BranchName(goalId) &&
            GitRefFileResolver.TryResolve(worktree, "HEAD", out var head) && head == expected;
    }

    private static DeveloperBranchIntegrationResult DeferredProof() =>
        new(DeveloperBranchIntegrationStatus.Current, RestoredMessage, []);

    private static DeveloperBranchIntegrationResult Failed(string message) =>
        new(DeveloperBranchIntegrationStatus.Failed, message, []);
}
