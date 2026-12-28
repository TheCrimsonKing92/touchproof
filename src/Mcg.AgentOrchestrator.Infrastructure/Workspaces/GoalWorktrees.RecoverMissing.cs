using Mcg.AgentOrchestrator.Core;
using Kind = Mcg.AgentOrchestrator.Infrastructure.GoalWorktreeCustodyObservation;

namespace Mcg.AgentOrchestrator.Infrastructure;

public enum GoalWorktreeCustodyObservation
{
    None, Unclassified, Missing, VerifiedExisting, Restored, OwnerRefused, TransientInspection,
    RedirectedPath, ForeignRegistration, LockedRegistration, StaleHead, PartialTree,
    ForeignMetadata, DirtyTrackedStatus, PathAppeared, TipChanged
}

public enum GoalWorktreeCustodyDirective { Stop, Reuse, Recover }

public sealed record GoalWorktreeRecoveryResult(
    GoalId GoalId, string CanonicalPath, string Branch, string? PreservedTip,
    bool Succeeded, bool Recreated, string Observation)
{
    public GoalWorktreeCustodyObservation Custody { get; init; }
}

public static partial class GoalWorktrees
{
    // The caller retains goal lifecycle ownership through ordinary dispatch preparation.
    // Eligibility is re-read inside the same root lock used by creation and sweeping.
    public static GoalWorktreeRecoveryResult RecoverMissing(
        string executionDirectory, GoalId goalId, Func<string?> readOwnerRefusal,
        Action<GoalWorktreeRecoveryResult> recordReceipt, GoalWorktreeCleanupHooks? hooks = null,
        Func<Kind, GoalWorktreeCustodyDirective>? decide = null) =>
        RecoverMissingCore(executionDirectory, goalId, readOwnerRefusal, recordReceipt, hooks, heldRootLock: null, decide: decide);

    // Initial creation and existing-branch recovery share the same root-lock lifetime.
    // The caller's authoritative lifecycle history controls whether initial creation is allowed.
    public static string PrepareForDispatch(
        string executionDirectory, GoalId goalId, bool allowInitialCreation,
        Func<string?> readOwnerRefusal, Action<GoalWorktreeRecoveryResult> recordReceipt,
        GoalWorktreeCleanupHooks? hooks = null)
    {
        var path = WorktreePath(executionDirectory, goalId);
        using var rootLock = GoalWorktreeRootLock.TryAcquire(Path.GetDirectoryName(path)!,
            TimeSpan.FromMilliseconds(GitCli.DefaultTimeoutMilliseconds));
        if (rootLock is null)
        {
            var failure = new GoalWorktreeRecoveryResult(goalId, path, BranchName(goalId), null, false, false, "creation/sweep lock unavailable");
            recordReceipt(failure);
            throw new InvalidOperationException(failure.Observation);
        }
        // Failed observations select the fail-closed recovery path; they never grant permission
        // to create a replacement branch. Recovery records their precise failure evidence.
        var initial = false;
        if (allowInitialCreation)
        {
            try
            {
                RequireUnredirectedRecoveryPath(path);
                var listing = GoalWorktreeRegistrationListing.Read(executionDirectory, hooks ?? new());
                RequireRecoveryListing(listing);
                var registration = RecoveryRegistration(listing, path, BranchName(goalId));
                var branch = GitCli.Run(executionDirectory, "show-ref", "--verify", "--quiet", $"refs/heads/{BranchName(goalId)}");
                initial = branch.ProcessStarted && !branch.DrainTimedOut && branch.ExitCode == 1 &&
                    registration is null && !Directory.Exists(path) && !File.Exists(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { }
        }
        if (initial && readOwnerRefusal() is null)
        {
            RequireUnredirectedRecoveryPath(path);
            if (Directory.Exists(path) || File.Exists(path))
                throw new InvalidOperationException("canonical path appeared before initial creation");
            RequireGitWorkTree(executionDirectory);
            EnsureWorktreeRootIgnored(executionDirectory);
            // Initial creation also preserves any state left by a failed add. The ordinary
            // Ensure API retains its existing cleanup contract for its other callers.
            RequireRecoveryGit(AddWorktree(executionDirectory, path, BranchName(goalId), branchExists: false), "initial worktree add");
            return path;
        }
        var recovered = RecoverMissingCore(executionDirectory, goalId, readOwnerRefusal, recordReceipt, hooks, rootLock);
        if (!recovered.Succeeded) throw new InvalidOperationException($"Goal worktree recovery refused: {recovered.Observation}");
        return recovered.CanonicalPath;
    }

    private static GoalWorktreeRecoveryResult RecoverMissingCore(
        string executionDirectory, GoalId goalId, Func<string?> readOwnerRefusal,
        Action<GoalWorktreeRecoveryResult> recordReceipt, GoalWorktreeCleanupHooks? hooks, GoalWorktreeRootLock? heldRootLock,
        Func<Kind, GoalWorktreeCustodyDirective>? decide = null)
    {
        ArgumentNullException.ThrowIfNull(readOwnerRefusal);
        ArgumentNullException.ThrowIfNull(recordReceipt);
        var path = WorktreePath(executionDirectory, goalId);
        var branch = BranchName(goalId);
        string? tip = null;
        GoalWorktreeRecoveryResult Result(Kind custody, bool success, bool recreated, string observation) =>
            new(goalId, path, branch, tip, success, recreated, observation) { Custody = custody };

        void RequireDirective(Kind observation, GoalWorktreeCustodyDirective expected)
        {
            if (decide is not null && decide(observation) != expected)
                throw new CustodyException(Kind.Unclassified, $"custody refused for {observation}");
        }

        GoalWorktreeRecoveryResult RecoverLocked()
        {
            using var rootLock = heldRootLock is null ? GoalWorktreeRootLock.TryAcquire(Path.GetDirectoryName(path)!,
                TimeSpan.FromMilliseconds(GitCli.DefaultTimeoutMilliseconds)) : null;
            if (rootLock is null && heldRootLock is null) return Result(Kind.TransientInspection, false, false, "creation/sweep lock unavailable");
            if (readOwnerRefusal() is { } owner) return Result(Kind.OwnerRefused, false, false, owner);
            RequireUnredirectedRecoveryPath(path);
            var listing = GoalWorktreeRegistrationListing.Read(executionDirectory, hooks ?? new());
            RequireRecoveryListing(listing);
            var registration = RecoveryRegistration(listing, path, branch);
            tip = ReadRecoveryRevision(executionDirectory, $"refs/heads/{branch}^{{commit}}");
            if (Directory.Exists(path) || File.Exists(path))
            {
                // A concurrent completed recovery is reusable; an empty/partial checkout is not.
                VerifyRecoveredWorktree(executionDirectory, path, branch, tip, registration);
                RequireDirective(Kind.VerifiedExisting, GoalWorktreeCustodyDirective.Reuse);
                var reused = Result(Kind.VerifiedExisting, true, false, "reused verified existing worktree");
                recordReceipt(reused);
                return reused;
            }
            if (registration is { Locked: true }) throw new CustodyException(Kind.LockedRegistration, "canonical registration is locked");
            if (registration is not null && registration.Head != tip)
                throw new CustodyException(Kind.StaleHead, "stale registration HEAD differs from preserved branch tip");
            // Recheck immediately before the single exact-path mutation. No cleanup, prune,
            // branch creation, freshness merge, reset or retry is authorized here.
            RequireUnredirectedRecoveryPath(path);
            if (Directory.Exists(path) || File.Exists(path)) throw new CustodyException(Kind.PathAppeared, "canonical path appeared before recovery");
            if (readOwnerRefusal() is { } changedOwner) return Result(Kind.OwnerRefused, false, false, changedOwner);
            var current = GoalWorktreeRegistrationListing.Read(executionDirectory, hooks ?? new());
            RequireRecoveryListing(current);
            var confirmed = RecoveryRegistration(current, path, branch);
            if (confirmed is { Locked: true })
                throw new CustodyException(Kind.LockedRegistration, "canonical registration is locked");
            // Moving the branch also changes the HEAD reported by the registration listing.
            if (ReadRecoveryRevision(executionDirectory, $"refs/heads/{branch}^{{commit}}") != tip)
                throw new CustodyException(Kind.TipChanged, "branch tip changed before recovery");
            if (confirmed != registration)
                throw new CustodyException(Kind.ForeignRegistration, "registration changed before recovery");
            RequireUnredirectedRecoveryPath(path);
            if (Directory.Exists(path) || File.Exists(path)) throw new CustodyException(Kind.PathAppeared, "canonical path appeared before recovery");
            RequireDirective(Kind.Missing, GoalWorktreeCustodyDirective.Recover);
            var add = AddWorktree(executionDirectory, path, branch, branchExists: true,
                recoverStaleRegistration: registration is not null);
            RequireRecoveryGit(add, "worktree add");
            var after = GoalWorktreeRegistrationListing.Read(executionDirectory, hooks ?? new());
            RequireRecoveryListing(after);
            RequireUnredirectedRecoveryPath(path);
            VerifyRecoveredWorktree(executionDirectory, path, branch, tip, RecoveryRegistration(after, path, branch));
            RequireDirective(Kind.Restored, GoalWorktreeCustodyDirective.Reuse);
            var recovered = Result(Kind.Restored, true, true, registration is null ? "absent registration restored" : "exact stale registration restored");
            // Persist success before releasing root protection or reporting readiness.
            recordReceipt(recovered);
            return recovered;
        }
        GoalWorktreeRecoveryResult result;
        try { result = RecoverLocked(); }
        catch (OperationCanceledException ex)
        {
            recordReceipt(Result(Kind.TransientInspection, false, false, $"recovery interrupted: {ex.Message}"));
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            var kind = ex switch
            {
                CustodyException observed => observed.Evidence,
                TimeoutException => Kind.TransientInspection,
                System.ComponentModel.Win32Exception { NativeErrorCode: 32 or 33 } => Kind.TransientInspection,
                IOException { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) } => Kind.TransientInspection,
                _ => Kind.Unclassified
            };
            result = Result(kind, false, false, ex.Message);
        }
        if (!result.Succeeded) recordReceipt(result);
        return result;
    }

    private sealed class CustodyException(Kind kind, string message) : InvalidOperationException(message)
    {
        internal Kind Evidence { get; } = kind;
    }

    private static void RequireRecoveryListing(GoalWorktreeRegistrationListing listing)
    {
        if (!listing.Succeeded || !listing.Terminated)
            throw new CustodyException(Kind.TransientInspection, $"registration listing unavailable: {listing.FailureReason ?? "unterminated listing"}");
        if (listing.Records.GroupBy(r => r.Path, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).Any(g => g.Count() != 1))
            throw new CustodyException(Kind.ForeignRegistration, "duplicate worktree registrations");
    }

    private static GoalWorktreeRegistration? RecoveryRegistration(GoalWorktreeRegistrationListing listing, string path, string branch)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var canonical = GoalWorktreeLayout.NormalizePath(path);
        var matches = listing.Records.Where(r => string.Equals(r.Path, canonical, comparison)).ToArray();
        if (matches.Length > 1 || matches.Any(r => r.Branch != $"refs/heads/{branch}" || r.Bare))
            throw new CustodyException(Kind.ForeignRegistration, "canonical path has a foreign or ambiguous registration");
        if (listing.Records.Any(r => r.Branch == $"refs/heads/{branch}" && !string.Equals(r.Path, canonical, comparison)))
            throw new CustodyException(Kind.ForeignRegistration, "expected branch is registered at another path");
        return matches.SingleOrDefault();
    }

    private static void VerifyRecoveredWorktree(string repo, string path, string branch, string tip, GoalWorktreeRegistration? registration)
    {
        if (!File.Exists(Path.Combine(path, ".git")) || registration is null || registration.Locked || registration.Head != tip)
            throw new CustodyException(registration switch
            {
                { Locked: true } => Kind.LockedRegistration,
                { Head: var head } when head != tip => Kind.StaleHead,
                _ => Kind.PartialTree
            }, "existing directory or registration is incomplete, partial or locked");
        if ((File.GetAttributes(Path.Combine(path, ".git")) & FileAttributes.ReparsePoint) != 0)
            throw new CustodyException(Kind.RedirectedPath, "redirected worktree Git link");
        GitCli.GitResult QueryPath(string directory, string operation, params string[] arguments) =>
            GitPathQuery.Run(directory, () =>
            {
                var result = GitCli.Run(directory, ["rev-parse", .. arguments]);
                RequireRecoveryGit(result, operation);
                return result;
            }, arguments);
        var expectedCommon = QueryPath(repo, "repository common directory", "--path-format=absolute", "--git-common-dir");
        var actualCommon = QueryPath(path, "worktree common directory", "--path-format=absolute", "--git-common-dir");
        var topLevel = QueryPath(path, "worktree root", "--show-toplevel");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(GoalWorktreeLayout.NormalizePath(expectedCommon.Output.Trim()), GoalWorktreeLayout.NormalizePath(actualCommon.Output.Trim()), comparison) ||
            !string.Equals(GoalWorktreeLayout.NormalizePath(topLevel.Output.Trim()), GoalWorktreeLayout.NormalizePath(path), comparison))
            throw new CustodyException(Kind.ForeignMetadata, "worktree Git metadata belongs to a foreign repository or path");
        var symbolic = GitCli.Run(path, "symbolic-ref", "--quiet", "HEAD");
        RequireRecoveryGit(symbolic, "symbolic HEAD");
        if (symbolic.Output.Trim() != $"refs/heads/{branch}" || ReadRecoveryRevision(path, "HEAD^{commit}") != tip ||
            ReadRecoveryRevision(repo, $"refs/heads/{branch}^{{commit}}") != tip)
            throw new CustodyException(Kind.StaleHead, "recovered branch or HEAD differs from preserved branch tip");
        // Valid metadata alone also describes a failed checkout. Observe both index and
        // working tree before reuse, without refreshing, resetting or repairing either.
        var status = GitCli.Run(path, "status", "--porcelain=v1", "--untracked-files=no");
        RequireRecoveryGit(status, "tracked checkout status");
        if (!string.IsNullOrWhiteSpace(status.Output))
            throw new CustodyException(Kind.DirtyTrackedStatus, "existing directory has incomplete or dirty tracked checkout state");
    }

    private static string ReadRecoveryRevision(string repo, string revision)
    {
        var result = GitCli.Run(repo, "rev-parse", "--verify", revision);
        RequireRecoveryGit(result, revision);
        var commit = result.Output.Trim();
        if (commit.Length is not (40 or 64) || !commit.All(Uri.IsHexDigit))
            throw new CustodyException(Kind.Unclassified, $"unusable revision for {revision}");
        return commit;
    }

    private static void RequireRecoveryGit(GitCli.GitResult result, string operation)
    {
        if (!result.ProcessStarted || result.ExitCode != 0 || result.DrainTimedOut)
        {
            var kind = !result.ProcessStarted || result.DrainTimedOut || result.ExitCode == -1
                ? Kind.TransientInspection : Kind.Unclassified;
            throw new CustodyException(kind, $"{operation} failed: exit={result.ExitCode} started={result.ProcessStarted} drain_timed_out={result.DrainTimedOut} {result.Error}");
        }
    }

    private static void RequireUnredirectedRecoveryPath(string path)
    {
        for (string? component = Path.GetFullPath(path); component is not null; component = Path.GetDirectoryName(component))
        {
            try
            {
                var attributes = File.GetAttributes(component);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new CustodyException(Kind.RedirectedPath, $"redirected recovery path component: {component}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
