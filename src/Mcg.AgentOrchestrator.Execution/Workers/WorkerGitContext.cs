using System.Text;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record ReviewerRoundTouchScope(
    IReadOnlyList<ReviewFindingLocation> TouchedAnchors,
    string? Diagnostic = null);

internal sealed class WorkerGitContext
{
    private readonly Func<string, int, string[], GitCli.GitResult> _reviewerMergeTreeGitRunner;
    private readonly ReviewerMergeTreeStatusMemo? _mergeTreeMemo;

    private const int DiffSummaryMaxChars = 6000;
    internal const int ReviewerChangedFilePromptMaxFiles = 120;
    internal const string ReviewerScopeUnavailableErrorCode = "ERR_REVIEWER_SCOPE_UNAVAILABLE";
    internal const string ReviewerMergeBaseUnavailableErrorCode = "ERR_REVIEWER_MERGE_BASE_UNAVAILABLE";
    internal const string ReviewerMergeTreeUnavailableErrorCode = "ERR_REVIEWER_MERGE_TREE_UNAVAILABLE";
    internal const string ReviewerRoundTouchScopeUnavailableErrorCode = "ERR_REVIEWER_ROUND_TOUCH_SCOPE_UNAVAILABLE";
    internal const int DiffSummaryRetrievalMaxChars = DiffSummaryMaxChars;

    internal WorkerGitContext(
        Func<string, int, string[], GitCli.GitResult>? reviewerMergeTreeGitRunner = null,
        Func<string, string, string?>? reviewerMergeTreeCommitResolver = null)
    {
        _reviewerMergeTreeGitRunner = reviewerMergeTreeGitRunner ??
            ((workingDirectory, timeoutMilliseconds, arguments) =>
                GitCli.Run(workingDirectory, timeoutMilliseconds, arguments));
        _mergeTreeMemo = reviewerMergeTreeCommitResolver is null
            ? null : new ReviewerMergeTreeStatusMemo(reviewerMergeTreeCommitResolver);
    }

    internal static string? ReadCurrentMainIdentityForRetry(string workingDirectory, string integrationBranch,
        Func<string, string, string?>? resolveRevision = null)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
            return null;

        var resolved = (resolveRevision ?? ResolveRevision)(workingDirectory, integrationBranch);
        if (resolved is not null) return resolved;
        var main = GitCli.Run(workingDirectory, "rev-parse", integrationBranch);
        if (main.ExitCode != 0)
            return null;
        var identity = main.Output.Trim();
        return string.IsNullOrWhiteSpace(identity) ? null : identity;
    }

    internal string[] ReadChangedFilesForTestImpact(string workingDirectory)
    {
        if (!LooksLikeGitWorkspace(workingDirectory))
        {
            return [];
        }

        var statusSucceeded = TryRunGit(workingDirectory, ["status", "--short"], out var statusOutput,
            out var scanDeadline, requireComplete: true, scanStatus: true);
        var diffOutput = string.Empty;
        var diffSucceeded = statusSucceeded && WorkerGitStatusChangeReader.TryDeriveDiffNameOnly(
            workingDirectory, statusOutput, out diffOutput);
        if (!diffSucceeded)
        {
            // The tracked diff remains available independently of the status scan.
            diffSucceeded = TryRunGit(workingDirectory, ["diff", "--name-only", "HEAD", "--"], out diffOutput);
            if (scanDeadline is null)
                statusSucceeded = TryRunGit(workingDirectory, ["status", "--short"], out statusOutput);
        }

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (diffSucceeded)
        {
            foreach (var line in SplitGitOutput(diffOutput))
            {
                files.Add(line);
            }
        }

        if (statusSucceeded)
        {
            foreach (var line in SplitGitOutput(statusOutput))
            {
                if (line.Length < 4)
                {
                    continue;
                }

                var path = line[3..].Trim();
                var renameIndex = path.IndexOf(" -> ", StringComparison.Ordinal);
                files.Add(renameIndex >= 0 ? path[(renameIndex + 4)..] : path);
            }
        }

        return files.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string? ResolveRevision(string workingDirectory, string revision) =>
        GitRevisionReader.Shared.TryResolve(workingDirectory, revision, out var id) ? id : null;

    internal ReviewerChangedFileScope ReadReviewerChangedFileScope(string workingDirectory, string integrationBranch,
        Func<string, string, string?>? resolveRevision = null)
    {
        if (!LooksLikeGitWorkspace(workingDirectory))
        {
            throw new ReviewerChangedFileScopeException(
                ReviewerScopeUnavailableErrorCode,
                "Reviewer changed-file scope unavailable because the working directory is not a git workspace.");
        }

        var resolved = (resolveRevision ?? ResolveRevision)(workingDirectory, $"{integrationBranch}^{{commit}}");
        var mainResult = resolved is not null ? new GitCli.GitResult(0, resolved + "\n", "") :
            GitCli.RunDirect(workingDirectory, "rev-parse", "--verify", $"{integrationBranch}^{{commit}}");
        if (!mainResult.Succeeded || string.IsNullOrWhiteSpace(mainResult.Output))
        {
            throw new ReviewerChangedFileScopeException(
                ReviewerScopeUnavailableErrorCode,
                $"Reviewer changed-file scope unavailable because git ref '{integrationBranch}' could not be resolved.",
                mainResult.Error);
        }

        var integrationCommit = mainResult.Output.Trim();
        var candidateCommit = (resolveRevision ?? ResolveRevision)(workingDirectory, "HEAD^{commit}");
        if (candidateCommit is null)
        {
            var headResult = GitCli.RunDirect(workingDirectory, "rev-parse", "--verify", "HEAD^{commit}");
            if (!headResult.Succeeded || string.IsNullOrWhiteSpace(headResult.Output))
            {
                throw new ReviewerChangedFileScopeException(
                    ReviewerMergeBaseUnavailableErrorCode,
                    $"Reviewer changed-file scope unavailable because git merge-base {integrationBranch} HEAD could not be computed.",
                    headResult.Error);
            }

            candidateCommit = headResult.Output.Trim();
        }

        var mergeBaseResult = GitCli.Run(workingDirectory, "merge-base", integrationCommit, candidateCommit);
        if (!mergeBaseResult.Succeeded || string.IsNullOrWhiteSpace(mergeBaseResult.Output))
        {
            throw new ReviewerChangedFileScopeException(
                ReviewerMergeBaseUnavailableErrorCode,
                $"Reviewer changed-file scope unavailable because git merge-base {integrationBranch} HEAD could not be computed.",
                mergeBaseResult.Error);
        }

        var mergeBase = mergeBaseResult.Output.Trim();
        // Diff drivers affect rename detection, so use the same candidate attributes as patch extraction.
        // Git quotes non-ASCII bytes and separator characters before the pipe decodes them.
        var diffResult = GitCli.RunWithUtf8Output(workingDirectory, "--no-lazy-fetch", $"--attr-source={candidateCommit}",
            "-c", "core.quotePath=true", "diff", "--raw", "--no-abbrev", "--no-ext-diff", "--no-textconv", "--no-relative",
            mergeBase, candidateCommit, "--");
        if (!diffResult.Succeeded || diffResult.DrainTimedOut)
        {
            throw new ReviewerChangedFileScopeException(
                ReviewerScopeUnavailableErrorCode,
                $"Reviewer changed-file scope unavailable because git diff --name-only {integrationBranch}...HEAD failed.",
                diffResult.Error);
        }

        var records = diffResult.Output.Split('\n');
        if (records[^1].Length != 0)
            throw InvalidScopeMetadata();
        var changes = new List<ReviewerScopedChange>();
        foreach (var record in records.AsSpan(0, records.Length - 1))
        {
            var fields = record.Split('\t');
            var metadata = fields[0].Split(' ');
            if (metadata.Length != 5 || metadata[4].Length == 0)
                throw InvalidScopeMetadata();

            var status = metadata[4][0];
            var paired = status is 'R' or 'C';
            if (fields.Length != (paired ? 3 : 2) || fields[1].Length == 0 || fields[^1].Length == 0)
                throw InvalidScopeMetadata();

            var path = DecodeReviewerPath(fields[^1]);
            var previousPath = paired ? DecodeReviewerPath(fields[1]) : null;
            var oldBlob = ExcerptableBlob(metadata[0].AsSpan(1), metadata[2]);
            var newBlob = ExcerptableBlob(metadata[1], metadata[3]);
            var canHaveTextHunks = oldBlob != newBlob;
            changes.Add(new ReviewerScopedChange(path, previousPath, status, canHaveTextHunks));
        }

        return new ReviewerChangedFileScope(mergeBase, integrationCommit, candidateCommit,
            changes.OrderBy(change => change.Path, StringComparer.OrdinalIgnoreCase).ToArray());

        ReviewerChangedFileScopeException InvalidScopeMetadata() => new(ReviewerScopeUnavailableErrorCode,
            $"Reviewer changed-file scope unavailable because git diff --name-only {integrationBranch}...HEAD failed.",
            "Git returned incomplete changed-file metadata.");
    }

    internal static string DecodeReviewerPath(string gitPath)
    {
        try { return GitCli.UnquotePath(gitPath); }
        catch (DecoderFallbackException) { return ReviewerScopedChange.EncodeNonUtf8Path(gitPath); }
    }

    // Git's SHA-1 and SHA-256 object IDs for the empty blob.
    private static string? ExcerptableBlob(ReadOnlySpan<char> mode, string objectId) =>
        mode is "000000" or "160000" || objectId is
            "e69de29bb2d1d6434b8b29ae775ad8c2e48c5391" or
            "473a0f4c3be8a93681a267e3b1e9a7dcda1185436fe141f7749120a303721813"
            ? null : objectId;

    internal IReadOnlyList<ReviewFindingLocation> ReadReviewerRoundTouchedAnchors(
        string workingDirectory,
        string? previousReviewedCommit,
        string? currentCommit,
        IReadOnlyList<ReviewFindingLocation> anchors) =>
        ReadReviewerRoundTouchScope(
            workingDirectory,
            previousReviewedCommit,
            currentCommit,
            anchors).TouchedAnchors;

    internal ReviewerRoundTouchScope ReadReviewerRoundTouchScope(
        string workingDirectory,
        string? previousReviewedCommit,
        string? currentCommit,
        IReadOnlyList<ReviewFindingLocation> anchors)
    {
        if (anchors.Count == 0)
        {
            return new ReviewerRoundTouchScope(
                [],
                "Round-diff touch proof unavailable because the carried finding ledger has no structural anchors.");
        }

        if (!LooksLikeGitWorkspace(workingDirectory))
        {
            throw new ReviewerRoundTouchScopeException(
                ReviewerRoundTouchScopeUnavailableErrorCode,
                "Reviewer round touched-anchor scope unavailable because the working directory is not a git workspace.");
        }

        var classified = anchors.ToLookup(anchor => IsRepositoryRelativeAnchor(workingDirectory, anchor.File));
        var skippedFiles = classified[false].Select(anchor => anchor.File).Distinct(StringComparer.Ordinal).ToArray();
        var skippedDiagnostic = skippedFiles.Length == 0 ? null
            : "Round-diff touch proof unavailable for carried anchors that are rooted, outside the working directory, or have no file anchor: " +
              string.Join(", ", skippedFiles.Select(file => $"'{file}'")) + ".";
        string? WithSkippedAnchors(string? diagnostic = null) =>
            diagnostic is null ? skippedDiagnostic
                : skippedDiagnostic is null ? diagnostic : $"{diagnostic} {skippedDiagnostic}";

        // No usable baseline: DEGRADE, do not throw. Record why proof is unavailable so an empty list is not
        // misclassified as positive evidence that every carried anchor was untouched. Throwing instead aborted the Reviewer
        // DISPATCH BEFORE IT STARTED, and because a task's first round records no reviewed commit the goal
        // could never advance again: retrying the Developer worked, the Reviewer threw every time, and no
        // operator verb could repopulate the baseline. That wedged goal 5f59b0d6 permanently, and it is
        // reachable from the ordinary review-retry cycle.
        //
        if (string.IsNullOrWhiteSpace(previousReviewedCommit))
        {
            return new ReviewerRoundTouchScope(
                [],
                WithSkippedAnchors("Round-diff touch proof unavailable because the carried finding round has no reviewed-commit baseline."));
        }

        if (string.IsNullOrWhiteSpace(currentCommit))
        {
            return new ReviewerRoundTouchScope(
                [],
                WithSkippedAnchors("Round-diff touch proof unavailable because the current target commit is missing."));
        }

        if (string.Equals(previousReviewedCommit, currentCommit, StringComparison.OrdinalIgnoreCase))
        {
            return new ReviewerRoundTouchScope([], WithSkippedAnchors());
        }

        var touched = new List<ReviewFindingLocation>();
        foreach (var fileGroup in classified[true].GroupBy(anchor => anchor.File, StringComparer.OrdinalIgnoreCase))
        {
            var path = fileGroup.Key.Replace('\\', '/');
            var diff = GitCli.Run(
                workingDirectory,
                "diff",
                "--unified=0",
                previousReviewedCommit,
                currentCommit,
                "--",
                path);
            if (!diff.Succeeded)
            {
                throw new ReviewerRoundTouchScopeException(
                    ReviewerRoundTouchScopeUnavailableErrorCode,
                    $"Reviewer round touched-anchor scope unavailable because git diff failed for '{path}'.",
                    diff.Error);
            }

            if (string.IsNullOrWhiteSpace(diff.Output))
            {
                continue;
            }

            var ranges = ParseChangedLineRanges(diff.Output);
            var oldSource = ReadCommitFile(
                workingDirectory,
                previousReviewedCommit,
                path,
                allowMissing: diff.Output.Contains("--- /dev/null", StringComparison.Ordinal));
            var newSource = ReadCommitFile(
                workingDirectory,
                currentCommit,
                path,
                allowMissing: diff.Output.Contains("+++ /dev/null", StringComparison.Ordinal));
            foreach (var anchor in fileGroup)
            {
                if (AnchorScopeWasTouched(anchor, oldSource, newSource, ranges))
                {
                    touched.Add(anchor);
                }
            }
        }

        return new ReviewerRoundTouchScope(touched, WithSkippedAnchors());
    }

    private static bool IsRepositoryRelativeAnchor(string workingDirectory, string file)
    {
        if (file == ReviewFindingConvergence.NoFileAnchor || Path.IsPathRooted(file))
            return false;

        try
        {
            var root = Path.GetFullPath(workingDirectory);
            var path = Path.GetFullPath(file.Replace('\\', Path.DirectorySeparatorChar), root);
            var boundary = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            return path.Length > root.Length && path.StartsWith(
                boundary,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    internal ReviewerMergeTreeStatus ReadReviewerMergeTreeStatus(
        string workingDirectory,
        string baseReference,
        string headReference = "HEAD")
    {
        if (!LooksLikeGitWorkspace(workingDirectory))
        {
            throw new ReviewerMergeTreeStatusException(
                ReviewerMergeTreeUnavailableErrorCode,
                "Reviewer merge-tree status unavailable because the working directory is not a git workspace.");
        }

        if (_mergeTreeMemo is null ||
            !_mergeTreeMemo.TryResolveKey(workingDirectory, baseReference, headReference, out var key))
            return RunReviewerMergeTree(workingDirectory, baseReference, headReference);
        if (_mergeTreeMemo.TryGet(key, out var remembered)) return remembered;
        var status = RunReviewerMergeTree(workingDirectory, key.Base, key.Head);
        _mergeTreeMemo.Add(key, status);
        return status;
    }

    internal (IReadOnlyList<ReviewerMergeTreeStatus> Results, int Launches) ReadBatchedMergeTreeStatus(
        string directory, string main, IReadOnlyList<string> candidates,
        Func<string, int, string, string[], GitCli.GitResult>? runBatch = null, Action? launched = null)
    {
        if (candidates.Count == 0) return ([], 0);
        if (!IsFullSha(main) || candidates.Any(candidate => !IsFullSha(candidate)))
            throw new ArgumentException("Batched merge checks require immutable commit ids.");

        if (_mergeTreeMemo is null)
            return ReadUncachedMergeTrees(directory, main, candidates, runBatch, launched);

        var ordered = new ReviewerMergeTreeStatus[candidates.Count];
        var missing = new List<string>();
        var positions = new List<int>();
        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            if (_mergeTreeMemo.TryGet((main, candidate), out var remembered))
                ordered[index] = remembered;
            else
            {
                missing.Add(candidate);
                positions.Add(index);
            }
        }
        if (missing.Count == 0) return (ordered, 0);

        var fresh = ReadUncachedMergeTrees(directory, main, missing, runBatch, launched);
        for (var index = 0; index < positions.Count; index++)
            ordered[positions[index]] = fresh.Results[index];
        return (ordered, fresh.Launches);
    }

    private (IReadOnlyList<ReviewerMergeTreeStatus> Results, int Launches) ReadUncachedMergeTrees(
        string directory, string main, IReadOnlyList<string> candidates,
        Func<string, int, string, string[], GitCli.GitResult>? runBatch, Action? launched)
    {
        GitCli.GitResult? batch = null;
        try
        {
            batch = (runBatch ?? ((root, timeout, input, args) =>
                GitCli.RunWithStandardInput(root, timeout, input, args)))(directory,
                GitCli.DefaultTimeoutMilliseconds, string.Concat(candidates.Select(candidate => $"{main} {candidate}\n")),
                ["merge-tree", "--write-tree", "--stdin", "--name-only", "--no-messages"]);
            if (batch.Value.ProcessStarted) launched?.Invoke();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            // A transport failure has the same per-candidate fallback as unusable output.
        }
        if (batch is { Succeeded: true, ProcessStarted: true, DrainTimedOut: false } completed &&
            TryParseBatchedMergeTrees(completed.Output, candidates.Count, out var results))
        {
            if (_mergeTreeMemo is not null)
            {
                for (var index = 0; index < candidates.Count; index++)
                    _mergeTreeMemo.Add((main, candidates[index]), results[index]);
            }
            return (results, 1);
        }

        var fallback = new ReviewerMergeTreeStatus[candidates.Count];
        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            var status = RunReviewerMergeTree(directory, main, candidate, requireComplete: true, launched);
            _mergeTreeMemo?.Add((main, candidate), status);
            fallback[index] = status;
        }
        return (fallback, (batch is { ProcessStarted: true } ? 1 : 0) + candidates.Count);
    }

    private static bool TryParseBatchedMergeTrees(string output, int count,
        out IReadOnlyList<ReviewerMergeTreeStatus> results)
    {
        var records = new List<ReviewerMergeTreeStatus>();
        var fields = output.Split('\0');
        var index = 0;
        while (records.Count < count && index + 2 < fields.Length)
        {
            var status = fields[index++];
            var tree = fields[index++];
            if (status is not ("0" or "1") || !IsFullSha(tree)) break;
            var paths = new List<string>();
            while (index < fields.Length && fields[index].Length > 0) paths.Add(fields[index++]);
            if (index >= fields.Length || (status == "1" && paths.Count != 0) ||
                (status == "0" && paths.Count == 0)) break;
            index++; // --no-messages leaves one NUL record terminator after the paths.
            records.Add(new(status == "1", paths.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                paths.Count, status == "1" ? tree : null));
        }
        results = records;
        return records.Count == count && index == fields.Length - 1 && fields[index].Length == 0;
    }

    private ReviewerMergeTreeStatus RunReviewerMergeTree(string workingDirectory, string baseReference, string headReference,
        bool requireComplete = false, Action? launched = null)
    {
        var mergeTreeResult = _reviewerMergeTreeGitRunner(
            workingDirectory,
            GitCli.DefaultTimeoutMilliseconds,
            [
                "merge-tree",
                "--write-tree",
                "--name-only",
                baseReference,
                headReference
            ]);
        if (mergeTreeResult.ProcessStarted) launched?.Invoke();
        if (requireComplete && mergeTreeResult.DrainTimedOut)
            throw new ReviewerMergeTreeStatusException(ReviewerMergeTreeUnavailableErrorCode,
                "Batched merge fallback returned incomplete git output.");
        if (!mergeTreeResult.ProcessStarted)
        {
            throw new ReviewerMergeTreeStatusException(
                ReviewerMergeTreeUnavailableErrorCode,
                "Reviewer merge-tree status unavailable because git could not start.",
                mergeTreeResult.Error,
                gitProcessStarted: false);
        }
        if (mergeTreeResult.ExitCode == 0)
        {
            var tree = mergeTreeResult.Output
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (requireComplete && (tree is null || !IsFullSha(tree)))
                throw new ReviewerMergeTreeStatusException(ReviewerMergeTreeUnavailableErrorCode,
                    "Batched merge fallback returned no valid tree id.");
            return new ReviewerMergeTreeStatus(IsClean: true, [], 0,
                TreeId: !mergeTreeResult.DrainTimedOut && tree is not null && IsFullSha(tree) ? tree : null);
        }

        var conflictPaths = ParseMergeTreeConflictPaths(mergeTreeResult.Output);
        if (mergeTreeResult.ExitCode == 1 && conflictPaths.Length > 0)
        {
            return new ReviewerMergeTreeStatus(
                IsClean: false,
                conflictPaths,
                conflictPaths.Length);
        }

        throw new ReviewerMergeTreeStatusException(
            ReviewerMergeTreeUnavailableErrorCode,
            $"Reviewer merge-tree status unavailable because git merge-tree --write-tree --name-only {baseReference} {headReference} failed.",
            string.Join(" ", [mergeTreeResult.Output.Trim(), mergeTreeResult.Error.Trim()]).Trim());
    }

    private static string[] ParseMergeTreeConflictPaths(string output)
    {
        var lines = output.ReplaceLineEndings("\n").Split('\n');
        var paths = new List<string>();
        var sawTree = false;
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (!sawTree)
            {
                if (IsFullSha(line))
                {
                    sawTree = true;
                }

                continue;
            }

            if (line.Length == 0 || IsMergeTreeDiagnostic(line))
            {
                break;
            }

            paths.Add(line);
        }

        return paths
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsFullSha(string value) =>
        value.Length == 40 && value.All(Uri.IsHexDigit);

    private static bool IsMergeTreeDiagnostic(string value) =>
        value.StartsWith("Auto-merging ", StringComparison.Ordinal) ||
        value.StartsWith("CONFLICT ", StringComparison.Ordinal);

    private static string[] SplitGitOutput(string output) =>
        output
            .ReplaceLineEndings("\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string ReadCommitFile(
        string workingDirectory,
        string commit,
        string path,
        bool allowMissing)
    {
        if (allowMissing)
        {
            return string.Empty;
        }

        var result = GitCli.Run(workingDirectory, "show", $"{commit}:{path}");
        if (result.Succeeded)
        {
            return result.Output;
        }

        throw new ReviewerRoundTouchScopeException(
            ReviewerRoundTouchScopeUnavailableErrorCode,
            $"Reviewer round touched-anchor scope unavailable because '{path}' could not be read at commit '{commit}'.",
            result.Error);
    }

    private static IReadOnlyList<ChangedLineRange> ParseChangedLineRanges(string diff)
    {
        var ranges = new List<ChangedLineRange>();
        foreach (var rawLine in diff.ReplaceLineEndings("\n").Split('\n'))
        {
            if (!rawLine.StartsWith("@@ ", StringComparison.Ordinal))
            {
                continue;
            }

            var secondMarker = rawLine.IndexOf(" @@", 3, StringComparison.Ordinal);
            var header = secondMarker < 0 ? rawLine : rawLine[..secondMarker];
            var parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3 ||
                !TryParseRange(parts[1], '-', out var oldStart, out var oldCount) ||
                !TryParseRange(parts[2], '+', out var newStart, out var newCount))
            {
                continue;
            }

            ranges.Add(new ChangedLineRange(oldStart, oldCount, newStart, newCount));
        }

        return ranges;
    }

    private static bool TryParseRange(string value, char prefix, out int start, out int count)
    {
        start = 0;
        count = 0;
        if (value.Length < 2 || value[0] != prefix)
        {
            return false;
        }

        var parts = value[1..].Split(',', 2);
        if (!int.TryParse(parts[0], out start))
        {
            return false;
        }

        if (parts.Length == 1)
        {
            count = 1;
            return true;
        }

        return int.TryParse(parts[1], out count);
    }

    private static bool AnchorScopeWasTouched(
        ReviewFindingLocation anchor,
        string oldSource,
        string newSource,
        IReadOnlyList<ChangedLineRange> changedRanges)
    {
        var oldScopes = FindStructuralScopes(oldSource, anchor);
        var newScopes = FindStructuralScopes(newSource, anchor);
        return changedRanges.Any(change =>
            oldScopes.Any(scope => scope.Overlaps(change.OldStart, change.OldCount)) ||
            newScopes.Any(scope => scope.Overlaps(change.NewStart, change.NewCount)));
    }

    private static IReadOnlyList<SourceLineRange> FindStructuralScopes(
        string source,
        ReviewFindingLocation anchor)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return [];
        }

        var lines = source.ReplaceLineEndings("\n").Split('\n');
        var regionPath = anchor.Region
            .Split(['.', ':', '#', '/', '\\', ' ', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
        var regionToken = regionPath.LastOrDefault();
        var matches = FindTokenLines(lines, regionToken, requireDeclaration: true);
        if (matches.Count > 0 && regionPath.Length > 1)
        {
            var ownerTokens = regionPath[..^1];
            matches = matches
                .Where(line => ownerTokens.All(owner =>
                    FindTokenLines(lines, owner, requireDeclaration: true)
                        .Select(ownerLine => FindBraceScope(lines, ownerLine))
                        .Any(scope => scope.Contains(line + 1))))
                .ToList();
        }

        var regionScopes = matches
            .Select(line => FindBraceScope(lines, line))
            .Distinct()
            .ToArray();
        if (string.IsNullOrWhiteSpace(anchor.Hunk))
        {
            return regionScopes;
        }

        var hunkMatches = FindTokenLines(lines, anchor.Hunk, requireDeclaration: false);
        if (regionScopes.Length > 0)
        {
            hunkMatches = hunkMatches
                .Where(line => regionScopes.Any(scope => scope.Contains(line + 1)))
                .ToList();
        }

        return hunkMatches
            .Select(line => new SourceLineRange(line + 1, line + 1))
            .Distinct()
            .ToArray();
    }

    private static List<int> FindTokenLines(string[] lines, string? token, bool requireDeclaration)
    {
        var matches = new List<int>();
        if (string.IsNullOrWhiteSpace(token))
        {
            return matches;
        }

        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var tokenIndex = IndexOfIdentifier(line, token);
            if (tokenIndex < 0)
            {
                continue;
            }

            if (requireDeclaration)
            {
                var prefix = line[..tokenIndex];
                var declarationLike =
                    prefix.Contains("class ", StringComparison.Ordinal) ||
                    prefix.Contains("record ", StringComparison.Ordinal) ||
                    prefix.Contains("struct ", StringComparison.Ordinal) ||
                    prefix.Contains("interface ", StringComparison.Ordinal) ||
                    prefix.Contains("namespace ", StringComparison.Ordinal) ||
                    prefix.Contains("public ", StringComparison.Ordinal) ||
                    prefix.Contains("private ", StringComparison.Ordinal) ||
                    prefix.Contains("protected ", StringComparison.Ordinal) ||
                    prefix.Contains("internal ", StringComparison.Ordinal);
                if (!declarationLike)
                {
                    continue;
                }
            }

            matches.Add(index);
        }

        return matches;
    }

    private static int IndexOfIdentifier(string line, string token)
    {
        var searchStart = 0;
        while (searchStart < line.Length)
        {
            var index = line.IndexOf(token, searchStart, StringComparison.Ordinal);
            if (index < 0)
            {
                return -1;
            }

            var beforeIsIdentifier = index > 0 && IsIdentifierCharacter(line[index - 1]);
            var afterIndex = index + token.Length;
            var afterIsIdentifier = afterIndex < line.Length && IsIdentifierCharacter(line[afterIndex]);
            if (!beforeIsIdentifier && !afterIsIdentifier)
            {
                return index;
            }

            searchStart = index + token.Length;
        }

        return -1;
    }

    private static bool IsIdentifierCharacter(char value) =>
        char.IsLetterOrDigit(value) || value == '_';

    private static SourceLineRange FindBraceScope(string[] lines, int anchorLine)
    {
        var openLine = -1;
        for (var index = anchorLine; index < Math.Min(lines.Length, anchorLine + 8); index++)
        {
            if (lines[index].Contains('{'))
            {
                openLine = index;
                break;
            }
        }

        if (openLine < 0)
        {
            return new SourceLineRange(anchorLine + 1, anchorLine + 1);
        }

        var depth = 0;
        for (var index = openLine; index < lines.Length; index++)
        {
            depth += lines[index].Count(ch => ch == '{');
            depth -= lines[index].Count(ch => ch == '}');
            if (depth <= 0)
            {
                return new SourceLineRange(anchorLine + 1, index + 1);
            }
        }

        return new SourceLineRange(anchorLine + 1, lines.Length);
    }

    private const string UnavailableGitData = "- git data unavailable for this workspace.";

    internal static string UnavailableDiffSummarySections { get; } = string.Join(Environment.NewLine,
        UnavailableGitData, string.Empty, "## Changed Files Against HEAD", UnavailableGitData,
        string.Empty, "## Diff Stat Against HEAD", UnavailableGitData);

    internal string BuildDiffSummary(string workingDirectory, bool preserveCompleteArtifact = false,
        string? suppliedSections = null)
    {
        var lines = new List<string>
        {
            "# Diff Summary",
            string.Empty,
            $"Working directory: {workingDirectory}",
            "Regeneration: generated at dispatch preparation; treat as stale when git status or HEAD changes after dispatch.",
            string.Empty,
            "## Git Status"
        };

        var header = string.Join(Environment.NewLine, lines) + Environment.NewLine;
        if (suppliedSections is null && !LooksLikeGitWorkspace(workingDirectory))
            return header + UnavailableDiffSummarySections;

        var summary = header + (suppliedSections ?? ReadDiffSummarySections(workingDirectory));
        return WorkerContextHelpers.TrimArtifactBlock(summary, DiffSummaryMaxChars, preserveCompleteArtifact);
    }

    internal static string ReadDiffSummarySections(string workingDirectory)
    {
        var lines = ReadGitSection(workingDirectory, ["status", "--short"], scanStatus: true);
        lines.Add(string.Empty);
        lines.Add("## Changed Files Against HEAD");
        lines.AddRange(ReadGitSection(workingDirectory, ["diff", "--name-status", "HEAD", "--"]));
        lines.Add(string.Empty);
        lines.Add("## Diff Stat Against HEAD");
        lines.AddRange(ReadGitSection(workingDirectory, ["diff", "--stat", "HEAD", "--"]));

        return string.Join(Environment.NewLine, lines);
    }

    private static bool LooksLikeGitWorkspace(string workingDirectory)
    {
        return Directory.Exists(Path.Combine(workingDirectory, ".git")) ||
            File.Exists(Path.Combine(workingDirectory, ".git"));
    }

    private static List<string> ReadGitSection(string workingDirectory, string[] arguments, bool scanStatus = false)
    {
        if (!TryRunGit(workingDirectory, arguments, out var output, scanStatus: scanStatus))
        {
            return [UnavailableGitData];
        }

        var lines = output
            .ReplaceLineEndings("\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(80)
            .Select(line => $"- {line}")
            .ToList();
        return lines.Count == 0 ? ["- clean"] : lines;
    }

    internal static bool TryRunGit(string workingDirectory, string[] arguments, out string output,
        bool scanStatus = false) =>
        TryRunGit(workingDirectory, arguments, out output, out _, requireComplete: false, scanStatus: scanStatus);

    internal static bool TryRunGit(string workingDirectory, string[] arguments, out string output,
        out WorktreeScanDeadlineFailure? scanDeadline, bool requireComplete, bool scanStatus)
    {
        GitCli.GitResult result;
        scanDeadline = null;
        if (!scanStatus || arguments is not ["status", "--short"] ||
            !WorktreeChangeSetScanner.TryReadTickStatusOutput(workingDirectory, "WorkerGitContext.TryRunGit",
                WorktreeChangeSetScanner.StatusUntracked.Normal, nulDelimited: false, out result, out scanDeadline))
        {
            if (scanDeadline is not null)
            {
                output = string.Empty;
                return false;
            }
            result = GitCli.Run(workingDirectory, arguments);
        }
        output = result.Output;
        return result.Succeeded && (!requireComplete || (result.ProcessStarted && !result.DrainTimedOut));
    }
}

internal sealed record ChangedLineRange(int OldStart, int OldCount, int NewStart, int NewCount);

internal sealed record SourceLineRange(int Start, int End)
{
    public bool Contains(int line) => line >= Start && line <= End;

    public bool Overlaps(int changedStart, int changedCount)
    {
        if (changedCount <= 0)
        {
            return false;
        }

        var changedEnd = changedStart + changedCount - 1;
        return changedStart <= End && changedEnd >= Start;
    }
}

internal sealed record ReviewerMergeTreeStatus(
    bool IsClean,
    IReadOnlyList<string> ConflictPaths,
    int TotalConflictPathCount,
    string? TreeId = null)
{
    public bool Truncated => ConflictPaths.Count < TotalConflictPathCount;
}

internal sealed class ReviewerChangedFileScopeException : InvalidOperationException
{
    public ReviewerChangedFileScopeException(string errorCode, string message, string? detail = null)
        : base(string.IsNullOrWhiteSpace(detail) ? message : $"{message} {detail.Trim()}")
    {
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }
}

internal sealed class ReviewerMergeTreeStatusException : InvalidOperationException
{
    public ReviewerMergeTreeStatusException(
        string errorCode,
        string message,
        string? detail = null,
        bool gitProcessStarted = true)
        : base(string.IsNullOrWhiteSpace(detail) ? message : $"{message} {detail.Trim()}")
    {
        ErrorCode = errorCode;
        GitProcessStarted = gitProcessStarted;
    }

    public string ErrorCode { get; }
    public bool GitProcessStarted { get; }
}

internal sealed class ReviewerRoundTouchScopeException : InvalidOperationException
{
    public ReviewerRoundTouchScopeException(string errorCode, string message, string? detail = null)
        : base(string.IsNullOrWhiteSpace(detail) ? message : $"{message} {detail.Trim()}")
    {
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }
}
