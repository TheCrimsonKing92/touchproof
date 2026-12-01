using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class RetryReservationReadmission
{
    internal static ProgressEvent RecordReadmission(
        AgentOrchestratorKernel kernel, Goal goal, TaskSpec task, RetryAdmissionReceipt receipt)
    {
        kernel.RecordGoalPolicyDecision(goal.Id,
            $"Batch loop re-admitted goal after retry reservation expired: task={task.Id.Value[..8]}; " +
            $"receipt={receipt.ReceiptId}; expired={receipt.ReservationLeaseExpiresAt:O}.");
        return goal.Timeline[^1];
    }

    internal static bool TrySelectExpired(
        Goal goal,
        DateTimeOffset now,
        IReadOnlySet<string> alreadyReadmittedReceiptIds,
        out TaskSpec task,
        out RetryAdmissionReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(goal);
        ArgumentNullException.ThrowIfNull(alreadyReadmittedReceiptIds);

        foreach (var candidateTask in goal.Tasks.OrderBy(candidate => candidate.Id.Value, StringComparer.Ordinal))
        {
            var candidateReceipt = PreparedRetryReservation.FindBlockingOwner(candidateTask);
            if (candidateReceipt is null ||
                !PreparedRetryReservation.IsExpiredUnstarted(candidateTask, candidateReceipt, now) ||
                alreadyReadmittedReceiptIds.Contains(candidateReceipt.ReceiptId))
            {
                continue;
            }

            task = candidateTask;
            receipt = candidateReceipt;
            return true;
        }

        task = null!;
        receipt = null!;
        return false;
    }
}
