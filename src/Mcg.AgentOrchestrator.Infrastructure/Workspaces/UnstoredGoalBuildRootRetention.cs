using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Absence from every discovered store permits reclamation only after all ambiguity checks pass.
internal sealed class UnstoredGoalBuildRootRetention(
    DotnetBuildStorageRoot storageRoot,
    IOwnedRunRootStore ownedRoots,
    Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection> inspectOwner,
    TimeProvider timeProvider)
{
    internal UnstoredGoalBuildRootRetention(
        DotnetBuildStorageRoot storageRoot, IOwnedRunRootStore ownedRoots,
        Func<int, bool> isOwnerRunning, TimeProvider timeProvider)
        : this(storageRoot, ownedRoots, TerminalBuildRootOwnerIdentity.FromRunningProbe(isOwnerRunning), timeProvider)
    {
    }

    public UnstoredGoalBuildRootRetentionResult Run(
        IReadOnlyCollection<string> storedGoalIds, IReadOnlyCollection<string> discoveredStorePaths,
        int retentionDays, int maxInspections, long maxReclaimBytes, string? cursor)
    {
        var kept = new Dictionary<UnstoredGoalBuildRootKeepReason, int>();
        var reclaimed = new List<string>();
        var targets = new List<BuildRootReclaimTarget>();
        if (retentionDays == 0) return new(0, 0, 0, kept, reclaimed, null, string.Empty);
        ArgumentOutOfRangeException.ThrowIfNegative(retentionDays);
        ArgumentOutOfRangeException.ThrowIfNegative(maxInspections);
        ArgumentOutOfRangeException.ThrowIfNegative(maxReclaimBytes);
        var byReason = new Dictionary<string, long>(StringComparer.Ordinal);
        var cutoff = timeProvider.GetUtcNow().AddDays(-retentionDays);
        var reclaimFolder = Path.Combine(storageRoot.RootPath, "goal-root-reclaim");
        var policy = FormattableString.Invariant($"unstored-goal window-days={retentionDays}");
        var prefixes = storedGoalIds.Where(id => id.Length >= 8)
            .Select(id => id[..8]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var stores = discoveredStorePaths.Select(Path.GetFullPath).ToHashSet(pathComparer);
        var inspected = 0;
        long bytes = 0;
        string? nextCursor = null;
        void Keep(UnstoredGoalBuildRootKeepReason reason) => kept[reason] = kept.GetValueOrDefault(reason) + 1;

        var goalsFolder = Path.Combine(storageRoot.RootPath, "goals");
        string[] roots;
        try
        {
            roots = Directory.Exists(goalsFolder)
                ? Directory.GetDirectories(goalsFolder).OrderBy(Path.GetFileName, StringComparer.Ordinal).ToArray()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Keep(UnstoredGoalBuildRootKeepReason.NotContained);
            roots = [];
        }
        var start = cursor is null ? 0 : Array.FindIndex(roots,
            root => StringComparer.Ordinal.Compare(Path.GetFileName(root), cursor) > 0);
        if (start < 0) start = 0;
        for (var offset = 0; offset < roots.Length; offset++)
        {
            var root = roots[(start + offset) % roots.Length];
            var name = Path.GetFileName(root);
            if (name.Length != 8 || !name.All(Uri.IsHexDigit))
                Keep(UnstoredGoalBuildRootKeepReason.NotGoalName);
            else if (prefixes.Contains(name))
                Keep(UnstoredGoalBuildRootKeepReason.GoalStored);
            else if (!IsContainedDirectory(root) ||
                (Directory.Exists(reclaimFolder) && !IsContainedDirectory(reclaimFolder)))
                Keep(UnstoredGoalBuildRootKeepReason.NotContained);
            else if (inspected >= maxInspections)
                Keep(UnstoredGoalBuildRootKeepReason.InspectionDeferred);
            else
            {
                inspected++;
                nextCursor = name;
                var observation = "lease absent";
                void Record(BuildRootReclaimOutcome outcome, string reason, (long Files, long Bytes) size) =>
                    targets.Add(new(root, BuildRootReclaimTarget.UnstoredGoalRetention, observation,
                        policy, outcome, reason, size.Files, size.Bytes));

                void KeepTarget(UnstoredGoalBuildRootKeepReason reason)
                {
                    Keep(reason);
                    Record(BuildRootReclaimOutcome.Kept, BuildRootReclaimTarget.FormatReason(reason),
                        BuildRootReclaimTarget.MeasureTree(root));
                }

                if (ownedRoots.ReadRegisteredPaths([root]).Contains(root))
                {
                    observation = "registered owned root";
                    KeepTarget(UnstoredGoalBuildRootKeepReason.RegisteredOwnedRoot);
                    continue;
                }
                var leaseAbsent = false;
                var checkLease = Directory.Exists(Path.Combine(root, "lease")) && !(leaseAbsent = IsLeaseFileAbsent(root));
                GoalLease lease = default;
                TerminalBuildRootOwnerInspection inspection = default;
                if (checkLease)
                {
                    if (!TryReadLease(root, name, out lease))
                    {
                        observation = "lease unreadable";
                        KeepTarget(UnstoredGoalBuildRootKeepReason.LeaseUnreadable);
                        continue;
                    }
                    observation = $"owner pid={lease.ProcessId} recorded in lease";
                    if (lease.LastUsed > cutoff)
                    {
                        KeepTarget(UnstoredGoalBuildRootKeepReason.WithinWindow);
                        continue;
                    }
                    var store = Path.GetFullPath(Path.Combine(lease.RepositoryRoot, ".orchestrator", "state.db"));
                    if (File.Exists(store) && !stores.Contains(store))
                    {
                        KeepTarget(UnstoredGoalBuildRootKeepReason.ForeignStore);
                        continue;
                    }
                    inspection = inspectOwner(lease.ProcessId, lease.StartedAt);
                    observation = inspection.Evidence;
                    if (inspection.ProtectsRoot)
                    {
                        KeepTarget(UnstoredGoalBuildRootKeepReason.OwnerLive);
                        continue;
                    }
                }
                try
                {
                    var directory = new DirectoryInfo(root);
                    if (directory.LastWriteTimeUtc > cutoff.UtcDateTime ||
                        directory.EnumerateFileSystemInfos("*", new EnumerationOptions
                        {
                            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
                            IgnoreInaccessible = false
                        }).Any(entry => entry.LastWriteTimeUtc > cutoff.UtcDateTime))
                    {
                        KeepTarget(leaseAbsent ? UnstoredGoalBuildRootKeepReason.LeaseAbsent : UnstoredGoalBuildRootKeepReason.WithinWindow);
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    KeepTarget(UnstoredGoalBuildRootKeepReason.TreeUnreadable);
                    continue;
                }
                if (bytes >= maxReclaimBytes)
                {
                    KeepTarget(UnstoredGoalBuildRootKeepReason.BudgetExhausted);
                    continue;
                }
                var renamed = Path.Combine(reclaimFolder, $"{name}-unstored-{timeProvider.GetUtcNow().UtcTicks}");
                try
                {
                    Directory.CreateDirectory(reclaimFolder);
                    if (checkLease)
                    {
                        if (!TryReadLease(root, name, out var currentLease))
                        {
                            KeepTarget(UnstoredGoalBuildRootKeepReason.OwnerLive);
                            continue;
                        }
                        var currentInspection = inspectOwner(currentLease.ProcessId, currentLease.StartedAt);
                        observation = currentInspection.Evidence;
                        if (currentLease != lease || currentInspection != inspection || currentInspection.ProtectsRoot)
                        {
                            KeepTarget(UnstoredGoalBuildRootKeepReason.OwnerLive);
                            continue;
                        }
                    }
                    else if (!IsLeaseFileAbsent(root, allowMissingFolder: true))
                    {
                        observation = "lease changed before relocation";
                        KeepTarget(UnstoredGoalBuildRootKeepReason.OwnerLive);
                        continue;
                    }
                    Directory.Move(root, renamed);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    KeepTarget(UnstoredGoalBuildRootKeepReason.Held);
                    continue;
                }
                (long Files, long Bytes)? measurement = null;
                try
                {
                    var size = BuildRootReclaimTarget.MeasureForRemoval(renamed);
                    measurement = size;
                    Directory.Delete(renamed, recursive: true);
                    bytes += size.Bytes;
                    var reason = checkLease ? "lease-aged" : "lease-absent";
                    if (size.Bytes > 0)
                        byReason[reason] = byReason.GetValueOrDefault(reason) + size.Bytes;
                    reclaimed.Add(root);
                    Record(BuildRootReclaimOutcome.Reclaimed, reason, size);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Keep(UnstoredGoalBuildRootKeepReason.RemovalFailed);
                    Record(BuildRootReclaimOutcome.Failed, "removal-failed",
                        measurement ?? BuildRootReclaimTarget.MeasureTree(renamed));
                }
            }
        }
        var reasons = string.Join(",", Enum.GetValues<UnstoredGoalBuildRootKeepReason>()
            .Where(reason => kept.GetValueOrDefault(reason) > 0)
            .Select(reason => $"{BuildRootReclaimTarget.FormatReason(reason)}:{kept[reason]}"));
        var reclaimedByReason = string.Join(",", new[] { "lease-aged", "lease-absent" }
            .Where(byReason.ContainsKey)
            .Select(reason => FormattableString.Invariant($"{reason}:{byReason[reason]}")));
        var summary = FormattableString.Invariant(
            $"SWEEP_UNSTORED_BUILD_ROOT_RETENTION window-days={retentionDays} inspected={inspected} reclaimed={reclaimed.Count} bytes={bytes} kept={kept.Values.Sum()} reasons={(reasons.Length == 0 ? "none" : reasons)}");
        return new(inspected, reclaimed.Count, bytes, kept, reclaimed, nextCursor,
            summary + $" reclaimed-bytes-by-reason={(reclaimedByReason.Length == 0 ? "none" : reclaimedByReason)}")
        {
            ReclaimedBytesByReason = byReason.AsReadOnly(),
            Targets = targets.AsReadOnly()
        };
    }

    private bool IsContainedDirectory(string path)
    {
        try
        {
            if (!storageRoot.ContainsPath(path)) return false;
            for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
            {
                if ((current.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                if (string.Equals(current.FullName, storageRoot.RootPath,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    private bool IsLeaseFileAbsent(string root, bool allowMissingFolder = false)
    {
        var folder = Path.Combine(root, "lease");
        if (allowMissingFolder)
        {
            try { File.GetAttributes(folder); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return IsContainedDirectory(root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
        if (!IsContainedDirectory(folder)) return false;
        try
        {
            File.GetAttributes(Path.Combine(folder, "lease.json"));
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    private readonly record struct GoalLease(
        string Content, int ProcessId, DateTimeOffset? StartedAt, DateTimeOffset LastUsed, string RepositoryRoot);

    private bool TryReadLease(string root, string prefix, out GoalLease snapshot)
    {
        snapshot = default;
        try
        {
            var folder = Path.Combine(root, "lease");
            var path = Path.Combine(folder, "lease.json");
            if (!IsContainedDirectory(folder) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return false;
            var content = File.ReadAllText(path);
            using var document = JsonDocument.Parse(content);
            var lease = document.RootElement;
            if (!lease.TryGetProperty("goalId", out var id) || id.ValueKind != JsonValueKind.String ||
                id.GetString() is not { Length: 32 } goal || !goal.All(Uri.IsHexDigit) ||
                !goal.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !lease.TryGetProperty("ownerProcessId", out var pid) || !pid.TryGetInt32(out var owner) || owner <= 0 ||
                !lease.TryGetProperty("lastUsedAt", out var used) || used.ValueKind != JsonValueKind.String ||
                !DateTimeOffset.TryParse(used.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var lastUsed) ||
                !TerminalBuildRootRetention.TryReadOwnerStartTime(lease, out var startedAt) ||
                !lease.TryGetProperty("repositoryRoot", out var repo) || repo.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(repo.GetString())) return false;
            snapshot = new(content, owner, startedAt, lastUsed, Path.GetFullPath(repo.GetString()!));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
