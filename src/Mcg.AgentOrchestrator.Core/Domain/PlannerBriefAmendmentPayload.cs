namespace Mcg.AgentOrchestrator.Core;

// Captures the Planner's proposal against a specific brief version and criterion.
public sealed record PlannerBriefAmendmentPayload(
    int CriterionIndex,
    int RequestedBriefVersion,
    string? ProposedText = null,
    PlannerBriefAmendmentKind Kind = PlannerBriefAmendmentKind.CriterionReplacement);

public enum PlannerBriefAmendmentDisposition
{
    Decline,
    Accept
}

internal static class PlannerBriefAmendmentDispositions
{
    internal static bool IsSupported(PlannerBriefAmendmentDisposition? disposition) =>
        PlannerBriefAmendmentWaitSpec.IsSupportedDisposition(disposition);

    internal static PlannerBriefAmendmentDisposition? ParseFlag(string? value) =>
        PlannerBriefAmendmentWaitSpec.ParseFlag(value);
}

public sealed class PlannerBriefAmendmentAcceptRejectedException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);
