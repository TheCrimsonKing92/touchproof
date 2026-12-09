namespace Mcg.AgentOrchestrator.Infrastructure;

// Immutable, read-only predictions keyed by <ProjectLabel>:<class name>. Null means unavailable.
internal interface IClassDurationHistory
{
    double? PredictSeconds(string projectQualifiedClass);

    double? PredictSeconds(string projectQualifiedClass, int minimumSamples) =>
        minimumSamples <= 1 ? PredictSeconds(projectQualifiedClass) : null;
}
