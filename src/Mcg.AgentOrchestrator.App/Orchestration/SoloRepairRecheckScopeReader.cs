using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloRepairRecheckScopeReader
{
    internal static SoloRepairRecheckScope Read(OrchestratorWorkspace workspace, Goal goal, string candidate, string main)
    {
        try
        {
            var root = workspace.ExecutionDirectory;
            if (!GitRevisionReader.IsBranchObjectId(candidate) || !GitRevisionReader.IsBranchObjectId(main))
                return SoloRepairRecheckScope.Unknown;

            var basis = GitCli.Run(root, "merge-base", "--all", main, candidate);
            if (!basis.Succeeded || basis.DrainTimedOut || !GitRevisionReader.IsBranchObjectId(basis.Output.Trim()))
                return SoloRepairRecheckScope.Unknown;

            // With rename detection disabled, Git reports both the deleted and added paths.
            var diff = GitCli.RunWithRawUtf8Output(root, "diff", "--no-ext-diff", "--no-renames", "--name-only", "-z",
                basis.Output.Trim(), candidate, "--");
            if (!diff.Succeeded || diff.DrainTimedOut || (diff.Output.Length > 0 && !diff.Output.EndsWith('\0')))
                return SoloRepairRecheckScope.Unknown;

            var paths = diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            var scope = SoloRepairRecheckScope.Unknown with { DiffKnown = true, ChangedPaths = paths };
            if (paths.Length == 0 || RepositoryChangeClassifier.Classify(paths).HasBuildSystemChanges)
                return scope;

            var checkout = GoalWorktreeLayout.TryResolve(root, goal.Id);
            if (checkout is null || !IsCleanCandidate(checkout, candidate))
                return scope;

            var input = AcceptanceImpactSelectionReader.ReadLive(checkout, paths, integrationBranch: main);
            if (input.Selection.Outcome != ReverseDependencySelectionOutcome.Resolved)
                return scope with { Selection = input.Selection };

            if (input.SupportSelections?.Any(item => item.FullRunTriggered) == true || !AllPathsMapped(checkout, paths, input))
                return scope with { Selection = ReverseDependencyTestSelection.Abandoned(
                    ReverseDependencyDegradationKind.ChangedFileUnmapped, "The goal diff contains an unmapped path.") };

            var sources = AcceptanceTestClassSourceScanner.ScanSources(checkout)
                .ToDictionary(item => item.FullName, item => item.SourcePaths, StringComparer.Ordinal);
            var selectedClasses = input.Selection.TestClassNames.Concat(
                input.SupportProjectClasses?.Values.SelectMany(classes => classes) ?? []);
            return IsCleanCandidate(checkout, candidate) ? scope with
            {
                Selection = input.Selection with { TestClassNames = selectedClasses.Distinct(StringComparer.Ordinal).ToArray() },
                TestSources = sources
            } : scope;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
        {
            return SoloRepairRecheckScope.Unknown with { Selection = ReverseDependencyTestSelection.Unreadable(ex.Message) };
        }
    }

    private static bool AllPathsMapped(string checkout, string[] paths, AcceptanceSelectedExecutionInput input)
    {
        // Reverse dependency selection may skip deleted sources and paths outside its mapping domain.
        var other = paths.Where(path => !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (paths.Except(other, StringComparer.OrdinalIgnoreCase).Any(path => !File.Exists(Path.Combine(checkout, path))))
            return false;
        if (other.Length == 0) return true;

        var routing = new ImpactReplayChangedSourceRouting(checkout);
        var sources = new ImpactReplayTestSourceIndex(LaneTestSourceRootResolver.SourceFiles(checkout,
            LaneTestSourceRootResolver.Resolve(checkout)), routing.TestProjects, checkout);
        var testProjects = ChangedFileTestClassPathMapper.TestProjectDirectories(AcceptanceGateEngineSettings.Load(checkout));
        return other.All(path => ChangedFileTestClassPathMapper.Read([path], sources, input.Classes, testProjects) is
            { Outcome: ReverseDependencySelectionOutcome.Resolved, TestClassNames.Count: > 0 });
    }

    private static bool IsCleanCandidate(string checkout, string candidate) =>
        GitCli.Run(checkout, "rev-parse", "HEAD") is { Succeeded: true, DrainTimedOut: false } head &&
        head.Output.Trim() == candidate &&
        GitCli.Run(checkout, "status", "--porcelain", "--untracked-files=normal") is
            { Succeeded: true, DrainTimedOut: false, Output.Length: 0 };
}
