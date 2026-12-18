using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class FinishedEvidenceWalkPromotion
{
    internal static IReadOnlyList<Goal> Order(
        IReadOnlyList<Goal> walkOrder, ConductorDriver driver, ConductorAutonomyPolicy policy,
        Action<Goal, Exception> reportReadFailure)
    {
        var ordered = new Goal[walkOrder.Count];
        var withoutFinishedEvidence = new List<Goal>();
        GoalPriority? currentLevel = null;
        var nextIndex = 0;

        foreach (var goal in walkOrder)
        {
            var level = GoalEffectivePriorityIndex.EffectiveLevel(goal, dispatch: true);
            if (level != currentLevel)
            {
                withoutFinishedEvidence.CopyTo(ordered, nextIndex);
                nextIndex += withoutFinishedEvidence.Count;
                withoutFinishedEvidence.Clear();
                currentLevel = level;
            }

            bool hasFinishedEvidence;
            try
            {
                hasFinishedEvidence = ConductorSelfRelaunchDrainIdleGoals.HasCurrentFinishedPreReviewEvidence(goal, driver, policy);
            }
            catch (Exception ex)
            {
                // A failed ordering read leaves the goal for the ordinary walk.
                reportReadFailure(goal, ex);
                hasFinishedEvidence = false;
            }

            if (hasFinishedEvidence)
                ordered[nextIndex++] = goal;
            else
                withoutFinishedEvidence.Add(goal);
        }

        withoutFinishedEvidence.CopyTo(ordered, nextIndex);
        return ordered;
    }
}
