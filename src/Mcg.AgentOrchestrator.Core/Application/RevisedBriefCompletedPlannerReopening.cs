namespace Mcg.AgentOrchestrator.Core;

internal static class RevisedBriefCompletedPlannerReopening
{
    internal static void Reopen(Goal goal, IGoalLifecycleEventWriter eventWriter, IClock clock)
    {
        var briefVersion = goal.AuthoritativeBrief.Version;
        // A started downstream task protects every Planner preceding it in task order.
        for (var index = goal.Tasks.Count - 1; index >= 0; index--)
        {
            var task = goal.Tasks[index];
            if (task.RequiredRole is AgentRole.Developer or AgentRole.Tester or AgentRole.Reviewer &&
                task.Status is WorkTaskStatus.Running or WorkTaskStatus.Completed)
            {
                break;
            }

            if (task.RequiredRole != AgentRole.Planner || task.Status != WorkTaskStatus.Completed ||
                (task.LastDispatch ?? task.DispatchHistory.LastOrDefault()) is not { } dispatch ||
                dispatch.BriefVersion >= briefVersion)
            {
                continue;
            }

            task.ClearLatestVerification();
            task.ClearLastProcess();
            TaskStatusTransitionRecorder.Record(eventWriter, goal.Id, task.SetStatus(WorkTaskStatus.Assigned), TaskStatusTransitionRecorder.RevisedBriefCompletedPlannerReopeningReopen);
            var progress = new ProgressEvent(goal.Id, task.Id, ProgressKind.TaskNote,
                $"Planner must re-plan: dispatch brief v{dispatch.BriefVersion} was superseded by current brief v{briefVersion}.",
                clock.UtcNow);
            goal.Append(progress);
            eventWriter.AppendTimelineEvent(progress);
        }
    }
}
