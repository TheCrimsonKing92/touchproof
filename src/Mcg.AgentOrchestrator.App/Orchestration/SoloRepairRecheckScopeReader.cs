using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloRepairRecheckScopeReader
{
    internal const string CleanlinessPendingReason = "candidate-cleanliness-pending";
    internal const string CleanlinessErrorReason = "candidate-cleanliness-error";
    internal const string BaseDiffPendingReason = "scope-base-diff-pending";
    internal const string BaseDiffErrorReason = "scope-base-diff-error";
    internal const string SelectionPendingReason = "scope-selection-pending";

    internal static bool IsPendingReason(string? reason) =>
        reason is CleanlinessPendingReason or BaseDiffPendingReason or SelectionPendingReason;

    internal static SoloRepairRecheckScope Read(OrchestratorWorkspace workspace, Goal goal, string candidate, string main,
        Func<string, string[], GitCli.GitResult>? readDiff = null,
        Func<string, SoloRepairCandidateCleanliness>? readCleanliness = null,
        Func<string, SoloRepairCandidateCleanliness>? readCandidateHead = null,
        Func<string, SoloRepairRecheckBaseDiff>? readBaseDiff = null,
        Func<Func<SoloRepairRecheckScope>, SoloRepairRecheckScope?>? readSelection = null)
    {
        try
        {
            var root = workspace.ExecutionDirectory;
            if (!GitRevisionReader.IsBranchObjectId(candidate) || !GitRevisionReader.IsBranchObjectId(main))
                return SoloRepairRecheckScope.Unknown with { Reason = "scope-unknown:invalid-revision" };

            var baseDiff = readBaseDiff is null ? ReadBaseDiff(root, candidate, main, readDiff) : readBaseDiff(root);
            switch (baseDiff.Status)
            {
                case SoloRepairRecheckBaseDiffStatus.Pending:
                    return SoloRepairRecheckScope.Unknown with { Reason = BaseDiffPendingReason };
                case SoloRepairRecheckBaseDiffStatus.Faulted:
                    return SoloRepairRecheckScope.Unknown with
                    {
                        Selection = ReverseDependencyTestSelection.Unreadable(baseDiff.Error!),
                        Reason = BaseDiffErrorReason
                    };
                case SoloRepairRecheckBaseDiffStatus.Completed:
                    if (baseDiff.UnknownReason is { } reason)
                        return SoloRepairRecheckScope.Unknown with { Reason = reason };
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(baseDiff), baseDiff.Status, null);
            }

            var paths = baseDiff.DiffOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            var scope = SoloRepairRecheckScope.Unknown with { DiffKnown = true, ChangedPaths = paths };
            if (RepositoryChangeClassifier.Classify(paths).HasBuildSystemChanges)
                return scope with { Reason = "scope-unknown:build-system" };

            var checkout = GoalWorktreeLayout.TryResolve(root, goal.Id);
            if (paths.Length == 0)
            {
                if (checkout is not null && readCandidateHead is not null)
                {
                    var head = readCandidateHead(checkout);
                    return head switch
                    {
                        SoloRepairCandidateCleanliness.Clean => scope with { Reason = "resolved:empty-diff" },
                        SoloRepairCandidateCleanliness.Dirty => SoloRepairRecheckScope.Unknown with { Reason = "candidate-dirty" },
                        SoloRepairCandidateCleanliness.Pending => SoloRepairRecheckScope.Unknown with { Reason = CleanlinessPendingReason },
                        SoloRepairCandidateCleanliness.Faulted => SoloRepairRecheckScope.Unknown with { Reason = CleanlinessErrorReason },
                        _ => throw new ArgumentOutOfRangeException(nameof(head), head, null)
                    };
                }
                if (checkout is not null && !HasCandidateHead(checkout, candidate))
                    return SoloRepairRecheckScope.Unknown with { Reason = "candidate-dirty" };
                return scope with { Reason = "resolved:empty-diff" };
            }
            if (checkout is null)
                return scope with { Reason = "scope-unknown:candidate-missing" };
            var cleanliness = readCleanliness?.Invoke(checkout) ??
                (IsCleanCandidate(checkout, candidate) ? SoloRepairCandidateCleanliness.Clean : SoloRepairCandidateCleanliness.Dirty);
            if (cleanliness != SoloRepairCandidateCleanliness.Clean)
                return scope with
                {
                    Reason = cleanliness switch
                    {
                        SoloRepairCandidateCleanliness.Pending => CleanlinessPendingReason,
                        SoloRepairCandidateCleanliness.Dirty => "candidate-dirty",
                        SoloRepairCandidateCleanliness.Faulted => CleanlinessErrorReason,
                        _ => throw new ArgumentOutOfRangeException(nameof(cleanliness), cleanliness, null)
                    }
                };

            return readSelection is null ? SelectScope() :
                readSelection(SelectScope) ?? scope with { Reason = SelectionPendingReason };

            SoloRepairRecheckScope SelectScope() => ReadSelection(checkout, paths, main, scope);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
        {
            return SoloRepairRecheckScope.Unknown with
            {
                Selection = ReverseDependencyTestSelection.Unreadable(ex.Message),
                Reason = $"scope-unknown:exception:{ex.GetType().Name}"
            };
        }
    }

    private static SoloRepairRecheckScope ReadSelection(string checkout, string[] paths, string main,
        SoloRepairRecheckScope scope)
    {
        var settings = AcceptanceGateEngineSettings.Load(checkout);
        var input = AcceptanceImpactSelectionReader.ReadLive(checkout, paths, settings, integrationBranch: main,
            allowUnownedSupportPaths: true);
        if (input.Selection.Outcome != ReverseDependencySelectionOutcome.Resolved)
            return scope with
            {
                Selection = input.Selection,
                Reason = $"scope-unknown:selection-{input.Selection.Outcome.ToString().ToLowerInvariant()}"
            };

        if (input.SupportSelections?.FirstOrDefault(item => item.FullRunTriggered) is { } support)
            return scope with { Selection = ReverseDependencyTestSelection.Abandoned(
                ReverseDependencyDegradationKind.ChangedFileUnmapped, "The goal diff contains an unmapped path."),
                Reason = $"abandoned:support-full-run:{support.Path}" };

        var sources = AcceptanceTestClassSourceScanner.ScanSources(checkout)
            .ToDictionary(item => item.FullName, item => item.SourcePaths, StringComparer.Ordinal);
        var selectedClasses = input.Selection.TestClassNames.Concat(
            input.SupportProjectClasses?.Values.SelectMany(classes => classes) ?? []);
        // At eed9796aa, SoloRepairRecheckScopeReader.cs:58 abandoned the whole scope when
        // a script or JSON path selected zero classes (:103) or a C# source was deleted (:89).
        // A zero-class path now reaches findings only through their test source or its recorded owner.
        return scope with
        {
            Selection = input.Selection with { TestClassNames = selectedClasses.Distinct(StringComparer.Ordinal).ToArray() },
            TestSources = sources,
            ProjectClosureHits = ReadProjectClosureHits(checkout, paths, input.Classes, settings, sources),
            Reason = "resolved"
        };
    }

    internal static SoloRepairRecheckBaseDiff ReadBaseDiff(string root, string candidate, string main,
        Func<string, string[], GitCli.GitResult>? readDiff,
        Func<string, string, string, GitCli.GitResult>? readMergeBase = null)
    {
        const SoloRepairRecheckBaseDiffStatus completed = SoloRepairRecheckBaseDiffStatus.Completed;
        var basis = readMergeBase is null ? GitCli.Run(root, "merge-base", "--all", main, candidate)
            : readMergeBase(root, candidate, main);
        if (!basis.Succeeded || basis.DrainTimedOut)
            return new(completed, UnknownReason: "scope-unknown:merge-base-failed");
        var mergeBase = basis.Output.Trim();
        if (!GitRevisionReader.IsBranchObjectId(mergeBase))
            return new(completed, UnknownReason: "scope-unknown:merge-base-output");

        // With rename detection disabled, Git reports both the deleted and added paths.
        var diff = (readDiff ?? GitCli.RunWithRawUtf8Output)(root,
            ["diff", "--no-ext-diff", "--no-renames", "--name-only", "-z", mergeBase, candidate, "--"]);
        if (!diff.Succeeded || diff.DrainTimedOut)
            return new(completed, UnknownReason: "scope-unknown:diff-failed");
        if (diff.Output.Length > 0 && !diff.Output.EndsWith('\0'))
            return new(completed, UnknownReason: "scope-unknown:diff-output");
        return new(completed, DiffOutput: diff.Output);
    }

    private static IReadOnlyDictionary<string, (string Path, string Owner)> ReadProjectClosureHits(
        string checkout, string[] paths, IReadOnlyList<AcceptanceTestClassDescriptor> classes,
        AcceptanceGateEngineSettings settings, IReadOnlyDictionary<string, IReadOnlyList<string>> testSources)
    {
        var roots = LaneTestSourceRootResolver.Resolve(checkout);
        var testProjects = ChangedFileTestClassPathMapper.TestProjectDirectories(settings);
        var orderedProjects = testProjects.OrderByDescending(directory => directory.Length).ToArray();
        var orderedRoots = roots.OrderByDescending(directory => directory.Length).ToArray();
        var pathsByOwner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mappingSources = new Lazy<ImpactReplayTestSourceIndex>(() => new(
            LaneTestSourceRootResolver.SourceFiles(checkout, roots),
            new ImpactReplayChangedSourceRouting(checkout).TestProjects, checkout));
        foreach (var path in paths)
        {
            var owner = FindOwner(path);
            if (owner is null || pathsByOwner.ContainsKey(owner)) continue;
            var unmapped = path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                ? !File.Exists(Path.Combine(checkout, path))
                : ChangedFileTestClassPathMapper.Read([path], mappingSources.Value, classes, testProjects,
                    allowUnownedSupportPaths: true) is { Outcome: ReverseDependencySelectionOutcome.Resolved, TestClassNames.Count: 0 };
            if (unmapped) pathsByOwner.Add(owner, path);
        }

        var hits = new Dictionary<string, (string Path, string Owner)>(StringComparer.Ordinal);
        if (pathsByOwner.Count == 0) return hits;
        foreach (var (className, files) in testSources)
        foreach (var file in files)
        {
            if (FindOwner(file) is not { } owner || !pathsByOwner.TryGetValue(owner, out var path)) continue;
            hits.Add(className, (path, owner));
            break;
        }
        return hits;

        string? FindOwner(string path)
        {
            var normalized = path.Replace('\\', '/');
            bool ContainsPath(string directory) => normalized.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase);
            return orderedProjects.FirstOrDefault(ContainsPath) ?? orderedRoots.FirstOrDefault(ContainsPath);
        }
    }

    internal static bool IsCleanCandidate(string checkout, string candidate) =>
        HasCandidateHead(checkout, candidate) &&
        GitCli.Run(checkout, "status", "--porcelain", "--untracked-files=normal") is
            { Succeeded: true, DrainTimedOut: false, Output.Length: 0 };

    internal static bool HasCandidateHead(string checkout, string candidate) =>
        GitCli.Run(checkout, "rev-parse", "HEAD") is { Succeeded: true, DrainTimedOut: false } head &&
        head.Output.Trim() == candidate;
}
