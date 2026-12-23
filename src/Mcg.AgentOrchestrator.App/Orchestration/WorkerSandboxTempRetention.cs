using System.IO.Enumeration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class WorkerSandboxTempRetention
{
    internal static readonly TimeSpan MinimumAge = TimeSpan.FromHours(72);
    private const FileAttributes EntryKind = FileAttributes.Directory | FileAttributes.ReparsePoint;
    private static readonly EnumerationOptions AllEntries = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    internal static void Sweep(string executionDirectory, IReadOnlyCollection<StorageRetentionGoal> goals,
        DateTimeOffset now, List<EvidenceRetentionDecision> decisions)
    {
        var executionRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(executionDirectory));
        var worktreeContainer = Path.Combine(executionRoot, GoalWorktreeLayout.DirectoryName);
        var cutoff = now.UtcDateTime - MinimumAge;
        foreach (var group in goals.GroupBy(goal => GoalWorktreeLayout.Prefix(new GoalId(goal.GoalId))))
        {
            var ambiguous = group.Skip(1).Any();
            foreach (var goal in group)
            {
                if (goal.IsStoreStandIn)
                    continue;

                var terminal = StorageRetentionMaintenance.IsReclaimableTerminalStatus(goal.Status);
                var owner = terminal ? EvidenceOwnerResolution.UniqueTerminal : EvidenceOwnerResolution.NonTerminal;
                if (group.Key.Length == 0 || group.Key.Any(ch => !char.IsAsciiLetterOrDigit(ch)))
                {
                    decisions.Add(Decision(goal, worktreeContainer, owner, EvidenceRetentionAction.Preserved, "goal-id-unsafe"));
                    continue;
                }

                var id = new GoalId(goal.GoalId);
                var worktree = GoalWorktreeLayout.WorktreePath(executionRoot, id);
                if (!string.Equals(Path.GetDirectoryName(worktree), worktreeContainer, StringComparison.OrdinalIgnoreCase))
                {
                    decisions.Add(Decision(goal, worktreeContainer, owner, EvidenceRetentionAction.Preserved, "goal-id-unsafe"));
                    continue;
                }

                var sandbox = Path.Combine(worktree, ".mcg-sandbox");
                var temp = Path.Combine(sandbox, "temp");
                if (ambiguous)
                {
                    decisions.Add(Decision(goal, temp, EvidenceOwnerResolution.AmbiguousPrefix,
                        EvidenceRetentionAction.Preserved, "ambiguous-prefix"));
                    continue;
                }

                var (reason, failure) = CheckRoot(executionRoot, worktreeContainer, worktree, sandbox, temp, id);
                if (reason is not null)
                {
                    decisions.Add(Decision(goal, temp, owner, failure is null
                        ? EvidenceRetentionAction.Preserved : EvidenceRetentionAction.RetainedUndecidable,
                        reason, exceptionType: failure));
                    continue;
                }

                if (terminal && (goal.TerminalAt is null || goal.TerminalAt.Value.UtcDateTime >= cutoff))
                {
                    decisions.Add(Decision(goal, temp, owner, EvidenceRetentionAction.Preserved,
                        goal.TerminalAt is null ? "terminal-time-unrecorded" : "terminal-within-age"));
                    continue;
                }

                SweepTemp(executionRoot, temp, goal, owner, terminal, cutoff, decisions);
            }
        }
    }

    private static (string? Reason, string? ExceptionType) CheckRoot(string executionRoot, string worktreeContainer,
        string worktree, string sandbox, string temp, GoalId id)
    {
        var missingReason = "worktree-missing";
        try
        {
            foreach (var (path, reparseReason) in new[]
            {
                (executionRoot, "execution-root-reparse-point"),
                (worktreeContainer, "worktree-container-reparse-point"),
                (worktree, "worktree-reparse-point")
            })
            {
                var kind = File.GetAttributes(path) & EntryKind;
                if (kind.HasFlag(FileAttributes.ReparsePoint))
                    return (reparseReason, null);
                if (kind != FileAttributes.Directory)
                    return (missingReason, null);
            }

            if (GoalWorktreeLayout.TryResolve(executionRoot, id) is null)
            {
                // File.Exists also returns false on access errors. Probe the metadata to distinguish them.
                _ = File.GetAttributes(Path.Combine(worktree, ".git"));
                return (missingReason, null);
            }

            missingReason = "temp-missing";
            var sandboxKind = File.GetAttributes(sandbox) & EntryKind;
            if (sandboxKind.HasFlag(FileAttributes.ReparsePoint))
                return ("sandbox-reparse-point", null);
            if (sandboxKind != FileAttributes.Directory)
                return (missingReason, null);

            var tempKind = File.GetAttributes(temp) & EntryKind;
            if (tempKind.HasFlag(FileAttributes.ReparsePoint))
                return ("temp-reparse-point", null);
            return tempKind == FileAttributes.Directory ? (null, null) : (missingReason, null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (missingReason, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ("inaccessible", ex.GetType().Name);
        }
    }

    private static void SweepTemp(string executionRoot, string temp, StorageRetentionGoal goal,
        EvidenceOwnerResolution owner, bool terminal, DateTime cutoff, List<EvidenceRetentionDecision> decisions)
    {
        long attempted = 0;
        long reclaimed = 0;
        string? locked = null;
        string? uncertain = null;
        bool rootDeleted = false;
        try
        {
            Visit(new Entry(temp, FileAttributes.Directory, default), isRoot: true);
        }
        catch (OverflowException ex)
        {
            uncertain = ex.GetType().Name;
        }

        if (terminal)
        {
            var (action, reason, failure) = (rootDeleted, uncertain, locked) switch
            {
                (true, _, _) => (EvidenceRetentionAction.Deleted, "terminal-past-age", (string?)null),
                (false, not null, _) => (EvidenceRetentionAction.RetainedUndecidable, "terminal-partial", uncertain),
                (false, null, not null) => (EvidenceRetentionAction.DeferredLocked, "terminal-partial-locked", locked),
                _ => (EvidenceRetentionAction.RetainedUndecidable, "terminal-partial", null)
            };
            decisions.Add(Decision(goal, temp, owner, action, reason, attempted, reclaimed, failure));
        }

        void Record(string path, EvidenceRetentionAction action, string reason, long length = 0, string? failure = null)
        {
            var deletedBytes = action == EvidenceRetentionAction.Deleted ? length : 0;
            if (terminal)
            {
                attempted = checked(attempted + length);
                reclaimed = checked(reclaimed + deletedBytes);
                if (action == EvidenceRetentionAction.DeferredLocked)
                    locked ??= failure;
                if (action == EvidenceRetentionAction.RetainedUndecidable)
                    uncertain ??= failure;
            }
            else
            {
                decisions.Add(Decision(goal, path, owner, action, reason, length, deletedBytes, failure));
            }
        }

        void Visit(Entry entry, bool isRoot = false)
        {
            var path = entry.Path;
            long length = 0;
            try
            {
                VerifyEntry(executionRoot, entry);
                // Capture directory age before visiting children. Removing a child changes its parent's time.
                var withinAge = !terminal && !isRoot &&
                    (entry.LastWriteUtc >= cutoff || File.GetLastWriteTimeUtc(path) >= cutoff);
                if (entry.Kind == FileAttributes.Directory)
                {
                    var children = new FileSystemEnumerable<Entry>(path, static (ref FileSystemEntry child) =>
                        new Entry(child.ToFullPath(), child.Attributes & EntryKind, child.LastWriteTimeUtc.UtcDateTime),
                        AllEntries).ToArray();
                    foreach (var child in children)
                        Visit(child);
                }

                if (isRoot && !terminal)
                    return;
                if (withinAge)
                {
                    Record(path, EvidenceRetentionAction.Preserved, "live-within-age");
                    return;
                }

                VerifyEntry(executionRoot, entry);
                if (entry.Kind.HasFlag(FileAttributes.Directory))
                {
                    if (entry.Kind == FileAttributes.Directory &&
                        Directory.EnumerateFileSystemEntries(path, "*", AllEntries).Any())
                    {
                        Record(path, EvidenceRetentionAction.Preserved, "live-directory-not-empty");
                        return;
                    }

                    Directory.Delete(path);
                }
                else
                {
                    if (!terminal && File.GetLastWriteTimeUtc(path) >= cutoff)
                    {
                        Record(path, EvidenceRetentionAction.Preserved, "live-within-age");
                        return;
                    }

                    if (entry.Kind == 0)
                    {
                        length = new FileInfo(path).Length;
                        // Match TryDeleteExclusive's share mode while retaining the OS error for classification.
                        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                        VerifyEntry(executionRoot, entry);
                        if (!terminal && File.GetLastWriteTimeUtc(path) >= cutoff)
                        {
                            Record(path, EvidenceRetentionAction.Preserved, "live-within-age");
                            return;
                        }
                    }

                    File.Delete(path);
                }

                rootDeleted |= isRoot;
                Record(path, EvidenceRetentionAction.Deleted, "live-past-age", length);
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                Record(path, EvidenceRetentionAction.DeferredLocked, "live-locked", length, ex.GetType().Name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Record(path, EvidenceRetentionAction.RetainedUndecidable, "inaccessible", length, ex.GetType().Name);
            }
        }
    }

    private static void VerifyEntry(string executionRoot, Entry entry)
    {
        // Check each ancestor from the outside in before resolving a child path.
        var directory = executionRoot;
        var components = Path.GetRelativePath(executionRoot, entry.Path).Split(Path.DirectorySeparatorChar);
        foreach (var component in components.AsSpan(0, components.Length - 1))
        {
            if ((File.GetAttributes(directory) & EntryKind) != FileAttributes.Directory)
                throw new IOException("A sandbox temp ancestor changed before traversal or removal.");
            directory = Path.Combine(directory, component);
        }

        if ((File.GetAttributes(directory) & EntryKind) != FileAttributes.Directory ||
            (File.GetAttributes(entry.Path) & EntryKind) != entry.Kind)
        {
            throw new IOException("A sandbox temp entry changed before traversal or removal.");
        }
    }

    private static bool IsSharingViolation(IOException failure) =>
        (failure.HResult & 0xffff) is 32 or 33 || (!OperatingSystem.IsWindows() && (failure.HResult & 0xffff) == 11);

    private static EvidenceRetentionDecision Decision(StorageRetentionGoal goal, string path, EvidenceOwnerResolution owner,
        EvidenceRetentionAction action, string reason, long attempted = 0, long reclaimed = 0, string? exceptionType = null) =>
        new(EvidenceArtifactFamily.WorkerSandboxTemp, action, path, goal.GoalId, owner,
            "worker-sandbox-temp-" + reason, BytesAttempted: attempted, BytesReclaimed: reclaimed,
            FailureExceptionType: exceptionType);

    private readonly record struct Entry(string Path, FileAttributes Kind, DateTime LastWriteUtc);
}
