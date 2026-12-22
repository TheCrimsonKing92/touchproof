namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PreTesterOverdueAttemptCount
{
    internal const int Threshold = 2;

    internal static int Count(IEnumerable<ConductorParallelAcceptanceAttempt> attempts) =>
        attempts.Where(FocusedEvidenceAttemptDeadline.IsOverdueCancellation)
            .DistinctBy(attempt => attempt.AttemptId, StringComparer.Ordinal)
            .Count();
}
