using System.Collections.Frozen;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record GoalBranchFacts(
    bool IsAcceptedOrVerifiedGitGoal,
    bool IsCompletedGitGoal,
    bool HasRegisteredWorktree,
    bool HasGoalBranch,
    bool HasGoalBranchArtifact,
    bool BranchAlreadyLanded,
    GoalBranchContentState ContentState);

internal sealed class GoalGitFactIndex(
    string executionDirectory,
    bool isGitWorkTree,
    IReadOnlyDictionary<string, string> goalBranchTips,
    IReadOnlySet<string> mergedGoalBranches,
    IReadOnlySet<string> registeredWorktreePaths,
    string? mainSha,
    bool evidenceAvailable = true,
    Func<string, IReadOnlyList<string>, GitCli.GitResult>? gitRunner = null,
    GoalBranchContentStateCache? branchContentStateCache = null,
    Func<string, GoalBranchObjectReader>? objectReaderFactory = null) : IDisposable
{
    internal const string GoalBranchRefPrefix = "refs/heads/goal/";
    private readonly Dictionary<string, GoalBranchContentState> branchContentStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GoalBranchContentState> treeContentStates = new(StringComparer.Ordinal);
    private readonly Func<string, IReadOnlyList<string>, GitCli.GitResult> _gitRunner = gitRunner ?? RunGitCli;
    private bool disposed;

    internal GoalBranchObjectReader? ObjectReader { get; private set; }
    internal int TreeContentFallbackCount { get; private set; }
    internal int PatchEquivalenceFallbackCount { get; private set; }
    internal int MergedSetFallbackCount { get; private set; }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ObjectReader?.Dispose();
    }

    internal static GitCli.GitResult RunGitCli(string workingDirectory, IReadOnlyList<string> args) =>
        GitCli.Run(workingDirectory, args.ToArray());

    internal GoalGitFactSnapshot Snapshot => new(
        isGitWorkTree,
        goalBranchTips.ToFrozenDictionary(StringComparer.Ordinal),
        mergedGoalBranches.ToFrozenSet(StringComparer.Ordinal),
        registeredWorktreePaths.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
        mainSha,
        evidenceAvailable);

    internal static GoalGitFactIndex FromSnapshot(
        GoalGitFactSnapshot snapshot, string executionDirectory,
        Func<string, IReadOnlyList<string>, GitCli.GitResult> gitRunner,
        GoalBranchContentStateCache? branchContentStateCache = null,
        Func<string, GoalBranchObjectReader>? objectReaderFactory = null) =>
        new(executionDirectory, snapshot.IsGitWorkTree, snapshot.GoalBranchTips,
            snapshot.MergedGoalBranches, snapshot.RegisteredWorktreePaths, snapshot.MainSha,
            snapshot.EvidenceAvailable, gitRunner, branchContentStateCache, objectReaderFactory);

    public static GoalGitFactIndex Build(
        string executionDirectory, string integrationBranch,
        Func<string, IReadOnlyList<string>, GitCli.GitResult>? gitRunner = null,
        GoalBranchContentStateCache? branchContentStateCache = null,
        GoalGitFactSnapshotCache? snapshotCache = null,
        Func<string, GoalBranchObjectReader>? objectReaderFactory = null,
        GoalGitColdFactReader? coldFactReader = null)
    {
        gitRunner ??= RunGitCli;
        var fullExecutionDirectory = Path.GetFullPath(executionDirectory);
        var fingerprint = snapshotCache is null
            ? null
            : GoalGitRefFingerprintReader.TryRead(fullExecutionDirectory, integrationBranch);
        if (snapshotCache is not null &&
            snapshotCache.TryGet(fullExecutionDirectory, integrationBranch, fingerprint, out var snapshot))
        {
            return FromSnapshot(snapshot, fullExecutionDirectory, gitRunner, branchContentStateCache, objectReaderFactory);
        }

        var fallbackCount = 0;
        GitCli.GitResult ReadMergedGoalBranches()
        {
            fallbackCount++;
            return RunGit(gitRunner, fullExecutionDirectory,
                "for-each-ref", "--format=%(refname:short)", "--merged", "HEAD", GoalBranchRefPrefix);
        }

        var coldFacts = coldFactReader?.Read(fullExecutionDirectory, integrationBranch);
        GoalGitFactIndex index;
        if (coldFacts is GoalGitColdFactReader.Result.Available facts)
        {
            GoalBranchObjectReader? reader = null;
            IReadOnlySet<string> merged = EmptySet();
            var mergedSucceeded = true;
            if (facts.HeadRef == $"refs/heads/{integrationBranch}" && facts.HeadCommit == facts.IntegrationTip)
            {
                reader = objectReaderFactory?.Invoke(fullExecutionDirectory) ?? new GoalBranchObjectReader(fullExecutionDirectory);
                if (!GoalBranchMergedSetReader.TryRead(reader, facts.IntegrationTip, facts.GoalTips, out merged, facts.CommonDirectory))
                {
                    reader.Dispose();
                    reader = null;
                }
                else if (facts.HeadRef.StartsWith(GoalBranchRefPrefix, StringComparison.Ordinal))
                {
                    merged = merged.Append(integrationBranch).ToHashSet(StringComparer.Ordinal);
                }
            }
            if (reader is null)
            {
                var mergedResult = ReadMergedGoalBranches();
                mergedSucceeded = mergedResult.ExitCode == 0;
                merged = mergedSucceeded ? ParseLines(mergedResult.Output) : EmptySet();
            }
            index = new GoalGitFactIndex(fullExecutionDirectory, true, facts.GoalTips,
                merged,
                facts.WorktreePaths.Select(NormalizePath).ToHashSet(StringComparer.OrdinalIgnoreCase), facts.IntegrationTip,
                evidenceAvailable: mergedSucceeded, gitRunner, branchContentStateCache, objectReaderFactory)
            {
                ObjectReader = reader
            };
        }
        else
        {
            var branchResult = RunGit(gitRunner, fullExecutionDirectory, "for-each-ref", "--format=%(refname:lstrip=2) %(objectname)", GoalBranchRefPrefix, $"refs/heads/{integrationBranch}");
            if (branchResult.ExitCode != 0)
            {
                return new GoalGitFactIndex(fullExecutionDirectory, false, EmptyTipMap(), EmptySet(), EmptyPathSet(), null, evidenceAvailable: false, gitRunner, branchContentStateCache);
            }

            var mergedResult = ReadMergedGoalBranches();
            var worktreeResult = RunGit(gitRunner, fullExecutionDirectory, "worktree", "list", "--porcelain");
            var branchTips = ParseBranchTips(branchResult.Output);
            var resolvedMainSha = branchTips.GetValueOrDefault(integrationBranch);
            var goalTips = branchTips
                .Where(tip => tip.Key.StartsWith("goal/", StringComparison.Ordinal) &&
                              !tip.Key.Equals(integrationBranch, StringComparison.Ordinal))
                .ToFrozenDictionary(StringComparer.Ordinal);

            index = new GoalGitFactIndex(
                fullExecutionDirectory,
                true,
                goalTips,
                mergedResult.ExitCode == 0 ? ParseLines(mergedResult.Output) : EmptySet(),
                worktreeResult.ExitCode == 0 ? ParseWorktreePaths(worktreeResult.Output) : EmptyPathSet(),
                resolvedMainSha,
                evidenceAvailable: mergedResult.ExitCode == 0 &&
                                   worktreeResult.ExitCode == 0 &&
                                   resolvedMainSha is not null,
                gitRunner,
                branchContentStateCache,
                objectReaderFactory);
        }
        index.MergedSetFallbackCount = fallbackCount;
        if (snapshotCache is not null && fingerprint is not null)
        {
            snapshotCache.Store(fullExecutionDirectory, integrationBranch, fingerprint, index.Snapshot);
        }
        return index;
    }

    public bool HasGoalBranch(string branchName) => isGitWorkTree && goalBranchTips.ContainsKey(branchName);

    public bool HasGoalBranch(GoalId goalId) => HasGoalBranch(GoalWorktrees.BranchName(goalId));

    public string? TryGetGoalBranchTip(GoalId goalId) =>
        goalBranchTips.TryGetValue(GoalWorktrees.BranchName(goalId), out var tip) ? tip : null;

    public string? MainSha => mainSha;

    public bool IsAvailable => evidenceAvailable;

    public GoalBranchFacts BuildGoalBranchFacts(Goal goal)
    {
        var branch = GoalWorktrees.BranchName(goal.Id);
        var isAcceptedOrVerifiedGitGoal = (goal.Status is GoalStatus.Verified or GoalStatus.Completed) && isGitWorkTree;
        var hasRegisteredWorktree = isAcceptedOrVerifiedGitGoal &&
            registeredWorktreePaths.Contains(NormalizePath(GoalWorktrees.WorktreePath(executionDirectory, goal.Id)));
        var hasGoalBranch = isAcceptedOrVerifiedGitGoal && goalBranchTips.ContainsKey(branch);
        var hasGoalBranchArtifact = hasRegisteredWorktree || hasGoalBranch;
        var branchAlreadyLanded = isAcceptedOrVerifiedGitGoal &&
            hasGoalBranchArtifact &&
            (!hasGoalBranch || mergedGoalBranches.Contains(branch));
        var contentState = isAcceptedOrVerifiedGitGoal && hasGoalBranch && !branchAlreadyLanded
            ? GetBranchContentState(branch, treeContentFallback: goal.Status == GoalStatus.Verified)
            : GoalBranchContentState.NotChecked;

        return new GoalBranchFacts(
            isAcceptedOrVerifiedGitGoal,
            goal.Status == GoalStatus.Completed && isGitWorkTree,
            hasRegisteredWorktree,
            hasGoalBranch,
            hasGoalBranchArtifact,
            branchAlreadyLanded,
            contentState);
    }

    public GoalBranchFacts BuildReplacementFacts(Goal goal)
    {
        var branch = GoalWorktrees.BranchName(goal.Id);
        var hasRegisteredWorktree = registeredWorktreePaths.Contains(
            NormalizePath(GoalWorktrees.WorktreePath(executionDirectory, goal.Id)));
        var hasGoalBranch = isGitWorkTree && goalBranchTips.ContainsKey(branch);
        var hasGoalBranchArtifact = hasRegisteredWorktree || hasGoalBranch;
        // Git reachability cannot distinguish a landed goal branch from a zero-commit
        // branch left at an older main ancestor. Replacement landing authority comes
        // from the durable operation journal in GoalReplacementEvidence.
        const bool branchAlreadyLanded = false;
        var contentState = hasGoalBranch
            ? GetBranchContentState(branch, treeContentFallback: false)
            : GoalBranchContentState.NotChecked;

        return new GoalBranchFacts(
            IsAcceptedOrVerifiedGitGoal: isGitWorkTree,
            IsCompletedGitGoal: goal.Status == GoalStatus.Completed && isGitWorkTree,
            hasRegisteredWorktree,
            hasGoalBranch,
            hasGoalBranchArtifact,
            branchAlreadyLanded,
            contentState);
    }

    public string BuildGoalEvidenceKey(Goal goal)
    {
        var branch = GoalWorktrees.BranchName(goal.Id);
        var hasTip = goalBranchTips.TryGetValue(branch, out var tip);
        var registeredWorktree = registeredWorktreePaths.Contains(NormalizePath(GoalWorktrees.WorktreePath(executionDirectory, goal.Id)));
        var merged = mergedGoalBranches.Contains(branch);
        return string.Join(
            "|",
            $"git={(isGitWorkTree ? "available" : "unavailable")}",
            $"branch={branch}",
            $"tip={(hasTip ? tip : "absent")}",
            $"worktree={(registeredWorktree ? "present" : "absent")}",
            $"merged={(merged ? "true" : "false")}");
    }

    private GoalBranchContentState GetBranchContentState(string branch, bool treeContentFallback)
    {
        var cherryState = GetCherryContentState(branch);
        if (!treeContentFallback || cherryState != GoalBranchContentState.AbsentFromMain || mainSha is null)
        {
            return cherryState;
        }

        // The shared caches hold patch-equivalence results. Tree-content promotion
        // belongs to the Verified lookup of this immutable snapshot.
        if (!treeContentStates.TryGetValue(branch, out var state))
        {
            var reader = GetOrCreateObjectReader();
            var usedFallback = false;
            try
            {
                var detected = GoalBranchTreeContentDetector.Classify(
                    executionDirectory, mainSha, branch, goalBranchTips.GetValueOrDefault(branch), _gitRunner,
                    reader, out usedFallback);
                state = detected == GoalBranchContentState.EquivalentToMain ? detected : cherryState;
                treeContentStates[branch] = state;
            }
            finally
            {
                if (usedFallback)
                {
                    TreeContentFallbackCount++;
                    GitLaunchWindowCensus.NotifyTreeContentFallback();
                }
            }
        }
        return state;
    }

    private GoalBranchContentState GetCherryContentState(string branch)
    {
        if (branchContentStates.TryGetValue(branch, out var cached))
        {
            return cached;
        }

        goalBranchTips.TryGetValue(branch, out var tipSha);
        if (branchContentStateCache is not null &&
            !string.IsNullOrEmpty(mainSha) && !string.IsNullOrEmpty(tipSha) &&
            branchContentStateCache.TryGet(mainSha, branch, tipSha, out cached))
        {
            branchContentStates[branch] = cached;
            return cached;
        }

        var state = GoalBranchContentState.Inconclusive;
        if (mainSha is not null &&
            !GoalBranchPatchEquivalenceDetector.TryClassify(GetOrCreateObjectReader(), mainSha, tipSha, out state))
        {
            PatchEquivalenceFallbackCount++;
            GitLaunchWindowCensus.NotifyPatchEquivalenceFallback();
            state = ClassifyCherryResult(RunGit(_gitRunner, executionDirectory, "cherry", mainSha, branch));
        }
        branchContentStates[branch] = state;
        if (branchContentStateCache is not null &&
            !string.IsNullOrEmpty(mainSha) && !string.IsNullOrEmpty(tipSha))
        {
            branchContentStateCache.Store(mainSha, branch, tipSha, state);
        }
        return state;
    }

    private GoalBranchObjectReader? GetOrCreateObjectReader() => disposed ? null : (ObjectReader ??=
        objectReaderFactory?.Invoke(executionDirectory) ?? new GoalBranchObjectReader(executionDirectory));

    internal static GoalBranchContentState ClassifyCherryResult(GitCli.GitResult result)
    {
        if (result.ExitCode != 0)
        {
            return GoalBranchContentState.Inconclusive;
        }

        var lines = result.Output.Split(
            ['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
        {
            return GoalBranchContentState.NoCommitsAhead;
        }

        var hasAbsentCommit = false;
        foreach (var line in lines)
        {
            var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length != 2 ||
                parts[0] is not ("+" or "-") ||
                !IsObjectId(parts[1]))
            {
                return GoalBranchContentState.Inconclusive;
            }

            hasAbsentCommit |= parts[0] == "+";
        }

        return hasAbsentCommit
            ? GoalBranchContentState.AbsentFromMain
            : GoalBranchContentState.EquivalentToMain;
    }

    private static GitCli.GitResult RunGit(
        Func<string, IReadOnlyList<string>, GitCli.GitResult> gitRunner,
        string executionDirectory,
        params string[] args) =>
        gitRunner(executionDirectory, args);

    internal static IReadOnlySet<string> ParseLines(string output) =>
        output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, string> ParseBranchTips(string output)
    {
        var tips = EmptyTipMap();
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 &&
                IsSingleToken(parts[0]) &&
                IsSingleToken(parts[1]))
            {
                tips[parts[0]] = parts[1];
            }
        }

        return tips;
    }

    internal static HashSet<string> ParseWorktreePaths(string output)
    {
        var paths = EmptyPathSet();
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                paths.Add(NormalizePath(line["worktree ".Length..]));
            }
        }

        return paths;
    }

    private static bool IsSingleToken(string value) =>
        value.Length > 0 && !value.Any(char.IsWhiteSpace);

    private static bool IsObjectId(string value) =>
        value.Length is 40 or 64 && value.All(Uri.IsHexDigit);

    private static HashSet<string> EmptySet() =>
        new(StringComparer.Ordinal);

    private static Dictionary<string, string> EmptyTipMap() =>
        new(StringComparer.Ordinal);

    private static HashSet<string> EmptyPathSet() =>
        new(StringComparer.OrdinalIgnoreCase);

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
