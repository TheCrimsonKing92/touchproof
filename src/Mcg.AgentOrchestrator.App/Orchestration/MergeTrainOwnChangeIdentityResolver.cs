using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class MergeTrainOwnChangeIdentityResolver
{
    private const int GitTimeoutMilliseconds = 10_000;
    private static readonly ConditionalWeakTable<OrchestratorWorkspace, MergeTrainOwnChangeIdentityResolver> Resolvers = new();
    private readonly ConcurrentDictionary<GoalId, (string Candidate, string Main, string Identity)> _identities = new();

    internal static GateReadyCandidateProjectionResult Attach(GateReadyCandidateProjectionResult result, OrchestratorWorkspace? workspace)
    {
        if (result is not GateReadyCandidateProjectionResult.Ready ready || workspace is null) return result;
        var resolver = Resolvers.GetValue(workspace, static _ => new MergeTrainOwnChangeIdentityResolver());
        return new GateReadyCandidateProjectionResult.Ready(ready.Projection.WithOwnChangeIdentity(
            () => resolver.Resolve(workspace.ExecutionDirectory, ready.Projection)));
    }

    internal string? Resolve(string directory, GateReadyCandidateProjection projection)
    {
        var candidate = projection.CandidateRevision;
        var main = projection.MainRevision;
        if (_identities.TryGetValue(projection.GoalId, out var cached) &&
            cached.Candidate == candidate && cached.Main == main)
            return cached.Identity;

        var mergeBase = GitCli.Run(directory, GitTimeoutMilliseconds, "merge-base", main, candidate);
        var baseRevision = mergeBase.Output.Trim();
        if (!IsUsable(mergeBase) || !ConductorGitRevisionReader.IsValid(baseRevision)) return null;

        // Context can change when main edits nearby lines without changing the member's patch.
        var diff = GitCli.Run(directory, GitTimeoutMilliseconds, "diff", "-U0", "--inter-hunk-context=0",
            "--binary", "--no-color", "--no-ext-diff", "--no-textconv", baseRevision, candidate);
        if (!IsUsable(diff) || string.IsNullOrEmpty(diff.Output)) return null;

        var patch = GitCli.RunWithStandardInput(directory, GitTimeoutMilliseconds, diff.Output, "patch-id", "--stable");
        if (!IsUsable(patch)) return null;
        var identity = patch.Output.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (identity is null || identity.Length != 40 || !identity.All(Uri.IsHexDigit)) return null;

        _identities[projection.GoalId] = (candidate, main, identity);
        return identity;
    }

    private static bool IsUsable(GitCli.GitResult result) =>
        result.Succeeded && !result.DrainTimedOut && result.ProcessStarted;
}
