using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Owns integration rounds for candidate heads. The journal is authoritative; the git marker
// only allows the dispatcher to recognize the merge that this round has actually started.
internal sealed partial class ConductorConflictIntegration(
    AgentOrchestratorKernel kernel, string executionDirectory, string integrationBranch,
    Func<GoalId, TaskId, string, RetryRoundKind?, RetryCause, TaskSpec> retry,
    Func<Goal, DeveloperBranchIntegrationResult> inner,
    Func<string, OrchestratorBuildCheckResult>? buildCheck = null,
    Func<string, string?>? objectiveReader = null, string? projectHomeDirectory = null,
    Func<string, string[], GitCli.GitResult>? restoreGit = null,
    Func<string, string[], GitCli.GitResult>? mergeGit = null, string? statePath = null)
{
    internal const string OperationName = "conductor:conflict-integration";
    private const string BlockerRetryOperation = "conductor:conflict-round-blocker-retry";
    private const string BriefScopePermission = "You may also edit files covered by these task brief scope entries:";
    private sealed record Round(string OriginalHead, string MainSha, string[] ConflictPaths,
        string DeveloperTaskId, string[] LandingGoalPrefixes, DateTimeOffset? RetryAt = null, bool Admitted = false,
        string? BuildCheck = null, string? RoundId = null, ScopeDecision[]? ScopeDecisions = null,
        bool ScopeRequired = false, AdmissionScope? Admission = null, bool QueuedDispatch = false,
        string? DriftNote = null, DateTimeOffset? DriftNoteRetryAt = null, PendingAdoption? Adoption = null,
        bool MainDriftRetired = false);
    private sealed record PendingAdoption(string CandidateSha, string PreservedRef, string[] OutsidePaths,
        string Question, string Escalation);
    private sealed record CandidateScope(string[] MergePaths, PathDiff[] Changes, PathDiff[] Outside);
    private sealed record PathDiff(string Path, string Added, string Deleted);
    private sealed record CandidateValidation(string? Failure = null, string? BuildCheck = null, PathDiff[]? Outside = null);
    private sealed record RoundNotes(string MergeBase, string Diff);
    private sealed record BlockerRetryClaim(string DeveloperTaskId, DateTimeOffset? RetryAt = null,
        DateTimeOffset? OriginalRetryAt = null, AdmissionScope? Admission = null);

    internal (bool Started, string Detail) TryRecord(Goal goal)
    {
        var worktree = GoalWorktrees.TryResolve(executionDirectory, goal.Id);
        if (worktree is null || !Directory.Exists(worktree)) return (false, "worktree missing");
        RetireStaleRound(goal, worktree, "record");
        var status = GitCli.InspectWorktreeStatus(worktree);
        if (!status.Succeeded) return (false, "worktree status unavailable: " + status.Error);
        if (status.IsDirty) return (false, "dirty worktree");
        if (ReadRef(worktree, "MERGE_HEAD") is not null) return (false, "merge already in progress");
        var attached = GitCli.Run(worktree, "symbolic-ref", "--quiet", "HEAD");
        if (!attached.Succeeded || attached.DrainTimedOut || attached.Output.Trim() != "refs/heads/" + GoalWorktrees.BranchName(goal.Id))
            return (false, "detached or unexpected branch");
        var original = ReadRevision(worktree, "HEAD").Trim();
        var main = ReadRevision(worktree, integrationBranch + "^{commit}").Trim();
        var journal = GoalOperationJournal.Read(executionDirectory, goal.Id);
        if (PriorRoundsBlockingRetry(journal, original, main).Any(recorded => recorded.OriginalHead == original))
            return (false, "repeat conflict on unchanged candidate");
        var developer = goal.Tasks.LastOrDefault(task => task.RequiredRole == AgentRole.Developer && task.Status == WorkTaskStatus.Completed);
        if (developer is null) return (false, "no completed Developer task");
        if (!goal.Tasks.SkipWhile(task => task.Id != developer.Id).Skip(1).Any(task => task.RequiredRole == AgentRole.Tester))
            return (false, "no Tester task after completed Developer");
        var tree = new WorkerGitContext().ReadReviewerMergeTreeStatus(worktree, main, original);
        if (tree.Truncated) return (false, "conflict path set truncated");
        if (tree.IsClean)
        {
            Run(worktree, [.. Identity, "merge", "--no-ff", "--no-edit", "-m",
                $"Integrate {integrationBranch} into {GoalWorktrees.BranchName(goal.Id)} before acceptance", main]);
            ResolvedCandidateObligationRebinder.Rebind(kernel, goal, ReadRevision(worktree, "HEAD").Trim());
            return (true, "merged main cleanly");
        }
        var paths = tree.ConflictPaths.Order(StringComparer.Ordinal).ToArray();
        var notes = BuildNote(worktree, original, main, paths, objectiveReader ?? ReadObjective, out var prefixes);
        var instruction = RenderConflictRoundInstruction(worktree, paths, original, main, notes.MergeBase,
            CaptureBriefScope(goal, developer));
        var round = new Round(original, main, paths, developer.Id.Value, prefixes, RoundId: Guid.NewGuid().ToString("N"));
        Save(goal, round, GoalOperationStatus.Begin);
        try
        {
            var task = retry(goal.Id, developer.Id, notes.Diff, RetryRoundKind.Standard, RetryCause.MainDriftConflict);
            Save(goal, round with { RetryAt = task.LatestRetryAt }, GoalOperationStatus.Begin);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Save(goal, round, GoalOperationStatus.Failed);
            return (false, "Developer retry failed: " + exception.Message);
        }
        kernel.RecordTaskNote(goal.Id, developer.Id, instruction);
        return (true, "conductor integration recorded; Developer retried for " + string.Join(", ", paths));
    }

    internal DeveloperBranchIntegrationResult IntegrateMainBeforeDeveloperDispatch(Goal goal) =>
        IntegrateMainBeforeDeveloperDispatch(goal, receipt: null);

    internal DeveloperBranchIntegrationResult IntegrateMainBeforeDeveloperDispatch(Goal goal, MainDriftReceipt? receipt)
    {
        ReconcileScopeRequirements(goal);
        var worktree = GoalWorktrees.TryResolve(executionDirectory, goal.Id);
        var round = worktree is null ? null : OpenRound(goal);
        if (round?.Adoption is { } adoption && worktree is not null)
        {
            if (RaiseScopeWait(goal, worktree, round, adoption.Question))
                return new(DeveloperBranchIntegrationStatus.Failed, adoption.Question, round.ConflictPaths);
            round = null;
        }
        var task = goal.Tasks.FirstOrDefault(item => item.RequiredRole == AgentRole.Developer && item.Status == WorkTaskStatus.Assigned);
        if (round is { Admitted: true, RoundId: { } roundId } && worktree is not null &&
            task?.Id.Value == round.DeveloperTaskId && task.PendingRetryCause == RetryCause.MainDriftConflict &&
            task.LatestRetryAt is { } retryAt && FindBlockerRetry(goal, roundId) is { } claim &&
            claim.DeveloperTaskId == task.Id.Value && claim.RetryAt == retryAt &&
            ConductorConflictIntegrationMarker.AdmitsBlockerRetry(task, worktree, claim.OriginalRetryAt, round.OriginalHead, round.MainSha) &&
            ReadRef(worktree, "refs/heads/" + GoalWorktrees.BranchName(goal.Id)) == round.OriginalHead)
        {
            // Resume the recorded merge even if main has advanced since its original admission.
            var resumed = round with { RetryAt = retryAt, Admission = claim.Admission };
            if (!IsCurrentAdmission(resumed, task))
            {
                if (NeedsScopeDecision(goal, round, task)) return RequireScope(goal, worktree, round);
                resumed = resumed with { Admission = CaptureAdmissionScope(goal, task, round) };
                SaveBlockerRetry(goal, roundId, claim with { Admission = resumed.Admission });
                RecordAdmittedScopeNote(goal, task, round, resumed.Admission!);
                ReconcileBriefScopeInstruction(goal, task, round, resumed.Admission!);
            }
            if (resumed.DriftNote is null)
                RecordAdmittedDriftNote(goal, task, AdmittedDriftNote(goal, resumed, receipt));
            return AdmittedResult(round, resumed.Admission!);
        }
        if (round is not null && worktree is not null) round = RetireStaleRound(goal, worktree, "dispatch", round);
        if (round is not null && task?.Id.Value == round.DeveloperTaskId && worktree is not null &&
            ReadRef(worktree, "HEAD") == round.OriginalHead && ReadRef(worktree, integrationBranch) == round.MainSha)
        {
            var captured = IsCurrentAdmission(round, task);
            if (!captured && NeedsScopeDecision(goal, round, task))
                return RequireScope(goal, worktree, round);
            if (!captured && round.RetryAt != task.LatestRetryAt &&
                (task.PendingRetryCause == RetryCause.MainDriftConflict ||
                 (task.PendingRetryCause == RetryCause.EnvironmentApparatusFailure && task.LatestRetryAt > round.RetryAt)) &&
                HasScopeDecision(round))
            {
                round = round with { RetryAt = task.LatestRetryAt, Admitted = false, Admission = null };
                Save(goal, round, GoalOperationStatus.Begin);
            }
        }
        if (round is null || worktree is null || task is null || task.Id.Value != round.DeveloperTaskId ||
            (!round.QueuedDispatch && (round.RetryAt is null ||
                (task.PendingRetryCause != RetryCause.MainDriftConflict && round.ScopeDecisions is not { Length: > 0 }))) ||
            task.LatestRetryAt != round.RetryAt ||
            ReadRef(worktree, "HEAD") != round.OriginalHead || ReadRef(worktree, integrationBranch) != round.MainSha)
        {
            if (worktree is not null) RetireStaleRound(goal, worktree, "dispatch");
            var guarded = inner(goal);
            if (task is null || worktree is null || TryRecordQueued(goal, task, worktree, guarded, receipt) is not { } queued)
                return guarded;
            if (NeedsScopeDecision(goal, queued.Round, task))
                return RequireScope(goal, worktree, queued.Round);
            return StartAdmissionMerge(goal, task, worktree, queued.Round, guarded, receipt, queued.Notes);
        }
        if (ReadRef(worktree, "MERGE_HEAD") == round.MainSha)
            return Admit(goal, task, worktree, round, receipt);
        var result = inner(goal);
        if (result.Status != DeveloperBranchIntegrationStatus.Conflict || !SamePaths(result.ConflictPaths, round.ConflictPaths))
            return result;
        return StartAdmissionMerge(goal, task, worktree, round, result, receipt);
    }

    internal void ReconcileOpenRound(Goal goal)
    {
        ReconcileScopeRequirements(goal);
        TryRedispatchMisreportedBlocker(goal);
    }

    internal bool TryRedispatchMisreportedBlocker(Goal goal)
    {
        if (goal.Status is GoalStatus.Completed or GoalStatus.Failed or GoalStatus.Cancelled or GoalStatus.Superseded or GoalStatus.Parked ||
            !goal.Tasks.Any(task => task.RequiredRole == AgentRole.Developer && task.Status == WorkTaskStatus.Failed))
            return false;

        try
        {
            if (OpenRound(goal) is not { Admitted: true, Adoption: null, RoundId: { } roundId } round ||
                goal.Tasks.FirstOrDefault(task => task.Id.Value == round.DeveloperTaskId) is not { } developer ||
                FindBlockerRetry(goal, roundId) is not null ||
                developer.LatestRetryAt != round.RetryAt ||
                GoalWorktrees.TryResolve(executionDirectory, goal.Id) is not { } worktree ||
                !ConductorConflictRoundBlockerClassifier.BlamesOwnRound(developer, round.DeveloperTaskId, round.Admitted,
                    round.MainSha, round.ConflictPaths, worktree, path => ReadRef(path, "MERGE_HEAD"), out var blocker) ||
                ReadRef(worktree, "HEAD") != round.OriginalHead)
                return false;

            var mergeBase = MergeBaseId(worktree, round.OriginalHead, round.MainSha);
            var instruction = RenderConflictRoundInstruction(worktree, round.ConflictPaths, round.OriginalHead,
                round.MainSha, mergeBase, CaptureBriefScope(goal, developer));
            var note = instruction + "\nThe previous result wrongly reported this round's own merge markers as pre-existing: " + blocker;
            if (round.DriftNote is { } driftNote)
                note += "\n\n" + driftNote;
            var claim = new BlockerRetryClaim(developer.Id.Value, OriginalRetryAt: developer.LatestRetryAt);
            if (!TryClaimBlockerRetry(goal, roundId, claim)) return false;

            try
            {
                var retried = retry(goal.Id, developer.Id, note, RetryRoundKind.Standard, RetryCause.MainDriftConflict);
                SaveBlockerRetry(goal, roundId, claim with { RetryAt = retried.LatestRetryAt });
                kernel.RecordTaskNote(goal.Id, developer.Id, note);
                return true;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                kernel.RecordGoalPolicyDecision(goal.Id, $"Conflict round {roundId} blocker retry failed: {exception.Message}");
                return false;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            return false;
        }
    }

    private bool TryClaimBlockerRetry(Goal goal, string roundId, BlockerRetryClaim claim)
    {
        var prefix = OperatingSystem.IsWindows() ? @"Global\mcg-" : "mcg-";
        using var mutex = new Mutex(false, $"{prefix}conflict-round-blocker-retry-{goal.Id.Value}-{roundId}");
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(1))) return false; }
        catch (AbandonedMutexException) { /* Re-read the journal after acquiring ownership. */ }
        try
        {
            if (FindBlockerRetry(goal, roundId) is not null) return false;
            SaveBlockerRetry(goal, roundId, claim);
            return true;
        }
        finally { mutex.ReleaseMutex(); }
    }

    private BlockerRetryClaim? FindBlockerRetry(Goal goal, string roundId) =>
        FindBlockerRetry(GoalOperationJournal.Read(executionDirectory, goal.Id), roundId);

    private static BlockerRetryClaim? FindBlockerRetry(GoalOperationJournalSummary journal, string roundId) =>
        journal.Entries.LastOrDefault(entry =>
            entry.Operation == BlockerRetryOperation && entry.OperationInstanceId == roundId) is { } entry
            ? JsonSerializer.Deserialize<BlockerRetryClaim>(entry.Detail ?? "null") ??
                throw new InvalidOperationException("Malformed conflict-round blocker retry claim.")
            : null;

    private void SaveBlockerRetry(Goal goal, string roundId, BlockerRetryClaim claim) =>
        GoalOperationJournal.Completed(executionDirectory, goal, BlockerRetryOperation, JsonSerializer.Serialize(claim),
            operationInstanceId: roundId);

    internal static bool AdmitsBlockerRetry(string executionDirectory, Goal goal, TaskSpec task, string worktree)
    {
        if (task.RequiredRole != AgentRole.Developer || task.PendingRetryCause != RetryCause.MainDriftConflict ||
            task.LatestRetryAt is null) return false;
        try
        {
            var journal = GoalOperationJournal.Read(executionDirectory, goal.Id);
            return OpenRound(goal, journal) is { Admitted: true, RoundId: { } roundId } round &&
                task.Id.Value == round.DeveloperTaskId &&
                FindBlockerRetry(journal, roundId) is { } claim &&
                CurrentBlockerRetryAdmission(round, task, claim) is not null &&
                ConductorConflictIntegrationMarker.AdmitsBlockerRetry(task, worktree, claim.OriginalRetryAt, round.OriginalHead, round.MainSha);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            return false;
        }
    }

    private static Round? CurrentBlockerRetryAdmission(Round round, TaskSpec task, BlockerRetryClaim? claim)
    {
        if (claim?.Admission is null || claim.DeveloperTaskId != task.Id.Value || claim.RetryAt != task.LatestRetryAt)
            return null;
        var resumed = round with { RetryAt = claim.RetryAt, Admission = claim.Admission };
        return IsCurrentAdmission(resumed, task) ? resumed : null;
    }

    private Round AdmissionForTask(Goal goal, Round round, TaskSpec task) =>
        round.RoundId is { } roundId && task.PendingRetryCause == RetryCause.MainDriftConflict &&
        task.LatestRetryAt is not null && !IsCurrentAdmission(round, task)
            ? CurrentBlockerRetryAdmission(round, task, FindBlockerRetry(goal, roundId)) ?? round
            : round;

    private (Round Round, RoundNotes Notes)? TryRecordQueued(Goal goal, TaskSpec task, string worktree,
        DeveloperBranchIntegrationResult result, MainDriftReceipt? receipt)
    {
        if (result.Status != DeveloperBranchIntegrationStatus.Conflict || result.ConflictPaths.Count == 0)
            return null;

        // The pre-Tester structural check validates the Developer's resolution commit.
        if (!goal.Tasks.SkipWhile(candidate => candidate.Id != task.Id).Skip(1).Any(candidate => candidate.RequiredRole == AgentRole.Tester))
            return null;

        var status = GitCli.InspectWorktreeStatus(worktree);
        if (!status.Succeeded || status.IsDirty || ReadRef(worktree, "MERGE_HEAD") is not null)
            return null;
        var attached = GitCli.Run(worktree, "symbolic-ref", "--quiet", "HEAD");
        if (!attached.Succeeded || attached.DrainTimedOut || attached.Output.Trim() != "refs/heads/" + GoalWorktrees.BranchName(goal.Id))
            return null;
        var original = ReadRef(worktree, "HEAD");
        var main = ReadRef(worktree, integrationBranch);
        if (original is null || main is null)
            return null;

        // The retry cause alone does not authorize a queued admission.
        if (task.PendingRetryCause == RetryCause.MainDriftConflict &&
            (receipt is not { HasDrift: true } || !MainDriftDeveloperRoute.IsCurrent(receipt, goal.Id, main, original)))
            return null;

        var journal = GoalOperationJournal.Read(executionDirectory, goal.Id);
        foreach (var recorded in PriorRoundsBlockingRetry(journal, original, main))
        {
            if (recorded.OriginalHead == original)
                return null;

            // A journaled conflict retry belongs to its recorded round, even after retirement.
            if (task.PendingRetryCause == RetryCause.MainDriftConflict && task.LatestRetryAt is { } retryAt &&
                recorded.DeveloperTaskId == task.Id.Value &&
                (recorded.RetryAt == retryAt || (recorded.RoundId is { } roundId &&
                    FindBlockerRetry(journal, roundId) is { } claim && claim.DeveloperTaskId == task.Id.Value &&
                    claim.RetryAt == retryAt)))
                return null;
        }

        // The guard result carries paths without a completeness flag. Check them against the candidate merge tree.
        ReviewerMergeTreeStatus tree;
        try { tree = new WorkerGitContext().ReadReviewerMergeTreeStatus(worktree, main, original); }
        catch (ReviewerMergeTreeStatusException) { return null; }
        if (tree.IsClean || tree.Truncated || !SamePaths(tree.ConflictPaths, result.ConflictPaths))
            return null;

        var paths = result.ConflictPaths.Order(StringComparer.Ordinal).ToArray();
        var notes = BuildNote(worktree, original, main, paths, objectiveReader ?? ReadObjective, out var prefixes);
        var round = new Round(original, main, paths, task.Id.Value, prefixes, RetryAt: task.LatestRetryAt,
            RoundId: Guid.NewGuid().ToString("N"), QueuedDispatch: true);
        Save(goal, round, GoalOperationStatus.Begin);
        return (round, notes);
    }

    private static IEnumerable<Round> PriorRoundsBlockingRetry(GoalOperationJournalSummary journal, string original, string main)
    {
        var entries = journal.Entries.Where(entry => entry.Operation == OperationName)
            .Select(entry => (entry.Status, Round: ReadRound(entry))).ToArray();
        var driftRetired = entries
            .Where(entry => entry.Status == GoalOperationStatus.Failed && entry.Round.MainDriftRetired &&
                entry.Round.OriginalHead == original && entry.Round.MainSha != main && entry.Round.RoundId is not null)
            .Select(entry => entry.Round.RoundId).ToHashSet(StringComparer.Ordinal);
        // Begin records remain in the journal after retirement. Exempt the whole retired identity.
        return entries.Select(entry => entry.Round).Where(round => !driftRetired.Contains(round.RoundId));
    }

    private DeveloperBranchIntegrationResult StartAdmissionMerge(
        Goal goal, TaskSpec task, string worktree, Round round, DeveloperBranchIntegrationResult result,
        MainDriftReceipt? receipt, RoundNotes? queuedNotes = null)
    {
        // Recheck after the inner guard: an inner integration or a moved ref cannot authorize this merge.
        if (ReadRef(worktree, "HEAD") != round.OriginalHead || ReadRef(worktree, integrationBranch) != round.MainSha || GitCli.IsWorktreeDirty(worktree))
        {
            RetireStaleRound(goal, worktree, "dispatch");
            return result;
        }
        string[] mergeArgs = [.. Identity, "-c", "merge.conflictStyle=diff3", "merge", "--no-ff", "--no-commit", round.MainSha];
        var merge = mergeGit is null ? GitCli.Run(worktree, mergeArgs) : mergeGit(worktree, mergeArgs);
        var paths = Run(worktree, "diff", "--name-only", "--diff-filter=U", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (!merge.ProcessStarted || merge.DrainTimedOut || merge.ExitCode != 1 || ReadRef(worktree, "MERGE_HEAD") != round.MainSha || !SamePaths(paths, round.ConflictPaths))
        {
            if (ReadRef(worktree, "MERGE_HEAD") is not null)
            {
                var restored = Restore(worktree, goal, round, candidate: null);
                if (restored.StaleHead is { } head)
                {
                    Retire(goal, round, head, "dispatch");
                    ConductorConflictIntegrationMarker.Remove(worktree);
                    return result;
                }
                if (!restored.Restored)
                    throw new InvalidOperationException("Conductor integration admission failed to restore the candidate.");
            }
            if (ReadRef(worktree, "HEAD") != round.OriginalHead || GitCli.IsWorktreeDirty(worktree))
                throw new InvalidOperationException("Conductor integration admission failed to restore the candidate.");
            return result;
        }
        return Admit(goal, task, worktree, round, receipt, queuedNotes);
    }

    internal string? Validate(Goal goal)
    {
        var round = OpenRound(goal);
        if (round is null || !round.Admitted) return null;
        var worktree = GoalWorktrees.TryResolve(executionDirectory, goal.Id)
            ?? throw new InvalidOperationException("Admitted integration worktree disappeared.");
        if (round.Adoption is { } pending)
            return RaiseScopeWait(goal, worktree, round, pending.Question) ? pending.Escalation : null;
        var task = goal.Tasks.FirstOrDefault(item => item.Id.Value == round.DeveloperTaskId);
        if (task is not null) round = AdmissionForTask(goal, round, task);
        var candidate = ReadRevision(worktree, "HEAD").Trim();
        CandidateValidation validation;
        try { validation = ValidateCandidate(worktree, goal.Id.Value, round, candidate); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        { validation = new("validation unavailable: " + exception.Message); }
        if (validation.Failure is null)
        {
            Save(goal, round with { BuildCheck = validation.BuildCheck }, GoalOperationStatus.Completed);
            ConductorConflictIntegrationMarker.Remove(worktree);
            return null;
        }
        var restored = Restore(worktree, goal, round, candidate);
        ConductorConflictIntegrationMarker.Remove(worktree);
        if (validation.Outside is { } outside && restored is { Restored: true, PreservedRef: { } preservedRef })
        {
            var roundId = round.RoundId ?? Guid.NewGuid().ToString("N");
            var briefScope = task is null ? [] : BriefScopeEntries(task);
            var paths = outside.Select(path => new ConductorConflictIntegrationScopeWait.OutsidePathStat(
                path.Path, path.Added, path.Deleted, IsWithinBriefScope(path.Path, briefScope))).ToArray();
            var question = ConductorConflictIntegrationScopeWait.Render(goal.Id.Value, roundId, round.OriginalHead,
                round.MainSha, candidate, preservedRef, paths);
            var escalation = ValidationFailure(round, validation.Failure,
                $"branch restored to {round.OriginalHead[..12]}" + PreservationDetail(candidate, preservedRef) +
                "; use integration-scope to decide whether to adopt the preserved candidate");
            round = round with
            {
                RoundId = roundId,
                Admission = round.RoundId is null && round.Admission is { } legacyAdmission
                    ? legacyAdmission with { RoundId = roundId } : round.Admission,
                BuildCheck = validation.BuildCheck,
                ScopeRequired = true,
                Adoption = new(candidate, preservedRef, outside.Select(path => path.Path).ToArray(), question, escalation)
            };
            Save(goal, round, GoalOperationStatus.Begin);
            return RaiseScopeWait(goal, worktree, round, question) ? escalation : null;
        }
        if (restored.StaleHead is { } staleHead) Retire(goal, round, staleHead, "restore");
        else Save(goal, round, GoalOperationStatus.Failed);
        var restoreDetail = restored switch
        {
            { PreservationFailure: { } error } => $"candidate preservation failed ({error}); branch restore skipped for rejected candidate {candidate}; operator recovery required",
            { StaleHead: { } head } => $"conductor integration round stale; branch preserved at {head} (original {round.OriginalHead})",
            { Restored: true } => $"branch restored to {round.OriginalHead[..12]}",
            { RestoreFailure: { } error } => $"branch restore failed ({error}); operator recovery required",
            _ => "compare-and-swap restore failed; operator recovery required"
        };
        if (restored is { PreservedRef: not null, StaleHead: not null })
            restoreDetail += "; branch restore did not complete; operator recovery required";
        return ValidationFailure(round, validation.Failure, restoreDetail + PreservationDetail(candidate, restored.PreservedRef) +
            "; the operator integrates main into the goal branch");
    }

    private static string ValidationFailure(Round round, string failure, string detail) =>
        $"pre-landing rebase conflict ({string.Join(", ", round.ConflictPaths)}); conductor integration failed: {failure}; {detail}";

    private static string PreservationDetail(string candidate, string? reference) => reference is null ? "" :
        $"; rejected candidate {candidate} preserved at {reference}; the candidate tree is available for adoption by merging or cherry-picking {reference}";

    private CandidateValidation ValidateCandidate(string worktree, string goalId, Round round, string head)
    {
        if (ReadRef(worktree, "MERGE_HEAD") is not null) return new("merge still in progress");
        var ancestry = CommitPairReadMemo.Shared.IsAncestor(worktree, round.OriginalHead, head);
        if (!ancestry.Value || ancestry.UncacheableCommand is { DrainTimedOut: true })
            throw new InvalidOperationException($"git merge-base --is-ancestor {round.OriginalHead} {head}: {ancestry.UncacheableCommand?.Error}");
        var commits = Run(worktree, "rev-list", "--first-parent", "--reverse", round.OriginalHead + ".." + head)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (commits.Length == 0) return new("merge parent check: no resolution commit");
        var parents = Run(worktree, "rev-list", "--parents", "-n", "1", commits[0]).Trim().Split(' ');
        if (parents.Length != 3 || parents[1] != round.OriginalHead || parents[2] != round.MainSha)
            return new("merge parent check: expected exactly original head and recorded main");
        var scope = ReadCandidateScope(worktree, goalId, round, head);
        if (scope is null) return new("scope check: could not read original merge tree");
        var scopeFailure = scope.Outside.Length == 0 ? null :
            "scope check: changed outside recorded paths: " + string.Join(", ", scope.Outside.Select(path => path.Path));

        var otherFailure = CheckCandidateContents(worktree, head, scope);
        if (otherFailure is not null) return new(WithScopeFailure(otherFailure));
        if (scopeFailure is not null && commits[0] != head)
            return new(WithScopeFailure("merge parent check: candidate has commits after the resolution merge"));
        using var qos = statePath is null ? null : HostedVerifierRunQos.Begin(statePath);
        var build = buildCheck is null ? RatchetConflictDispatchIntegration.BuildChangedProjects(worktree, round.OriginalHead, head, projectHomeDirectory) : buildCheck(worktree);
        var buildOutput = VerificationTextBounds.BoundText(build.Output, path: null);
        if ((!build.Ran || build.ExitCode != 0) && !ManifestCommandBuildCheck.IsNoBuildDeclared(build))
            return new(WithScopeFailure("build check: " + buildOutput));
        if (ReadRef(worktree, "HEAD") != head) return new(WithScopeFailure("candidate moved during build check"));
        if (scopeFailure is null) return new(BuildCheck: buildOutput);
        if (ReadRef(worktree, "MERGE_HEAD") is not null || GitCli.IsWorktreeDirty(worktree))
            return new(WithScopeFailure("resolution worktree changed during build check"));
        return new(scopeFailure, buildOutput, scope.Outside);

        string WithScopeFailure(string failure) => scopeFailure is null ? failure : scopeFailure + "; " + failure;
    }

    private static CandidateScope? ReadCandidateScope(string worktree, string goalId, Round round, string head)
    {
        var mergeTree = GitCli.Run(worktree, "merge-tree", "--write-tree", round.OriginalHead, round.MainSha);
        var tree = mergeTree.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (mergeTree.DrainTimedOut || mergeTree.ExitCode is not (0 or 1) || tree is null || !FullSha(tree))
            return null;
        var admission = ValidatedAdmissionScope(goalId, round);
        var mergePaths = round.ConflictPaths.Concat(admission?.Paths ?? []).ToArray();
        var briefScope = admission?.BriefScope ?? [];
        // Disabling rename detection accounts for both paths in a move and keeps each numstat record self-contained.
        var changes = Run(worktree, "diff", "--numstat", "--no-renames", "--no-ext-diff", "--no-textconv", "-z", tree, head)
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(record =>
            {
                var fields = record.Split('\t', 3);
                return new PathDiff(fields[2], fields[0], fields[1]);
            }).ToArray();
        // Anchor the goal paths to the recorded original head so the candidate cannot widen its own scope.
        var mergeBase = MergeBaseId(worktree, round.OriginalHead, round.MainSha);
        var goalPaths = Run(worktree, "diff", "--name-only", "--no-renames", "--no-ext-diff", "-z", mergeBase, round.OriginalHead)
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var admitted = mergePaths.Concat(goalPaths).ToHashSet(StringComparer.Ordinal);
        var outside = changes.Where(change => !admitted.Contains(change.Path) &&
            !IsWithinBriefScope(change.Path, briefScope)).ToArray();
        return new(mergePaths, changes, outside);
    }

    private static string? CheckCandidateContents(string worktree, string head, CandidateScope scope)
    {
        if (GitCli.IsWorktreeDirty(worktree)) return "resolution worktree is dirty";
        var paths = scope.Outside.Length == 0 ? scope.MergePaths : scope.MergePaths.Concat(scope.Changes.Select(change => change.Path));
        foreach (var path in paths.Distinct(StringComparer.Ordinal))
        {
            // Deletions, directories, and submodule links have no blob to scan.
            if (Run(worktree, "--literal-pathspecs", "ls-tree", "--format=%(objecttype)", head, "--", path).Trim() != "blob")
                continue;
            var lines = Run(worktree, "show", head + ":" + path).ReplaceLineEndings("\n").Split('\n');
            if (lines.Any(line => line.StartsWith("<<<<<<< ", StringComparison.Ordinal) || line.StartsWith("||||||| ", StringComparison.Ordinal) ||
                line.StartsWith(">>>>>>> ", StringComparison.Ordinal) || line == "======="))
                return "conflict marker check: " + path;
        }
        return null;
    }

    private DeveloperBranchIntegrationResult Admit(Goal goal, TaskSpec task, string worktree, Round round,
        MainDriftReceipt? receipt, RoundNotes? queuedNotes = null)
    {
        var driftNote = round.DriftNote ?? AdmittedDriftNote(goal, round, receipt);
        if (round.QueuedDispatch && task.PendingRetryCause != RetryCause.MainDriftConflict && driftNote is not null)
        {
            var feedback = task.AcceptedRetryFeedback is { } prior ? driftNote + "\n\n" + prior.Message : driftNote;
            task = retry(goal.Id, task.Id, feedback, RetryRoundKind.Standard, RetryCause.MainDriftConflict);
            round = round with { RetryAt = task.LatestRetryAt, DriftNoteRetryAt = task.LatestRetryAt };
        }
        var admission = IsCurrentAdmission(round, task) ? round.Admission! : CaptureAdmissionScope(goal, task, round);
        round = round with { Admitted = true, Admission = admission, DriftNote = driftNote };
        Save(goal, round, GoalOperationStatus.Begin);
        RecordAdmittedScopeNote(goal, task, round, admission);
        ConductorConflictIntegrationMarker.Write(task, worktree, round.OriginalHead, round.MainSha);
        if (round.QueuedDispatch)
        {
            queuedNotes ??= BuildNote(worktree, round.OriginalHead, round.MainSha, round.ConflictPaths, objectiveReader ?? ReadObjective, out _);
            var instruction = RenderConflictRoundInstruction(worktree, round.ConflictPaths, round.OriginalHead,
                round.MainSha, queuedNotes.MergeBase, admission.BriefScope);
            var recordedNotes = goal.Timeline.Where(evt => evt.TaskId == task.Id && evt.Kind == ProgressKind.TaskNote)
                .Select(evt => evt.Message).ToHashSet(StringComparer.Ordinal);
            if (!recordedNotes.Contains(instruction))
                kernel.RecordTaskNote(goal.Id, task.Id, instruction);
            if (!recordedNotes.Contains(queuedNotes.Diff))
                kernel.RecordTaskNote(goal.Id, task.Id, queuedNotes.Diff);
        }
        else
        {
            ReconcileBriefScopeInstruction(goal, task, round, admission);
        }
        if (round.DriftNoteRetryAt is null || round.DriftNoteRetryAt != task.LatestRetryAt)
            RecordAdmittedDriftNote(goal, task, driftNote);
        return AdmittedResult(round, admission);
    }

    private static string? AdmittedDriftNote(Goal goal, Round round, MainDriftReceipt? receipt) =>
        receipt is { HasDrift: true } && MainDriftDeveloperRoute.IsCurrent(receipt, goal.Id, round.MainSha, round.OriginalHead)
            ? MainDriftDeveloperRoute.RenderNote(receipt) : null;

    private void RecordAdmittedDriftNote(Goal goal, TaskSpec task, string? driftNote)
    {
        if (driftNote is null)
            return;

        var instruction = MainDriftDeveloperRoute.ConflictInstruction(driftNote);
        if (!goal.Timeline.Any(evt => evt.TaskId == task.Id && evt.OccurredAt >= task.LatestRetryAt &&
                evt.Kind == ProgressKind.TaskNote && evt.Message == instruction))
            kernel.RecordTaskNote(goal.Id, task.Id, instruction);
    }

    private void RecordAdmittedScopeNote(Goal goal, TaskSpec task, Round round, AdmissionScope admission)
    {
        if (admission.Paths.Length > 0)
            kernel.RecordTaskNote(goal.Id, task.Id, $"Integration scope amendment for round {round.RoundId}: " +
                "the earlier edit-only limit now also permits these exact adjacent files: " + string.Join(", ", admission.Paths) +
                ". Resolve the original conflicts and preserve all merge, clean-tree and build requirements. " +
                "This admission's captured authority is recorded in the integration journal.");
    }

    private void ReconcileBriefScopeInstruction(Goal goal, TaskSpec task, Round round, AdmissionScope admission)
    {
        var prefix = $"Integration brief scope at admission for round {round.RoundId}.";
        var latestInstruction = goal.Timeline.LastOrDefault(evt => evt.TaskId == task.Id &&
            evt.Kind == ProgressKind.TaskNote &&
            (evt.Message.StartsWith(PromptContextFormatter.ConflictRoundInstructionPrefix + " ", StringComparison.Ordinal) ||
             evt.Message.StartsWith(prefix, StringComparison.Ordinal)))?.Message;
        var briefScope = admission.BriefScope ?? [];
        if (briefScope.Length == 0 && latestInstruction?.Contains(BriefScopePermission, StringComparison.Ordinal) != true)
            return;

        var instruction = briefScope.Length > 0 ? BriefScopeInstruction(briefScope)
            : "Edit only the recorded conflict paths and any operator-approved paths.";
        if (latestInstruction?.Contains(instruction, StringComparison.Ordinal) != true)
            kernel.RecordTaskNote(goal.Id, task.Id, $"{prefix} {instruction} This replaces earlier brief scope instructions for this round.");
    }

    private static AdmissionScope CaptureAdmissionScope(Goal goal, TaskSpec task, Round round) =>
        new(goal.Id.Value, round.RoundId, round.OriginalHead, round.MainSha, task.LatestRetryAt,
            ActiveApprovals(round).Select(item => item.IntentId).ToArray(),
            ActiveApprovals(round).SelectMany(item => item.Request.Paths).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            task.DispatchHistory.Count + 1,
            BriefScope: CaptureBriefScope(goal, task));

    private static DeveloperBranchIntegrationResult AdmittedResult(Round round, AdmissionScope admission) =>
        new(DeveloperBranchIntegrationStatus.ConflictAdmitted, "Conductor admitted integration merge; edit only " +
            string.Join(", ", round.ConflictPaths.Concat(admission.Paths)) +
            (admission.BriefScope is { Length: > 0 } briefScope
                ? " and files covered by task brief scope entries " + string.Join(", ", briefScope)
                : ""),
            round.ConflictPaths, round.OriginalHead, round.MainSha, round.OriginalHead) { ApprovedAdditionalPaths = admission.Paths };

    private Round? OpenRound(Goal goal) =>
        OpenRound(goal, GoalOperationJournal.Read(executionDirectory, goal.Id), round => Save(goal, round, GoalOperationStatus.Failed));

    private static Round? OpenRound(Goal goal, GoalOperationJournalSummary journal, Action<Round>? retire = null)
    {
        var entry = journal.LatestByOperation.SingleOrDefault(item => item.Operation == OperationName);
        if (entry?.Status != GoalOperationStatus.Begin) return null;
        var round = ReadRound(entry);
        if (goal.Status is GoalStatus.Completed or GoalStatus.Failed or GoalStatus.Cancelled or GoalStatus.Superseded)
        {
            retire?.Invoke(round);
            return null;
        }
        return journal.Entries.Any(item => item.Operation == OperationName &&
            item.Status is GoalOperationStatus.Completed or GoalOperationStatus.Failed &&
            (round.RoundId is null ? ReadRound(item).OriginalHead == round.OriginalHead : ReadRound(item).RoundId == round.RoundId))
            ? null : round;
    }

    private Round? RetireStaleRound(Goal goal, string worktree, string site, Round? observed = null,
        bool requireCurrentMain = false)
    {
        var round = observed ?? OpenRound(goal);
        if (round is null) return null;
        var head = ReadRef(worktree, "refs/heads/" + GoalWorktrees.BranchName(goal.Id));
        if (!OwnsHead(worktree, round, head))
        {
            Retire(goal, round, head ?? "missing", site);
            ConductorConflictIntegrationMarker.Remove(worktree);
        }
        else
        {
            var main = ReadRef(worktree, integrationBranch);
            // A captured attempt can settle against its recorded main. Pending adoption and
            // scope publication require a decision applicable to the live integration branch.
            if (main == round.MainSha || (!requireCurrentMain && round.Adoption is null && HasCurrentAdmission(goal, round)))
                return round;
            RetireMainDriftedRound(goal, worktree, round, main, site);
        }
        return null;
    }

    private void RetireMainDriftedRound(Goal goal, string worktree, Round round, string? main, string site)
    {
        if (ReadRef(worktree, "MERGE_HEAD") is { } mergeHead &&
            (mergeHead != round.MainSha || !Restore(worktree, goal, round, candidate: null).Restored))
            throw new InvalidOperationException("Conductor integration admission failed to restore the candidate.");

        Save(goal, round with { MainDriftRetired = true }, GoalOperationStatus.Failed);
        kernel.RecordGoalPolicyDecision(goal.Id,
            $"conflict-round-main-drift round={round.RoundId} main={round.MainSha} current={main ?? "missing"} site={site}");
        ConductorConflictIntegrationMarker.Remove(worktree);
    }

    private bool HasCurrentAdmission(Goal goal, Round round)
    {
        var task = goal.Tasks.Single(item => item.Id.Value == round.DeveloperTaskId);
        return IsCurrentAdmission(AdmissionForTask(goal, round, task), task);
    }

    private void Retire(Goal goal, Round round, string head, string site)
    {
        Save(goal, round, GoalOperationStatus.Failed);
        kernel.RecordGoalPolicyDecision(goal.Id,
            $"conflict-round-stale original={round.OriginalHead} head={head} site={site}");
    }

    private static bool OwnsHead(string worktree, Round round, string? head)
    {
        if (head == round.OriginalHead) return true;
        if (head is null || !round.Admitted) return false;
        // Admission starts this exact two-parent merge. Commits on top of it are not
        // the round's merge result and cannot authorize rolling back the branch.
        var parents = Run(worktree, "rev-list", "--parents", "-n", "1", head).Trim().Split(' ');
        return parents.SequenceEqual(new[] { head, round.OriginalHead, round.MainSha }, StringComparer.Ordinal);
    }

    private static Round ReadRound(GoalOperationJournalEntry entry) => JsonSerializer.Deserialize<Round>(entry.Detail ?? "null")
        ?? throw new InvalidOperationException("Malformed conductor integration journal record.");

    private void Save(Goal goal, Round round, GoalOperationStatus status)
    {
        var detail = JsonSerializer.Serialize(round);
        if (status == GoalOperationStatus.Begin) GoalOperationJournal.Begin(executionDirectory, goal, OperationName, detail, round.MainSha);
        else if (status == GoalOperationStatus.Completed) GoalOperationJournal.Completed(executionDirectory, goal, OperationName, detail, round.MainSha);
        else GoalOperationJournal.Failed(executionDirectory, goal, OperationName, detail, round.MainSha);
    }

    private string? ReadObjective(string prefix)
    {
        var matches = kernel.Goals.Where(goal => goal.Id.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Objective : null;
    }

    private static RoundNotes BuildNote(string worktree, string original, string main, string[] paths,
        Func<string, string?> readObjective, out string[] prefixes)
    {
        var note = new StringBuilder();
        var goals = new HashSet<string>(StringComparer.Ordinal);
        var mergeBase = MergeBaseId(worktree, original, main);
        var total = 0;
        foreach (var path in paths)
        {
            note.AppendLine("Conflicted path: " + path);
            var commits = Run(worktree, "log", "--reverse", "--format=%H", mergeBase + ".." + main, "--", path)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            var pathLines = 0;
            var omitted = 0;
            foreach (var commit in commits)
            {
                var message = Run(worktree, "log", "-1", "--format=%B", commit);
                note.AppendLine("Main commit " + commit + ": " + message.Trim());
                var match = Regex.Match(message, @"(?m)^Integrate goal/([0-9a-fA-F]{8})\b");
                if (match.Success)
                {
                    var prefix = match.Groups[1].Value;
                    goals.Add(prefix);
                    var intent = readObjective(prefix) ?? Regex.Match(message, @"(?m)^Goal: (.+)$").Groups[1].Value.Trim();
                    note.AppendLine("Landing goal " + prefix + " objective: " + intent[..Math.Min(4000, intent.Length)]);
                }
                var diff = Run(worktree, "diff", commit + "^", commit, "--", path).ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
                foreach (var line in diff)
                {
                    if (pathLines < 200 && total < 600) { note.AppendLine(line); pathLines++; total++; }
                    else omitted++;
                }
            }
            if (omitted > 0) note.AppendLine($"{omitted} more lines omitted");
        }
        prefixes = goals.Order(StringComparer.Ordinal).ToArray();
        return new(mergeBase, note.ToString().TrimEnd());
    }

    internal static string RenderConflictRoundInstruction(string worktree, IReadOnlyList<string> paths, string goalHead,
        string main, string mergeBase, IReadOnlyList<string>? briefScope = null)
    {
        var mainId = Run(worktree, "rev-parse", "--short", main).Trim();
        var baseId = Run(worktree, "rev-parse", "--short", mergeBase).Trim();
        var lines = new List<string>
        {
            $"{PromptContextFormatter.ConflictRoundInstructionPrefix} A merge of main ({mainId}) into the goal branch is in progress in this worktree.",
            "The listed unmerged paths are this round's assigned work. Their merge markers are expected and must not be reported as a pre-existing fault."
        };
        lines.AddRange(paths.Select(path => "- " + path));
        AddCommits("Goal", goalHead);
        AddCommits("Main", main);
        lines.Add("Preserve the behavior from both sides in each conflict block. The round succeeds only when every listed path is resolved without conflict markers, the merge completes as a two-parent commit with the original goal head and recorded main as its parents, the worktree is clean, and the build check passes.");
        lines.Add("Check for <<<<<<<, |||||||, ======= and >>>>>>> markers before finishing. Leave the merge for the conductor's commit step. Do not abort, reset or commit it yourself.");
        var allowedEdits = briefScope is { Count: > 0 }
            ? BriefScopeInstruction(briefScope)
            : "Edit only the listed paths.";
        lines.Add(allowedEdits + " Before editing any other path, request integration scope through HUMAN_INPUT with the exact path and wait for an approved integration-scope amendment naming it.");
        return string.Join('\n', lines);

        void AddCommits(string side, string head)
        {
            lines.Add($"{side}-side commits since merge base {baseId}:");
            var commits = Run(worktree, "log", "--topo-order", "--reverse", "--format=%h %s", mergeBase + ".." + head)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (commits.Length == 0)
                lines.Add("- (none)");
            else
                lines.AddRange(commits.Select(commit => "- " + commit));
        }
    }

    private static string BriefScopeInstruction(IReadOnlyList<string> entries) =>
        "This round carries open findings. " + BriefScopePermission + " " +
        string.Join(", ", entries) + ".";

    private sealed record RestoreResult(bool Restored, string? StaleHead = null,
        string? PreservedRef = null, string? PreservationFailure = null, string? RestoreFailure = null);

    private RestoreResult Restore(string worktree, Goal goal, Round round, string? candidate)
    {
        var branch = "refs/heads/" + GoalWorktrees.BranchName(goal.Id);
        var attached = GitCli.Run(worktree, "symbolic-ref", "--quiet", "HEAD");
        if (!attached.Succeeded || attached.DrainTimedOut || attached.Output.Trim() != branch) return new(false);
        var observed = ReadRef(worktree, branch);
        if (observed is null || !OwnsHead(worktree, round, observed)) return new(false, observed ?? "missing");
        string? preservedRef = null;
        if (observed != round.OriginalHead)
        {
            if (candidate is not null && observed != candidate) return new(false, observed);
            var (reference, failure) = Preserve(worktree, goal, round, observed);
            if (failure is not null) return new(false, PreservationFailure: failure);
            preservedRef = reference;
        }
        try
        {
            return RestoreBranch(worktree, branch, round.OriginalHead, observed) with { PreservedRef = preservedRef };
        }
        catch (InvalidOperationException exception) when (preservedRef is not null)
        {
            return new(false, PreservedRef: preservedRef, RestoreFailure: exception.Message);
        }
    }

    private RestoreResult RestoreBranch(string worktree, string branch, string originalHead, string observed)
    {
        var reset = RestoreGit(worktree, "update-ref", "-m", "conductor integration restore", branch, originalHead, observed);
        if (!reset.Succeeded || reset.DrainTimedOut) return new(false, ReadRef(worktree, branch) ?? "missing");
        var afterSwap = ReadRef(worktree, branch);
        if (afterSwap != originalHead) return new(false, afterSwap ?? "missing");
        // Neither cleanup command writes a branch ref. A reset/abort here could overwrite a
        // commit made after the successful compare-and-swap, even with no reset argument.
        var checkout = RestoreGit(worktree, "read-tree", "--reset", "-u", originalHead);
        var quit = ReadRef(worktree, "MERGE_HEAD") is null ? (GitCli.GitResult?)null : RestoreGit(worktree, "merge", "--quit");
        var clean = checkout.Succeeded && !checkout.DrainTimedOut &&
            (quit is null || (quit.Value.Succeeded && !quit.Value.DrainTimedOut)) &&
            ReadRef(worktree, "HEAD") == originalHead && !GitCli.IsWorktreeDirty(worktree) && ReadRef(worktree, "MERGE_HEAD") is null;
        var current = ReadRef(worktree, branch);
        if (current != originalHead) return new(false, current ?? "missing");
        return new(clean);
    }

    private (string Ref, string? Failure) Preserve(string worktree, Goal goal, Round round, string candidate)
    {
        var reference = $"refs/orchestrator/rejected-integration/{goal.Id.Value}/{round.RoundId ?? "legacy"}/{candidate}";
        var write = RestoreGit(worktree, "update-ref", "--no-deref", "-m", "conductor integration preserve rejected candidate",
            reference, candidate, new string('0', candidate.Length));
        if (write.Succeeded && !write.DrainTimedOut) return (reference, null);

        // Only a direct ref pins the commit independently of the branch being restored.
        var existing = GitCli.Run(worktree, "for-each-ref", "--count=1", "--format=%(refname) %(symref) %(objectname)", reference);
        if (existing.Succeeded && !existing.DrainTimedOut && existing.Output.Trim() == $"{reference}  {candidate}")
            return (reference, null);
        var error = write.Error.Trim();
        return (reference, error.Length > 0 ? error : $"git update-ref did not confirm the write (exit {write.ExitCode})");
    }

    private GitCli.GitResult RestoreGit(string worktree, params string[] args) =>
        restoreGit is null ? GitCli.Run(worktree, args) : restoreGit(worktree, args);

    private static readonly string[] Identity = [.. ConductorGitIdentity.ConductorArguments, "-c", "commit.gpgSign=false"];
    private static bool SamePaths(IEnumerable<string> left, IEnumerable<string> right) =>
        left.Order(StringComparer.Ordinal).SequenceEqual(right.Order(StringComparer.Ordinal), StringComparer.Ordinal);
    private string? ReadRef(string worktree, string reference) =>
        ReadReference(worktree, reference, integrationBranch);

    internal static string? ReadReference(string worktree, string reference, string integrationBranch,
        Func<string, string, string?>? resolveRevision = null)
    {
        // Pseudo-refs keep the original single process call, including on absence.
        if ((reference == "HEAD" || reference.StartsWith("refs/heads/", StringComparison.Ordinal) ||
             reference == integrationBranch) &&
            (resolveRevision ?? ResolveRevision)(worktree, reference) is { } resolved)
            return resolved;
        string[] arguments = ["rev-parse", "--verify", "--quiet", reference];
        // An injected resolver miss explicitly requests the process fallback.
        var result = resolveRevision is null
            ? GitMetadataLookup.Run(worktree, arguments, GitCli.Run)
            : GitCli.RunDirect(worktree, arguments);
        if (result.Succeeded && !result.DrainTimedOut) return result.Output.Trim();
        if (result.ExitCode == 1 && !result.DrainTimedOut) return null;
        throw new InvalidOperationException("Could not read git reference " + reference + ": " + result.Error);
    }
    private static string MergeBaseId(string worktree, string first, string second)
    {
        var answer = CommitPairReadMemo.Shared.MergeBase(worktree, first, second);
        if (answer.UncacheableCommand is { } command && (!command.Succeeded || command.DrainTimedOut))
            throw new InvalidOperationException($"git merge-base {first} {second}: {command.Error}");
        return answer.Value;
    }

    private static string Run(string worktree, params string[] args)
    {
        var result = GitCli.Run(worktree, args);
        if (!result.Succeeded || result.DrainTimedOut)
            throw new InvalidOperationException("git " + string.Join(' ', args) + ": " + result.Error);
        return result.Output;
    }

    private static string? ResolveRevision(string worktree, string revision) =>
        GitRevisionReader.Shared.TryResolve(worktree, revision, out var id) ? id : null;

    internal static string ReadRevision(string worktree, string revision,
        Func<string, string, string?>? resolveRevision = null) =>
        (resolveRevision ?? ResolveRevision)(worktree, revision) ?? Run(worktree, "rev-parse", revision);
}
