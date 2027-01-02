using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class FailedGateLaneSerialCostGuard
{
    internal sealed record Decision(bool Run, string Line);

    internal static Decision Read(string? executionDirectory, GoalId goalId, string integrationBranch,
        string? projectHomeDirectory, IReadOnlyList<(string Alias, string ClassName)> laneClasses)
    {
        var laneCount = 0;
        try
        {
            if (executionDirectory is null || GoalWorktrees.TryResolve(executionDirectory, goalId) is not { } worktree)
                return Evaluate(ReverseDependencyEvidenceCostInputs.Unavailable("goal worktree unavailable"), laneCount);

            var pool = ConductorTickStepLedger.MeasureWalkSubstep("failed-gate-lane-cost-engine-settings",
                () => AcceptanceGateEngineSettings.Load(worktree, projectHomeDirectory).BalancedLanePool);
            laneCount = pool?.LaneCount ?? 0;
            var durationSettings = pool ?? new AcceptanceBalancedLanePoolSettings();
            IReadOnlyDictionary<string, double> medians;
            string? failure;
            using (ConductorTickStepLedger.OpenWalkSubstep("failed-gate-lane-cost-duration-history"))
                medians = AcceptanceClassDurationHistoryStore.ReadMedians(worktree, durationSettings.HistoryWindow, out failure);
            if (failure is not null)
                return Evaluate(ReverseDependencyEvidenceCostInputs.Unavailable(failure), laneCount);

            IReadOnlyList<string> gateClasses = [];
            if (pool is not null)
            {
                var changedFiles = ConductorTickStepLedger.MeasureWalkSubstep("failed-gate-lane-cost-changed-files",
                    () => GoalAcceptanceEvidenceBundleBuilder.GetChangedFiles(worktree, integrationBranch));
                gateClasses = ConductorTickStepLedger.MeasureWalkSubstep("failed-gate-lane-cost-gate-classes",
                    () => ReverseDependencyEvidenceGateClasses.Read(worktree, changedFiles, projectHomeDirectory));
            }
            var inputs = ReverseDependencyEvidenceCostInputs.Compute(laneClasses.Select(item => item.ClassName).ToArray(),
                gateClasses, medians, durationSettings.DefaultClassSecondsWhenNoHistory, [], DateTimeOffset.UnixEpoch);
            return Evaluate(inputs, laneCount);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or InvalidOperationException or InvalidDataException or NotSupportedException or System.Xml.XmlException)
        {
            return Evaluate(ReverseDependencyEvidenceCostInputs.Unavailable(
                $"input read failed: {error.GetType().Name}: {error.Message}"), laneCount);
        }
    }

    internal static Decision Evaluate(ReverseDependencyEvidenceCostInputs inputs, int laneCount)
    {
        var serialSeconds = inputs.SelectionSeconds;
        var parallelSeconds = laneCount > 0 && IsEstimate(inputs.FullGateSeconds)
            ? inputs.FullGateSeconds / laneCount
            : double.NaN;
        if (inputs.UnavailableReason is null && IsEstimate(serialSeconds) && IsEstimate(parallelSeconds) &&
            serialSeconds <= parallelSeconds)
            return new(true, string.Empty);

        var detail = inputs.UnavailableReason is { } reason
            ? $" input_unavailable={reason.Replace('\r', ' ').Replace('\n', ' ')}" : string.Empty;
        return new(false, "failed-gate lane breadth deferred to the acceptance gate: " +
            $"serial_seconds={FormatEstimate(serialSeconds)} parallel_full_gate_seconds={FormatEstimate(parallelSeconds)}{detail}");
    }

    private static bool IsEstimate(double seconds) => double.IsFinite(seconds) && seconds >= 0;

    private static string FormatEstimate(double seconds) =>
        IsEstimate(seconds) ? seconds.ToString("G", CultureInfo.InvariantCulture) : "unavailable";
}
