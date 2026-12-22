namespace Mcg.AgentOrchestrator.Core;

internal static class KernelGoalMonitoring
{
    internal static GoalMonitor BuildMonitor(
        AgentOrchestratorKernel kernel, Goal goal, Func<Goal, TaskSpec, TaskVerificationGate> buildTaskGate)
    {
        var pendingHumanInput = kernel.GetPendingHumanInput(goal.Id);
        var attention = pendingHumanInput.Select(request => new TaskAttentionItem(
            TaskAttentionKind.PendingHumanInput, request.TaskId, request.Question)).ToList();
        AddPlannerEvidenceOwnerMismatchAttention(kernel, goal, attention);

        foreach (var task in goal.Tasks)
        {
            var gate = buildTaskGate(goal, task);
            if (task.Status == WorkTaskStatus.Failed)
            {
                attention.Add(new TaskAttentionItem(
                    TaskAttentionKind.FailedTask,
                    task.Id,
                    $"{task.RequiredRole}: {task.Description}"));
            }

            if (gate.GateStatus == VerificationGateStatus.FailedVerification)
            {
                attention.Add(new TaskAttentionItem(
                    TaskAttentionKind.FailedVerification,
                    task.Id,
                    BuildFailedVerificationAttentionMessage(task, gate)));
            }

            if (task.Status == WorkTaskStatus.Running && task.LastDispatch is not null)
            {
                attention.Add(new TaskAttentionItem(
                    TaskAttentionKind.RunningDispatch,
                    task.Id,
                    $"{task.LastDispatch.WorkerName}: {task.LastDispatch.Command}"));
            }

            if (task.LastProcess is { IsRunning: true })
            {
                attention.Add(new TaskAttentionItem(
                    TaskAttentionKind.RunningDispatch,
                    task.Id,
                    $"pid={task.LastProcess.ProcessId}: {task.LastProcess.Command}"));
            }

            if (task.Status == WorkTaskStatus.Completed && task.LastVerification is null)
            {
                attention.Add(new TaskAttentionItem(
                    TaskAttentionKind.MissingVerification,
                    task.Id,
                    $"{task.RequiredRole}: {task.Description}"));
            }
        }

        var counts = goal.Tasks
            .GroupBy(task => task.Status)
            .Select(group => new TaskStatusCount(group.Key, group.Count()))
            .OrderBy(count => count.Status)
            .ToList();

        return new GoalMonitor(
            goal.Id,
            goal.Objective,
            goal.Status,
            goal.Tasks.Count,
            counts,
            pendingHumanInput.Count,
            attention,
            goal.Timeline.OrderBy(evt => evt.OccurredAt).LastOrDefault()?.OccurredAt);
    }

    private static string BuildFailedVerificationAttentionMessage(TaskSpec task, TaskVerificationGate gate)
    {
        return task.LastVerification is { Succeeded: false }
            ? $"exit={task.LastVerification.ExitCode}: {task.LastVerification.Command}"
            : gate.Message;
    }

    internal static GoalNextActions BuildNextActions(
        AgentOrchestratorKernel kernel, Goal goal, IClock clock, bool terminal, Func<Goal, TaskSpec, TaskVerificationGate> buildTaskGate)
    {
        var items = new List<NextActionItem>();

        if (terminal)
        {
            items.Add(new NextActionItem(
                NextActionKind.MonitorGoal,
                null,
                null,
                $"Goal is {goal.Status}; no further action is required."));
            return new GoalNextActions(goal.Id, goal.Objective, goal.Status, items);
        }

        foreach (var request in kernel.GetPendingHumanInput(goal.Id).OrderBy(request => request.RequestedAt))
        {
            var counts = kernel.GetHumanInputRequestCounts(goal.Id, request.TaskId);
            items.Add(new NextActionItem(
                NextActionKind.AnswerHumanInput,
                request.TaskId,
                request.Id,
                $"{request.Kind} wait age={FormatAge(clock.UtcNow - request.CreatedAt)}: {request.Question}. " +
                $"Requests: {counts.Open} open / {counts.Total} total. Resume: {request.ResumeCommand}",
                request.ResumeCommand));
        }

        foreach (var task in goal.Tasks)
        {
            var gate = buildTaskGate(goal, task);
            if (task.Status == WorkTaskStatus.Failed)
            {
                var message = DirtyDispatchEvidence.TryBuildDirtyDispatchRecovery(task, out var recovery)
                    ? BuildDirtyDispatchRecoveryMessage(recovery)
                    : $"{task.RequiredRole}: {task.Description}";
                items.Add(new NextActionItem(
                    NextActionKind.InspectFailedTask,
                    task.Id,
                    null,
                    message));
            }

            if (gate.GateStatus == VerificationGateStatus.FailedVerification)
            {
                var message = DirtyDispatchEvidence.TryBuildDirtyDispatchRecovery(task, out var recovery)
                    ? BuildDirtyDispatchRecoveryMessage(recovery)
                    : gate.Message;
                items.Add(new NextActionItem(
                    NextActionKind.FixFailedVerification,
                    task.Id,
                    null,
                    message));
            }
        }

        foreach (var task in goal.Tasks)
        {
            if (task.LastProcess is { IsRunning: true })
            {
                items.Add(new NextActionItem(
                    NextActionKind.RefreshRunningProcess,
                    task.Id,
                    null,
                    $"Refresh process {task.LastProcess.ProcessId}: {task.LastProcess.Command}"));
            }
            else if (task.Status == WorkTaskStatus.Running && task.LastDispatch is not null)
            {
                items.Add(new NextActionItem(
                    NextActionKind.ExecuteRecordedDispatch,
                    task.Id,
                    null,
                    $"{task.LastDispatch.WorkerName}: {task.LastDispatch.Command}"));
            }
        }

        foreach (var task in goal.Tasks.Where(task => task.Status == WorkTaskStatus.Completed && task.LastVerification is null))
        {
            items.Add(new NextActionItem(
                NextActionKind.VerifyCompletedTask,
                task.Id,
                null,
                $"{task.RequiredRole}: {task.Description}"));
        }

        foreach (var task in goal.Tasks.Where(task => task.Status == WorkTaskStatus.Assigned))
        {
            items.Add(new NextActionItem(
                NextActionKind.RunAssignedTask,
                task.Id,
                null,
                $"{task.RequiredRole}: {task.Description}"));
        }

        foreach (var task in goal.Tasks.Where(task => task.Status == WorkTaskStatus.Pending))
        {
            items.Add(new NextActionItem(
                NextActionKind.DelegatePendingTask,
                task.Id,
                null,
                $"{task.RequiredRole}: {task.Description}"));
        }

        if (items.Count == 0)
        {
            items.Add(new NextActionItem(
                NextActionKind.MonitorGoal,
                null,
                null,
                AcceptanceFailedRecoveryPolicy.Decide(goal)?.MonitorMessage ?? "No immediate action is required; monitor the goal for new progress."));
        }

        return new GoalNextActions(goal.Id, goal.Objective, goal.Status, items);
    }

    internal static string BuildDirtyDispatchRecoveryMessage(DirtyDispatchRecovery recovery)
    {
        var changed = string.Join(", ", recovery.ChangedFiles);
        var evidence = recovery.HasUsefulVerification
            ? string.Join("; ", recovery.VerificationEvidence)
            : "no verification evidence found; rerun focused tests before committing";
        return $"{recovery.Label} dispatch recovery needed: changed files [{changed}]; verification evidence: {evidence}.";
    }

    private static string FormatAge(TimeSpan age)
    {
        if (age.TotalDays >= 1)
            return $"{(int)age.TotalDays}d";
        if (age.TotalHours >= 1)
            return $"{(int)age.TotalHours}h";
        if (age.TotalMinutes >= 1)
            return $"{(int)age.TotalMinutes}m";
        return $"{Math.Max(0, (int)age.TotalSeconds)}s";
    }

    private static void AddPlannerEvidenceOwnerMismatchAttention(
        AgentOrchestratorKernel kernel, Goal goal, List<TaskAttentionItem> attention)
    {
        lock (kernel.PlannerEvidenceRequestLock)
        {
            if (kernel.GetPlannerOperatorEvidenceConsistencyHold(goal.Id) is not { } hold)
                return;

            foreach (var discrepancy in hold.Discrepancies.DistinctBy(item => (item.Source, item.CriterionVersion)))
            {
                if (!PlannerEvidenceOwnerMismatchHistory.HasRepeated(goal, discrepancy) ||
                    AcceptanceCriterionOwnershipMarker.ResolveDeclaredEvidenceOwner(discrepancy.Criterion).Kind ==
                        DeclaredEvidenceOwnerKind.None)
                    continue;

                var plannerId = new TaskId(discrepancy.Source.RequestingTaskId);
                var taskNumber = TaskDisplayNumber.Resolve(goal, plannerId);
                attention.Add(new TaskAttentionItem(TaskAttentionKind.PendingHumanInput, plannerId,
                    $"Planner evidence owner mismatch persists for criterion {discrepancy.Source.CriterionIndex} " +
                    $"(v{discrepancy.CriterionVersion}), key={discrepancy.Source.EvidenceKey}. " +
                    $"Use adjudicate --goal {goal.Id.Value[..8]} {taskNumber} route --cause {RetryCause.CriterionEvidenceOwnerMismatch} " +
                    "--text-file <explanation> --evidence <ref>."));
            }
        }
    }
}
