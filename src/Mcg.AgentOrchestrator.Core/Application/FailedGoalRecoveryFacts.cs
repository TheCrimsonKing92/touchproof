using System.Collections.Immutable;

namespace Mcg.AgentOrchestrator.Core;

public sealed class FailedGoalRecoveryFacts : IEquatable<FailedGoalRecoveryFacts>
{
    public FailedGoalRecoveryFacts(
        GoalId goalId,
        GoalLifecycleState state,
        int automaticAcceptanceRetryCount,
        int maxCriterionRetries,
        int maxTransientAttempts,
        string contextVersion,
        IEnumerable<FailedGoalRecoveryTaskFacts> tasks,
        string terminalEscalationReason,
        bool reviewContractObservationCompleted = false,
        FailedGoalFindingObservation? reviewContractObservation = null,
        bool verifyingFindingObservationCompleted = false,
        FailedGoalFindingObservation? verifyingFindingObservation = null,
        int transientAttemptsPerCycle = 1,
        int transientRecoveryCycles = 1,
        IEnumerable<string>? docsOnlyTesterCriteria = null)
    {
        GoalId = goalId;
        State = state;
        AutomaticAcceptanceRetryCount = automaticAcceptanceRetryCount;
        MaxCriterionRetries = maxCriterionRetries;
        MaxTransientAttempts = maxTransientAttempts;
        ContextVersion = contextVersion;
        Tasks = tasks.ToImmutableArray();
        TerminalEscalationReason = terminalEscalationReason;
        ReviewContractObservationCompleted = reviewContractObservationCompleted;
        ReviewContractObservation = reviewContractObservation;
        VerifyingFindingObservationCompleted = verifyingFindingObservationCompleted;
        VerifyingFindingObservation = verifyingFindingObservation;
        TransientAttemptsPerCycle = Math.Max(1, transientAttemptsPerCycle);
        TransientRecoveryCycles = Math.Max(1, transientRecoveryCycles);
        DocsOnlyTesterCriteria = docsOnlyTesterCriteria?.ToImmutableArray() ?? [];
    }

    public GoalId GoalId { get; }
    public GoalLifecycleState State { get; }
    public int AutomaticAcceptanceRetryCount { get; }
    public int MaxCriterionRetries { get; }
    public int MaxTransientAttempts { get; }
    public string ContextVersion { get; }
    public ImmutableArray<FailedGoalRecoveryTaskFacts> Tasks { get; }
    public string TerminalEscalationReason { get; }
    public bool ReviewContractObservationCompleted { get; }
    public FailedGoalFindingObservation? ReviewContractObservation { get; }
    public bool VerifyingFindingObservationCompleted { get; }
    public FailedGoalFindingObservation? VerifyingFindingObservation { get; }
    public int TransientAttemptsPerCycle { get; }
    public int TransientRecoveryCycles { get; }
    public ImmutableArray<string> DocsOnlyTesterCriteria { get; }

    public FailedGoalRecoveryFacts WithReviewContractObservation(FailedGoalFindingObservation? observation) =>
        new(
            GoalId,
            State,
            AutomaticAcceptanceRetryCount,
            MaxCriterionRetries,
            MaxTransientAttempts,
            ContextVersion,
            Tasks,
            TerminalEscalationReason,
            reviewContractObservationCompleted: true,
            observation,
            VerifyingFindingObservationCompleted,
            VerifyingFindingObservation,
            TransientAttemptsPerCycle,
            TransientRecoveryCycles,
            DocsOnlyTesterCriteria);

    public FailedGoalRecoveryFacts WithVerifyingFindingObservation(FailedGoalFindingObservation? observation) =>
        new(
            GoalId,
            State,
            AutomaticAcceptanceRetryCount,
            MaxCriterionRetries,
            MaxTransientAttempts,
            ContextVersion,
            Tasks,
            TerminalEscalationReason,
            ReviewContractObservationCompleted,
            ReviewContractObservation,
            verifyingFindingObservationCompleted: true,
            observation,
            TransientAttemptsPerCycle,
            TransientRecoveryCycles,
            DocsOnlyTesterCriteria);

    public bool Equals(FailedGoalRecoveryFacts? other) =>
        other is not null &&
        GoalId == other.GoalId &&
        State == other.State &&
        AutomaticAcceptanceRetryCount == other.AutomaticAcceptanceRetryCount &&
        MaxCriterionRetries == other.MaxCriterionRetries &&
        MaxTransientAttempts == other.MaxTransientAttempts &&
        string.Equals(ContextVersion, other.ContextVersion, StringComparison.Ordinal) &&
        string.Equals(TerminalEscalationReason, other.TerminalEscalationReason, StringComparison.Ordinal) &&
        ReviewContractObservationCompleted == other.ReviewContractObservationCompleted &&
        VerifyingFindingObservationCompleted == other.VerifyingFindingObservationCompleted &&
        TransientAttemptsPerCycle == other.TransientAttemptsPerCycle &&
        TransientRecoveryCycles == other.TransientRecoveryCycles &&
        Equals(ReviewContractObservation, other.ReviewContractObservation) &&
        Equals(VerifyingFindingObservation, other.VerifyingFindingObservation) &&
        Tasks.SequenceEqual(other.Tasks) &&
        DocsOnlyTesterCriteria.SequenceEqual(other.DocsOnlyTesterCriteria);

    public override bool Equals(object? obj) => Equals(obj as FailedGoalRecoveryFacts);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(GoalId);
        hash.Add(State);
        hash.Add(AutomaticAcceptanceRetryCount);
        hash.Add(MaxCriterionRetries);
        hash.Add(MaxTransientAttempts);
        hash.Add(ContextVersion, StringComparer.Ordinal);
        hash.Add(TerminalEscalationReason, StringComparer.Ordinal);
        hash.Add(ReviewContractObservationCompleted);
        hash.Add(VerifyingFindingObservationCompleted);
        hash.Add(TransientAttemptsPerCycle);
        hash.Add(TransientRecoveryCycles);
        hash.Add(ReviewContractObservation);
        hash.Add(VerifyingFindingObservation);
        foreach (var task in Tasks)
            hash.Add(task);
        foreach (var criterion in DocsOnlyTesterCriteria)
            hash.Add(criterion, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}
