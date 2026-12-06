using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliOperatorIntentAttributionResolver
{
    internal static CliPersistentStateRunner.OperatorIntentAttribution Resolve(
        CliPersistentStateRunner.OperatorIntentSubmissionSource submissionSource,
        string? actor,
        OperatorActorKind actorKind,
        string? driverSessionId,
        OrchestratorWorkspace? goalWorkspace,
        DateTimeOffset? submissionTime = null)
    {
        if (submissionSource != CliPersistentStateRunner.OperatorIntentSubmissionSource.Cli)
            throw new ArgumentOutOfRangeException(nameof(submissionSource), submissionSource,
                "Unsupported operator intent submission source.");

        if (driverSessionId is null && actorKind == OperatorActorKind.Agent && goalWorkspace is not null)
        {
            submissionTime ??= DateTimeOffset.UtcNow;
            driverSessionId = CliDriverSessionLabelDefault.Find(goalWorkspace, submissionTime.Value);
        }

        return new(actor ?? "operator", "cli", "local-process", actorKind, driverSessionId, submissionTime);
    }
}
