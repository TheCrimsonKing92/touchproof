using System.Collections.Frozen;

namespace Mcg.AgentOrchestrator.Core;

public enum HumanWaitOwnerSeat
{
    Conductor,
    Author,
    Steward,
    Owner
}

public sealed record HumanWaitKindDeclaration(
    HumanWaitKind Kind,
    HumanWaitOwnerSeat Seat,
    string DecisionProcedure,
    bool MayAutoDefault,
    bool MayDismiss,
    string? OwnerReservationReason = null);

/// <summary>Kind defaults only. Individual requests can carry more specific routing and bounds.</summary>
public static class HumanWaitKindRegistry
{
    private const string AuthorProcedure = "docs/operator-runbook.md#steward-and-author";
    private const string GeneralProcedure = "docs/operator-runbook.md#bias-for-action";
    private const string ProviderProcedure = "docs/operator-runbook.md#provider-connections";

    public static IReadOnlyDictionary<HumanWaitKind, HumanWaitKindDeclaration> Entries { get; } =
        new HumanWaitKindDeclaration[]
        {
            // App/Orchestration/ConductorAuthorItems.cs::IsAuthorOfferedHumanInput offers the
            // Domain/HumanWaitPolicyDefaults.cs::IsSpecClarificationClass kinds to the Author.
            new(HumanWaitKind.SpecClarification, HumanWaitOwnerSeat.Author, AuthorProcedure,
                MayAutoDefault: false, MayDismiss: true),
            // App/Orchestration/ConductorStoreEvidenceStep.cs::ServiceTick answers store references instead.
            new(HumanWaitKind.PlannerPrerequisiteEvidence, HumanWaitOwnerSeat.Author, AuthorProcedure,
                MayAutoDefault: false, MayDismiss: true),
            // App/Orchestration/ConductorAuthorHost.cs:309 handles the scope grant.
            new(HumanWaitKind.PlannerBriefAmendment, HumanWaitOwnerSeat.Author, AuthorProcedure,
                MayAutoDefault: false, MayDismiss: true),

            // Generic driver waits map to Conductor. Neither approval nor risk has a dedicated
            // handler in App/Orchestration/ConductorAuthorItems.cs::IsAuthorOfferedHumanInput.
            new(HumanWaitKind.OperatorApproval, HumanWaitOwnerSeat.Conductor, GeneralProcedure,
                MayAutoDefault: false, MayDismiss: false),
            new(HumanWaitKind.RiskReview, HumanWaitOwnerSeat.Conductor, GeneralProcedure,
                MayAutoDefault: false, MayDismiss: false),
            // App/Orchestration/ConductorConflictIntegration.Scope.cs:344 raises a generic wait.
            new(HumanWaitKind.Other, HumanWaitOwnerSeat.Conductor, GeneralProcedure,
                MayAutoDefault: false, MayDismiss: true),
            // Core/Application/AgentOrchestratorKernel.Recording.cs:1713 leaves recovery to the driver.
            new(HumanWaitKind.RecoveryChoice, HumanWaitOwnerSeat.Conductor,
                "docs/operator-runbook.md#choose-the-recovery-verb", MayAutoDefault: false, MayDismiss: true),
            // App/Cli/GateOwnedWaitLabel.cs::IsGateOwned and App/Orchestration/DeferredOperatorVerdictRecorder.cs:27
            // defer to per-request evidence ownership. Conductor coordinates the default.
            new(HumanWaitKind.ProspectiveAcceptanceEvidence, HumanWaitOwnerSeat.Conductor,
                "docs/operator-runbook.md#stuck-goal-signatures", MayAutoDefault: false, MayDismiss: false),

            // Domain/HumanWaitPolicyDefaults.cs::IsExternallyBlocked and
            // Core/Application/AgentOrchestratorKernel.InternalState.cs:262 require external action.
            new(HumanWaitKind.ExternalCredential, HumanWaitOwnerSeat.Owner, ProviderProcedure,
                MayAutoDefault: false, MayDismiss: false,
                OwnerReservationReason: "Only the owner can supply the required external credential."),
            // Core/Application/DispatchFailureClassifier.cs:455 recommends OperatorNeeded.
            new(HumanWaitKind.ProviderAuth, HumanWaitOwnerSeat.Owner, ProviderProcedure,
                MayAutoDefault: false, MayDismiss: false,
                OwnerReservationReason: "The owner must sign in to restore provider access.")
        }.ToFrozenDictionary(entry => entry.Kind);

    public static HumanWaitKindDeclaration Get(HumanWaitKind kind) =>
        Entries.TryGetValue(kind, out var entry)
            ? entry
            : throw new ArgumentOutOfRangeException(nameof(kind), kind, "No human wait declaration exists for this kind.");
}
