using Mcg.AgentOrchestrator.App.ReadModels;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal sealed record EpicProgressRollup(
    PortfolioEpic Epic,
    PortfolioProject? Project,
    IReadOnlyList<PortfolioEpicMember> Members,
    IReadOnlyList<EpicProgressMemberGoal> MemberGoals,
    int GoalCount,
    int BacklogItemCount,
    int ActiveCount,
    int VerifiedCount,
    int ParkedCount,
    int LandedCount,
    DateTimeOffset? NewestUpdatedAt,
    int VerifyingCount,
    int FailedCount,
    int ClosedCount,
    int MissingCount,
    int BacklogOpenCount,
    int BacklogDoneCount,
    int? WindowCreatedCount = null,
    int? WindowTransitionedCount = null,
    int? WindowFailedCount = null,
    int? WindowLandedCount = null,
    EpicPlanView? Plan = null,
    DateTimeOffset? OldestOpenBacklogCreatedAt = null)
{
    internal string? ProgramCoverageLine(DateTimeOffset? now)
    {
        if (!Epic.Program) return null;

        var live = MemberGoals.Count(goal => goal.Bucket != EpicProgressBucket.Missing &&
            !EpicPlanSourceFacts.IsTerminal(goal.Status));
        var age = (now, OldestOpenBacklogCreatedAt) switch
        {
            (null, _) => "unknown",
            (_, null) => "none",
            ({ } observed, { } created) => $"{Math.Max(0, (observed - created).Days)}d"
        };
        var suffix = live == 0 && OldestOpenBacklogCreatedAt.HasValue ? " UNCOVERED" : "";
        return $"program: live-goals={live} oldest-open={age}{suffix}";
    }

    internal EpicOutcomeProjection Outcome => Plan?.OutcomeProgress ?? EpicOutcomeProjection.Unevaluated;
    public int UnknownLandingDateCount => MemberGoals.Count(member =>
        member.Bucket == EpicProgressBucket.Landed && member.PromotionFact is null);
}
