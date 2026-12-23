using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PreTesterSerialEvidenceCostGuard
{
    internal sealed record Inputs(IReadOnlyDictionary<string, double> Medians, double DefaultSeconds,
        FocusedEvidenceDeadlineCaptureStep.Values? Deadline, string? Failure = null);

    internal sealed record Decision(bool Run, double PredictedSeconds, double BoundSeconds, string? Reason = null);

    internal static Decision Evaluate(IReadOnlyList<FindingEvidenceSelection> selections, Inputs inputs)
    {
        if (inputs.Failure is { } failure) return new(true, 0, 0, failure);
        if (inputs.Deadline is not { } deadline) return new(true, 0, 0, "deadline inputs unavailable");
        var predict = ReverseDependencyEvidenceCostInputs.CreateSerialDurationEstimator(inputs.Medians, inputs.DefaultSeconds);
        if (predict is null) return new(true, 0, 0, "invalid duration input");

        var predicted = predict(selections.Select(selection => selection.TestClass));
        var bound = FocusedEvidenceAttemptDeadline.OneArmBound(deadline).TotalSeconds;
        return predicted > bound
            ? new(false, predicted, bound, "Predicted serial focused evidence exceeds the one-arm overdue bound")
            : new(true, predicted, bound);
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
