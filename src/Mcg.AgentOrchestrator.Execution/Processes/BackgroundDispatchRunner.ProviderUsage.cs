using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed partial class BackgroundDispatchRunner
{
    internal ClaudeTranscriptUsageReader ClaudeTranscriptUsage { get; init; } = ClaudeTranscriptUsageReader.CreateDefault();

    internal ClaudeTranscriptUsageResult ResolveDispatchProviderUsage(TaskDispatchRecord? dispatch, string standardOutputPath)
    {
        var codex = NormalizeStructuredCodexOutput(dispatch, standardOutputPath);
        if (codex is not null)
            return new(codex.Usage, codex.UsageUnavailableReason);

        if (dispatch?.WorkerProviderKind == ProviderKind.AnthropicClaudeCli)
        {
            return ClaudeTranscriptUsage.ReadDispatch(dispatch);
        }

        return new(null, "unsupported");
    }

    internal static (TaskDispatchRecord? Attempt, bool StreamBound) ResolveDeveloperUsageAttempt(
        TaskSpec task, TaskProcessRecord process)
    {
        // Legacy records can bind the current process through the task: recording a new
        // dispatch clears LastProcess before the new worker's process is recorded.
        var currentAttempt = task.LastProcess is { } current && SameUsageProcess(current, process)
            ? task.LastDispatch
            : null;
        var attemptAt = currentAttempt?.DispatchedAt;
        const string outputSuffix = ".out.log";
        if (process.StandardOutputPath.EndsWith(outputSuffix, StringComparison.Ordinal))
        {
            try
            {
                var launch = DispatchProcessHost.ReadParameters(
                    process.StandardOutputPath[..^outputSuffix.Length] + ".dispatch.json");
                if (launch.WorkerTaskId is not null || launch.DispatchAttemptAt is not null)
                {
                    if (launch.WorkerTaskId != task.Id.Value || launch.DispatchAttemptAt is not { } launchedAt ||
                        !string.Equals(launch.StdoutPath, process.StandardOutputPath, StringComparison.Ordinal) ||
                        (attemptAt is { } currentAt && currentAt != launchedAt))
                        return (currentAttempt, false);

                    attemptAt = launchedAt;
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                return (currentAttempt, false);
            }
        }

        if (attemptAt is null)
            return (null, false);

        var matches = task.DispatchHistory.Where(dispatch => dispatch.DispatchedAt == attemptAt).Take(2).ToArray();
        if (matches.Length != 1)
            return (null, false);

        var attempt = matches[0];
        var streamBound = task.CompletionBuildEvidence is not { } build ||
            build.DispatchAt != attempt.DispatchedAt || SameUsageProcess(build.WorkerProcess, process);
        return (attempt, streamBound);
    }

    private static bool SameUsageProcess(TaskProcessRecord left, TaskProcessRecord right) =>
        left.ProcessId == right.ProcessId && left.StartedAt == right.StartedAt &&
        string.Equals(left.StandardOutputPath, right.StandardOutputPath, StringComparison.Ordinal);

    private static bool ShouldRecordPendingUsage(TaskSpec task, DispatchRefreshOutcome outcome) =>
        outcome.PendingBuildEvidence is { } pendingBuild &&
        outcome.ProviderUsage is not null &&
        task.RequiredRole == AgentRole.Developer &&
        task.LastDispatch is { WorkerProviderKind: ProviderKind.OpenAICodexCli or ProviderKind.OpenAICodexLuna } pendingDispatch &&
        pendingDispatch.DispatchedAt == pendingBuild.DispatchAt &&
        pendingDispatch.DispatchedAt == (outcome.DispatchAttemptAt ?? outcome.ReceiptlessUsageAttemptAt) &&
        SameUsageProcess(pendingBuild.WorkerProcess, outcome.ProcessRecord);

    private static void RecordReceiptlessUsage(
        AgentOrchestratorKernel kernel, GoalId goalId, TaskSpec task, DispatchRefreshOutcome outcome, bool recordsPendingUsage)
    {
        if ((outcome.Verification is null && !recordsPendingUsage) || outcome.ReceiptlessUsageAttemptAt is not { } attemptAt)
            return;

        var matches = task.DispatchHistory.Where(candidate => candidate.DispatchedAt == attemptAt).Take(2).ToArray();
        // Telemetry must not prevent reconciliation when its attempt is missing or ambiguous.
        if (matches.Length != 1 || matches[0].ContextPackageReceipt is not null)
            return;

        var attempt = matches[0];
        var previousUsage = attempt.ProviderUsage;
        var usage = DispatchProviderUsage.From(outcome.ProviderUsage, outcome.ProviderUsageUnavailableReason);
        // The finishing pass can lose access to the stream after the pending pass measured it.
        if (outcome.ProviderUsage is null && outcome.ProviderUsageUnavailableReason != "unresolved-attempt" &&
            previousUsage is not null && task.RequiredRole == AgentRole.Developer &&
            attempt.WorkerProviderKind is ProviderKind.OpenAICodexCli or ProviderKind.OpenAICodexLuna &&
            attempt.Command.Contains("--json", StringComparison.OrdinalIgnoreCase) &&
            task.CompletionBuildEvidence is { } build && build.DispatchAt == attemptAt &&
            SameUsageProcess(build.WorkerProcess, outcome.ProcessRecord))
        {
            usage = previousUsage;
        }

        kernel.RecordDispatchProviderUsage(goalId, task.Id, attemptAt,
            usage with { WtCalls = outcome.WtCalls ?? previousUsage?.WtCalls });
    }

    private static void RecordContextReceiptUsage(
        AgentOrchestratorKernel kernel, GoalId goalId, TaskSpec task, DispatchRefreshOutcome outcome, DateTimeOffset attemptAt)
    {
        var matches = task.DispatchHistory.Where(candidate => candidate.DispatchedAt == attemptAt).Take(2).ToArray();
        // Missing telemetry targets must not fail process verification or reconciliation.
        if (matches.Length != 1 || matches[0].ContextPackageReceipt is not { } receipt)
            return;

        var measuredReceipt = (receipt with { WtCalls = outcome.WtCalls ?? receipt.WtCalls })
            .WithProviderUsage(outcome.ProviderUsage, outcome.ProviderUsageUnavailableReason);
        if (outcome.Verification is { } verification)
        {
            measuredReceipt = measuredReceipt.WithToolTranscriptCharacters(
                verification.AuthoritativeStandardOutput?.Length ?? verification.StandardOutput.Length);
            if (outcome.ProviderUsage is not null)
                measuredReceipt = measuredReceipt.WithValidatedContext();
        }
        kernel.RecordDispatchContextPackageReceipt(goalId, task.Id, attemptAt, measuredReceipt);
    }
}
