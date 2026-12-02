using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class TesterFindingClarificationRoute
{
    private const string Attribution = "tester-finding-clarification";

    internal static bool TryObserve(AgentOrchestratorKernel? kernel, Goal goal, VerifyingFindingTrigger? trigger,
        out FailedGoalFindingObservation observation)
    {
        observation = FailedGoalFindingObservation.None;
        if (kernel is null || trigger is { TriggeringTask.RequiredRole: AgentRole.Reviewer }) return false;

        foreach (var tester in goal.Tasks)
        {
            if ((trigger is not null && trigger.TriggeringTask.Id != tester.Id) ||
                tester is not { Status: WorkTaskStatus.Failed, RequiredRole: AgentRole.Tester } ||
                tester.LastVerification is not
                    { ReviewFindingContractViolation: null, MergedReviewFindings: { Count: > 0 } mergedFindings } verification ||
                !WorkerResultBlockers.AssessSubscriptionVerification(tester, verification).AllowsCompletion ||
                !VerifyingFindingCurrency.IsCurrent(goal, tester, verification))
            {
                continue;
            }

            var findings = Select(goal, mergedFindings);
            if (findings.Count == 0) continue;

            var stableIds = string.Join(",", findings.Select(finding => finding.StableId)
                .Order(StringComparer.Ordinal).Select(Uri.EscapeDataString));
            var fingerprint = $"{Attribution}:{tester.Id.Value}:{stableIds}";
            var details = findings.Select(finding =>
                $"stable_id={finding.StableId} category={FindingCategoryJsonConverter.ToWireValue(finding.Category)} description={finding.Description}");
            var question = $"How should the blocking findings from Tester task {tester.Id.Value[..8]} be resolved?" +
                Environment.NewLine + string.Join(Environment.NewLine, details);
            var request = kernel.RequestHumanInputDeduplicated(goal.Id, null, question, HumanWaitKind.SpecClarification,
                isAutoDefaultable: false, isDismissible: false, isAnswerRequired: true, isExternallyBlocked: false,
                questionFingerprint: fingerprint, blockerFingerprint: fingerprint, recordDuplicateSuppression: false);
            if (request.WasSuppressedByAnswer) return false;

            observation = FailedGoalFindingObservation.Observed(
                FailedGoalFindingObservationKind.FindingStagnationDecisionRecorded,
                $"Awaiting Tester finding clarification request={request.Request.Id.Value} task={tester.Id.Value[..8]} stable_ids={stableIds}")
                with { Attribution = Attribution };
            return true;
        }

        return false;
    }

    internal static IReadOnlyList<ReviewFinding> Select(Goal goal, IReadOnlyList<ReviewFinding> mergedFindings)
    {
        var openBlocking = ReviewFindings.GetOpenBlockingFindings(mergedFindings, goal.EffectiveAcceptanceCriteriaCorrections);
        if (TesterFindingOwnerRoute.Select(openBlocking).Any() || TesterTestFileFindingRoute.Select(goal, mergedFindings).Count > 0)
            return [];

        return openBlocking.Where(finding =>
            finding.Category != FindingCategory.AcceptanceOwned &&
            !(finding.Category == FindingCategory.TestEvidence && finding.EvidenceRequest is not null) &&
            (finding.Category is FindingCategory.SpecDefect or FindingCategory.OperatorOwned ||
             TesterFindingOwnerRoute.NormalizeLocationPath(finding.Location?.File) is null or ReviewFindingConvergence.NoFileAnchor))
            .ToArray();
    }
}
