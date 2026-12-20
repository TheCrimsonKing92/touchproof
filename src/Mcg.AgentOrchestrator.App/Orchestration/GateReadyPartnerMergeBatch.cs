using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record GateReadyPartnerMergeRead(
    GoalId GoalId,
    string Repository,
    string MainRevision,
    string BranchRevision,
    GateReadyMergeTreeObservation? Observation,
    string? Error);

// A projector is bound to one execution repository. Its goal worktrees share that object store.
internal sealed class GateReadyPartnerMergeBatch(
    string executionDirectory,
    Func<GoalId, string> resolveWorktree,
    Func<GoalId, GateReadyCandidateRevisionPair> readRevisions,
    WorkerGitContext gitContext)
{
    internal string Repository { get; } = Path.GetFullPath(executionDirectory);

    internal GateReadyMergeTreeObservation ReadMergeTree(GoalId goalId, string branchRevision, string mainRevision)
    {
        var status = gitContext.ReadReviewerMergeTreeStatus(resolveWorktree(goalId), mainRevision, branchRevision);
        return new GateReadyMergeTreeObservation(status.IsClean, status.ConflictPaths);
    }

    internal IReadOnlyDictionary<GoalId, GateReadyPartnerMergeRead> Read(IReadOnlyList<GoalId> goals)
    {
        var captured = new List<(GoalId GoalId, string MainRevision, string BranchRevision)>();
        foreach (var goalId in goals)
        {
            if (GateReadyCandidateProjector.TryReadRevisions(readRevisions, goalId, out var pair))
                captured.Add((goalId, pair.MainRevision!, pair.BranchRevision!));
        }

        var observations = new Dictionary<GoalId, GateReadyPartnerMergeRead>();
        foreach (var group in captured.GroupBy(pair => pair.MainRevision, StringComparer.Ordinal))
        {
            var members = group.ToArray();
            IReadOnlyList<ReviewerMergeTreeStatus> statuses;
            try
            {
                statuses = gitContext.ReadBatchedMergeTreeStatus(
                    Repository, group.Key, members.Select(pair => pair.BranchRevision).ToArray()).Results;
            }
            catch (Exception)
            {
                // The batch reader's own fallback can throw on one member. Recover each worktree independently.
                foreach (var (goalId, main, branch) in members)
                {
                    try
                    {
                        observations[goalId] = new(goalId, Repository, main, branch,
                            ReadMergeTree(goalId, branch, main), null);
                    }
                    catch (Exception failure)
                    {
                        observations[goalId] = new(goalId, Repository, main, branch, null, failure.Message);
                    }
                }
                continue;
            }

            for (var index = 0; index < members.Length; index++)
            {
                var (goalId, main, branch) = members[index];
                var status = statuses[index];
                observations[goalId] = new(goalId, Repository, main, branch,
                    new GateReadyMergeTreeObservation(status.IsClean, status.ConflictPaths), null);
            }
        }
        return observations;
    }
}

internal static class InReviewCohortPartnerSelector
{
    internal static string[] Select(
        IReadOnlyList<Goal> inReview,
        ConductorSpeculativeAcceptanceCandidate readyCandidate,
        GateReadyPartnerMergeBatch? batch,
        Func<Goal, GateReadyPartnerMergeRead?, GateReadyCandidateProjectionResult> project,
        IReadOnlySet<string> suppressedPairs,
        IReadOnlySet<string> ineligibleGoalIds,
        IReadOnlySet<string> trainImplicatedKeys)
    {
        var merges = batch?.Read(inReview.Select(goal => goal.Id).ToArray());
        return inReview
            .Where(goal => ConductorMergeTrainSelector.Select(
                [readyCandidate, new ConductorSpeculativeAcceptanceCandidate(
                    goal.Id, project(goal, merges?.GetValueOrDefault(goal.Id)))],
                suppressedPairFingerprints: suppressedPairs,
                ineligibleGoalIds: ineligibleGoalIds,
                trainImplicatedMemberKeys: trainImplicatedKeys) is not null)
            .Select(goal => goal.Id.Value)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }
}
