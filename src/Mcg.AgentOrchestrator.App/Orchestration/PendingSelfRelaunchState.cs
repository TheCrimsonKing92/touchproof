using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record PendingSelfRelaunchState(
    ConductorSelfRelaunchRequest Request,
    int RetriesUsed = 0,
    bool RetryScheduled = false,
    string? TargetCommit = null)
{
    internal const int MaxSelfRelaunchRetries = 3;

    internal PendingSelfRelaunchState BeginAttempt() =>
        RetryScheduled ? this with { RetriesUsed = RetriesUsed + 1, RetryScheduled = false } : this;

    internal PendingSelfRelaunchState? ScheduleRetry(string context, Action<string> emit, Action<string>? recordGivenUp = null)
    {
        if (RetriesUsed >= MaxSelfRelaunchRetries)
        {
            if (TargetCommit is { } commit) recordGivenUp?.Invoke(commit);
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

    // Retain the launch file as a receipt without an active request, so later launches can recognize the exhausted head.
    internal static void WriteGivenUp(string exitArtifactPath, string commit) =>
        AtomicFile.WriteAllText(LaunchPath(exitArtifactPath), JsonSerializer.Serialize(new GivenUpLaunch(commit)));

    internal static PendingSelfRelaunchState? ReadLaunch(IReadOnlyList<string> args, string? exitArtifactPath)
    {
        if (!IsSupervisorLaunch(args, exitArtifactPath))
            return null;

        var state = Read<PendingSelfRelaunchState>(LaunchPath(exitArtifactPath!));
        return state is { Request: { HomeBuildTarget: null }, RetriesUsed: >= 0 and <= MaxSelfRelaunchRetries }
            && (!state.RetryScheduled || state.RetriesUsed < MaxSelfRelaunchRetries) ? state : null;
    }

    internal static HeadSuppression ReadHeadSuppression(
        IReadOnlyList<string> args, string? exitArtifactPath, string? blockedActivationCommit)
    {
        if (!IsSupervisorLaunch(args, exitArtifactPath))
            return new HeadSuppression();

        var directory = Path.GetDirectoryName(Path.GetFullPath(exitArtifactPath!))!;
        var launches = Directory.Exists(directory) ? Directory.EnumerateFiles(directory, LaunchPath("conduct-*.json")) : [];
        return new HeadSuppression(blockedActivationCommit, exitArtifactPath,
            launches.Select(path => Read<GivenUpLaunch>(path)?.GivenUpCommit).OfType<string>());
    }

    private static bool IsSupervisorLaunch(IReadOnlyList<string> args, string? exitArtifactPath) =>
        !string.IsNullOrWhiteSpace(exitArtifactPath) &&
        args.Contains(ConductorContinuitySupervisor.ChildFlag, StringComparer.OrdinalIgnoreCase);

    private static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path))
            return null;

        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private sealed record GivenUpLaunch(string GivenUpCommit);

    internal sealed class HeadSuppression(
        string? blockedActivationCommit = null, string? exitArtifactPath = null, IEnumerable<string>? givenUpCommits = null)
    {
        private readonly HashSet<string> _givenUpCommits = new(givenUpCommits ?? [], StringComparer.OrdinalIgnoreCase);

        internal bool Contains(string commit) =>
            string.Equals(commit, blockedActivationCommit, StringComparison.OrdinalIgnoreCase) || _givenUpCommits.Contains(commit);

        internal void RecordGivenUp(string commit)
        {
            if (exitArtifactPath is not null) WriteGivenUp(exitArtifactPath, commit);
            _givenUpCommits.Add(commit);
        }
    }
}
