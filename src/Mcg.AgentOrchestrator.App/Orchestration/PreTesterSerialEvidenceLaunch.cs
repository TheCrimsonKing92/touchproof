using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class PreTesterSerialEvidenceLaunch(
    ConductorParallelAcceptanceAttemptCoordinator coordinator,
    PreTesterOutOfDiffRerun.ReconcileAttempt reconcile,
    PreTesterEvidenceRecorder recorder,
    Action<string> recordNote)
{
    internal PreTesterAttemptObservation? TryReconcile(
        Goal goal, TaskId testerId, string worktreePath, ConductorAutonomyPolicy policy,
        ConductorFocusedEvidenceRequestContext context, PreTesterSelectionMemo.Entry selection,
        PreTesterEvidenceEntry? prior, PreTesterEvidenceEntry started, bool recordedReplacement,
        string testsField, AcceptanceGateEngineSettings settings,
        Func<string, AcceptanceGateEngineSettings, PreTesterSerialEvidenceCostGuard.Inputs>? readCost,
        Action<string, string>? launchProbe)
    {
        var candidateSha = started.CandidateSha;
        var receiptId = selection.ReceiptId;
        var overdue = coordinator.CountOverdueFocusedReceiptAttempts(goal.Id, receiptId, candidateSha);
        var repeatedOverdue = overdue >= PreTesterOverdueAttemptCount.Threshold;
        if (!repeatedOverdue && ReadAdmittedRequest(goal, candidateSha, context, receiptId) is { } admittedRequest)
        {
            var observation = PreTesterAttemptObservation.Reconcile(goal, policy, admittedRequest, candidateSha, context, reconcile);
            if (observation.Kind == ConductorParallelAcceptanceAttemptDecisionKind.Started)
                launchProbe?.Invoke(admittedRequest, receiptId);
            return observation;
        }

        var (exit, detail, parallelPlan) = repeatedOverdue
            ? (PreTesterDeferredEvidenceExit.RepeatedOverdue, FormattableString.Invariant(
                $"overdue_cancellations={overdue} threshold={PreTesterOverdueAttemptCount.Threshold}"), null)
            : Evaluate(goal, worktreePath, settings, selection, readCost);
        if (exit is { } skip)
        {
            // A holder may have published a result before this tick. Observe it without allowing a launch.
            if (coordinator.ReadUnreconciledFocusedReceiptResult(goal.Id, receiptId, candidateSha) is { } readyAttempt)
                return PreTesterAttemptObservation.Reconcile(goal, policy, readyAttempt.FocusedEvidenceRequest ?? selection.Request,
                    candidateSha, context, reconcile, readyAttempt);

            if (prior is null && !recordedReplacement)
                PreTesterStartedEvidence.RecordStarted(started, (entry, line) => recorder.Request(goal.Id, testerId, entry, line));
            PreTesterStartedEvidence.TryAbandon(prior ?? started, skip.ToString(),
                (entry, line) => recorder.Run(goal.Id, testerId, entry, line));
            recordNote(PreTesterDeferredEvidenceExitNote.FormatSkipped(testsField, skip, prior?.Outcome, selection.NotRun, detail));
            return null;
        }

        var request = parallelPlan?.Request ?? selection.Request;
        launchProbe?.Invoke(request, receiptId);
        return PreTesterAttemptObservation.Reconcile(goal, policy, request, candidateSha, context, reconcile);
    }

    private string? ReadAdmittedRequest(Goal goal, string candidateSha, ConductorFocusedEvidenceRequestContext context, string receiptId)
    {
        // Duration history can change while a holder runs. Its persisted request owns the packing for this receipt.
        var candidate = ConductorParallelAcceptanceCandidate.Create(goal, slotIndex: 0, fileScopes: [], branchHeadSha: candidateSha);
        var attempt = coordinator.ReadLatestFocusedEvidenceAttempt(candidate, context.BatchId);
        return attempt is not null && attempt.FocusedEvidenceReceiptId == receiptId &&
            attempt.FocusedExecutionBasisIdentity == context.ExecutionBasisIdentity
            ? attempt.FocusedEvidenceRequest : null;
    }

    private (PreTesterDeferredEvidenceExit? Exit, string? Detail, FocusedEvidenceOverflowPacker.ParallelPlan? Plan) Evaluate(
        Goal goal, string worktreePath, AcceptanceGateEngineSettings settings,
        PreTesterSelectionMemo.Entry selection,
        Func<string, AcceptanceGateEngineSettings, PreTesterSerialEvidenceCostGuard.Inputs>? readCost)
    {
        var inputs = readCost?.Invoke(worktreePath, settings) ??
            PreTesterSerialEvidenceCostGuard.Read(worktreePath, settings, () =>
                ReadSelectionDeadline(goal, worktreePath, settings, selection));
        var cost = PreTesterSerialEvidenceCostGuard.Evaluate(selection.Distinct, inputs, selection.Request, settings, worktreePath);
        if (!cost.Run)
            return (PreTesterDeferredEvidenceExit.PredictedOverBound, FormattableString.Invariant(
                $"{cost.Reason}; route=tester-focused-tests full-gate-backstop predicted_seconds={cost.PredictedSeconds:G} bound_seconds={cost.BoundSeconds:G} {PreTesterDeferredEvidenceExitNote.FormatLanePrediction(cost)}"), null);
        if (cost.ParallelPlan is not null)
            recordNote(PreTesterDeferredEvidenceExitNote.FormatParallelLanes(cost));
        else if (cost.Reason is { } reason)
            recordNote(PreTesterDeferredEvidenceExitNote.FormatCostUnavailable(reason));
        return (null, null, cost.ParallelPlan);
    }

    internal static FocusedEvidenceDeadlineCaptureStep.Values ReadSelectionDeadline(
        Goal goal, string worktreePath, AcceptanceGateEngineSettings settings, PreTesterSelectionMemo.Entry selection)
    {
        var declared = FocusedEvidenceDeadlineCaptureStep.ComputeDeclaredOnly(new(
            new(goal.Id, "", goal.AuthoritativeBrief.Version, selection.Request, "pre-tester-deferred",
                null, null, null, worktreePath, null, null),
            settings));

        IReadOnlyList<GoalAcceptanceVerifier.AcceptanceManifestCheck>? planned = null;
        double? selectedTimeoutSeconds = null;
        int? targetCount = null;
        foreach (var testProject in selection.Distinct.Select(item => item.TestProject).Distinct(StringComparer.Ordinal))
        {
            if (!FocusedEvidenceProjectResolver.TryResolve(testProject, settings, out var project))
                return declared;

            int? timeoutMinutes;
            if (VstestFocusedEvidenceCheckShape.TryResolve(project, settings, out var check))
                timeoutMinutes = check.TimeoutMinutes;
            else if (settings.HasMtpInvocation(project))
            {
                // The planner's timeout applies to the whole request's positive operands.
                targetCount ??= selection.Distinct.Sum(item => CountPositiveTargets(item.TestClass));
                timeoutMinutes = FocusedEvidenceManifestChecks.DefaultTimeoutMinutes(targetCount.Value);
                // A batched check cannot be attributed to just one of several selections for this project.
                if (AcceptancePolicyShardPlanner.ProjectMatches(project, AcceptancePolicyShardPlanner.InfrastructureTestsProject) &&
                    selection.Distinct.Count(item => FocusedEvidenceProjectResolver.TryResolve(item.TestProject, settings, out var path) &&
                        AcceptancePolicyShardPlanner.ProjectMatches(path, project)) == 1)
                {
                    planned ??= ResolveSelectionChecks(selection.Request, settings, worktreePath);
                    var matches = planned.Where(item => item.Project is { } path &&
                        AcceptancePolicyShardPlanner.ProjectMatches(path, project)).Take(2).ToArray();
                    if (matches is [{ TimeoutMinutes: int minutes }] &&
                        settings.ResolveCheckTimeout(minutes) > settings.ResolveCheckTimeout(timeoutMinutes))
                        timeoutMinutes = minutes;
                }
            }
            else
                return declared;

            var timeoutSeconds = settings.ResolveCheckTimeout(timeoutMinutes).TotalSeconds;
            selectedTimeoutSeconds = Math.Max(selectedTimeoutSeconds ?? 0, timeoutSeconds);
        }

        return declared with { CheckTimeoutSeconds = selectedTimeoutSeconds ?? declared.CheckTimeoutSeconds };
    }

    private static IReadOnlyList<GoalAcceptanceVerifier.AcceptanceManifestCheck> ResolveSelectionChecks(
        string request, AcceptanceGateEngineSettings settings, string worktreePath)
    {
        try
        {
            return GoalAcceptanceVerifier.TryBuildFocusedEvidenceChecks(request, settings, worktreePath,
                out var checks, out _, out _) ? checks : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
            or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            // A failed plan leaves the selection's fixed timeout in effect.
            return [];
        }
    }

    private static int CountPositiveTargets(string filter) => filter.Split('&', '|').Count(operand =>
        FindingEvidenceFilterSyntax.TryGetExpandableClass(operand.Trim().Trim('(', ')').Trim(), out _, out _));
}
