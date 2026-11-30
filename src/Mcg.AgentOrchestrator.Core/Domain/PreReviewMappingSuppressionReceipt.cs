namespace Mcg.AgentOrchestrator.Core;

public sealed record PreReviewMappingSuppressionReceipt(
    string GoalId,
    string ReviewerTaskId,
    string CandidateSha,
    PreReviewEvidenceDisposition Disposition,
    int SuppressedCount)
{
    internal bool Matches(GoalId goalId, TaskId reviewerTaskId, string candidateSha, PreReviewEvidenceDisposition disposition) =>
        string.Equals(GoalId, goalId.Value, StringComparison.Ordinal) &&
        string.Equals(ReviewerTaskId, reviewerTaskId.Value, StringComparison.Ordinal) &&
        string.Equals(CandidateSha, candidateSha, StringComparison.OrdinalIgnoreCase) &&
        Disposition == disposition;
}
