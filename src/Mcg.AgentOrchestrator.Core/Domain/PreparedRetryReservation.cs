namespace Mcg.AgentOrchestrator.Core;

public static class PreparedRetryReservation
{
    public static RetryAdmissionReceipt? FindBlockingOwner(TaskSpec task)
    {
        if (task.Status != WorkTaskStatus.Running || task.LastProcess is not null ||
            task.LastDispatch is not { } dispatch || task.RetryAdmissionHoldRoute != RetryAdmissionRoute.ReservationLease)
            return null;

        var refusal = task.RetryAdmissionHistory.LastOrDefault(receipt =>
            receipt.LinkedDispatchAt == dispatch.DispatchedAt &&
            receipt.Route == RetryAdmissionRoute.ReservationLease &&
            receipt.Decision == RetryAdmissionDecision.Prevented &&
            (dispatch.RetryContextFingerprint is null || receipt.Fingerprint == dispatch.RetryContextFingerprint));
        if (refusal is null)
            return null;

        var ownerDispatchAt = refusal.PriorAttemptAt ?? dispatch.DispatchedAt;
        var owner = task.RetryAdmissionHistory.LastOrDefault(receipt =>
            receipt.LinkedDispatchAt == ownerDispatchAt &&
            receipt.Fingerprint == refusal.Fingerprint &&
            receipt.Decision is RetryAdmissionDecision.Allowed or RetryAdmissionDecision.ResumedReservation);
        return owner is { ReservationReleasedAt: null } ? owner : null;
    }

    public static bool IsExpiredUnstarted(TaskSpec task, RetryAdmissionReceipt owner, DateTimeOffset now) =>
        owner.ReservationLeaseExpiresAt is { } expiry && now >= expiry &&
        !task.RetryAdmissionHistory.Any(receipt =>
            (receipt.LinkedDispatchAt == task.LastDispatch?.DispatchedAt || receipt.LinkedDispatchAt == owner.LinkedDispatchAt) &&
            (receipt.WorkerStartClaimedAt is not null || receipt.WorkerStartedAt is not null));

    public static bool TryRederive(
        AgentOrchestratorKernel kernel, GoalId goalId, TaskId taskId, DateTimeOffset dispatchAt, string receiptId, DateTimeOffset now)
    {
        var goal = kernel.GetGoal(goalId);
        if (goal.Status != GoalStatus.Active || goal.Tasks.FirstOrDefault(candidate => candidate.Id == taskId) is not { } task ||
            task.LastDispatch?.DispatchedAt != dispatchAt ||
            FindBlockingOwner(task) is not { } owner || owner.ReceiptId != receiptId || !IsExpiredUnstarted(task, owner, now))
            return false;

        // The never-started recovery transition preserves the retry marker and leaves
        // fresh preparation to the normal dispatch path.
        if (owner.LinkedDispatchAt != dispatchAt)
            task.ReleaseUnstartedRetryAdmission(owner.LinkedDispatchAt, now);
        task.SetRetryAdmissionHold(null);
        kernel.DiscardUnstartedPreparedDispatch(goalId, taskId, dispatchAt,
            "Conductor returned a reservation-blocked, unstarted dispatch to assignment.");
        return true;
    }
}
