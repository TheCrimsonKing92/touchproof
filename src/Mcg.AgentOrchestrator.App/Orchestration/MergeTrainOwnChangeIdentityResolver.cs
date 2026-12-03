using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class MergeTrainOwnChangeIdentityResolver
{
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

        if (!GitRevisionReader.TryLocateRefStore(directory, Environment.GetEnvironmentVariable, out _, out var commonDirectory))
            return null;

        try
        {
            var objects = new MergeTrainGitObjectReader(commonDirectory);
            using var reader = new GoalBranchObjectReader(directory, objects.Read);
            if (reader.FindUniqueMergeBase(main, candidate) is not { } mergeBase)
                return null;

            var changes = GoalBranchTreeContentDetector.DiffTrees(reader,
                reader.ReadCommitTree(mergeBase), reader.ReadCommitTree(candidate));
            var identity = MergeTrainOwnChangePatchId.Compute(changes, objects,
                () => ReadPreIntegrationChanges(reader, candidate, mergeBase));
            if (identity is not null)
                _identities[projection.GoalId] = (candidate, main, identity);
            return identity;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static List<GoalBranchTreeContentDetector.Entry>? ReadPreIntegrationChanges(
        GoalBranchObjectReader reader, string candidate, string mergeBase)
    {
        var beforeIntegration = candidate;
        while (reader.ReadCommitParents(beforeIntegration) is [var first, var second] &&
            (second == mergeBase || reader.FindUniqueMergeBase(second, mergeBase) == second))
        {
            beforeIntegration = first;
        }

        if (beforeIntegration == candidate ||
            reader.FindUniqueMergeBase(mergeBase, beforeIntegration) is not { } beforeBase)
            return null;

        return GoalBranchTreeContentDetector.DiffTrees(reader,
            reader.ReadCommitTree(beforeBase), reader.ReadCommitTree(beforeIntegration));
    }
}
