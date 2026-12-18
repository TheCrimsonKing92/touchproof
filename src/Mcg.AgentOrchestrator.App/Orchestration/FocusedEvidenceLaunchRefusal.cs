using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Launch refusals have no attempt identity; both driver paths retry through their normal next tick.
internal static class FocusedEvidenceLaunchRefusal
{
    internal static FailedGoalFindingObservation Observe(Exception exception, string subject) =>
        FailedGoalFindingObservation.Observed(FailedGoalFindingObservationKind.FindingEvidencePending,
            Describe(exception, subject)) with
        {
            HoldOwner = exception is PreReviewEvidenceBuildSlotsBusyException
                ? ConductorHoldOwner.BuildCapacity
                : ConductorHoldOwner.WorkerCapacity
        };

    internal static string Describe(Exception exception, string subject) => exception switch
    {
        AcceptanceArtifactWriterLeaseBusyException =>
            $"Background {subject} artifact writer is busy; retry on next conduct tick. {exception.Message}",
        PreReviewEvidenceBuildSlotsBusyException =>
            $"Background {subject} is waiting for build capacity; retry on next conduct tick. {exception.Message}",
        _ => throw new ArgumentException("Unsupported focused-evidence launch refusal.", nameof(exception))
    };
}
