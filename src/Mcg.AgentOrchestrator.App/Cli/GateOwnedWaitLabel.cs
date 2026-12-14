using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class GateOwnedWaitLabel
{
    internal static bool IsGateOwned(HumanInputRequest wait) =>
        !wait.IsCompleted
        && wait.Kind == HumanWaitKind.ProspectiveAcceptanceEvidence
        && GateTestObligation.IsAcceptanceGateOwner(wait.EvidenceOwner);

    internal static bool IsAnswerRequired(HumanInputRequest wait) =>
        !IsGateOwned(wait) && wait.IsAnswerRequired;
}
