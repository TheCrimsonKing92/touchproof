using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AcceptanceAttemptCandidateIdentity
{
    private const int GitTimeoutMilliseconds = 15_000;

    internal static FindingEvidenceCandidateIdentity Capture(
        ConductorParallelAcceptanceCandidate candidate,
        string? executionDirectory,
        IReadOnlyList<string>? focusedMembers,
        AcceptanceGateEngineSettings? projectResolutionSettings,
        Func<string, string[], GitCli.GitResult>? runGit)
    {
        var projects = (focusedMembers ?? []).Select(member => ResolveProject(member, projectResolutionSettings))
            .OrderBy(project => project.DirectoryPath ?? project.Project, StringComparer.Ordinal)
            .ThenBy(project => project.Project, StringComparer.Ordinal)
            .DistinctBy(project => (project.DirectoryPath, project.DirectoryPath is null ? project.Project : null))
            .ToArray();

        var (worktree, worktreeReason) = ResolveWorktree(executionDirectory, candidate.Goal.Id);
        if (worktree is null)
            return Unavailable(worktreeReason!);

        if (candidate.BranchHeadSha is not { Length: > 0 } sha || !sha.All(Uri.IsHexDigit))
            return Unavailable("Candidate commit ID is unavailable");

        var (commit, commitReason) = ReadObjectId("Candidate commit",
            "rev-parse", "--verify", "--quiet", "--end-of-options", $"{sha}^{{commit}}");
        if (commit is null)
            return Unavailable(commitReason!);

        var (source, sourceReason) = ReadObjectId("Candidate source tree",
            "rev-parse", "--verify", "--quiet", "--end-of-options", $"{commit}^{{tree}}");
        return new(source, sourceReason, Array.AsReadOnly(projects.Select(CaptureProject).ToArray()));

        FindingEvidenceCandidateIdentity Unavailable(string reason) =>
            new(null, reason, Array.AsReadOnly(projects.Select(project =>
                project with { TreeIdReason = project.TreeIdReason ?? reason }).ToArray()));

        FindingEvidenceCandidateTestProjectIdentity CaptureProject(FindingEvidenceCandidateTestProjectIdentity project)
        {
            if (project.DirectoryPath is not { } directory)
                return project;
            if (directory == ".")
                return project with { TreeId = source, TreeIdReason = sourceReason };

            var (tree, reason) = ReadObjectId("Test project directory at the candidate commit",
                "rev-parse", "--verify", "--quiet", "--end-of-options", $"{commit}:{directory}");
            if (tree is null)
                return project with { TreeIdReason = reason };

            var (type, typeReason) = ReadGit("Test project directory object type", "cat-file", "-t", tree);
            return type == "tree"
                ? project with { TreeId = tree }
                : project with { TreeIdReason = typeReason ?? "Test project directory object is not a tree" };
        }

        (string? Value, string? Reason) ReadObjectId(string subject, params string[] args)
        {
            var (value, reason) = ReadGit(subject, args);
            return value is not null && value.All(Uri.IsHexDigit)
                ? (value, null)
                : (null, reason ?? $"{subject} did not return a Git object ID");
        }

        (string? Value, string? Reason) ReadGit(string subject, params string[] args)
        {
            try
            {
                string[] gitArgs = ["--no-replace-objects", .. args];
                var result = runGit is null
                    ? GitCli.RunForRepository(worktree!, GitTimeoutMilliseconds, gitArgs)
                    : runGit(worktree!, gitArgs);
                if (result.DrainTimedOut)
                    return (null, $"{subject} is unavailable (Git output timed out)");
                if (!result.Succeeded)
                    return (null, $"{subject} is unavailable (Git exit {result.ExitCode})");
                var output = result.Output.Trim();
                return output.Length > 0 ? (output, null) : (null, $"{subject} returned no value");
            }
            catch (Exception ex)
            {
                return (null, ReportFailure(subject, ex));
            }
        }
    }

    private static (string? Path, string? Reason) ResolveWorktree(string? executionDirectory, GoalId goalId)
    {
        try
        {
            var worktree = string.IsNullOrWhiteSpace(executionDirectory)
                ? null
                : GoalWorktrees.TryResolve(executionDirectory, goalId);
            return worktree is null ? (null, "Goal worktree is unavailable") : (worktree, null);
        }
        catch (Exception ex)
        {
            return (null, ReportFailure("Goal worktree", ex));
        }
    }

    private static FindingEvidenceCandidateTestProjectIdentity ResolveProject(
        string member, AcceptanceGateEngineSettings? settings)
    {
        var separator = member.IndexOf(':');
        var alias = separator < 0 ? AcceptancePolicyShardPlanner.InfrastructureTestsProject : member[..separator].Trim();
        string project;
        try
        {
            if (!GoalAcceptanceVerifier.TryResolveFocusedEvidenceProject(alias, settings, out project))
                return new(alias, null, null, "Focused test project could not be resolved");
        }
        catch (Exception ex)
        {
            return new(alias, null, null, ReportFailure("Focused test project resolution", ex));
        }

        if (!project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            return new(alias, null, null, "Focused test project did not resolve to a project file");

        var normalized = project.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':'))
            return new(project, null, null, "Focused test project path is outside the repository");

        var segments = new List<string>();
        foreach (var segment in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
                continue;
            if (segment == "..")
            {
                if (segments.Count == 0)
                    return new(project, null, null, "Focused test project path is outside the repository");
                segments.RemoveAt(segments.Count - 1);
            }
            else
            {
                segments.Add(segment);
            }
        }

        var directory = segments.Count <= 1 ? "." : string.Join("/", segments.Take(segments.Count - 1));
        return new(project, directory, null, null);
    }

    private static string ReportFailure(string subject, Exception exception)
    {
        var reason = $"{subject} is unavailable ({exception.GetType().Name})";
        Console.Error.WriteLine($"ACCEPTANCE_ATTEMPT_CANDIDATE_IDENTITY_UNAVAILABLE {reason}");
        return reason;
    }
}
