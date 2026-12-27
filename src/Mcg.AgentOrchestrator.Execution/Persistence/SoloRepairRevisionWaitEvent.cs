namespace Mcg.AgentOrchestrator.Infrastructure;

[Flags]
internal enum SoloRepairMissingRevisions { None = 0, Candidate = 1, Integration = 2 }

internal abstract record SoloRepairRevisionWaitEvent(string Goal, Guid Tick)
{
    internal sealed record MissingObserved(string Goal, Guid Tick, SoloRepairMissingRevisions Missing)
        : SoloRepairRevisionWaitEvent(Goal, Tick);

    internal sealed record Withdrawn(string Goal, Guid Tick, string ParentStatus, long AtUtcTicks)
        : SoloRepairRevisionWaitEvent(Goal, Tick);

    internal sealed record Resolved(string Goal, Guid Tick) : SoloRepairRevisionWaitEvent(Goal, Tick);
}

internal enum SoloRepairRevisionWaitState { Absent, AwaitingCurrentRevisions, Resolved, RevisionWaitEscalated, Withdrawn }
internal enum SoloRepairRevisionWaitRejection { None, ConflictingObservation, AlreadyEscalated, AlreadyWithdrawn }

internal readonly record struct SoloRepairRevisionWaitTransitionOutcome(
    SoloRepairCheckTransitionKind Kind, SoloRepairRevisionWaitState State, int CountedTicks,
    SoloRepairMissingRevisions Missing, SoloRepairRevisionWaitRejection Rejection = SoloRepairRevisionWaitRejection.None);
