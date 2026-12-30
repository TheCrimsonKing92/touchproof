using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum CapabilityBarState { Clear, Breached, Unevaluable }

internal sealed record CapabilityBarResult
{
    private CapabilityBarResult(CapabilityBarState state, string evidence)
    {
        State = state;
        Evidence = OneLineText.Flatten(evidence);
    }

    internal CapabilityBarState State { get; }
    internal string Evidence { get; }

    internal static CapabilityBarResult Clear(string evidence) => new(CapabilityBarState.Clear, evidence);
    internal static CapabilityBarResult Breached(string evidence) => new(CapabilityBarState.Breached, evidence);
    internal static CapabilityBarResult Unevaluable(string evidence) => new(CapabilityBarState.Unevaluable, evidence);
}

internal sealed record CapabilityBar(
    string Capability, string DeliveredValue, Func<DateTimeOffset, CapabilityBarResult> Evaluate, TimeSpan? Interval = null)
{
    internal static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(10);
    internal TimeSpan EvaluationInterval => Interval ?? DefaultInterval;
}

internal static class CapabilityBars
{
    internal static IReadOnlyList<CapabilityBar> Declare(OrchestratorWorkspace workspace, Action<string> progress) =>
        [
            MainFullVerificationFreshnessBar.Create(workspace, progress),
            JudgePanelDeliveryBar.Create(workspace),
            MainFullVerificationRepeatedNonPassBar.Create(workspace)
        ];
}
