using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record PendingSelfRelaunchState(
    ConductorSelfRelaunchRequest Request,
    int RetriesUsed = 0,
    bool RetryScheduled = false)
{
    internal const int MaxSelfRelaunchRetries = 3;

    internal PendingSelfRelaunchState BeginAttempt() =>
        RetryScheduled ? this with { RetriesUsed = RetriesUsed + 1, RetryScheduled = false } : this;

    internal PendingSelfRelaunchState? ScheduleRetry(string context, Action<string> emit)
    {
        if (RetriesUsed >= MaxSelfRelaunchRetries)
        {
            emit($"LOOP_RELAUNCH_GIVEN_UP {context} goal={Request.GoalId} retries={RetriesUsed}/{MaxSelfRelaunchRetries} pending=cleared");
            return null;
        }

        emit(DescribePending(context));
        return this with { RetryScheduled = true };
    }

    internal string DescribePending(string context) =>
        $"LOOP_RELAUNCH_PENDING {context} goal={Request.GoalId} retry={RetriesUsed + 1}/{MaxSelfRelaunchRetries}";

    // The existing child exit-artifact argument identifies this launch, even for large landings.
    internal static string LaunchPath(string exitArtifactPath) => exitArtifactPath + ".pending-self-relaunch";

    internal void WriteLaunch(string path) => AtomicFile.WriteAllText(path, JsonSerializer.Serialize(this));

    internal static PendingSelfRelaunchState? ReadLaunch(IReadOnlyList<string> args, string? exitArtifactPath)
    {
        if (string.IsNullOrWhiteSpace(exitArtifactPath) ||
            !args.Contains(ConductorContinuitySupervisor.ChildFlag, StringComparer.OrdinalIgnoreCase))
            return null;
        var path = LaunchPath(exitArtifactPath);
        if (!File.Exists(path))
            return null;

        try
        {
            var state = JsonSerializer.Deserialize<PendingSelfRelaunchState>(File.ReadAllText(path));
            return state is { Request: { HomeBuildTarget: null }, RetriesUsed: >= 0 and <= MaxSelfRelaunchRetries }
                && (!state.RetryScheduled || state.RetriesUsed < MaxSelfRelaunchRetries) ? state : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
