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
        var blocking = solo.SelectMany(coordinator => coordinator.GetCapacityReservingAttempts(goalIds))
            .Select(attempt => attempt.AttemptId)
            .Concat(grouped.ReadAll().Where(grouped.ReservesCapacity).Select(attempt => attempt.AttemptId))
            .Order(StringComparer.Ordinal).ToArray();
        if (blocking.Length > 0)
            throw new GoalCreationIntentDeferredException(
                new InvalidOperationException($"main-fix-waiting live-attempts={string.Join(',', blocking)}"));

        var advance = PullRequestTrunkFastForward.Advance(root, branch, effectiveTarget);
        if ((advance.Reconcile ?? advance.Unavailable) is { } failure)
            throw new InvalidOperationException($"main-fix-advance-failed: {failure}");
        if (advance.LocalTip == effectiveTarget)
            throw new InvalidOperationException($"main-fix-target-already-main target={effectiveTarget}");
        if (LandingExecutor.TryResolveBranch(root, branch) != effectiveTarget)
            throw new InvalidOperationException($"main-fix-superseded target={effectiveTarget}");

        var replaySummary = effectiveTarget == target ? "" : $" submitted={target} replay-commit={effectiveTarget}";
        summary = $"main={advance.LocalTip}..{effectiveTarget}{replaySummary} note-chars={payload.Note.Length}";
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
