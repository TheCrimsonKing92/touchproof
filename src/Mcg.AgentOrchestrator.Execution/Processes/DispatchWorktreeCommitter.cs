using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class DispatchWorktreeCommitter
{
    private readonly Func<string, string[], GitCli.GitResult> _runGit;
    private readonly bool _useInProcessStatus;
    private readonly bool _useFramedDispatchLog;
    private readonly Func<string, string, string?>? _resolveRevision;
    private readonly Func<string, bool> _directoryExists;
    private readonly Func<string, bool> _fileExists;
    private readonly Action? _beforeWorktreeInspection;
    private readonly ConcurrentDictionary<WorktreeInspectionCacheKey, GoalWorktreeInspectionResult> _worktreeInspectionCache = [];

    internal DispatchWorktreeCommitter(
        Func<string, string[], GitCli.GitResult>? runGit = null,
        Func<string, bool>? directoryExists = null,
        Func<string, bool>? fileExists = null,
        Action? beforeWorktreeInspection = null,
        Func<string, string, string?>? resolveRevision = null,
        bool? framedDispatchLog = null)
    {
        _runGit = runGit ?? GitCli.Run;
        _useInProcessStatus = runGit is null;
        // Injected runners can opt in once they support the framed log command.
        _useFramedDispatchLog = framedDispatchLog ?? (runGit is null);
        _resolveRevision = runGit is null ? resolveRevision ??
            ((directory, revision) => GitRevisionReader.Shared.TryResolve(directory, revision, out var id) ? id : null) : null;
        _directoryExists = directoryExists ?? Directory.Exists;
        _fileExists = fileExists ?? File.Exists;
        _beforeWorktreeInspection = beforeWorktreeInspection;
    }

    internal void BeginRefreshCycle() => _worktreeInspectionCache.Clear();

    // Commits the worker's uncommitted worktree edits from the orchestrator after verification guards
    // pass. The dirty path list is filtered from git status so generated/noise paths are not absorbed
    // into the recovery commit.
    internal CommitWorktreeEditsResult TryCommitWorktreeEdits(
        string workingDirectory,
        string subject,
        IReadOnlyList<string> dirtyPaths) =>
        TryCommitWorktreeEdits(workingDirectory, subject, null, dirtyPaths);

    internal CommitWorktreeEditsResult TryCommitWorktreeEdits(
        string workingDirectory,
        OrchestratorCommitMessage message,
        IReadOnlyList<string> dirtyPaths) =>
        TryCommitWorktreeEdits(workingDirectory, message.Subject, message.Body, dirtyPaths);

    private CommitWorktreeEditsResult TryCommitWorktreeEdits(
        string workingDirectory,
        string subject,
        string? body,
        IReadOnlyList<string> dirtyPaths)
    {
        try
        {
            if (dirtyPaths.Count == 0)
            {
                return CommitWorktreeEditsResult.Failed("Orchestrator commit-on-behalf skipped: no commit-worthy dirty paths.");
            }

            var (add, _) = StageFromPathspecFile(workingDirectory, dirtyPaths);
            if (!add.Succeeded || !add.ProcessStarted)
            {
                var fallback = TryStageUnstagedDirtyPaths(workingDirectory, dirtyPaths);
                if (!fallback.Succeeded)
                {
                    return fallback;
                }
            }

            var staged = _runGit(workingDirectory, ["diff", "--cached", "--name-only"]);
            if (staged.ExitCode != 0 || string.IsNullOrWhiteSpace(staged.Output))
            {
                // Nothing to commit (e.g. only the excluded sandbox scratch was dirty) — leave the
                // dispatch to fail/report rather than create an empty commit.
                return staged.ExitCode == 0
                    ? CommitWorktreeEditsResult.Failed("Orchestrator commit-on-behalf found no staged changes after git add.")
                    : CommitWorktreeEditsResult.FromGitFailure("diff", ["diff", "--cached", "--name-only"], staged);
            }

            var substantive = _runGit(
                workingDirectory,
                ["diff", "--cached", "--ignore-all-space", "--quiet", "--exit-code", "--"]);
            if (substantive.ExitCode == 0)
            {
                return CommitWorktreeEditsResult.Failed("Orchestrator commit-on-behalf found no substantive staged changes after ignoring whitespace.");
            }

            if (substantive.ExitCode != 1)
            {
                return CommitWorktreeEditsResult.FromGitFailure(
                    "diff",
                    ["diff", "--cached", "--ignore-all-space", "--quiet", "--exit-code", "--"],
                    substantive);
            }

            var messageFile = Path.Combine(GetCommitTempDirectory(workingDirectory), $"commit-message-{Guid.NewGuid():N}.txt");
            try
            {
                var message = string.IsNullOrWhiteSpace(body) ? subject : $"{subject}\n\n{body}";
                File.WriteAllText(messageFile, message, new UTF8Encoding(false));
                string[] commitArgs = ["commit", "-F", messageFile];
                var commit = _runGit(workingDirectory, commitArgs);
                return commit.Succeeded
                    ? CommitWorktreeEditsResult.Success
                    : CommitWorktreeEditsResult.FromGitFailure("commit", commitArgs, commit);
            }
            finally
            {
                try
                {
                    File.Delete(messageFile);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Preserve the commit result or the original write failure.
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return CommitWorktreeEditsResult.Failed(
                $"Orchestrator commit-on-behalf failed with {ex.GetType().Name}: {NormalizeDiagnosticText(ex.Message)}");
        }
    }

    private CommitWorktreeEditsResult TryStageUnstagedDirtyPaths(
        string workingDirectory,
        IReadOnlyList<string> dirtyPaths)
    {
        string[] statusArgs = ["status", "--porcelain=v1", "-z", "--untracked-files=all"];
        var status = _runGit(workingDirectory, statusArgs);
        if (!status.Succeeded || !status.ProcessStarted || status.DrainTimedOut)
        {
            return CommitWorktreeEditsResult.FromGitFailure("status", statusArgs, status);
        }

        var paths = ParseUnstagedDirtyPaths(status.Output, dirtyPaths);
        if (paths.Count == 0)
        {
            return CommitWorktreeEditsResult.Success;
        }

        var (add, addArgs) = StageFromPathspecFile(workingDirectory, paths);
        return add.Succeeded && add.ProcessStarted && !add.DrainTimedOut
            ? CommitWorktreeEditsResult.Success
            : CommitWorktreeEditsResult.FromGitFailure("add", addArgs, add);
    }

    private (GitCli.GitResult Result, string[] Arguments) StageFromPathspecFile(
        string workingDirectory,
        IReadOnlyList<string> paths)
    {
        var pathspecFile = Path.Combine(GetCommitTempDirectory(workingDirectory), $"pathspec-{Guid.NewGuid():N}.nul");
        try
        {
            File.WriteAllText(pathspecFile, string.Join('\0', paths) + '\0', new UTF8Encoding(false));
            string[] addArgs = ["add", "-A", $"--pathspec-from-file={pathspecFile}", "--pathspec-file-nul"];
            return (_runGit(workingDirectory, addArgs), addArgs);
        }
        finally
        {
            File.Delete(pathspecFile);
        }
    }

    private static string GetCommitTempDirectory(string workingDirectory)
    {
        var tempDirectory = OrchestratorTempRoot.GetPurposeDirectory("commit-pathspecs");
        var relativeTemp = Path.GetRelativePath(Path.GetFullPath(workingDirectory), tempDirectory);
        if (!Path.IsPathRooted(relativeTemp) && relativeTemp != ".." &&
            !relativeTemp.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The system temp directory must be outside the worktree.");
        }

        return tempDirectory;
    }

    private static IReadOnlyList<string> ParseUnstagedDirtyPaths(
        string status,
        IReadOnlyList<string> dirtyPaths)
    {
        var dirty = dirtyPaths.ToHashSet(StringComparer.Ordinal);
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        var offset = 0;
        while (offset < status.Length)
        {
            var end = status.IndexOf('\0', offset);
            if (end < offset + 4 || status[offset + 2] != ' ')
            {
                throw new InvalidOperationException("Incomplete or malformed NUL-delimited git status entry.");
            }

            var indexCode = status[offset];
            var worktreeCode = status[offset + 1];
            var path = status[(offset + 3)..end];
            offset = end + 1;
            // Porcelain v1 -z emits the destination first, then a separate source field.
            if (indexCode is 'R' or 'C' || worktreeCode is 'R' or 'C')
            {
                end = status.IndexOf('\0', offset);
                if (end <= offset)
                {
                    throw new InvalidOperationException("Incomplete git status rename or copy source.");
                }

                offset = end + 1;
            }

            if (worktreeCode != ' ' && dirty.Contains(path))
            {
                paths.Add(path);
            }
        }

        return paths.ToArray();
    }

    internal CommitWorktreeEditsResult TryCommitCheckpoint(
        string workingDirectory,
        InterruptedWorkCheckpoint checkpoint,
        IReadOnlyList<string> dirtyPaths) =>
        TryCommitWorktreeEdits(workingDirectory, checkpoint.RenderCommitMessage(), dirtyPaths);

    internal static OrchestratorCommitMessage BuildOrchestratorCommitMessage(
        Goal goal,
        TaskSpec task,
        string? dispatchId,
        string standardOutput,
        string standardError,
        IReadOnlyList<string> committedPaths) =>
        OrchestratorCommitMessage.ForWorker(
            goal,
            task,
            dispatchId,
            ExtractWorkerSummary(standardOutput, standardError),
            committedPaths);

    private static string ExtractWorkerSummary(string standardOutput, string standardError)
    {
        if (WorkerResultParser.TryParseFields($"{standardOutput}\n{standardError}", out var fields, out _) &&
            fields.TryGetValue("summary", out var summary))
        {
            return NormalizeCommitSubjectPart(summary);
        }

        foreach (var line in $"{standardOutput}\n{standardError}".Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 ||
                WorkerResultParser.IsOpener(trimmed) ||
                WorkerResultParser.IsEndMarker(trimmed) ||
                trimmed.Contains(':', StringComparison.Ordinal))
            {
                continue;
            }

            return NormalizeCommitSubjectPart(trimmed);
        }

        return string.Empty;
    }

    private static string NormalizeCommitSubjectPart(string value)
    {
        return Regex.Replace(value.Trim(), @"\s+", " ");
    }

    internal static string BuildCommitOnBehalfFailureDiagnostic(
        string gitFailureDiagnostic,
        GoalWorktreeDispatchEvidence worktreeEvidence)
    {
        return gitFailureDiagnostic + " " +
            "Developer/Tester dispatch exited 0 but left the worktree dirty. " +
            "Commit-on-behalf failure is retryable; worktree preserved. " +
            "operator_action=inspect the preserved worktree, resolve the named git failure, then rerun refresh-dispatch for this task; " +
            $"branch={worktreeEvidence.Branch}; head={worktreeEvidence.Head}; worktree={worktreeEvidence.WorktreeStatus}; " +
            $"commits_after_dispatch={worktreeEvidence.CommitsAfterDispatch}; status_short={worktreeEvidence.StatusShort}.";
    }

    internal GoalWorktreeInspectionResult InspectGoalWorktree(
        string workingDirectory,
        GoalId goalId,
        DateTimeOffset dispatchedAt,
        bool forceRefresh = false,
        string? expectedBranch = null)
    {
        var key = new WorktreeInspectionCacheKey(workingDirectory, goalId, dispatchedAt, expectedBranch);
        if (!forceRefresh && _worktreeInspectionCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        _beforeWorktreeInspection?.Invoke();
        var result = InspectGoalWorktreeCore(workingDirectory, goalId, dispatchedAt, expectedBranch);
        _worktreeInspectionCache[key] = result;
        return result;
    }

    internal bool TryInspectGoalWorktree(
        string workingDirectory,
        GoalId goalId,
        DateTimeOffset dispatchedAt,
        out GoalWorktreeDispatchEvidence evidence,
        bool forceRefresh = false)
    {
        var inspection = InspectGoalWorktree(workingDirectory, goalId, dispatchedAt, forceRefresh);
        evidence = inspection.Evidence;
        return inspection.IsAvailable;
    }

    private GoalWorktreeInspectionResult InspectGoalWorktreeCore(
        string workingDirectory,
        GoalId goalId,
        DateTimeOffset dispatchedAt,
        string? expectedBranch = null)
    {
        if (!_directoryExists(workingDirectory))
        {
            return GoalWorktreeInspectionResult.Unavailable("directory-missing", "git-not-run");
        }

        if (!_fileExists(Path.Combine(workingDirectory, ".git")))
        {
            return GoalWorktreeInspectionResult.Unavailable("git-metadata-missing", "git-not-run");
        }

        var branch = _runGit(workingDirectory, ["branch", "--show-current"]);
        expectedBranch ??= GoalWorktreeLayout.BranchName(goalId);
        if (branch.ExitCode != 0)
        {
            return GoalWorktreeInspectionResult.Unavailable(
                "branch-inspection-failed",
                BuildGitInspectionReceipt("branch", branch));
        }

        if (!string.Equals(branch.Output.Trim(), expectedBranch, StringComparison.Ordinal))
        {
            return GoalWorktreeInspectionResult.Unsafe(
                "branch-mismatch",
                $"expected={expectedBranch}; actual={NormalizeDiagnosticText(branch.Output)}");
        }

        var resolved = _resolveRevision?.Invoke(workingDirectory, "HEAD");
        var head = resolved is not null ? new GitCli.GitResult(0, resolved + "\n", "") :
            _runGit(workingDirectory, ["rev-parse", "HEAD"]);
        GitCli.GitResult status;
        WorktreeScanDeadlineFailure? statusDeadline = null;
        if (!_useInProcessStatus ||
            !WorktreeChangeSetScanner.TryReadTickStatusOutput(workingDirectory, "DispatchWorktreeCommitter.InspectGoalWorktreeCore",
                WorktreeChangeSetScanner.StatusUntracked.All, nulDelimited: false, out status, out statusDeadline))
        {
            if (statusDeadline is { } deadline)
                return GoalWorktreeInspectionResult.Unavailable(WorktreeScanDeadlineFailure.Kind,
                    $"operation=status; entries={deadline.EntriesObserved}; elapsed_ms={deadline.ElapsedMs}")
                    with { ScanDeadline = deadline };

            status = _runGit(workingDirectory, ["status", "--short", "--untracked-files=all"]);
        }
        var log = _useFramedDispatchLog ? DispatchWorktreeLogReader.TryRead(_runGit, workingDirectory, dispatchedAt) : null;
        GitCli.GitResult? dispatch = null;
        GitCli.GitResult? changedPaths = null;
        if (log is null)
        {
            dispatch = _runGit(workingDirectory, ["log", "--format=%H", $"--since={dispatchedAt:O}"]);
            changedPaths = _runGit(workingDirectory, ["log", "--name-only", "--format=", $"--since={dispatchedAt:O}"]);
        }

        var failedGitOperation = new[]
        {
            (Name: "head", Result: (GitCli.GitResult?)head),
            (Name: "status", Result: (GitCli.GitResult?)status),
            (Name: "dispatch-log", Result: dispatch),
            (Name: "changed-paths", Result: changedPaths)
        }.FirstOrDefault(item => item.Result is { } result && (!result.Succeeded || result.DrainTimedOut));
        if (failedGitOperation.Result is { } failure)
        {
            return GoalWorktreeInspectionResult.Unavailable(
                "git-inspection-failed",
                BuildGitInspectionReceipt(failedGitOperation.Name, failure));
        }

        var commitsAfterDispatch = log?.CommitCount ?? dispatch!.Value.Output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Length;
        var pathsChangedAfterDispatch = (log?.PathText ?? changedPaths!.Value.Output)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (commitsAfterDispatch > 0 && pathsChangedAfterDispatch.Length == 0 &&
            IntegrationMergeChangedPaths.Read(workingDirectory, _runGit) is { } integrationPaths)
            pathsChangedAfterDispatch = [.. integrationPaths];

        var filteredStatusOutput = GitCli.FilterCommitWorthyStatus(status.Output);
        var evidence = new GoalWorktreeDispatchEvidence(
            branch.Output.Trim(),
            head.Output.Trim(),
            ComputeDirtyStateHash(status.Output),
            string.IsNullOrWhiteSpace(filteredStatusOutput),
            string.IsNullOrWhiteSpace(filteredStatusOutput) ? "clean" : "dirty",
            FormatStatusShort(new GitCli.GitResult(status.ExitCode, filteredStatusOutput, string.Empty)),
            commitsAfterDispatch,
            pathsChangedAfterDispatch,
            GitCli.ParseCommitWorthyStatusPaths(filteredStatusOutput));
        return GoalWorktreeInspectionResult.Available(evidence);
    }

    internal static string ComputeDirtyStateHash(string statusOutput)
    {
        var normalized = statusOutput.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    private static string BuildGitInspectionReceipt(string operation, GitCli.GitResult result)
    {
        var detail = string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error;
        var normalizedDetail = NormalizeDiagnosticText(detail);
        return $"operation={operation}; exit_code={result.ExitCode}; drain_timed_out={result.DrainTimedOut.ToString().ToLowerInvariant()}; " +
            $"detail={normalizedDetail[..Math.Min(normalizedDetail.Length, 256)]}";
    }

    private sealed record WorktreeInspectionCacheKey(
        string WorkingDirectory,
        GoalId GoalId,
        DateTimeOffset DispatchedAt,
        string? ExpectedBranch);

    internal static string FormatChangedPaths(IReadOnlyList<string> changedPaths)
    {
        if (changedPaths.Count == 0)
        {
            return "none";
        }

        var entries = changedPaths.Take(8).ToArray();
        return string.Join(" | ", entries);
    }

    private static string FormatStatusShort(GitCli.GitResult status)
    {
        if (status.ExitCode != 0)
        {
            return "unavailable";
        }

        var entries = status.Output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(8)
            .ToArray();
        return entries.Length == 0
            ? "clean"
            : string.Join(" | ", entries);
    }

    internal static string NormalizeDiagnosticText(string value)
    {
        var normalized = string.Join(
            " ",
            value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return string.IsNullOrWhiteSpace(normalized) ? "none" : normalized;
    }
}

internal sealed record GoalWorktreeInspectionResult(
    bool IsAvailable,
    bool IsUnsafe,
    GoalWorktreeDispatchEvidence Evidence,
    string? UnavailableReason,
    string GitReceipt)
{
    internal WorktreeScanDeadlineFailure? ScanDeadline { get; init; }

    public static GoalWorktreeInspectionResult Available(GoalWorktreeDispatchEvidence evidence) =>
        new(true, false, evidence, null, "git-inspection-succeeded");

    public static GoalWorktreeInspectionResult Unsafe(string reason, string gitReceipt) =>
        new(false, true, GoalWorktreeDispatchEvidence.Unknown, reason, gitReceipt);

    public static GoalWorktreeInspectionResult Unavailable(string reason, string gitReceipt) =>
        new(false, false, GoalWorktreeDispatchEvidence.Unknown, reason, gitReceipt);
}

internal sealed record GoalWorktreeDispatchEvidence(
    string Branch,
    string Head,
    string DirtyStateHash,
    bool IsClean,
    string WorktreeStatus,
    string StatusShort,
    int CommitsAfterDispatch,
    IReadOnlyList<string> ChangedPaths,
    IReadOnlyList<string> DirtyPaths)
{
    public bool HasCommitAfterDispatch => CommitsAfterDispatch > 0;
    public bool HasRelevantCommitAfterDispatch => ChangedPaths.Any(path => !GitCli.IsOrchestratorInternalArtifactPath(path));
    public string ChangedPathsSummary => DispatchWorktreeCommitter.FormatChangedPaths(ChangedPaths);

    public static GoalWorktreeDispatchEvidence Unknown { get; } = new("unknown", "unknown", "unknown", false, "unknown", "unavailable", 0, [], []);
}

internal readonly record struct CommitWorktreeEditsResult(bool Succeeded, string Diagnostic)
{
    public static CommitWorktreeEditsResult Success { get; } = new(true, string.Empty);

    public static CommitWorktreeEditsResult Failed(string diagnostic) => new(false, diagnostic);

    public static CommitWorktreeEditsResult FromGitFailure(
        string operation,
        IReadOnlyList<string> arguments,
        GitCli.GitResult result)
    {
        var detail = string.IsNullOrWhiteSpace(result.Error)
            ? result.Output
            : result.Error;
        return Failed(
            "Orchestrator commit-on-behalf git command failed. " +
            $"operation={operation}; command=git {FormatGitArguments(arguments)}; exit_code={result.ExitCode}; " +
            $"error={DispatchWorktreeCommitter.NormalizeDiagnosticText(detail)}.");
    }

    private static string FormatGitArguments(IReadOnlyList<string> arguments)
    {
        return string.Join(
            ' ',
            arguments.Select(argument => argument.Contains(' ', StringComparison.Ordinal) ? $"\"{argument}\"" : argument));
    }
}
