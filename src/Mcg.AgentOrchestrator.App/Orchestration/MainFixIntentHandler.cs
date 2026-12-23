using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class MainFixIntentHandler(
    IReadOnlyList<ConductorParallelAcceptanceAttemptCoordinator> solo,
    ConductorGroupedGateAttemptCoordinator grouped,
    OrchestratorWorkspace workspace)
{
    internal bool Apply(AgentOrchestratorKernel kernel, OperatorIntentRecord intent, out string summary)
    {
        var payload = JsonSerializer.Deserialize<MainFixOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options);
        if (payload is null || payload.Note is null)
            throw new InvalidOperationException("main-fix-invalid-payload");
        if (string.IsNullOrWhiteSpace(payload.Commit))
            throw new InvalidOperationException("main-fix-target-missing");

        var root = workspace.ExecutionDirectory;
        var branch = workspace.IntegrationBranch;
        var target = ResolveTarget(root, payload.Commit);
        if (target is null || !target.Equals(payload.Commit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"main-fix-target-unresolvable target={payload.Commit}");

        var tip = LandingExecutor.TryResolveBranch(root, branch)
            ?? throw new InvalidOperationException($"main-fix-branch-unresolvable branch={branch}");
        if (target == tip)
            throw new InvalidOperationException($"main-fix-target-already-main target={target}");

        var effectiveTarget = target;
        if (!IsAncestor(root, tip, target))
        {
            if (IsAncestor(root, target, tip))
                throw new InvalidOperationException($"main-fix-target-behind-main main={tip} target={target}");

            effectiveTarget = MainFixReplay.Run(root, tip, target) switch
            {
                MainFixReplay.Result.Clean clean => clean.Commit,
                MainFixReplay.Result.NotSingleParent =>
                    throw new InvalidOperationException($"main-fix-not-fast-forward main={tip} target={target}"),
                MainFixReplay.Result.Conflict conflict =>
                    throw new InvalidOperationException($"main-fix-replay-conflict: {string.Join(", ", conflict.Paths)}"),
                _ => throw new InvalidOperationException("main-fix-replay-unavailable unexpected replay result")
            };
        }

        // The tick may have loaded a subset of the workspace's goals.
        var savedGoals = SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath)
            .ListStatusGoalIdsAsync().GetAwaiter().GetResult();
        var goalIds = kernel.Goals.Select(goal => goal.Id.Value).Concat(savedGoals.Select(goal => goal.Id)).ToArray();
        var soloAttempts = solo.SelectMany(coordinator => coordinator.GetUnreconciledAttempts(goalIds)
            .Select(attempt => (Coordinator: coordinator, Attempt: attempt))).ToArray();
        var blocking = soloAttempts
            .Where(live => live.Attempt.Kind != ConductorParallelAcceptanceAttemptCoordinator.PreReviewEvidenceDispatchKind &&
                live.Coordinator.ReservesCapacityForMainFix(live.Attempt, out _))
            .Select(live => live.Attempt.AttemptId)
            .Concat(grouped.ReadAll().Where(grouped.ReservesCapacity).Select(attempt => attempt.AttemptId))
            .Order(StringComparer.Ordinal).ToArray();
        if (blocking.Length > 0)
            throw new GoalCreationIntentDeferredException(
                new InvalidOperationException($"main-fix-waiting live-attempts={string.Join(',', blocking)}"));

        var focused = soloAttempts
            .Where(live => live.Attempt.Kind == ConductorParallelAcceptanceAttemptCoordinator.PreReviewEvidenceDispatchKind)
            .OrderBy(live => live.Attempt.AttemptId, StringComparer.Ordinal);
        var stopped = new List<string>();
        foreach (var (coordinator, attempt) in focused)
        {
            if (!coordinator.ReservesCapacityForMainFix(attempt, out var deadlineSettlementPending))
                continue;
            if (deadlineSettlementPending)
                throw new GoalCreationIntentDeferredException(new InvalidOperationException(
                    $"main-fix-waiting focused-evidence-deadline-settlement attempt={attempt.AttemptId}"));

            var reason = $"main-fix-waiting focused-evidence-stop attempt={attempt.AttemptId}";
            OperatorGateStopResult result;
            try
            {
                result = coordinator.CancelForOperator(attempt, intent.Id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                throw new GoalCreationIntentDeferredException(
                    new InvalidOperationException($"{reason} status={OperatorGateStopResult.Unproven}", ex));
            }

            if (result != OperatorGateStopResult.Stopped)
                throw new GoalCreationIntentDeferredException(new InvalidOperationException($"{reason} status={result}"));

            stopped.Add(attempt.AttemptId);
        }

        var advance = PullRequestTrunkFastForward.Advance(root, branch, effectiveTarget);
        if ((advance.Reconcile ?? advance.Unavailable) is { } failure)
            throw new InvalidOperationException($"main-fix-advance-failed: {failure}");
        if (advance.LocalTip == effectiveTarget)
            throw new InvalidOperationException($"main-fix-target-already-main target={effectiveTarget}");
        if (LandingExecutor.TryResolveBranch(root, branch) != effectiveTarget)
            throw new InvalidOperationException($"main-fix-superseded target={effectiveTarget}");

        var replaySummary = effectiveTarget == target ? "" : $" submitted={target} replay-commit={effectiveTarget}";
        var stoppedSummary = stopped.Count == 0 ? "" : $" stopped-focused-evidence={string.Join(',', stopped)}";
        summary = $"main={advance.LocalTip}..{effectiveTarget}{replaySummary} note-chars={payload.Note.Length}{stoppedSummary}";
        return false;
    }

    internal static string? ResolveTarget(string root, string revision)
    {
        var result = LandingExecutor.GitRunner(root,
            ["--no-lazy-fetch", "rev-parse", "--verify", "--quiet", "--end-of-options", $"{revision}^{{commit}}"]);
        var resolved = result.Output.Trim();
        return result.Succeeded && result.ProcessStarted && !result.DrainTimedOut &&
            resolved.Length > 0 && resolved.All(char.IsAsciiHexDigit) ? resolved : null;
    }

    private static bool IsAncestor(string root, string ancestor, string descendant)
    {
        var result = LandingExecutor.GitRunner(root, ["--no-lazy-fetch", "merge-base", "--is-ancestor", ancestor, descendant]);
        if (!result.ProcessStarted || result.DrainTimedOut || result.ExitCode is not (0 or 1))
            throw new InvalidOperationException($"main-fix-ancestry-unavailable ancestor={ancestor} descendant={descendant}");
        return result.ExitCode == 0;
    }
}

internal sealed partial class ConductorParallelAcceptanceAttemptCoordinator
{
    internal bool ReservesCapacityForMainFix(ConductorParallelAcceptanceAttempt attempt, out bool deadlineSettlementPending)
    {
        deadlineSettlementPending = false;
        if (attempt.Kind != PreReviewEvidenceDispatchKind || attempt.HolderContractVersion != 1 ||
            attempt.ExecutionProtocol != "out-of-process")
            return IsCapacityReservingAttempt(attempt);

        var binding = AcceptanceHolderBinding.For(attempt);
        if (MissingHolderLeaseReservation(attempt, binding) is { } missing)
            return missing;

        // Deadline cancellation can settle the holder before the attempt writer is available.
        // Finish that publication before considering generic holder settlement or an intent stop.
        if ((FocusedEvidenceAttemptDeadline.IsOverdueCancellation(attempt) ||
            HasMainFixDeadlineCancellation(attempt, binding)) && TryStopOverdueFocusedEvidence(attempt) is { } overdue)
        {
            deadlineSettlementPending = overdue.Kind == ConductorParallelAcceptanceAttemptDecisionKind.Running;
            return deadlineSettlementPending;
        }

        return ReservesHolderLease(attempt);
    }

    private bool HasMainFixDeadlineCancellation(ConductorParallelAcceptanceAttempt attempt, AcceptanceHolderBinding binding)
    {
        if (attempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Running ||
            !FocusedEvidenceAttemptDeadline.IsOverdue(attempt, _utcNow(), out _, out _))
            return false;

        try
        {
            var lease = HolderLease.Read(binding);
            return lease.Phase == "Cancelled" && lease.Receipts.LastOrDefault()?.Reason.StartsWith(
                FocusedEvidenceAttemptDeadline.OverdueDetailPrefix + ":", StringComparison.Ordinal) == true;
        }
        catch (Exception ex) when (AcceptanceHolderLeaseFault.From(ex, binding) is not null ||
            ex is IOException or UnauthorizedAccessException)
        {
            // The normal holder observation handles read faults and retains uncertain reservations.
            return false;
        }
    }
}
