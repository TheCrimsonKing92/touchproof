namespace Mcg.AgentOrchestrator.Core;

internal static class TaskRetryCauseReceiptLegacyReader
{
    internal const string FindingEvidenceOnDemandPrefix = "finding evidence-on-demand:";
    internal const string ReviewFindingContractRepairPrefix = "review-finding contract-repair:";

    internal static TaskRetryCauseKind? ReadDisplayCause(ProgressEvent evt)
    {
        if (evt.Message.StartsWith(FindingEvidenceOnDemandPrefix, StringComparison.Ordinal))
            return TaskRetryCauseKind.FindingEvidenceOnDemand;
        if (evt.Message.StartsWith(ReviewFindingContractRepairPrefix, StringComparison.Ordinal))
            return TaskRetryCauseKind.ReviewFindingContractRepair;

        return null;
    }
}

internal static class TaskRetryCauseTimeline
{
    internal static TaskRetryCauseKind? ReadCause(ProgressEvent evt) =>
        evt.Kind == ProgressKind.TaskRetried
            ? evt.TaskRetryCause?.Cause ?? TaskRetryCauseReceiptLegacyReader.ReadDisplayCause(evt)
            : null;

    // Deliveries to other roles carry the same receipt. Only the current reviewer's
    // mechanical retries stay in the same review round.
    internal static bool IsMechanicalRetryOf(ProgressEvent evt, TaskId reviewerTaskId) =>
        evt.TaskId == reviewerTaskId &&
        ReadCause(evt) is TaskRetryCauseKind.FindingEvidenceOnDemand or TaskRetryCauseKind.ReviewFindingContractRepair;
}
