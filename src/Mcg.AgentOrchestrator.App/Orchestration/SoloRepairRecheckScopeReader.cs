using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloRepairRecheckScopeReader
{
    internal static SoloRepairRecheckScope Read(OrchestratorWorkspace workspace, Goal goal, string candidate, string main,
        Func<string, string[], GitCli.GitResult>? readDiff = null)
    {
        try
        {
            var root = workspace.ExecutionDirectory;
            if (!GitRevisionReader.IsBranchObjectId(candidate) || !GitRevisionReader.IsBranchObjectId(main))
                return SoloRepairRecheckScope.Unknown with { Reason = "scope-unknown:invalid-revision" };

            var basis = GitCli.Run(root, "merge-base", "--all", main, candidate);
            if (!basis.Succeeded || basis.DrainTimedOut)
                return SoloRepairRecheckScope.Unknown with { Reason = "scope-unknown:merge-base-failed" };
            var mergeBase = basis.Output.Trim();
            if (!GitRevisionReader.IsBranchObjectId(mergeBase))
                return SoloRepairRecheckScope.Unknown with { Reason = "scope-unknown:merge-base-output" };

            // With rename detection disabled, Git reports both the deleted and added paths.
            var diff = (readDiff ?? GitCli.RunWithRawUtf8Output)(root,
                ["diff", "--no-ext-diff", "--no-renames", "--name-only", "-z", mergeBase, candidate, "--"]);
            if (!diff.Succeeded || diff.DrainTimedOut)
                return SoloRepairRecheckScope.Unknown with { Reason = "scope-unknown:diff-failed" };
            if (diff.Output.Length > 0 && !diff.Output.EndsWith('\0'))
                return SoloRepairRecheckScope.Unknown with { Reason = "scope-unknown:diff-output" };

            var paths = diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            var scope = SoloRepairRecheckScope.Unknown with { DiffKnown = true, ChangedPaths = paths };
            if (paths.Length == 0)
                return scope with { Reason = "resolved:empty-diff" };
            if (RepositoryChangeClassifier.Classify(paths).HasBuildSystemChanges)
                return scope with { Reason = "scope-unknown:build-system" };

            var checkout = GoalWorktreeLayout.TryResolve(root, goal.Id);
            if (checkout is null)
                return scope with { Reason = "scope-unknown:candidate-missing" };
            if (!IsCleanCandidate(checkout, candidate))
                return scope with { Reason = "candidate-dirty" };

            var input = AcceptanceImpactSelectionReader.ReadLive(checkout, paths, integrationBranch: main);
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

            if (FirstUnmappedPath(checkout, paths, input) is { } unmapped)
                return scope with { Selection = ReverseDependencyTestSelection.Abandoned(
                    ReverseDependencyDegradationKind.ChangedFileUnmapped, "The goal diff contains an unmapped path."),
                    Reason = $"abandoned:changed-file-unmapped:{unmapped}" };

            var sources = AcceptanceTestClassSourceScanner.ScanSources(checkout)
                .ToDictionary(item => item.FullName, item => item.SourcePaths, StringComparer.Ordinal);
            var selectedClasses = input.Selection.TestClassNames.Concat(
                input.SupportProjectClasses?.Values.SelectMany(classes => classes) ?? []);
            return scope with
            {
                Selection = input.Selection with { TestClassNames = selectedClasses.Distinct(StringComparer.Ordinal).ToArray() },
                TestSources = sources,
                Reason = "resolved"
            };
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

    private static string? FirstUnmappedPath(string checkout, string[] paths, AcceptanceSelectedExecutionInput input)
    {
        // Reverse dependency selection may skip deleted sources and paths outside its mapping domain.
        var other = paths.Where(path => !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToArray();
        var missingSource = paths.Except(other, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(path => !File.Exists(Path.Combine(checkout, path)));
        if (missingSource is not null || other.Length == 0) return missingSource;

        var roots = LaneTestSourceRootResolver.Resolve(checkout);
        var testProjects = ChangedFileTestClassPathMapper.TestProjectDirectories(AcceptanceGateEngineSettings.Load(checkout));
        var testDirectories = roots.Concat(testProjects).ToArray();
        // The mapper returns an empty selection for paths outside its mapping domain. Outside test
        // roots, a non-source path in that domain gap contributes zero classes to the re-check scope.
        var needsMapping = other.Where(path => NeedsTestMapping(path, testDirectories)).ToArray();
        if (needsMapping.Length == 0) return null;
        var routing = new ImpactReplayChangedSourceRouting(checkout);
        var sources = new ImpactReplayTestSourceIndex(LaneTestSourceRootResolver.SourceFiles(checkout, roots),
            routing.TestProjects, checkout);
        return needsMapping.FirstOrDefault(path => ChangedFileTestClassPathMapper.Read([path], sources, input.Classes,
            testProjects) is not { Outcome: ReverseDependencySelectionOutcome.Resolved, TestClassNames.Count: > 0 });
    }

    private static bool NeedsTestMapping(string path, string[] testDirectories)
    {
        var normalized = path.Replace('\\', '/');
        // Keep the non-C# mapping kinds in ChangedFileTestClassPathMapper.IsEligible conservative,
        // along with other repository source types and paths under declared test directories.
        return Path.GetExtension(normalized).ToLowerInvariant() is
            ".ps1" or ".psm1" or ".psd1" or ".cmd" or ".sh" or ".json" or ".fs" or ".vb" ||
            normalized.Split('/').SkipLast(1).Contains("Fixtures", StringComparer.OrdinalIgnoreCase) ||
            testDirectories.Any(directory => normalized.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsCleanCandidate(string checkout, string candidate) =>
        GitCli.Run(checkout, "rev-parse", "HEAD") is { Succeeded: true, DrainTimedOut: false } head &&
        head.Output.Trim() == candidate &&
        GitCli.Run(checkout, "status", "--porcelain", "--untracked-files=normal") is
            { Succeeded: true, DrainTimedOut: false, Output.Length: 0 };
}
