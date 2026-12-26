namespace Mcg.AgentOrchestrator.Core;

public enum PlannerEvidenceWaitState { Open, Answered, Superseded, Retired }

public sealed record PlannerEvidenceWaitKey(string GoalId, int CriterionVersion, string DeclaredEvidenceRole);

public abstract record PlannerEvidenceWaitInput
{
    private PlannerEvidenceWaitInput() { }

    public sealed record Answer : PlannerEvidenceWaitInput;
    public sealed record BriefSuperseded : PlannerEvidenceWaitInput;
    public sealed record GoalTerminal(GoalStatus Outcome, string? Availability, bool HasPlannerIdentity) : PlannerEvidenceWaitInput;
    public sealed record RoleMismatchObserved(bool AlreadyRouted) : PlannerEvidenceWaitInput;
    public sealed record CheckDeadline(DateTimeOffset Since, DateTimeOffset Now) : PlannerEvidenceWaitInput;
}

public sealed record PlannerEvidenceWaitTransition(
    PlannerEvidenceWaitState Next, string? RejectionReason = null, RetryCause? PlannerRouteCause = null,
    bool OperatorDecision = false, string? Escalation = null);

// The caller supplies route history for the same goal, criterion version and declared evidence role.
public static class PlannerEvidenceWaitSpec
{
    public static readonly TimeSpan OpenBound = TimeSpan.FromMinutes(60);

    public static bool HoldsEarlierWork(HumanWaitKind kind) => HumanWaitPolicyDefaults.BlocksActiveWork(kind);

    public static PlannerEvidenceWaitTransition Transition(PlannerEvidenceWaitState state, PlannerEvidenceWaitInput input)
    {
        if (!Enum.IsDefined(state))
            throw new ArgumentOutOfRangeException(nameof(state));
        if (state != PlannerEvidenceWaitState.Open)
            return new(state, "Planner evidence wait is closed.");

        return input switch
        {
            PlannerEvidenceWaitInput.Answer => new(PlannerEvidenceWaitState.Answered),
            PlannerEvidenceWaitInput.BriefSuperseded => new(PlannerEvidenceWaitState.Superseded),
            PlannerEvidenceWaitInput.GoalTerminal terminal when !AgentOrchestratorKernel.IsReopenProtectedGoalStatus(terminal.Outcome)
                => new(state, "Goal is still reopenable."),
            PlannerEvidenceWaitInput.GoalTerminal { HasPlannerIdentity: false }
                => new(state, "Missing Planner identity."),
            PlannerEvidenceWaitInput.GoalTerminal terminal when string.Equals(terminal.Availability,
                PostLandingOperatorCheck.Availability, StringComparison.OrdinalIgnoreCase)
                => new(state, "Post-landing operator check remains open."),
            PlannerEvidenceWaitInput.GoalTerminal => new(PlannerEvidenceWaitState.Retired),
            PlannerEvidenceWaitInput.RoleMismatchObserved { AlreadyRouted: false }
                => new(state, PlannerRouteCause: RetryCause.CriterionEvidenceOwnerMismatch),
            PlannerEvidenceWaitInput.RoleMismatchObserved => new(state, OperatorDecision: true),
            PlannerEvidenceWaitInput.CheckDeadline check when check.Now - check.Since >= OpenBound
                => new(state, OperatorDecision: true, Escalation: "PlannerEvidenceOpenStalled"),
            PlannerEvidenceWaitInput.CheckDeadline => new(state),
            _ => throw new ArgumentOutOfRangeException(nameof(input))
        };
    }
}
