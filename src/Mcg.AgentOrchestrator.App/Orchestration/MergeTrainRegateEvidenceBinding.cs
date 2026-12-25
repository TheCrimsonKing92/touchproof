using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainRegateEvidenceBinding
{
    internal static AcceptanceRunExecutionOptions Apply(
        MergeTrainAcceptanceStore store, MergeTrainIdentity identity, AcceptanceRunExecutionOptions options)
    {
        // The member index also includes receipts hidden from replay by invalidation or recovery.
        var stored = store.ReadReceiptsForGoal(identity.Members[0].GoalId)
            .Any(receipt => receipt.Identity.Value == identity.Value);
        return stored ? options with { ForcePartitionVerdictFullRerun = true } : options;
    }
}
