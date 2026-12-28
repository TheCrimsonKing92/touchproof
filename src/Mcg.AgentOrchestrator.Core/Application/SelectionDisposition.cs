namespace Mcg.AgentOrchestrator.Core;

public enum SelectionDisposition
{
    ExecutedPass,
    ExecutedFailure,
    CompilerDiagnostic,
    ProvenStaticSkip,
    GateOnlyExecution,
    ZeroMatch,
    AmbiguousOrMissingResults,
    InfrastructureFailure
}
