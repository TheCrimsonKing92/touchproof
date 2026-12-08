using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PreTesterDiffTestClasses
{
    internal static IReadOnlyList<FindingEvidenceSelection> Read(string worktree, string baseCommit,
        string candidate, DeferredTestSourceFacts facts)
    {
        // Treat renames as a deletion and an addition. Only candidate-side files can contribute.
        var diff = GitCli.RunForRepository(worktree, "diff", "--no-ext-diff", "--no-renames",
            "--diff-filter=AMT", "--name-only", "-z", baseCommit, candidate, "--", "tests/");
        if (!diff.Succeeded || diff.DrainTimedOut)
            throw new IOException($"Cannot read candidate test paths: {diff.Error.Trim()}");
        if (diff.Output.Length == 0) return [];
        var paths = diff.Output.Split('\0');
        if (paths[^1].Length != 0 || paths.Take(paths.Length - 1).Any(string.IsNullOrEmpty))
            throw new InvalidDataException("Malformed candidate test path list.");

        var selection = Select(worktree, paths[..^1], facts);
        // The probe also uses other project files for partial declarations and attribute aliases.
        // Verify that the project sources it read belong to the same candidate as the diff.
        var status = GitCli.RunForRepository(worktree, "status", "--porcelain=v2", "--branch",
            "--untracked-files=all", "--", "tests/");
        const string headPrefix = "# branch.oid ";
        var lines = status.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (!status.Succeeded || status.DrainTimedOut ||
            !lines.Any(line => line.StartsWith(headPrefix, StringComparison.Ordinal) &&
                line[headPrefix.Length..].StartsWith(candidate, StringComparison.OrdinalIgnoreCase)) ||
            lines.Any(line => !line.StartsWith("# ", StringComparison.Ordinal)))
            throw new IOException("Candidate test sources could not be verified against the worktree.");
        return selection;
    }

    internal static IReadOnlyList<FindingEvidenceSelection> Select(string worktree,
        IReadOnlyList<string> paths, DeferredTestSourceFacts sourceFacts)
    {
        var testPaths = paths.Where(path => path.StartsWith("tests/", StringComparison.Ordinal) &&
            path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (testPaths.Length == 0) return [];

        var facts = sourceFacts.ForWorktree(worktree);
        var projects = DeveloperDeferredTestSelections.EnumerateTestProjects(Path.Combine(worktree, "tests"), null, facts)
            .ToDictionary(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        var probe = new DeferredTestClassTestMethodProbe(facts);
        var selections = new List<FindingEvidenceSelection>();
        foreach (var path in testPaths)
        {
            var segments = path.Split('/');
            if (segments.Length < 3 || !projects.TryGetValue(segments[1], out var project) ||
                segments.Skip(2).Any(segment => segment is "bin" or "obj"))
                continue;

            if (DirectSourcePath(project, segments[2..]) is not { } source) continue;

            selections.AddRange(probe.TestClassesDeclaredIn(project, source)
                .Select(name => new FindingEvidenceSelection(Path.GetFileName(project), name)));
        }
        return selections.Distinct().OrderBy(ConductorDriver.FormatFindingEvidenceSelection, StringComparer.Ordinal).ToArray();
    }

    private static string? DirectSourcePath(string project, IEnumerable<string> segments)
    {
        var path = project;
        foreach (var segment in segments)
        {
            path = Path.Combine(path, segment);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
        }
        return path;
    }
}
