using Mcg.AgentOrchestrator.Infrastructure;

internal static class SoloBaselineRepairStoreTestWrites
{
    internal static bool TryClaimCheck(this SoloBaselineRepairStore store, string key) =>
        Apply(store, new SoloRepairCheckEvent.Claim(key)).Kind == SoloRepairCheckTransitionKind.Applied;

    internal static void CompleteCheck(this SoloBaselineRepairStore store, string key, SoloRepairCheckReceipt receipt) =>
        Apply(store, new SoloRepairCheckEvent.Complete(key, receipt));

    internal static void RecordCheckExecution(this SoloBaselineRepairStore store, string key, SoloRepairCheckReceipt receipt) =>
        Apply(store, new SoloRepairCheckEvent.Stage(key, receipt));

    internal static void AcknowledgeEffect(this SoloBaselineRepairStore store, string key, string detail) =>
        Apply(store, new SoloRepairCheckEvent.AcknowledgeEffect(key, detail));

    private static SoloRepairCheckTransitionOutcome Apply(SoloBaselineRepairStore store, SoloRepairCheckEvent checkEvent)
    {
        var outcome = SoloBaselineRepairTransitions.Apply(store, checkEvent, TimeProvider.System);
        if (outcome.Kind == SoloRepairCheckTransitionKind.Rejected)
            throw new InvalidOperationException($"Test setup for {checkEvent.Key} was rejected: {outcome.Rejection}.");
        return outcome;
    }
}
