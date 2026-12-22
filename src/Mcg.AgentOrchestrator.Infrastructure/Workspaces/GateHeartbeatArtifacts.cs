using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed record AcceptanceGateProgress(
    string? GoalId,
    string Phase,
    string CurrentTarget,
    int? SlotIndex,
    int? ProcessId,
    int? ChildProcessId,
    DateTimeOffset StartedAt,
    DateTimeOffset LastObservedAt,
    DateTimeOffset LastProgressAt,
    TimeSpan Elapsed,
    long OutputBytes,
    string HeartbeatPath,
    GateLoadContext? LoadContext = null,
    AcceptanceGatePhaseBreakdown? PhaseBreakdown = null,
    string? Outcome = null,
    int FailedTestCount = 0,
    string? Executor = null,
    string? TreeRevision = null,
    string? EvidenceKind = null,
    string? ReproductionMemberId = null,
    string? ExecutionId = null)
{
    internal GateLaneSlowdownDiff.GateLaneSlowdownResult? Slowdown { get; init; }
    public string ShardOutcomeTokens => Phase switch
    {
        "shard-complete" => (LoadContext is null ? "" : " " + GateLoadContextProbe.FormatProgressTokens(LoadContext))
            + $" outcome={Outcome ?? "unknown"} failed={FailedTestCount}",
        "remote-shard-complete" or "check-complete" or "attribution-complete" => $" outcome={Outcome ?? "unknown"} failed={FailedTestCount}",
        "lane-slowdown" => GateLaneSlowdownDiff.FormatProgressSuffix(Slowdown, CurrentTarget),
        _ => string.Empty
    } + (string.IsNullOrEmpty(Executor) ? string.Empty : $" executor={Executor}") + ProvenanceTokens;
    public string ProvenanceTokens =>
        (string.IsNullOrWhiteSpace(TreeRevision) ? "" : $" tree={TreeRevision}") +
        (string.IsNullOrWhiteSpace(EvidenceKind) ? "" : $" evidence_kind={EvidenceKind}") +
        (string.IsNullOrWhiteSpace(ReproductionMemberId) ? "" : $" reproduction_member={ReproductionMemberId}");
}

public sealed record GateHeartbeatSnapshot(
    string? GoalId,
    string Phase,
    string CurrentTarget,
    int? SlotIndex,
    int? ProcessId,
    int? ChildPid,
    string State,
    DateTimeOffset StartedAt,
    DateTimeOffset LastObservedAt,
    DateTimeOffset LastProgressAt,
    long StdoutBytes,
    long StderrBytes,
    long OutputBytes,
    string? CommandLine = null,
    int? ExitCode = null,
    string? StdoutPath = null,
    string? StderrPath = null,
    string? RetainedStderrPath = null,
    string? RetainedStderrSha256 = null,
    string? RunClass = null,
    string? RunId = null,
    DateTimeOffset? PreStopObservedAt = null,
    DateTimeOffset? PreStopProgressAt = null,
    string? OwnerStateDirectory = null,
    GateReplayReceipt? ReplayReceipt = null);

public sealed record GateHeartbeatStatus(
    int SlotIndex,
    string Path,
    bool IsAvailable,
    string? UnavailableReason,
    GateHeartbeatSnapshot? Snapshot,
    TimeSpan? HeartbeatAge,
    TimeSpan? IdleDuration);

public static class GateHeartbeatArtifacts
{
    public const string FileName = "gate-heartbeat.json";
    private static readonly TimeSpan RunScopedHeartbeatFreshness = TimeSpan.FromMinutes(2);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    public static string GetStableSlotPath(int slotIndex) =>
        DotnetBuildEnvironmentManager.BuildSlotHeartbeatPath(slotIndex);

    public static string GetStableSlotPath(int slotIndex, DotnetBuildStorageRoot storageRoot) =>
        DotnetBuildEnvironmentManager.BuildSlotHeartbeatPath(slotIndex, storageRoot);

    public static string GetRunScopedStableSlotPath(int slotIndex, string runIdentity)
        => GetRunScopedStableSlotPath(slotIndex, runIdentity, DotnetBuildEnvironmentManager.CaptureStorageRoot());

    public static string GetRunScopedStableSlotPath(
        int slotIndex,
        string runIdentity,
        DotnetBuildStorageRoot storageRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runIdentity);
        var stablePath = GetStableSlotPath(slotIndex, storageRoot);
        var directory = Path.GetDirectoryName(stablePath) ?? ".";
        var fileName = Path.GetFileNameWithoutExtension(stablePath);
        var extension = Path.GetExtension(stablePath);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(runIdentity)))[..12]
            .ToLowerInvariant();
        return Path.Combine(directory, $"{fileName}-{hash}{extension}");
    }

    // Key each mirror by its primary heartbeat so terminal updates cannot overwrite a sibling run.
    internal static string? ResolveStableSlotHeartbeatMirrorPath(
        DotnetBuildEnvironment? environment,
        string primaryHeartbeatPath,
        DotnetBuildStorageRoot storageRoot)
    {
        if (environment?.BuildPermitIndex is not { } slotIndex ||
            slotIndex < 0 ||
            slotIndex >= DotnetBuildEnvironmentManager.StableSlotCount)
        {
            return null;
        }

        var stableSlotPath = GetStableSlotPath(slotIndex, storageRoot);
        return primaryHeartbeatPath.Equals(stableSlotPath, StringComparison.OrdinalIgnoreCase)
            ? null
            : GetRunScopedStableSlotPath(slotIndex, primaryHeartbeatPath, storageRoot);
    }

    public static string GetManualPath(string worktreePath) =>
        Path.Combine(worktreePath, ".orchestrator", FileName);

    internal static string GetMergeTrainOccupancyPath(int slotIndex, DotnetBuildStorageRoot storageRoot) =>
        Path.ChangeExtension(GetStableSlotPath(slotIndex, storageRoot), "train-occupancy.json");

    internal static GateHeartbeatStatus? ReadMergeTrainOccupancy(
        int slotIndex, DotnetBuildStorageRoot storageRoot, DateTimeOffset observedAt)
    {
        var status = Read(slotIndex, GetMergeTrainOccupancyPath(slotIndex, storageRoot), observedAt);
        // The lease holder owns this path. A read of an old snapshot must not delete a newer one.
        return IsLiveHeartbeat(status.Snapshot, observedAt) ? status : null;
    }

    public static IReadOnlyList<GateHeartbeatStatus> ReadStableSlots(DateTimeOffset? observedAt = null)
        => ReadStableSlots(DotnetBuildEnvironmentManager.CaptureStorageRoot(), observedAt);

    public static IReadOnlyList<GateHeartbeatStatus> ReadStableSlots(
        DotnetBuildStorageRoot storageRoot,
        DateTimeOffset? observedAt = null)
    {
        var now = observedAt ?? DateTimeOffset.UtcNow;
        var statuses = new List<GateHeartbeatStatus>(DotnetBuildEnvironmentManager.StableSlotCount);
        for (var slot = 0; slot < DotnetBuildEnvironmentManager.StableSlotCount; slot++)
        {
            var runStatuses = EnumerateRunScopedStableSlotPaths(slot, storageRoot)
                .Select(path => Read(slot, path, now))
                .Where(status => IsLiveRunScopedHeartbeat(status, now))
                .ToArray();
            if (runStatuses.Length == 0)
            {
                statuses.Add(ReadStableSlot(slot, storageRoot, now));
                continue;
            }

            statuses.AddRange(runStatuses);
        }

        return statuses;
    }

    public static GateHeartbeatStatus ReadStableSlot(int slotIndex, DateTimeOffset? observedAt = null)
        => ReadStableSlot(slotIndex, DotnetBuildEnvironmentManager.CaptureStorageRoot(), observedAt);

    public static GateHeartbeatStatus ReadStableSlot(
        int slotIndex,
        DotnetBuildStorageRoot storageRoot,
        DateTimeOffset? observedAt = null)
    {
        var path = GetStableSlotPath(slotIndex, storageRoot);
        var now = observedAt ?? DateTimeOffset.UtcNow;
        return Read(slotIndex, path, now);
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Heartbeats are observability artifacts; they must never decide acceptance.
        }
    }

    internal static void AttachRetainedStderr(string heartbeatPath, AcceptanceRetainedDiagnostic diagnostic)
    {
        try
        {
            if (!File.Exists(heartbeatPath))
            {
                throw new IOException($"Retry-driving heartbeat is missing: {heartbeatPath}");
            }

            var snapshot = JsonSerializer.Deserialize<GateHeartbeatSnapshot>(
                File.ReadAllText(heartbeatPath),
                JsonOptions) ?? throw new IOException($"Retry-driving heartbeat is unreadable: {heartbeatPath}");
            TryWrite(
                heartbeatPath,
                snapshot with
                {
                    RetainedStderrPath = diagnostic.Path,
                    RetainedStderrSha256 = diagnostic.Sha256
                });
            var retained = JsonSerializer.Deserialize<GateHeartbeatSnapshot>(
                File.ReadAllText(heartbeatPath),
                JsonOptions);
            if (retained?.RetainedStderrPath != diagnostic.Path ||
                retained.RetainedStderrSha256 != diagnostic.Sha256)
            {
                throw new IOException($"Retry-driving heartbeat did not retain diagnostic metadata: {heartbeatPath}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new IOException(
                $"Failed to attach retained retry diagnostic to heartbeat '{heartbeatPath}'. The retry was not launched.",
                ex);
        }
    }

    private static GateHeartbeatStatus Read(int slotIndex, string path, DateTimeOffset now)
    {
        if (!File.Exists(path))
        {
            return new GateHeartbeatStatus(slotIndex, path, false, "missing", null, null, null);
        }

        try
        {
            var snapshot = ReadSnapshot(path);
            if (snapshot is null)
            {
                return new GateHeartbeatStatus(slotIndex, path, false, "invalid", null, null, null);
            }

            return new GateHeartbeatStatus(
                slotIndex,
                path,
                true,
                null,
                snapshot,
                Positive(now - snapshot.LastObservedAt),
                Positive(now - snapshot.LastProgressAt));
        }
        catch
        {
            return new GateHeartbeatStatus(slotIndex, path, false, "invalid", null, null, null);
        }
    }

    private static bool IsLiveRunScopedHeartbeat(GateHeartbeatStatus status, DateTimeOffset now)
    {
        if (IsLiveHeartbeat(status.Snapshot, now))
        {
            return true;
        }

        TryDelete(status.Path);
        return false;
    }

    private static bool IsLiveHeartbeat(GateHeartbeatSnapshot? snapshot, DateTimeOffset now) =>
        snapshot is not null &&
        string.Equals(snapshot.State, "running", StringComparison.OrdinalIgnoreCase) &&
        now - snapshot.LastObservedAt <= RunScopedHeartbeatFreshness &&
        IsProcessAlive(snapshot.ProcessId);

    private static bool IsProcessAlive(int? processId)
    {
        if (processId is not > 0)
        {
            return false;
        }
        if (processId == Environment.ProcessId)
        {
            return true;
        }

        switch (ProcessLivenessProbe.Probe(processId.Value))
        {
            case ProcessLiveness.Live:
                return true;
            case ProcessLiveness.Exited:
                return false;
            case ProcessLiveness.Unknown:
                Trace.TraceWarning($"{nameof(GateHeartbeatArtifacts)}: liveness unknown for pid {processId}. Preserving the gate heartbeat.");
                return true;
            default:
                throw new InvalidOperationException("Unexpected process liveness result.");
        }
    }

    private static IReadOnlyList<string> EnumerateRunScopedStableSlotPaths(
        int slotIndex,
        DotnetBuildStorageRoot storageRoot)
    {
        var stablePath = GetStableSlotPath(slotIndex, storageRoot);
        var directory = Path.GetDirectoryName(stablePath) ?? ".";
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var pattern =
            $"{Path.GetFileNameWithoutExtension(stablePath)}-*{Path.GetExtension(stablePath)}";
        try
        {
            return Directory.EnumerateFiles(directory, pattern)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal static GateHeartbeatSnapshot? TryReadSnapshot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            return ReadSnapshot(path);
        }
        catch
        {
            return null;
        }
    }

    private static GateHeartbeatSnapshot? ReadSnapshot(string path)
    {
        // A timer may atomically replace the artifact while a census reads it.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return JsonSerializer.Deserialize<GateHeartbeatSnapshot>(reader.ReadToEnd(), JsonOptions);
    }

    public static void Write(string path, GateHeartbeatSnapshot snapshot)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var ownedSnapshot = snapshot.OwnerStateDirectory is null
            ? snapshot with { OwnerStateDirectory = GateHeartbeatOwner.Current } : snapshot;
        File.WriteAllText(tempPath, JsonSerializer.Serialize(ownedSnapshot, JsonOptions));
        File.Move(tempPath, path, overwrite: true);
    }

    public static void TryWrite(string path, GateHeartbeatSnapshot snapshot)
    {
        try
        {
            Write(path, snapshot);
        }
        catch
        {
            // Missing, unreadable or older-format heartbeats keep today's RED verdict;
            // a heartbeat write failure can never make a lane worse than today.
        }
    }

    private static TimeSpan Positive(TimeSpan value) =>
        value < TimeSpan.Zero ? TimeSpan.Zero : value;
}
