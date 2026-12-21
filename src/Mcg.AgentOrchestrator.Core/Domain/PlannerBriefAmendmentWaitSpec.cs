namespace Mcg.AgentOrchestrator.Core;

public enum PlannerBriefAmendmentWaitState
{
    Open,
    Accepted,
    Declined,
    RevisionRequested,
    Superseded,
    Expired
}

public enum PlannerBriefAmendmentAnswerForm
{
    Bare,
    Accept,
    Decline
}

public abstract record PlannerBriefAmendmentWaitInput
{
    private PlannerBriefAmendmentWaitInput() { }

    public sealed record Answer(PlannerBriefAmendmentAnswerForm Form) : PlannerBriefAmendmentWaitInput;
    public sealed record ReplaceDisposition(PlannerBriefAmendmentAnswerForm Form) : PlannerBriefAmendmentWaitInput;
    public sealed record RevisionHoldRecorded : PlannerBriefAmendmentWaitInput;
    public sealed record BriefRevised : PlannerBriefAmendmentWaitInput;
    public sealed record Superseded : PlannerBriefAmendmentWaitInput;
    public sealed record CheckDeadline(DateTimeOffset Since, DateTimeOffset Now) : PlannerBriefAmendmentWaitInput;
}

public sealed record PlannerBriefAmendmentWaitTransition(
    PlannerBriefAmendmentWaitState Next, string? RejectionReason = null, string? Escalation = null);

public static class PlannerBriefAmendmentWaitSpec
{
    public const string AmendmentFlag = "--amendment";
    private const string AcceptToken = "accept";
    private const string DeclineToken = "decline";
    public const string AcceptForm = AmendmentFlag + " " + AcceptToken;
    public const string DeclineForm = AmendmentFlag + " " + DeclineToken;
    public const string OpenEscalation = "PlannerBriefAmendmentOpenStalled";
    public const string RevisionRequestedEscalation = "PlannerBriefAmendmentRevisionPendingStalled";

    public static TimeSpan OpenBound { get; } = TimeSpan.FromMinutes(60);
    public static TimeSpan RevisionRequestedBound => OpenBound;

    public static PlannerBriefAmendmentWaitTransition Transition(
        PlannerBriefAmendmentWaitState state, PlannerBriefAmendmentWaitInput input)
    {
        if (state is not (PlannerBriefAmendmentWaitState.Open or PlannerBriefAmendmentWaitState.RevisionRequested))
            return new(state, $"Planner brief amendment wait is already closed ({state}).");

        return input switch
        {
            PlannerBriefAmendmentWaitInput.Answer { Form: PlannerBriefAmendmentAnswerForm.Bare } =>
                new(state, $"A Planner brief amendment answer must carry {AcceptForm} or {DeclineForm}."),
            PlannerBriefAmendmentWaitInput.Answer { Form: PlannerBriefAmendmentAnswerForm.Accept }
                when state == PlannerBriefAmendmentWaitState.Open =>
                new(PlannerBriefAmendmentWaitState.Accepted),
            PlannerBriefAmendmentWaitInput.Answer { Form: PlannerBriefAmendmentAnswerForm.Decline }
                when state == PlannerBriefAmendmentWaitState.Open =>
                new(PlannerBriefAmendmentWaitState.Declined),
            PlannerBriefAmendmentWaitInput.ReplaceDisposition { Form: PlannerBriefAmendmentAnswerForm.Accept }
                when state == PlannerBriefAmendmentWaitState.RevisionRequested =>
                new(PlannerBriefAmendmentWaitState.Accepted),
            PlannerBriefAmendmentWaitInput.ReplaceDisposition { Form: PlannerBriefAmendmentAnswerForm.Decline }
                when state == PlannerBriefAmendmentWaitState.RevisionRequested =>
                new(PlannerBriefAmendmentWaitState.Declined),
            PlannerBriefAmendmentWaitInput.RevisionHoldRecorded when state == PlannerBriefAmendmentWaitState.Open =>
                new(PlannerBriefAmendmentWaitState.RevisionRequested),
            PlannerBriefAmendmentWaitInput.BriefRevised when state == PlannerBriefAmendmentWaitState.RevisionRequested =>
                new(PlannerBriefAmendmentWaitState.Accepted),
            PlannerBriefAmendmentWaitInput.Superseded => new(PlannerBriefAmendmentWaitState.Superseded),
            PlannerBriefAmendmentWaitInput.CheckDeadline deadline
                when state == PlannerBriefAmendmentWaitState.Open && deadline.Now - deadline.Since >= OpenBound =>
                new(PlannerBriefAmendmentWaitState.Expired, Escalation: OpenEscalation),
            PlannerBriefAmendmentWaitInput.CheckDeadline deadline
                when state == PlannerBriefAmendmentWaitState.RevisionRequested &&
                     deadline.Now - deadline.Since >= RevisionRequestedBound =>
                new(PlannerBriefAmendmentWaitState.Expired, Escalation: RevisionRequestedEscalation),
            PlannerBriefAmendmentWaitInput.CheckDeadline => new(state),
            _ => new(state, $"Input {input.GetType().Name} is invalid for a Planner brief amendment wait in {state}.")
        };
    }

    public static bool IsAmendmentWait(HumanInputRequest? request) =>
        request is { Kind: HumanWaitKind.PlannerBriefAmendment, Amendment: not null };

    public static PlannerBriefAmendmentWaitState Project(
        HumanInputRequest request, PlannerBriefAmendmentRevisionPendingHold? hold)
    {
        if (request.SupersededByRequestId is not null || request.WasDismissed || request.IsSyntheticParkedHumanWaitCompletion)
            return PlannerBriefAmendmentWaitState.Superseded;
        if (!request.IsCompleted)
            return PlannerBriefAmendmentWaitState.Open;
        const PlannerBriefAmendmentWaitState open = PlannerBriefAmendmentWaitState.Open;
        var form = AnswerForm(request.AuthoritativeAnswer?.AmendmentDisposition);
        if (hold?.RequestId == request.Id && form != PlannerBriefAmendmentAnswerForm.Decline)
            return Transition(open, new PlannerBriefAmendmentWaitInput.RevisionHoldRecorded()).Next;

        // A legacy bare answer could complete the request without deciding the amendment.
        return form is PlannerBriefAmendmentAnswerForm.Accept or PlannerBriefAmendmentAnswerForm.Decline
            ? Transition(open, new PlannerBriefAmendmentWaitInput.Answer(form.Value)).Next
            : open;
    }

    internal static string? AdmissionRejection(
        HumanInputRequest? request, Goal goal, PlannerBriefAmendmentRevisionPendingHold? hold,
        PlannerBriefAmendmentDisposition? disposition, bool hasScopeGrant)
    {
        if (!IsAmendmentWait(request))
            return disposition is null ? null : $"{AmendmentFlag} requires a request carrying a Planner brief amendment payload.";

        var form = AnswerForm(disposition);
        if (form is not { } answer)
            return InvalidFlagReason;

        var state = Project(request!, hold);
        // An accepted scope-only amendment can still have separately validated grants to apply.
        if (state == PlannerBriefAmendmentWaitState.Accepted && answer == PlannerBriefAmendmentAnswerForm.Accept &&
            hasScopeGrant && request!.AuthoritativeAnswer?.AmendmentDisposition == disposition &&
            PlannerBriefAmendmentAnswer.HasRemainingScopeGrants(goal, request))
            return null;

        if (state == PlannerBriefAmendmentWaitState.RevisionRequested && disposition is not null)
        {
            if (request!.AuthoritativeAnswer?.AmendmentDisposition == disposition)
                return $"The Planner brief amendment wait already carries {FormatAnswerForm(answer)}.";
            return Transition(state, new PlannerBriefAmendmentWaitInput.ReplaceDisposition(answer)).RejectionReason;
        }
        return Transition(state, new PlannerBriefAmendmentWaitInput.Answer(answer)).RejectionReason;
    }

    private static string FormatAnswerForm(PlannerBriefAmendmentAnswerForm form) =>
        form == PlannerBriefAmendmentAnswerForm.Accept ? AcceptForm : DeclineForm;

    private static PlannerBriefAmendmentAnswerForm? AnswerForm(PlannerBriefAmendmentDisposition? disposition) => disposition switch
    {
        null => PlannerBriefAmendmentAnswerForm.Bare,
        PlannerBriefAmendmentDisposition.Accept => PlannerBriefAmendmentAnswerForm.Accept,
        PlannerBriefAmendmentDisposition.Decline => PlannerBriefAmendmentAnswerForm.Decline,
        _ => null
    };

    internal static bool IsSupportedDisposition(PlannerBriefAmendmentDisposition? disposition) =>
        disposition is not null && AnswerForm(disposition) is not null;

    private const string InvalidFlagReason = AmendmentFlag + " accepts only " + AcceptToken + " or " + DeclineToken + ".";

    internal static PlannerBriefAmendmentDisposition? ParseFlag(string? value) => value switch
    {
        null => null,
        _ when value.Equals(AcceptToken, StringComparison.OrdinalIgnoreCase) => PlannerBriefAmendmentDisposition.Accept,
        _ when value.Equals(DeclineToken, StringComparison.OrdinalIgnoreCase) => PlannerBriefAmendmentDisposition.Decline,
        _ => throw new ArgumentException(InvalidFlagReason)
    };

    public static string ResumeCommand(GoalId goalId, HumanInputRequestId requestId)
    {
        var answer = $"attention answer {ShortId(goalId.Value)} {ShortId(requestId.Value)} --text-file <path>";
        return $"{answer} {AcceptForm} | {answer} {DeclineForm}";
    }

    internal static string RevisionRequestedCommands(GoalId goalId, HumanInputRequestId requestId) =>
        $"{ResumeCommand(goalId, requestId)} | revise {ShortId(goalId.Value)} --brief-file <path> --reason <reason>";

    public static string DisplayResumeCommand(HumanInputRequest request) =>
        IsAmendmentWait(request) && (string.IsNullOrWhiteSpace(request.ResumeCommand) ||
            request.ResumeCommand.Contains("<answer>", StringComparison.Ordinal))
            ? ResumeCommand(request.GoalId, request.Id)
            : request.ResumeCommand;

    private static string ShortId(string value) => value[..Math.Min(8, value.Length)];
}
