using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class GitInProgressOperationProbe
{
    private static readonly string[] MarkerNames =
        ["MERGE_HEAD", "REVERT_HEAD", "CHERRY_PICK_HEAD", "sequencer", "rebase-merge", "rebase-apply"];

    internal static bool IsInProgress(string directory, Func<string, string[], string> fallback,
        Func<string, string?> environment) =>
        MarkerPaths(directory, fallback, environment).Any(path => File.Exists(path) || Directory.Exists(path));

    internal static IEnumerable<string> MarkerPaths(string directory, Func<string, string[], string> fallback,
        Func<string, string?> environment)
    {
        var relaxation = new GitConfigProofRelaxation(AcceptTrustCtimeBoolean: true, AcceptBareForLinkedWorktree: true);
        var proved = GitPathQuery.TryQuery(directory, ["--path-format=absolute", "--git-dir"], environment,
            out var gitDirectory, out _, out _, relaxation) &&
            GitMetadataLookup.HasProvenPathOutput(directory, gitDirectory);
        foreach (var name in MarkerNames)
            yield return proved
                ? gitDirectory + "/" + name
                : fallback(directory, ["rev-parse", "--path-format=absolute", "--git-path", name]);
    }
}
