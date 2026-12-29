using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorConflictIntegration
{
    private const string ScopeRequirementPrefix = "integration-scope:";

    private sealed record ScopeDecision(string IntentId, string IdempotencyKey, string PayloadJson, IntegrationScopeAuthorization Request,
        string Actor, string Channel, string AuthenticationAssurance, DateTimeOffset RequestedAt, DateTimeOffset AppliedAt);
    private sealed record AdmissionScope(string GoalId, string? RoundId, string OriginalHead, string MainSha,
        DateTimeOffset? RetryAt, string[] ApprovalIds, string[] Paths, int? DispatchOrdinal = null,
        string[]? BriefScope = null);

    private static bool IsCurrentAdmission(Round round, TaskSpec task)
    {
        if (!round.Admitted || round.Admission is not { } admission ||
            admission.RetryAt != task.LatestRetryAt) return false;
        // Older snapshots may settle an already running/completed attempt, but cannot
        // authorize redispatch after it returns to Assigned without an attempt binding.
        if (admission.DispatchOrdinal is not { } ordinal)
            return task.Status is WorkTaskStatus.Running or WorkTaskStatus.Completed ||
                (task.Status == WorkTaskStatus.WaitingForHuman && task.LastProcess is { IsRunning: true });
        // Admission precedes dispatch preparation. The task's durable, append-only history
        // identifies that next attempt even when an answered question leaves RetryAt unchanged.
        // An ended attempt returned to Assigned needs a fresh snapshot; an active attempt
        // (or its result awaiting settlement) retains its captured authority.
        return ordinal > 0 && (task.DispatchHistory.Count == ordinal - 1 ||
            (task.DispatchHistory.Count == ordinal && task.Status != WorkTaskStatus.Assigned));
    }

    internal void ApplyScope(Goal goal, OperatorIntentRecord intent)
    {
        var request = JsonSerializer.Deserialize<IntegrationScopeAuthorization>(intent.PayloadJson, OperatorIntentJson.Options)
            ?? throw new InvalidOperationException("Missing integration scope request.");
        ValidateScopeRequest(goal, intent, request);
        ReconcileScopeRequirements(goal);
        // The journal effect, rather than a timeline message, proves replay. Never rewrite the old grant,
        // including after revocation or terminal settlement.
        if (FindScopeDecision(goal, intent.Id) is { } prior)
        {
            ValidateScopeReplay(intent, prior);
            if (OpenRound(goal) is { Adoption: not null } pending && pending.ScopeDecisions?.LastOrDefault()?.IntentId == prior.IntentId)
            {
                var pendingWorktree = GoalWorktrees.TryResolve(executionDirectory, goal.Id)
                    ?? throw new InvalidOperationException("Integration worktree missing.");
                SettlePendingAdoption(goal, pendingWorktree, pending, prior, replay: true);
            }
            ResolveScopeRequirement(goal, request.RoundId);
            return;
        }
        var worktree = ResolveScopeWorktree(goal);
        var round = RetireStaleRound(goal, worktree, "scope")
            ?? throw new InvalidOperationException("Integration scope requires an open integration round.");
        ValidateScopeRound(worktree, round, request);
        var paths = ValidateScopePaths(worktree, request);
        if (request.Action == IntegrationScopeAction.Revoke &&
            !ActiveApprovals(round).Any(item => item.IntentId == request.ApprovalId))
            throw new InvalidOperationException("Revoke requires an active approval id from this round.");
        var decision = new ScopeDecision(intent.Id, intent.IdempotencyKey, intent.PayloadJson, request with { Paths = paths }, intent.Actor,
            intent.Channel, intent.AuthenticationAssurance, intent.CreatedAt, DateTimeOffset.UtcNow);
        var task = goal.Tasks.Single(item => item.Id.Value == round.DeveloperTaskId);
        round = round with
        {
            ScopeDecisions = [.. round.ScopeDecisions ?? [], decision],
            ScopeRequired = round.Adoption is not null || request.Action == IntegrationScopeAction.Revoke,
            RetryAt = round.Adoption is null ? task.LatestRetryAt : round.RetryAt
        };
        Save(goal, round, GoalOperationStatus.Begin);
        if (round.Adoption is not null) SettlePendingAdoption(goal, worktree, round, decision);
        else if (request.Action != IntegrationScopeAction.Revoke) ResolveScopeRequirement(goal, request.RoundId);
    }

    internal (string RoundId, string OriginalHead, string MainSha)? SelectAnswerScopeRound(
        Goal goal, TaskId taskId, string path)
    {
        var round = OpenRound(goal, GoalOperationJournal.Read(executionDirectory, goal.Id));
        if (round is not { RoundId: { } roundId, Adoption: null } || round.DeveloperTaskId != taskId.Value) return null;
        var task = goal.Tasks.Single(item => item.Id == taskId);
        if (round.ConflictPaths.Contains(path, StringComparer.Ordinal) ||
            ActiveApprovals(round).Any(item => item.Request.Paths.Contains(path, StringComparer.Ordinal)) ||
            IsWithinBriefScope(path, round.Admission?.BriefScope ?? CaptureBriefScope(goal, task)))
            return null;
        if (GoalWorktrees.TryResolve(executionDirectory, goal.Id) is { } worktree &&
            ReadRef(worktree, integrationBranch) is { } currentMain && currentMain != round.MainSha)
            return null;
        return (roundId, round.OriginalHead, round.MainSha);
    }

    internal (OperatorIntentRecord Intent, bool CanApply) PrepareAnswerScopeApproval(
        Goal goal, OperatorIntentRecord answer, IntegrationScopeAuthorization request, bool recoveringAnswer)
    {
        var id = $"answer-scope:{answer.Id}";
        var intent = answer with
        {
            Id = id,
            IdempotencyKey = id,
            Verb = OperatorIntentVerbs.IntegrationScope,
            PayloadJson = JsonSerializer.Serialize(request, OperatorIntentJson.Options)
        };
        ValidateScopeRequest(goal, intent, request);
        if (FindScopeDecision(goal, id) is { } prior)
        {
            ValidateScopeReplay(intent, prior);
            return (intent, true);
        }

        // The answer has already taken effect during recovery. Keep its durable binding, but finish
        // the brief edit if the unrecorded approval has lost its round or ref authority.
        var round = OpenRound(goal, GoalOperationJournal.Read(executionDirectory, goal.Id));
        if (round is null)
        {
            if (recoveringAnswer) return (intent, false);
            throw new InvalidOperationException("Integration scope requires an open integration round.");
        }
        var worktree = ResolveScopeWorktree(goal);
        if (!ValidateScopeRound(worktree, round, request, recoveringAnswer)) return (intent, false);
        var head = ReadRef(worktree, "refs/heads/" + GoalWorktrees.BranchName(goal.Id));
        if (!OwnsHead(worktree, round, head))
        {
            if (recoveringAnswer) return (intent, false);
            throw new InvalidOperationException("Integration scope round is stale; the goal branch head no longer belongs to it.");
        }
        ValidateScopePaths(worktree, request);
        return (intent, true);
    }

    private ScopeDecision? FindScopeDecision(Goal goal, string intentId) =>
        GoalOperationJournal.Read(executionDirectory, goal.Id).Entries
            .Where(item => item.Operation == OperationName).SelectMany(item => ReadRound(item).ScopeDecisions ?? [])
            .FirstOrDefault(item => item.IntentId == intentId);

    private string ResolveScopeWorktree(Goal goal) => GoalWorktrees.TryResolve(executionDirectory, goal.Id)
        ?? throw new InvalidOperationException("Integration worktree missing.");

    private static void ValidateScopeRequest(Goal goal, OperatorIntentRecord intent, IntegrationScopeAuthorization request)
    {
        if (intent.ActorKind != OperatorActorKind.Human || intent.AuthenticationAssurance != "local-process" ||
            string.IsNullOrWhiteSpace(intent.Actor))
            throw new InvalidOperationException("Integration scope requires a human local operator.");
        if (request.GoalId != goal.Id.Value || intent.GoalId != goal.Id.Value ||
            !Guid.TryParseExact(request.RoundId, "N", out _) || !FullSha(request.OriginalHead) || !FullSha(request.MainSha) ||
            string.IsNullOrWhiteSpace(request.Reason) || string.IsNullOrWhiteSpace(intent.IdempotencyKey))
            throw new InvalidOperationException("Integration scope requires exact goal, round, original/main SHAs, reason and idempotency key.");
    }

    private static void ValidateScopeReplay(OperatorIntentRecord intent, ScopeDecision prior)
    {
        if (prior.PayloadJson != intent.PayloadJson ||
            prior.Actor != intent.Actor || prior.Channel != intent.Channel || prior.IdempotencyKey != intent.IdempotencyKey ||
            prior.AuthenticationAssurance != intent.AuthenticationAssurance)
            throw new InvalidOperationException("Integration scope replay does not match its durable provenance.");
    }

    private bool ValidateScopeRound(string worktree, Round round, IntegrationScopeAuthorization request, bool recoveringAnswer = false)
    {
        if (round.RoundId == request.RoundId && round.OriginalHead == request.OriginalHead && round.MainSha == request.MainSha &&
            ReadRef(worktree, integrationBranch) == request.MainSha)
            return true;
        if (recoveringAnswer) return false;
        throw new InvalidOperationException("Integration scope identity mismatch; inspect the current open round.");
    }

    private static string[] ValidateScopePaths(string worktree, IntegrationScopeAuthorization request)
    {
        var paths = NormalizeScopePaths(worktree, request.Paths);
        if (!Enum.IsDefined(request.Action) ||
            (request.Action == IntegrationScopeAction.Approve ? paths.Length == 0 || request.ApprovalId is not null : paths.Length != 0) ||
            (request.Action == IntegrationScopeAction.OriginalOnly && request.ApprovalId is not null))
            throw new InvalidOperationException("Approve requires exact paths; original-only/revoke do not accept paths.");
        return paths;
    }

    private void SettlePendingAdoption(Goal goal, string worktree, Round round, ScopeDecision decision, bool replay = false)
    {
        var adoption = round.Adoption!;
        if (decision.Request.Action == IntegrationScopeAction.Revoke) return;
        if (ReadRef(worktree, integrationBranch) != round.MainSha)
            throw new InvalidOperationException("Integration scope identity mismatch; inspect the current open round.");

        var adopted = false;
        if (decision.Request.Action == IntegrationScopeAction.Approve)
        {
            var scope = ReadCandidateScope(worktree, goal.Id.Value, round, adoption.CandidateSha)
                ?? throw new InvalidOperationException("Scope check could not read the original merge tree for adoption.");
            var outside = scope.Outside.Select(path => path.Path).ToArray();
            // Captured grants already contribute to the baseline. Only the remaining active grants
            // can authorize the outside paths, and the operator's current approval must name them all.
            var capturedIds = ValidatedAdmissionScope(goal.Id.Value, round)?.ApprovalIds ?? [];
            var approved = ActiveApprovals(round)
                .Where(item => item.Request.GoalId == goal.Id.Value && !capturedIds.Contains(item.IntentId, StringComparer.Ordinal))
                .SelectMany(item => item.Request.Paths).Distinct(StringComparer.Ordinal);
            if (outside.Length > 0 && SamePaths(outside, adoption.OutsidePaths) &&
                SamePaths(outside, approved) && SamePaths(outside, decision.Request.Paths))
            {
                AdoptPreservedCandidate(goal, worktree, round, adoption, replay);
                adopted = true;
            }
        }

        Save(goal, round with { ScopeRequired = false }, adopted ? GoalOperationStatus.Completed : GoalOperationStatus.Failed);
        CompleteScopeRequirement(goal, round.RoundId!, adopted
            ? "Preserved candidate adopted by the typed integration-scope decision."
            : "Typed integration-scope decision declined adoption; candidate ref retained.");
    }

    private void AdoptPreservedCandidate(Goal goal, string worktree, Round round, PendingAdoption adoption, bool replay)
    {
        var candidate = adoption.CandidateSha;
        if (ReadRef(worktree, adoption.PreservedRef) != candidate || candidate == round.OriginalHead ||
            !OwnsHead(worktree, round, candidate))
            throw new InvalidOperationException("Integration scope adoption could not verify the preserved candidate.");
        var branch = "refs/heads/" + GoalWorktrees.BranchName(goal.Id);
        var attached = GitCli.Run(worktree, "symbolic-ref", "--quiet", "HEAD");
        if (!attached.Succeeded || attached.DrainTimedOut || attached.Output.Trim() != branch ||
            ReadRef(worktree, "MERGE_HEAD") is not null)
            throw new InvalidOperationException("Integration scope adoption requires a clean, attached goal worktree.");

        var alreadySwapped = replay && ReadRef(worktree, branch) == candidate;
        var dirty = GitCli.IsWorktreeDirty(worktree);
        if (alreadySwapped && !dirty) return;
        // After an interrupted swap the index can still match the original tree. Resume
        // its checkout only if the index and tracked worktree files have no other edits.
        if (dirty && (!alreadySwapped ||
            GitCli.Run(worktree, "diff-index", "--cached", "--quiet", round.OriginalHead) is not { Succeeded: true, DrainTimedOut: false } ||
            GitCli.Run(worktree, "diff-files", "--quiet") is not { Succeeded: true, DrainTimedOut: false }))
            throw new InvalidOperationException("Integration scope adoption requires a clean, attached goal worktree.");

        if (!alreadySwapped)
        {
            var swap = RestoreGit(worktree, "update-ref", "-m", "conductor integration adopt preserved candidate",
                branch, candidate, round.OriginalHead);
            if (!swap.Succeeded || swap.DrainTimedOut || ReadRef(worktree, branch) != candidate)
                throw new InvalidOperationException("Integration scope adoption compare-and-swap failed; candidate ref retained.");
        }

        // The two-tree checkout protects tracked changes that appear after the clean check.
        if (ReadRef(worktree, branch) != candidate)
            throw new InvalidOperationException("Integration scope adoption branch moved before checkout; candidate ref retained.");
        var checkout = RestoreGit(worktree, "read-tree", "-m", "-u", round.OriginalHead, candidate);
        if (!checkout.Succeeded || checkout.DrainTimedOut)
        {
            var rollback = RestoreGit(worktree, "update-ref", branch, round.OriginalHead, candidate);
            var detail = rollback.Succeeded && !rollback.DrainTimedOut ? "" : "; could not confirm branch rollback: " + rollback.Error;
            throw new InvalidOperationException("Integration scope adoption checkout failed: " + checkout.Error + detail);
        }
        if (ReadRef(worktree, "HEAD") != candidate || GitCli.IsWorktreeDirty(worktree) ||
            ReadRef(worktree, "MERGE_HEAD") is not null || ReadRef(worktree, branch) != candidate)
            throw new InvalidOperationException("Integration scope adoption could not verify the checked-out candidate.");
    }

    internal void RequireScopeAfterAnswer(Goal goal, string? taskId)
    {
        var round = OpenRound(goal);
        if (round is null || round.Adoption is not null || taskId != round.DeveloperTaskId) return;
        var task = goal.Tasks.Single(item => item.Id.Value == taskId);
        Save(goal, round with { ScopeRequired = !HasScopeDecision(round), RetryAt = task.LatestRetryAt }, GoalOperationStatus.Begin);
    }

    private static bool HasScopeDecision(Round round) => ActiveApprovals(round).Any() ||
        round.ScopeDecisions?.LastOrDefault()?.Request.Action == IntegrationScopeAction.OriginalOnly;

    private bool NeedsScopeDecision(Goal goal, Round round, TaskSpec task) => round.ScopeRequired ||
        (!HasScopeDecision(round) && (task.PendingRetryCause == RetryCause.ContractClarification ||
            kernel.HumanInputRequests.Any(request => request.GoalId == goal.Id && request.TaskId == task.Id &&
                request.IsCompleted && round.RetryAt is { } retryAt && request.RequestedAt >= retryAt)));

    private static IEnumerable<ScopeDecision> ActiveApprovals(Round round) => (round.ScopeDecisions ?? [])
        .Where(item => item.Request.Action == IntegrationScopeAction.Approve && item.Request.RoundId == round.RoundId &&
            item.Request.OriginalHead == round.OriginalHead && item.Request.MainSha == round.MainSha &&
            !(round.ScopeDecisions ?? []).Any(revoke => revoke.Request.Action == IntegrationScopeAction.Revoke &&
                revoke.Request.ApprovalId == item.IntentId));

    private static AdmissionScope? ValidatedAdmissionScope(string goalId, Round round)
    {
        if (round.Admission is not { } admission) return null; // Legacy rounds grant only original conflicts.
        if (admission.GoalId != goalId || admission.RoundId != round.RoundId || admission.OriginalHead != round.OriginalHead ||
            admission.MainSha != round.MainSha || admission.RetryAt != round.RetryAt)
            throw new InvalidOperationException("Integration admission scope identity mismatch.");
        var grants = (round.ScopeDecisions ?? []).Where(item => admission.ApprovalIds.Contains(item.IntentId, StringComparer.Ordinal)).ToArray();
        if (grants.Length != admission.ApprovalIds.Length || grants.Any(item => item.Request.Action != IntegrationScopeAction.Approve ||
            item.Request.GoalId != goalId || item.Request.RoundId != round.RoundId || item.Request.OriginalHead != round.OriginalHead ||
            item.Request.MainSha != round.MainSha) ||
            !SamePaths(admission.Paths, grants.SelectMany(item => item.Request.Paths).Distinct(StringComparer.Ordinal)))
            throw new InvalidOperationException("Integration admission scope lacks matching approval provenance.");
        return admission;
    }

    private static string[] CaptureBriefScope(Goal goal, TaskSpec task)
    {
        // Verification tasks belong to the Developer phase preceding them.
        var findings = goal.Tasks.SkipWhile(candidate => candidate.Id != task.Id).Skip(1)
            .TakeWhile(candidate => candidate.RequiredRole != AgentRole.Developer)
            .Where(candidate => candidate.RequiredRole is AgentRole.Tester or AgentRole.Reviewer)
            .GroupBy(candidate => candidate.RequiredRole)
            .SelectMany(role => role.SelectMany(candidate => candidate.VerificationHistory)
                .Where(verification => verification.MergedReviewFindings is not null)
                .OrderBy(verification => verification.CompletedAt)
                .LastOrDefault()?.MergedReviewFindings ?? []);
        if (ReviewFindings.GetEffectiveOpenFindings(findings, goal.EffectiveAcceptanceCriteriaCorrections).Count == 0)
            return [];

        return BriefScopeEntries(task);
    }

    private static string[] BriefScopeEntries(TaskSpec task) =>
        GoalFileScopeInference.FromTextParts(
                string.IsNullOrWhiteSpace(task.VerificationPlan)
                    ? [task.Description]
                    : [task.Description, task.VerificationPlan!],
                64_000,
                out _)
            .Where(scope => scope.IsTrusted)
            .Select(scope => scope.Path.TrimEnd('/'))
            .Where(IsSafeScopePath)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static bool IsWithinBriefScope(string path, IReadOnlyList<string> briefScope)
    {
        var normalized = RepositoryPathOverlap.Normalize(path);
        return briefScope.Any(entry => normalized.Equals(entry, StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(entry + "/", StringComparison.OrdinalIgnoreCase));
    }

    private DeveloperBranchIntegrationResult RequireScope(Goal goal, string worktree, Round round)
    {
        var save = !round.ScopeRequired || round.RoundId is null;
        round = round with { RoundId = round.RoundId ?? Guid.NewGuid().ToString("N"), ScopeRequired = true };
        if (save) Save(goal, round, GoalOperationStatus.Begin);
        var question = ScopeQuestion(goal, round);
        var published = RaiseScopeWait(goal, worktree, round, question);
        return new(DeveloperBranchIntegrationStatus.Failed,
            published ? question : "Conductor integration round retired before scope confirmation.", round.ConflictPaths);
    }

    private bool RaiseScopeWait(Goal goal, string worktree, Round round, string question)
    {
        if (RetireStaleRound(goal, worktree, "scope-publish", round, requireCurrentMain: true) is null)
        {
            ReconcileScopeRequirements(goal);
            return false;
        }
        kernel.RequestHumanInputDeduplicated(goal.Id, null, question, kind: HumanWaitKind.Other,
            isAutoDefaultable: false, isDismissible: false,
            questionFingerprint: ScopeRequirementPrefix + round.RoundId,
            blockerFingerprint: ScopeRequirementPrefix + round.RoundId + ":" +
                (round.Adoption is { } adoption ? "adopt:" + adoption.CandidateSha :
                    round.ScopeDecisions?.LastOrDefault()?.IntentId ?? "initial"), recordDuplicateSuppression: false);
        return true;
    }

    private static string ScopeQuestion(Goal goal, Round round) =>
        $"Integration scope confirmation required. Use integration-scope {goal.Id.Value} {round.RoundId} {round.OriginalHead} {round.MainSha} " +
        "<approve|original-only> --text-file <reason> --idempotency-key <key> [--path <exact-file> ...]. Answer prose grants no path authority.";

    internal void ReconcileScopeRequirements(Goal goal)
    {
        var pending = kernel.HumanInputRequests.Where(item => item.GoalId == goal.Id && !item.IsCompleted &&
            IsScopeRequirement(item)).ToArray();
        var round = OpenRound(goal);
        // Adoption may have been recorded before its wait was published.
        // Other rounds without a wait are still handled by dispatch and validation.
        if (pending.Length == 0 && round?.Adoption is null) return;
        var worktree = GoalWorktrees.TryResolve(executionDirectory, goal.Id);
        if (round is not null && worktree is not null && Directory.Exists(worktree))
        {
            var hasPublishedWait = pending.Any(item => item.QuestionFingerprint == ScopeRequirementPrefix + round.RoundId);
            round = RetireStaleRound(goal, worktree, "scope-reconcile", round, requireCurrentMain: hasPublishedWait);
        }
        if (pending.Length == 0) return;
        var entries = GoalOperationJournal.Read(executionDirectory, goal.Id).Entries
            .Where(item => item.Operation == OperationName).ToArray();
        var latestId = entries.LastOrDefault() is { } latest ? ReadRound(latest).RoundId : null;
        foreach (var request in pending)
        {
            var roundId = request.QuestionFingerprint[ScopeRequirementPrefix.Length..];
            if (round?.RoundId == roundId)
            {
                // Recover a journaled decision whose kernel checkpoint was interrupted.
                ResolveScopeRequirement(goal, roundId);
                continue;
            }
            var history = entries.Where(item => ReadRound(item).RoundId == roundId).ToArray();
            // Absence of authority is not evidence of retirement. Require a durable terminal
            // outcome or a recorded replacement, and never copy a decision into that replacement.
            if (history.Any(item => item.Status is GoalOperationStatus.Completed or GoalOperationStatus.Failed) ||
                (history.Length > 0 && latestId is not null && latestId != roundId))
                kernel.SubmitHumanInput(request.Id,
                    $"Integration scope requirement retired with round {roundId}; no path authority transferred. " +
                    "The goal brief's own Scope still stands and covers every path it already lists.",
                    origin: HumanInputAnswerOrigin.Worker, supersedeSiblings: false);
        }
    }

    private void ResolveScopeRequirement(Goal goal, string roundId)
    {
        var round = OpenRound(goal);
        if (round?.RoundId != roundId || round.ScopeRequired || !HasScopeDecision(round)) return;
        CompleteScopeRequirement(goal, roundId, "Resolved by durable typed integration-scope decision.");
    }

    private void CompleteScopeRequirement(Goal goal, string roundId, string answer)
    {
        foreach (var request in kernel.HumanInputRequests.Where(item => item.GoalId == goal.Id && !item.IsCompleted &&
            item.TaskId is null && item.QuestionFingerprint == ScopeRequirementPrefix + roundId).ToArray())
            kernel.SubmitHumanInput(request.Id, answer, supersedeSiblings: false);
    }

    internal static bool IsScopeRequirement(HumanInputRequest request) => request.TaskId is null &&
        request.QuestionFingerprint.StartsWith(ScopeRequirementPrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(request.QuestionFingerprint[ScopeRequirementPrefix.Length..], "N", out _);
    internal static bool FullSha(string value) => value is { Length: 40 } && value.All(Uri.IsHexDigit);

    internal static string[] NormalizeScopePaths(string worktree, IReadOnlyList<string>? paths)
    {
        if (paths is null) throw new InvalidOperationException("Integration paths are missing.");
        var normalized = new HashSet<string>(StringComparer.Ordinal);
        var root = Path.GetFullPath(worktree) + Path.DirectorySeparatorChar;
        foreach (var path in paths)
        {
            var file = path.Replace('\\', '/');
            if (!IsSafeScopePath(file))
                throw new InvalidOperationException("Integration scope accepts exact repository files, without metadata, traversal, directories or globs.");
            var absolute = Path.GetFullPath(file, worktree);
            if (!absolute.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) || Directory.Exists(absolute))
                throw new InvalidOperationException("Integration scope path is outside the repository or names a directory.");
            for (var probe = absolute; probe.Length >= root.Length; probe = Path.GetDirectoryName(probe)!)
                if ((File.Exists(probe) || Directory.Exists(probe)) && (File.GetAttributes(probe) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Integration scope cannot traverse a linked repository path.");
            normalized.Add(file);
        }
        return normalized.Order(StringComparer.Ordinal).ToArray();
    }

    private static bool IsSafeScopePath(string path)
    {
        var segments = path.Split('/');
        return !string.IsNullOrWhiteSpace(path) && !Path.IsPathRooted(path) && path.IndexOfAny(['*', '?', ':', '\0', '\r', '\n']) < 0 &&
            !segments.Any(item => item is "" or "." or ".." || item.TrimEnd(' ', '.') != item || item.Equals(".git", StringComparison.OrdinalIgnoreCase)) &&
            !segments[0].StartsWith(".orchestrator", StringComparison.OrdinalIgnoreCase);
    }
}
