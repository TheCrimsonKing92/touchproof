using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class RatchetConflictDispatchIntegration(
    AgentOrchestratorKernel kernel, string executionDirectory, string integrationBranch,
    string conductEventsLogPath, Func<string, OrchestratorBuildCheckResult>? buildCheck = null,
    string? projectHomeDirectory = null, string? statePath = null)
{
    private readonly FailedRoundCheckpointPreDispatch _inner = new(kernel, executionDirectory, integrationBranch);

    internal DeveloperBranchIntegrationResult IntegrateMainBeforeDeveloperDispatch(Goal goal)
    {
        var worktree = GoalWorktrees.TryResolve(executionDirectory, goal.Id);
        if (worktree is not null && GoalWorktrees.TryResumeAdditiveMergeValidation(worktree,
                GoalWorktrees.BranchName(goal.Id), integrationBranch, goal.Id, out var pending) is { } resumed)
        {
            if (resumed.Status != GoalWorktreeRebaseStatus.Rebased)
                return new(DeveloperBranchIntegrationStatus.Failed, resumed.Message, []);
            if (pending!.RatchetOnly)
            {
                var ancestry = ReadTrunkAncestry(worktree, pending.CandidateHead);
                if (ancestry is not true)
                {
                    // The checkout has been validated. Restore the original head only when Git
                    // proves the saved merge is stale, so a later attempt can merge current trunk.
                    var restored = ancestry is false && TryRestore(worktree, goal.Id, pending.OriginalHead, pending.CandidateHead);
                    if (restored)
                        pending.Complete();
                    return new(DeveloperBranchIntegrationStatus.Failed,
                        restored
                            ? $"Saved ratchet merge is behind {integrationBranch}. Restored the original candidate for a fresh integration."
                            : $"Could not confirm that the saved ratchet merge contains current {integrationBranch}; dispatch is held.", []);
                }
                var conflict = new DeveloperBranchIntegrationResult(DeveloperBranchIntegrationStatus.Conflict,
                    resumed.Message, [SourceSizeRatchet.SourcePath]);
                return BuildAndBindResolvedCandidate(goal, worktree, pending.OriginalHead, pending.CandidateHead,
                    conflict, pending);
            }
            ResolvedCandidateObligationRebinder.Rebind(kernel, goal, pending.CandidateHead);
            pending.Complete();
        }

        var original = _inner.IntegrateMainBeforeDeveloperDispatch(goal);
        if (original.Status != DeveloperBranchIntegrationStatus.Conflict || original.ConflictPaths.Count != 1 ||
            !string.Equals(original.ConflictPaths[0], SourceSizeRatchet.SourcePath, StringComparison.Ordinal))
            return original;
        if (worktree is null) return original;
        var oldHead = GoalWorktrees.ResolveRequiredRef(worktree, "HEAD");
        var merged = GoalBranchMainMerge.TryMergeMainIntoGoalBranch(executionDirectory, goal.Id,
            ConductorDriver.CreateAdditiveConflictMergeOptions(kernel, goal, conductEventsLogPath), integrationBranch);
        if (merged.Status != GoalWorktreeRebaseStatus.Rebased)
            return merged.Status == GoalWorktreeRebaseStatus.Failed
                ? original with { Message = original.Message + Environment.NewLine + merged.Message } : original;
        var newHead = GoalWorktrees.ResolveRequiredRef(worktree, "HEAD");
        if (newHead == oldHead) return original;
        return BuildAndBindResolvedCandidate(goal, worktree, oldHead, newHead, original);
    }

    private DeveloperBranchIntegrationResult BuildAndBindResolvedCandidate(Goal goal, string worktree,
        string oldHead, string newHead, DeveloperBranchIntegrationResult original,
        GoalWorktrees.PendingAdditiveMergeValidation? pending = null)
    {
        // Retightening can add one commit after the merge. Bind receipts to the final head,
        // but derive the integrated main identity from the actual merge's second parent.
        var mergeRevision = newHead;
        var subject = GitCli.Run(worktree, "log", "-1", "--format=%s", newHead);
        if (subject.Succeeded && subject.Output.Trim() == SourceSizeRatchetRetightener.CommitSubject)
            mergeRevision = newHead + "^";
        var parents = GitCli.Run(worktree, "rev-list", "--parents", "-n", "1", mergeRevision);
        var ids = parents.Output.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        OrchestratorBuildCheckResult check;
        if (!parents.Succeeded || ids.Length != 3 || ids[1] != oldHead)
            check = new(false, -1, "Resolved merge parent identities could not be verified.");
        else
        {
            try
            {
                using var qos = statePath is null ? null : HostedVerifierRunQos.Begin(statePath);
                check = buildCheck is null ? BuildChangedProjects(worktree, oldHead, newHead, projectHomeDirectory) : buildCheck(worktree);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            { check = new(false, -1, "Build check failed: " + exception.Message); }
        }
        if ((!check.Ran || check.ExitCode != 0) && !ManifestCommandBuildCheck.IsNoBuildDeclared(check))
        {
            var restored = TryRestore(worktree, goal.Id, oldHead, newHead);
            if (restored) pending?.Complete();
            var output = VerificationTextBounds.BoundText(check.Output, path: null);
            return original with { Message = original.Message + Environment.NewLine + output +
                (restored ? "" : Environment.NewLine + "Compare-and-swap reset did not restore the original head; operator recovery required.") };
        }
        if (pending is not null && ReadTrunkAncestry(worktree, newHead) is not true)
            return new(DeveloperBranchIntegrationStatus.Failed,
                $"Could not confirm that the built ratchet merge contains current {integrationBranch}; dispatch is held.", []);
        ResolvedCandidateObligationRebinder.Rebind(kernel, goal, newHead);
        pending?.Complete();
        return new(DeveloperBranchIntegrationStatus.Integrated,
            $"Conductor integrated main by ratchet ceiling conflict resolution at {newHead}." +
                (ManifestCommandBuildCheck.IsNoBuildDeclared(check) ? Environment.NewLine + check.Output : ""), original.ConflictPaths,
            OriginalCandidateSha: oldHead, IntegratedMainSha: ids[2], ResultingCandidateSha: newHead);
    }

    private bool? ReadTrunkAncestry(string worktree, string candidate)
    {
        var result = GitCli.Run(worktree, "merge-base", "--is-ancestor", $"refs/heads/{integrationBranch}", candidate);
        if (!result.ProcessStarted || result.DrainTimedOut || !string.IsNullOrWhiteSpace(result.Error))
            return null;
        return result.ExitCode switch { 0 => true, 1 => false, _ => null };
    }

    internal static GoalWorktreeRebaseResult MergeMainBeforeLanding(
        AgentOrchestratorKernel kernel, string executionDirectory, Goal goal,
        AdditiveConflictMergeOptions options, string integrationBranch)
    {
        var result = GoalBranchMainMerge.TryMergeMainIntoGoalBranch(executionDirectory, goal.Id, options,
            integrationBranch, out var pending);
        if (result.Status == GoalWorktreeRebaseStatus.Rebased && result.Detail == GoalWorktrees.AdditiveMergeCompletedDetail)
        {
            var worktree = GoalWorktrees.TryResolve(executionDirectory, goal.Id)
                ?? throw new InvalidOperationException("Resolved goal worktree disappeared before obligation rebind.");
            var head = GoalWorktrees.ResolveRequiredRef(worktree, "HEAD");
            if (pending is not null && pending.CandidateHead != head)
                return new(GoalWorktreeRebaseStatus.Failed, result.BranchName,
                    "The additive merge candidate changed before obligation rebinding.", [], null);
            ResolvedCandidateObligationRebinder.Rebind(kernel, goal, head);
            pending?.Complete();
        }
        return result;
    }

    internal static OrchestratorBuildCheckResult BuildChangedProjects(string worktree, string oldHead, string newHead,
        string? projectHomeDirectory = null) => BuildChangedProjects(worktree, oldHead, newHead,
            projectHomeDirectory, OrchestratorBuildEvidenceCheck.RunDefault, ManifestCommandBuildCheck.RunCommand);

    internal static OrchestratorBuildCheckResult BuildChangedProjects(string worktree, string oldHead, string newHead,
        string? projectHomeDirectory, Func<OrchestratorBuildCheckRequest, OrchestratorBuildCheckResult> dotnetBuild,
        Func<string[], string, TimeSpan, GoalAcceptanceVerifier.CommandResult> commandRunner)
    {
        var (paths, error, _) = ReadBuildScopePaths(worktree, oldHead, newHead);
        if (paths is null) return new(false, -1, "Could not determine build scope: " + error);
        var projects = WorkerBuildEvidenceRequirement.FindRequiredProjects(worktree, AgentRole.Developer, paths, []);
        return projects.Count == 0
            ? ManifestCommandBuildCheck.Run(worktree, projectHomeDirectory, TimeSpan.FromMinutes(7), commandRunner)
            : dotnetBuild(new(worktree, projects, TimeSpan.FromMinutes(7)));
    }

    internal static (string[]? Paths, string? Error, CommitPairDecline? Decline) ReadBuildScopePaths(
        string worktree, string oldHead, string newHead)
    {
        var result = CommitPairChangedPathsReader.ReadOrLaunch(worktree, oldHead, newHead,
            CommitPairRenameHandling.Default, CommitPairListingFormat.Nul,
            () => GitCli.Run(worktree, "diff", "--name-only", "-z", oldHead, newHead));
        if (result.Paths is { } paths) return (paths, null, null);
        var diff = result.Git!.Value;
        if (!diff.Succeeded) return (null, diff.Error, result.Decline);
        return (diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries), null, result.Decline);
    }

    internal static bool TryRestore(string worktree, GoalId goalId, string oldHead, string newHead)
    {
        var branch = "refs/heads/" + GoalWorktrees.BranchName(goalId);
        var attached = GitCli.Run(worktree, "symbolic-ref", "HEAD");
        if (!attached.Succeeded || attached.Output.Trim() != branch) return false;
        // Never overwrite a successor head: update-ref's old-value argument is the CAS guard.
        var resetRef = GitCli.Run(worktree, "update-ref", branch, oldHead, newHead);
        if (!resetRef.Succeeded) return false;
        var resetTree = GitCli.Run(worktree, "reset", "--hard");
        return resetTree.Succeeded && GoalWorktrees.ResolveRequiredRef(worktree, "HEAD") == oldHead &&
            !GitCli.IsWorktreeDirty(worktree);
    }
}
