using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainChildOutcome
{
    internal const string PassedWithFlakes = "passed-with-flakes";
    internal const string InfrastructureFailure = "infrastructure-failure";
    internal const string Invalidated = "invalidated";
    internal const string NoReceipt = "no-receipt";

    internal static ConductorGroupedGateOutcome From(ConductorMergeTrainRunResult result)
    {
        if (result.RecordedReceipt is { } receipt)
        {
            if (MergeTrainFlakeLandingPolicy.TryRead(receipt) is { } exemption)
                return new(PassedWithFlakes, receipt.ReceiptId) { Detail = Describe(result.Detail, exemption) };

            var verdict = receipt.Outcome switch
            {
                MergeTrainGateOutcome.Passed => "passed",
                MergeTrainGateOutcome.Failed => "failed",
                MergeTrainGateOutcome.InfrastructureFailure => InfrastructureFailure,
                MergeTrainGateOutcome.Invalidated => Invalidated,
                _ => throw new ArgumentOutOfRangeException(nameof(result), receipt.Outcome, "Unknown train gate outcome.")
            };
            var infrastructure = verdict == InfrastructureFailure ? receipt : null;
            return new(verdict, receipt.ReceiptId)
            {
                Detail = result.Detail,
                InfrastructureReasonCode = infrastructure?.InfrastructureReasonCode,
                InfrastructureDetail = infrastructure?.InfrastructureDetail
            };
        }

        if (result.Detail.StartsWith($"outcome={CohortStableSlotAcquisitionRounds.DeferredVerdict} ",
            StringComparison.Ordinal))
            return CohortStableSlotAcquisitionRounds.DeferredGroupedOutcome;

        return new(NoReceipt, null) { Detail = result.Detail };
    }

    internal static string GateDetail(MergeTrainReceipt receipt) =>
        Describe($"outcome=gate-passed receipt={receipt.ReceiptId}", MergeTrainFlakeLandingPolicy.TryRead(receipt));

    internal static string Describe(string detail, MergeTrainFlakeLanding? exemption) =>
        exemption is null || detail.StartsWith(exemption.OutcomeDescription, StringComparison.Ordinal)
            ? detail
            : $"{exemption.OutcomeDescription} | {detail}";
}
