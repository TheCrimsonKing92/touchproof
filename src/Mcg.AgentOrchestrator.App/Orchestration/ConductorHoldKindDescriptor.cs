using Mcg.AgentOrchestrator.Core.Conductor;
namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record ConductorHoldKindDescriptor(
    string Kind, (string Actor, string Verb)? NextAction, string? Phrase,
    string? Release = null, string? Exit = null, TimeSpan? Budget = null, string? Owner = null)
{
    internal static readonly IReadOnlyList<ConductorHoldKindDescriptor> All =
    [
        new(RecurringUnrelatedTestDisposition.HoldKey, ("operator", "land-fix-item"), null),
        new(RecurringUnrelatedTestDisposition.RegateKey, ("conductor", "next-tick"), null),
        new("multi-repository-landing-failed", ("operator", "repair-multi-repository-landing"), null),
        new("multi-repository-tuple-landing", ("conductor", "next-tick"), null),
        new("multi-repository-acceptance-stale", ("conductor", "next-tick"), null),
        new("multi-repository-acceptance-pending", ("conductor", "next-tick"), null),
        new("multi-repository-landing-blocked", ("conductor", "next-tick"), null),
        new("criterion-evidence-hold", ("evidence-owner", "criterion-evidence-record"), "waiting for criterion evidence"),
        new("operator-prelanding-repeat-gate", ("Operator", "criterion-evidence-record"), null),
        new("acceptance-apparatus-hold", ("operator", "acceptance-retry"), "gate apparatus problem: operator retry needed"),
        new("environmental-apparatus-hold", ("operator", "acceptance-retry"), "gate apparatus problem: operator retry needed"),
        new("evidence-mutation-lease-hold", ("conductor", "next-tick"), "waiting for another evidence run"),
        new("replacement-evidence-mutation-lease", ("conductor", "next-tick"), "waiting for another evidence run"),
        new("acceptance-width-admission", ("conductor", "next-tick"), "waiting for a gate slot",
            "live acceptance occupancy falls below the configured width"),
        new("gate-start-infrastructure-deferred", ("conductor", "next-tick"), "gate start deferred"),
        new("gate-start-build-slots-busy", ("conductor", "next-tick"), "waiting for a build slot"),
        new("gate-start-build-lock-blocked", ("conductor", "next-tick"), "waiting for the build lock"),
        new("attempt-running-in-background", ("conductor", "gate-reconciliation"), "focused tests running"),
        new(ConductorLandingBlockerRecorder.DependencyWaitSlug, ("conductor", "next-tick"), "waiting on a dependency",
            "the dependency lands and the blocking edge clears",
            $"AgedOut at {DependencyWaitTransitions.AgeBudget.TotalHours:0} hours", DependencyWaitTransitions.AgeBudget),
        new("landing-held-after-pass", null, "landing held"),
        new(nameof(GateReadyCandidateExclusionReason.EvidenceTranscriptionPending),
            null, null, OperatorAnswerTranscriptionHold.Release, Owner: "conductor")
    ];

    internal static ConductorHoldKindDescriptor? Find(string kind) =>
        All.FirstOrDefault(item => item.Kind == kind[(kind.LastIndexOf('/') + 1)..]);
}
