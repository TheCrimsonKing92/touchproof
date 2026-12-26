namespace Mcg.AgentOrchestrator.Core;

internal static class PlannerAmendmentBatchRecorder
{
    internal static bool TryHandleDispatch(AgentOrchestratorKernel kernel, Goal goal, TaskSpec task,
        HumanInputDirectiveParseResult batch, TaskVerificationRecord verification, int completedRound)
    {
        if (batch.IsMalformed)
        {
            PlannerEvidenceCompletion.Reject(kernel, goal, task, verification, batch.Diagnostic!);
            return true;
        }
        var brief = goal.AuthoritativeBrief;
        var formats = new Dictionary<string, HumanInputDirective>();
        foreach (var directive in batch.Directives)
        {
            var refusal = PlannerScopeGrantRecordCheck.Classify(brief, directive);
            if (refusal is null)
                continue;
            if (!refusal.IsFormatOnly)
                return TryRejectDispatch(kernel, goal, task, verification, refusal.Text);

            var identity = PlannerScopeGrantFormatRevision.Identity(task.Id, directive);
            formats.TryAdd(identity, directive with
            {
                Question = $"{directive.Question}\nRefusal: {refusal.Text}",
                QuestionFingerprint = identity,
                BlockerFingerprint = identity
            });
        }
        IReadOnlyList<HumanInputDirective> requests = batch.Directives;
        if (formats.Count > 0)
        {
            if (PlannerScopeGrantFormatRevision.TryReturn(kernel, goal, task, formats))
                return true;
            requests = formats.Values.ToArray();
        }
        else if (requests.Count <= 1 || requests.Any(item => item.PlannerEvidence is not null))
            return false;

        return Record(kernel, goal, task, requests,
                verification.AuthoritativeStandardOutput ?? verification.StandardOutput,
                verification.WorkerResultPresent, completedRound, verification.StandardOutputPath);
    }

    internal static bool TryRejectDispatch(AgentOrchestratorKernel kernel, Goal goal, TaskSpec task,
        TaskVerificationRecord verification, string? rejection)
    {
        if (rejection is null)
            return false;

        PlannerEvidenceCompletion.Reject(kernel, goal, task, verification, rejection);
        return true;
    }

    // The parser validates the entire batch before either execution path records any request.
    internal static bool Record(AgentOrchestratorKernel kernel, Goal goal, TaskSpec task,
        IReadOnlyList<HumanInputDirective> directives, string output, bool workerResultPresent,
        int completedRound, string? workerResultReference)
    {
        var hasBlocker = WorkerResultBlockers.TryFindBlocker(output, out var blocker);
        var hold = workerResultPresent || directives.Any(item => item.Kind == HumanWaitKind.PlannerBriefAmendment);
        foreach (var directive in directives)
        {
            var question = directive.Question;
            if (workerResultPresent && hasBlocker)
                question += $"{Environment.NewLine}Accompanying WORKER_RESULT blocker evidence: {blocker}";
            var result = kernel.CreateHumanInputRegistrar().Request(goal, task.Id, question, isAnswerRequired: true,
                kind: directive.Kind, questionFingerprint: directive.QuestionFingerprint,
                blockerFingerprint: directive.BlockerFingerprint,
                completedRound: workerResultPresent ? completedRound : null,
                workerResultLogReference: workerResultReference,
                recordDuplicateSuppression: workerResultPresent,
                amendmentCriterionIndex: directive.AmendmentCriterionIndex,
                amendmentProposedText: directive.AmendmentProposedText,
                amendmentKind: directive.AmendmentKind);
            if (workerResultPresent && result.WasSuppressedByAnswer &&
                WorkerResultBlockers.TryGetBlockersStatus(output, out var status) &&
                status == WorkerResultBlockers.BlockersStatus.None)
                kernel.RecordHumanInputWorkerResultContradiction(goal.Id, task.Id, result.Request.Id,
                    completedRound, workerResultReference);
            hold |= !result.WasSuppressedByAnswer;
        }

        // An answered replay can restore Assigned after an open sibling held the task.
        // Reconcile only after recording every sibling, retaining suppression failures.
        var pending = kernel.GetPendingBlockingHumanInput(goal.Id).FirstOrDefault(item => item.TaskId == task.Id);
        // Answered amendments can still await brief revision after the final request closes.
        var revisionPending = kernel.GetPlannerBriefAmendmentRevisionPending(goal.Id)?.TaskId == task.Id;
        if (pending is not null || revisionPending)
        {
            if (task.Status != WorkTaskStatus.Failed &&
                (task.Status != WorkTaskStatus.WaitingForHuman || goal.Status != GoalStatus.WaitingForHuman))
                kernel.HoldTaskForExistingHumanInput(goal, task.Id, pending?.Kind ?? HumanWaitKind.PlannerBriefAmendment);
            return true;
        }
        return hold;
    }
}
