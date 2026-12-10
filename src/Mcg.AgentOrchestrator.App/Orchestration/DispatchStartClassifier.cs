using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

/// <summary>Maps process results shared by subscription and recorded-dispatch starts.</summary>
internal static class DispatchStartClassifier
{
    internal static DispatchStartOutcome ClassifyRecordedStart(
        ProcessBatchExecutionResult result,
        Func<ReadyBlockedDiagnostic, string> describeProviderHold) =>
        ClassifyProcessStart(result, describeProviderHold) ??
        DispatchStartOutcome.EmptyBatch(DispatchStartRefusalReasonBuilder.Build(result));

    // A result with no process outcome needs the caller's dispatch-preparation diagnostics.
    internal static DispatchStartOutcome? ClassifyProcessStart(
        ProcessBatchExecutionResult result, Func<ReadyBlockedDiagnostic, string> describeProviderHold)
    {
        if (result.RecoveryActions?.FirstOrDefault() is { } recoveryAction)
            return DispatchStartOutcome.RecoverableSandboxPrep(recoveryAction);
        if (result.Tasks.Count > 0)
            return DispatchStartOutcome.Started(result.Tasks);
        if (result.StartFailures?.FirstOrDefault() is { } startFailure)
            return DispatchStartOutcome.SpawnFailed(startFailure.Reason);

        if (result.RequeueSkippedCount > 0)
        {
            return DispatchStartOutcome.EmptyBatch(
                $"Skipped {result.RequeueSkippedCount} automatic interrupted-dispatch requeue(s) after terminal-state preflight");
        }

        return result.StartRefusals?.FirstOrDefault(refusal => refusal.ProviderHold is not null)?.ProviderHold is { } providerHold
            ? DispatchStartOutcome.Deferred(describeProviderHold(providerHold))
            : null;
    }
}
