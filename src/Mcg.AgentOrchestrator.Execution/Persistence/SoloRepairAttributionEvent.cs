using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record SoloRepairAttributionPair(string Goal, string FindingKey, string Candidate, string Main);
internal sealed record SoloRepairAttributionRequest(string Key, string ProofIdentity, bool MovedPair);

internal abstract record SoloRepairAttributionEvent(SoloRepairAttributionPair Pair, Guid Tick)
{
    // An owning pass can supersede a different pair even if this pair already settled.
    internal sealed record CurrentPairObserved(SoloRepairAttributionEvent Evidence)
        : SoloRepairAttributionEvent(Evidence.Pair, Evidence.Tick);

    internal sealed record WaitObserved(SoloRepairAttributionPair Pair, Guid Tick, string Detail,
        SoloRepairAttributionRequest? Request = null) : SoloRepairAttributionEvent(Pair, Tick);

    internal sealed record Unresolved(SoloRepairAttributionPair Pair, Guid Tick, string Detail,
        SoloRepairAttributionRequest? Request = null, SoloAcceptanceArtifact? Proof = null) : SoloRepairAttributionEvent(Pair, Tick);

    internal sealed record UnmovedPairPassed(SoloRepairAttributionPair Pair, Guid Tick,
        SoloRepairAttributionRequest Request, SoloRepairCheckReceipt Receipt) : SoloRepairAttributionEvent(Pair, Tick);

    internal sealed record Withdrawn(SoloRepairAttributionPair Pair, Guid Tick, string ParentStatus)
        : SoloRepairAttributionEvent(Pair, Tick);

    internal sealed record Accepted(SoloRepairAttributionPair Pair, Guid Tick, SoloRepairAttributionAcceptance Reason,
        SoloRepairAttributionRequest? Request = null, SoloRepairCheckReceipt? Receipt = null) : SoloRepairAttributionEvent(Pair, Tick);
}

internal enum SoloRepairAttributionAcceptance { Classified, MovedPairPass, ExactReplacement, UnmovedPairRetirement }
internal enum SoloRepairAttributionState { Absent, AttributionWaiting, ProofUnresolved, Superseded, AttributionAccepted, AttributionEscalated, Withdrawn }
internal enum SoloRepairAttributionRejection { None, AlreadyTerminal, InvalidOutcome }

internal readonly record struct SoloRepairAttributionTransitionOutcome(
    SoloRepairCheckTransitionKind Kind, SoloRepairAttributionState State, string? Detail = null, long? FirstWaitAt = null,
    SoloRepairAttributionRejection Rejection = SoloRepairAttributionRejection.None, SoloRepairCheckReceipt? Reconciled = null);
