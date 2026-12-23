using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PreTesterSerialEvidenceCostGuard
{
    internal sealed record Inputs(IReadOnlyDictionary<string, double> Medians, double DefaultSeconds,
        FocusedEvidenceDeadlineCaptureStep.Values? Deadline, string? Failure = null);

    internal sealed record Decision(bool Run, double PredictedSeconds, double BoundSeconds, string? Reason = null,
        FocusedEvidenceOverflowPacker.ParallelPlan? ParallelPlan = null, string? LanePredictionUnavailable = null);

    internal static Decision Evaluate(IReadOnlyList<FindingEvidenceSelection> selections, Inputs inputs,
        string request, AcceptanceGateEngineSettings settings, string worktreePath)
    {
        if (inputs.Failure is { } failure) return new(true, 0, 0, failure);
        if (inputs.Deadline is not { } deadline) return new(true, 0, 0, "deadline inputs unavailable");
        var predict = ReverseDependencyEvidenceCostInputs.CreateSerialDurationEstimator(inputs.Medians, inputs.DefaultSeconds);
        if (predict is null) return new(true, 0, 0, "invalid duration input");

        var predicted = predict(selections.Select(selection => selection.TestClass));
        var bound = FocusedEvidenceAttemptDeadline.OneArmBound(deadline).TotalSeconds;
        if (predicted <= bound)
            return new(true, predicted, bound);

        const string overBound = "Predicted serial focused evidence exceeds the one-arm overdue bound";
        if (inputs.Medians.Count == 0)
            return new(false, predicted, bound, overBound, LanePredictionUnavailable: "history-empty");

        var plan = FocusedEvidenceOverflowPacker.PackParallel(request, settings, worktreePath,
            new AcceptanceClassDurationHistoryAdapter(inputs.Medians), out var unavailable);
        if (plan is null)
            return new(false, predicted, bound, overBound, LanePredictionUnavailable: unavailable);
        var run = plan.SlowestSeconds <= bound;
        return new(run, predicted, bound, run ? null : overBound, plan);
    }

    internal static Inputs Read(string worktree, AcceptanceGateEngineSettings settings,
        Func<FocusedEvidenceDeadlineCaptureStep.Values> readDeadline)
    {
        var durationSettings = settings.BalancedLanePool ?? new AcceptanceBalancedLanePoolSettings();
        var defaultSeconds = durationSettings.DefaultClassSecondsWhenNoHistory;
        try
        {
            var medians = AcceptanceClassDurationHistoryStore.ReadMedians(worktree, durationSettings.HistoryWindow, out var failure);
            return new(medians, defaultSeconds, failure is null ? readDeadline() : null, failure);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or InvalidOperationException or InvalidDataException or NotSupportedException or System.Xml.XmlException)
        {
            return new(new Dictionary<string, double>(), defaultSeconds, null,
                $"input read failed: {error.GetType().Name}: {error.Message}");
        }
    }
}
