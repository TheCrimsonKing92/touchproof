namespace Mcg.AgentOrchestrator.Core;

// Captures the criterion and proposal the Planner requested against a specific brief version.
public sealed record PlannerBriefAmendmentPayload(int CriterionIndex, int RequestedBriefVersion, string? ProposedText = null);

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
