namespace Mcg.AgentOrchestrator.Infrastructure;

internal abstract record SoloRepairBindingEvent(string GroupKey)
{
    internal sealed record Reserve(string GroupKey, string Payload, Guid? Tick) : SoloRepairBindingEvent(GroupKey);
    internal sealed record Acknowledge(string GroupKey, string RepairGoal, Guid? Tick) : SoloRepairBindingEvent(GroupKey);
    internal sealed record RepairGoalInvalid(string GroupKey, string RepairGoal, string IntakeIdentity, SoloRepairGoalFault Fault)
        : SoloRepairBindingEvent(GroupKey);
    internal sealed record Rebind(string GroupKey, string PriorIntakeIdentity, string IntakeIdentity, string SuccessorGoal)
        : SoloRepairBindingEvent(GroupKey);
    internal sealed record Link(string GroupKey, string Dependent, long Generation = 0) : SoloRepairBindingEvent(GroupKey);
    internal sealed record Withdraw(string GroupKey, string Dependent, SoloRepairWithdrawalReason Reason, long Generation = 0)
        : SoloRepairBindingEvent(GroupKey);
    internal sealed record ReleaseEscalated(string GroupKey, string Dependent, SoloRepairEscalatedReleaseReason Reason,
        string RetirementAttempt, long Generation) : SoloRepairBindingEvent(GroupKey);
    internal sealed record DeadlineObserved(string GroupKey, Guid Tick, long ObservedAtUtcTicks,
        SoloRepairGroupState ExpectedGroupState, string? IntakeIdentity, string? Dependent, long? LinkGeneration,
        bool Validated = false)
        : SoloRepairBindingEvent(GroupKey);
}

internal enum SoloRepairGoalFault { Missing, Abandoned }
internal enum SoloRepairWithdrawalReason { ConflictingProof, SelfBinding, AbandonedRepairGoal }
internal enum SoloRepairEscalatedReleaseReason { FixedOnMain, OperatorRetired }
internal enum SoloRepairGroupState { Absent, Reserved, Bound, IntakeEscalated, Retired, RepairEscalated }
internal enum SoloRepairLinkState { Absent, Linked, Withdrawn, Escalated }
internal enum SoloRepairBindingRejection
{
    None, ConflictingBinding, AlreadyDisposed, StaleIntakeIdentity, StaleGroupState, StaleLinkGeneration, SelfLink, NotBound,
    NotEscalated
}

internal readonly record struct SoloRepairBindingTransitionOutcome(
    SoloRepairCheckTransitionKind Kind, SoloRepairGroupState Group, SoloRepairLinkState Link,
    SoloRepairBindingRejection Rejection = SoloRepairBindingRejection.None, bool Satisfied = false);
