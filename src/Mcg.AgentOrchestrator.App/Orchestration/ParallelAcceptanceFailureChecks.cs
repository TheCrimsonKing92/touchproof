using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ParallelAcceptanceFailureChecks
{
    internal static AcceptanceVerificationSummary NormalizeNamedFailedChecksForRetry(AcceptanceVerificationSummary acceptance)
    {
        if (acceptance.Passed ||
            acceptance.RequiredUnmetCriteria.Count > 0 ||
            acceptance.FailedChecks is not { Count: > 0 } failedChecks)
        {
            return acceptance;
        }

        var output = string.Join(Environment.NewLine, failedChecks);
        var summary = $"Named failing acceptance checks: {string.Join(", ", failedChecks)}";
        var attributions = acceptance.CheckAttributions;
        var allEnvironmentalApparatus = attributions is { Count: > 0 } &&
            failedChecks.All(name => attributions.Any(attribution =>
                attribution.CheckName.Equals(name, StringComparison.Ordinal) &&
                attribution.Cause == AcceptanceFailureCause.EnvironmentalApparatus));
        var allInherited = allEnvironmentalApparatus && failedChecks.All(name => attributions!.Any(attribution =>
            attribution.CheckName.Equals(name, StringComparison.Ordinal) &&
            attribution.Origin == AcceptanceFailureOrigin.Inherited));
        var check = new AcceptanceCheckResult(
            "acceptance failed checks",
            false,
            1,
            string.IsNullOrWhiteSpace(acceptance.FailureDetail) ? output : acceptance.FailureDetail,
            ResultSummary: summary,
            FailureClassification: allEnvironmentalApparatus
                ? allInherited
                    ? AcceptanceFailureClassifications.InheritedBaselineApparatus
                    : AcceptanceFailureClassifications.GateEnvironmentInterference
                : null);
        return acceptance with { UnmetCriteria = [check] };
    }
}
