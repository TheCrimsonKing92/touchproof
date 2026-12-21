using System.Text;
using System.Text.Json;
using static Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record AcceptanceHungLaneSnapshot(
    string Lane, string InvocationId, TimeSpan? Silence, TimeSpan? SilenceLimit, TimeSpan? Timeout,
    string? StdoutTail, string? StdoutUnavailableReason, AcceptanceHungLaneSnapshot.Heartbeat? LastHeartbeat,
    string? HeartbeatUnavailableReason, string[] Tests, string? StackCaptureUnavailableReason)
{
    internal const int MaxStdoutTailBytes = 16 * 1024;
    internal const string SourcePattern = "hung-lane-source-*.json";

    internal sealed record Heartbeat(string Phase, string CurrentTarget, DateTimeOffset LastProgressAt, long OutputBytes);

    internal static void CaptureIfStopped(AcceptanceProcessRequest request, CommandResult result, int processId)
    {
        if (!result.TimedOut || request.HeartbeatContext is not { Phase: "verification-check" } context)
            return;
        var captureId = Guid.NewGuid().ToString("N");
        var invocationId = request.GateInvocationId is { Length: > 0 } gateId
            ? $"{gateId}/{Path.GetFileName(context.HeartbeatPath)}/{captureId}" : captureId;
        try
        {
            var prefix = request.AttemptResultsPrefix;
            if (string.IsNullOrWhiteSpace(prefix))
            {
                ReportUnavailable("attempt-prefix-unavailable");
                return;
            }

            var heartbeat = GateHeartbeatArtifacts.TryReadSnapshot(context.HeartbeatPath);
            var lastHeartbeat = heartbeat is { State: "timed-out" } && heartbeat.ChildPid == processId
                ? new Heartbeat(heartbeat.Phase, heartbeat.CurrentTarget,
                    heartbeat.PreStopProgressAt ?? heartbeat.LastProgressAt, heartbeat.OutputBytes)
                : null;
            var stdout = result.StandardOutput ?? "";
            var stdoutReason = request.SuppressDiagnosticCaptures ? "diagnostic-captures-suppressed"
                : !File.Exists(result.StdoutPath) || (stdout.Length == 0 && result.StdoutBytes > 0) ? "stdout-unavailable"
                : result.CaptureIncomplete ? "stdout-capture-incomplete" : null;
            var stackCapture = result.TimeoutStackCapture;
            var tests = stackCapture?.Processes.SelectMany(process => process.Threads ?? [])
                .Select(thread => thread.TestMethod).Where(test => !string.IsNullOrWhiteSpace(test))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() ?? [];
            var stacksUnavailable = stackCapture is null ? "stack-capture-unavailable" : stackCapture.UnavailableReason ??
                (stackCapture.Processes.Count > 0 && stackCapture.Processes.All(item => item.Status != "captured")
                    ? stackCapture.Processes[0].Status : null);
            var snapshot = new AcceptanceHungLaneSnapshot(context.CurrentTarget, invocationId,
                result.LaneStallSilence, result.LaneStallLimit, result.Timeout,
                stdoutReason is null or "stdout-capture-incomplete" ? BoundStdoutTail(stdout) : null,
                stdoutReason, lastHeartbeat, lastHeartbeat is null ? "heartbeat-unavailable" : null,
                tests, stacksUnavailable);
            Directory.CreateDirectory(prefix);
            using var destination = new FileStream(Path.Combine(prefix, $"hung-lane-source-{captureId}.json"),
                FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(destination, snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ReportUnavailable("snapshot-write-failed:" + ex.GetType().Name);
        }

        void ReportUnavailable(string reason) => Console.Error.WriteLine(
            $"HUNG_LANE_EVIDENCE_UNAVAILABLE gate={request.GateInvocationId} invocation={invocationId} lane={context.CurrentTarget.ReplaceLineEndings(" ")} reason={reason}");
    }

    internal static string BoundStdoutTail(string stdout)
    {
        var start = stdout.Length;
        var bytes = 0;
        while (start > 0)
        {
            var status = Rune.DecodeLastFromUtf16(stdout.AsSpan(0, start), out var rune, out var consumed);
            if (status != System.Buffers.OperationStatus.Done || bytes + rune.Utf8SequenceLength > MaxStdoutTailBytes)
                break;

            start -= consumed;
            bytes += rune.Utf8SequenceLength;
        }
        return stdout[start..];
    }
}
