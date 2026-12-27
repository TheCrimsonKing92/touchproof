using System.Globalization;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Infrastructure;

public static partial class GoalWorktrees
{
    private const int PatchEquivalenceCommitLimit = 200;
    private static readonly Regex CommitShaPattern = new(
        "^[0-9a-f]{40}([0-9a-f]{24})?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RangeDiffHeaderPattern = new(
        @"^\s*(?<left>\d+):\s+[0-9a-f]+\s+(?<operator>[=!<>])\s+(?<right>\d+):\s+[0-9a-f]+\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool TryComputePatchEquivalence(
        string executionDirectory,
        string oldHeadSha,
        string newHeadSha, string integrationBranch,
        out string evidence) =>
        TryComputePatchEquivalence(executionDirectory, oldHeadSha, newHeadSha, integrationBranch, out evidence, out _);

    public static bool TryComputePatchEquivalence(
        string executionDirectory,
        string oldHeadSha,
        string newHeadSha, string integrationBranch,
        out string evidence,
        out string refusalReason)
        => TryComputePatchEquivalence(executionDirectory, oldHeadSha, newHeadSha, integrationBranch,
            false, out evidence, out refusalReason, out _);

    public static bool TryComputePatchEquivalence(
        string executionDirectory,
        string oldHeadSha,
        string newHeadSha, string integrationBranch,
        bool boundCandidateCarry,
        out string evidence,
        out string refusalReason,
        out string evaluatedHead)
    {
        var boundCandidate = boundCandidateCarry ? oldHeadSha : null;
        oldHeadSha = PeelRetightenCommits(executionDirectory, oldHeadSha);
        newHeadSha = PeelRetightenCommits(executionDirectory, newHeadSha);
        if (TryComputeLinearPatchEquivalence(executionDirectory, oldHeadSha, newHeadSha, integrationBranch,
                boundCandidate, out evidence, out refusalReason, out evaluatedHead))
            return true;
        if (!TryComputeSquashEquivalence(executionDirectory, oldHeadSha, newHeadSha, integrationBranch, out var squashEvidence))
            return false;
        evidence = squashEvidence;
        refusalReason = string.Empty;
        return true;
    }

    private static bool TryComputeLinearPatchEquivalence(
        string executionDirectory,
        string oldHeadSha,
        string newHeadSha, string integrationBranch,
        string? boundCandidate,
        out string evidence,
        out string refusalReason,
        out string evaluatedHead)
    {
        evidence = string.Empty;
        refusalReason = string.Empty;
        evaluatedHead = string.Empty;
        if (string.IsNullOrWhiteSpace(executionDirectory) || !Directory.Exists(executionDirectory))
        {
            refusalReason = "no-execution-directory";
            return false;
        }
        if (!TryResolveCommit(executionDirectory, oldHeadSha, out var oldHead) ||
            !TryResolveCommit(executionDirectory, newHeadSha, out var newHead))
        {
            refusalReason = "unresolvable-head";
            return false;
        }
        evaluatedHead = newHead;
        bool TryReadIntegrationMergeBase(string head, out string mergeBase)
        {
            var answer = CommitPairReadMemo.Shared.MergeBase(executionDirectory, $"refs/heads/{integrationBranch}", head);
            mergeBase = answer.Value;
            return answer.UncacheableCommand is null && mergeBase.Length != 0;
        }

        if (!TryReadIntegrationMergeBase(oldHead, out var oldBase) ||
            !TryReadIntegrationMergeBase(newHead, out var newBase))
        {
            refusalReason = "no-merge-base";
            return false;
        }
        var containedBound = boundCandidate is null ? null
            : BoundCandidateMergeRange.ContainedBound(executionDirectory, boundCandidate, newHead);
        if ((containedBound is null &&
             !TryVerifyIntegrationMergesClean(executionDirectory, oldBase, oldHead, out refusalReason)) ||
            !TryVerifyIntegrationMergesClean(executionDirectory, newBase, newHead, out refusalReason, containedBound))
        {
            if (refusalReason.StartsWith("integration-merge-not-clean;", StringComparison.Ordinal) &&
                TryReadIntegratedMainParent(executionDirectory, newBase, newHead, out var merge, out var mainParent))
            {
                if (merge.Length > 0)
                {
                    if (TryCompareGoalOwnedLines(executionDirectory, oldBase, oldHead, mainParent, newHead))
                    {
                        evidence = $"goal-owned lines {oldBase}..{oldHead} vs {mainParent}..{newHead} (merge {merge} main parent): zero-context added and removed lines per file are identical";
                        refusalReason = string.Empty;
                        return true;
                    }
                }
                else if ((GitRevisionReader.Shared.TryResolve(executionDirectory, $"refs/heads/{integrationBranch}", out var currentMain) ||
                          TryReadGit(executionDirectory, ["rev-parse", "--verify", $"refs/heads/{integrationBranch}"], out currentMain)) &&
                         TryCompareGoalOwnedLines(executionDirectory, oldBase, oldHead, currentMain, newHead))
                {
                    evidence = $"goal-owned lines {oldBase}..{oldHead} vs {currentMain}..{newHead}: zero-context added and removed lines per file are identical";
                    refusalReason = string.Empty;
                    return true;
                }
            }
            return false;
        }
        if (!TryReadCommitCount(executionDirectory, oldBase, oldHead, out var oldCount) ||
            !TryReadCommitCount(executionDirectory, newBase, newHead, out var newCount))
        {
            refusalReason = "commit-count-unavailable";
            return false;
        }
        if (oldCount != newCount)
        {
            refusalReason = "commit-count-mismatch";
            return false;
        }

        var rangeDiff = GitCli.Run(
            executionDirectory,
            "range-diff",
            "--no-color",
            $"{oldBase}..{oldHead}",
            $"{newBase}..{newHead}");
        if (!rangeDiff.Succeeded || rangeDiff.DrainTimedOut || string.IsNullOrWhiteSpace(rangeDiff.Output))
        {
            refusalReason = "range-diff-unavailable";
            return false;
        }

        var headers = rangeDiff.Output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => RangeDiffHeaderPattern.Match(line))
            .Where(match => match.Success)
            .ToArray();
        if (headers.Length != oldCount || headers.Any(match =>
                match.Groups["operator"].Value != "=" ||
                !string.Equals(
                    match.Groups["left"].Value,
                    match.Groups["right"].Value,
                    StringComparison.Ordinal)))
        {
            if (TryCompareZeroContextCommitsInOrder(
                    executionDirectory, oldBase, oldHead, newBase, newHead, oldCount))
            {
                evidence = $"range-diff {oldBase}..{oldHead} vs {newBase}..{newHead}: patch ids differ only in context; zero-context comparison: {oldCount}/{newCount} commits have identical added and removed lines per file in order";
                return true;
            }
            refusalReason = "range-diff-not-identical";
            return false;
        }

        evidence = $"range-diff {oldBase}..{oldHead} vs {newBase}..{newHead}: {oldCount}/{newCount} commits have identical patch ids in order";
        return true;
    }

    internal static bool TryResolveCommit(string executionDirectory, string sha, out string resolved)
    {
        resolved = string.Empty;
        return CommitShaPattern.IsMatch(sha) &&
            (GitRevisionReader.Shared.TryResolve(executionDirectory, $"{sha}^{{commit}}", out resolved) ||
             TryReadGit(executionDirectory, ["rev-parse", "--verify", "--quiet", $"{sha}^{{commit}}"], out resolved)) &&
            CommitShaPattern.IsMatch(resolved);
    }

    private static bool TryReadCommitCount(
        string executionDirectory,
        string baseSha,
        string headSha,
        out int count)
    {
        count = 0;
        return TryReadGit(executionDirectory, ["rev-list", "--no-merges", "--count", $"{baseSha}..{headSha}"], out var output) &&
            int.TryParse(output, NumberStyles.None, CultureInfo.InvariantCulture, out count) &&
            count is > 0 and <= PatchEquivalenceCommitLimit;
    }

    internal static bool TryVerifyIntegrationMergesClean(
        string executionDirectory,
        string baseSha,
        string headSha,
        out string refusalReason,
        string? containedBound = null)
    {
        refusalReason = string.Empty;
        var listed = GitCli.Run(executionDirectory, BoundCandidateMergeRange.ListArguments(baseSha, headSha, containedBound));
        if (!listed.Succeeded || listed.DrainTimedOut)
        {
            refusalReason = "integration-merge-unverifiable";
            return false;
        }

        var merges = listed.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (merges.Length > PatchEquivalenceCommitLimit || merges.Any(merge => !CommitShaPattern.IsMatch(merge)))
        {
            refusalReason = "integration-merge-unverifiable";
            return false;
        }

        foreach (var merge in merges)
        {
            var unverifiable = $"integration-merge-unverifiable; merge={merge}";
            if (!TryReadGit(executionDirectory, ["rev-list", "--parents", "-n", "1", merge], out var parentLine))
            {
                refusalReason = unverifiable;
                return false;
            }

            var parents = parentLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parents.Length != 3 ||
                !string.Equals(parents[0], merge, StringComparison.OrdinalIgnoreCase) ||
                parents.Any(parent => !CommitShaPattern.IsMatch(parent)) ||
                !(GitRevisionReader.Shared.TryResolve(executionDirectory, $"{merge}^{{tree}}", out var recordedTree) ||
                  TryReadGit(executionDirectory, ["rev-parse", "--verify", $"{merge}^{{tree}}"], out recordedTree)) ||
                !CommitShaPattern.IsMatch(recordedTree))
            {
                refusalReason = unverifiable;
                return false;
            }

            var automatic = GitCli.Run(executionDirectory, "merge-tree", "--write-tree", parents[1], parents[2]);
            if (automatic.DrainTimedOut || !automatic.ProcessStarted || automatic.ExitCode is not (0 or 1))
            {
                refusalReason = unverifiable;
                return false;
            }

            var automaticTree = automatic.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (automatic.ExitCode == 1 ||
                (CommitShaPattern.IsMatch(automaticTree ?? string.Empty) &&
                 !string.Equals(recordedTree, automaticTree, StringComparison.OrdinalIgnoreCase)))
            {
                if (CommitShaPattern.IsMatch(automaticTree ?? string.Empty) &&
                    IsRatchetOnlyResolution(executionDirectory, baseSha, merge, parents, recordedTree, automaticTree!))
                    continue;
                refusalReason = $"integration-merge-not-clean; merge={merge}";
                return false;
            }
            if (!CommitShaPattern.IsMatch(automaticTree ?? string.Empty))
            {
                refusalReason = unverifiable;
                return false;
            }
        }

        return true;
    }

    private static bool IsRatchetOnlyResolution(
        string directory, string baseSha, string merge, string[] parents, string recordedTree, string automaticTree)
    {
        // Include conflicts even when their resolution happens to match the automatic tree.
        var conflicts = GitCli.Run(directory, "merge-tree", "--write-tree", "--name-only", "--no-messages",
            parents[1], parents[2]);
        if (!conflicts.ProcessStarted || conflicts.DrainTimedOut || conflicts.ExitCode is not (0 or 1))
            return false;
        var conflictLines = conflicts.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (conflictLines.Length == 0 ||
            !string.Equals(conflictLines[0], automaticTree, StringComparison.OrdinalIgnoreCase) ||
            (conflicts.ExitCode == 1 && conflictLines.Length == 1)) return false;

        var differences = GitCli.Run(directory, "diff", "--no-ext-diff", "--no-textconv", "--name-only",
            "--no-renames", automaticTree, recordedTree);
        if (!differences.ProcessStarted || !differences.Succeeded || differences.DrainTimedOut) return false;
        var resolutionPaths = conflictLines.Skip(1).Concat(
            differences.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).ToArray();
        if (resolutionPaths.Length == 0 ||
            resolutionPaths.Any(path => !string.Equals(path, SourceSizeRatchet.SourcePath, StringComparison.Ordinal)))
            return false;

        // Parent order is not provenance: exactly one parent must be outside the goal range.
        string? goalParent = null;
        var mainParents = 0;
        foreach (var parent in parents.Skip(1))
        {
            var ancestor = GitCli.Run(directory, "merge-base", "--is-ancestor", parent, baseSha);
            if (!ancestor.ProcessStarted || ancestor.DrainTimedOut || ancestor.ExitCode is not (0 or 1)) return false;
            if (ancestor.ExitCode == 0) mainParents++;
            else
            {
                if (goalParent is not null) return false;
                goalParent = parent;
            }
        }

        return mainParents == 1 && goalParent is not null &&
            TryReadChangedLines(directory, goalParent, merge, out var ratchetChanges, SourceSizeRatchet.SourcePath) &&
            IntegrationOnlyCandidateDrift.CompareChanges([], ratchetChanges);
    }

    private static bool TryReadGit(string executionDirectory, string[] arguments, out string output)
    {
        var result = GitCli.Run(executionDirectory, arguments);
        output = result.Output.Trim();
        return result.Succeeded && !result.DrainTimedOut && !string.IsNullOrWhiteSpace(output);
    }
}
