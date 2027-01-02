using System.Globalization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorBatchLoop;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorGoalAdvanceRetry(Action<TimeSpan> delay, Func<double> jitter)
{
    private const int MaxAttempts = 3;

    internal bool TryAdvance(Func<ConductorAdvanceResult?> advance, AgentOrchestratorKernel kernel,
        GoalId goalId, int tick, string label, List<string> tickLines, ref int tickHeld,
        Action<string> finishGoalWalk, out ConductorAdvanceResult? result)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                result = advance();
                return true;
            }
            catch (Exception error) when (IsRetryableAdvanceLock(error))
            {
                if (attempt < MaxAttempts)
                {
                    delay(RetryLoopPolicy.GetWriteDelay(attempt, jitter()));
                    continue;
                }

                var detail = DescribeAdvanceLock(error);
                EmitProgress($"ADVANCE_TRANSIENT_LOCK_HELD tick={tick} goal={label} {detail}", tickLines);
                kernel.RecordGoalPolicyDecision(goalId,
                    $"Batch loop tick {tick}: ADVANCE_TRANSIENT_LOCK_HELD {detail} error={SanitizeReason(error.Message)}");
                tickHeld++;
                finishGoalWalk("advance-transient-lock");
                result = null;
                return false;
            }
        }
    }

    private static bool IsRetryableAdvanceLock(Exception error)
    {
        // A dispatch write may have failed after a worker started. Preserve specialized handling.
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is DispatchRecordWriteException or DotnetBuildSlotsBusyException
                or BuildLockBlockedException or ProviderCliTestHostLaunchException or OperationCanceledException)
                return false;
        }

        return IsTransientSqliteLock(error);
    }

    private static string DescribeAdvanceLock(Exception error)
    {
        var code = DispatchRecordWriteException.TryGetSqliteErrorCode(error, out var value)
            ? value.ToString(CultureInfo.InvariantCulture) : "unavailable";
        var source = error;
        while (source.InnerException is { } inner && IsTransientSqliteLock(inner))
            source = inner;

        var method = new System.Diagnostics.StackTrace(source, false).GetFrame(0)?.GetMethod();
        var site = method is null ? "unavailable" : SanitizeReason($"{method.DeclaringType?.FullName}.{method.Name}");
        return $"sqliteCode={code} attempts={MaxAttempts}/{MaxAttempts} callSite={site}";
    }
}
