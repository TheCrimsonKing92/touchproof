using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record AcceptanceSelectedExecutionInput(ReverseDependencyTestSelection Selection,
    IReadOnlyList<AcceptanceTestClassDescriptor> Classes, IReadOnlyList<string> GuardClasses,
    IReadOnlyList<string>? ObligationSelectors = null,
    Func<string, IReadOnlyList<AcceptanceTestClassDescriptor>>? ProjectClasses = null,
    IReadOnlyList<AssemblyScanningGuardTestClasses.SelectionReason>? AssemblyScanReasons = null,
    IReadOnlyList<ImpactReplayChangedSupportFileSummary>? SupportSelections = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? SupportProjectClasses = null,
    UnprovenCoverageWideningEvidence? UnprovenCoverageWidening = null);
