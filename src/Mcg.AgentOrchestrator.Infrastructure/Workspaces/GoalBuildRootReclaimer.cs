using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record GoalBuildRootReclaimResult(
    IReadOnlyList<string> ReclaimedRoots,
    IReadOnlyList<string> Failures)
{
    public IReadOnlyList<BuildRootReclaimTarget> Targets { get; init; } = [];
}

/// <summary>Reclaims only locally owned goal leases that no goal in the state store references.</summary>
internal sealed class GoalBuildRootReclaimer(
    DotnetBuildStorageRoot storageRoot,
    IOwnedRunRootStore ownedRoots,
    string owningRepositoryRoot,
    Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection>? inspectOwner = null)
{
    private readonly Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection> _inspectOwner =
        inspectOwner ?? TerminalBuildRootOwnerIdentity.Inspect;

    public GoalBuildRootReclaimResult Reclaim(IReadOnlySet<string> storedGoalIds, int maxReclaims)
    {
        ArgumentNullException.ThrowIfNull(storedGoalIds);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxReclaims, 1);
        var goalsFolder = Path.Combine(storageRoot.RootPath, "goals");
        if (!Directory.Exists(goalsFolder))
            return new GoalBuildRootReclaimResult([], []);

        var reclaimed = new List<string>();
        var failures = new List<string>();
        var targets = new List<BuildRootReclaimTarget>();
        var storedPrefixes = storedGoalIds
            .Where(id => id.Length >= 8)
            .Select(id => id[..8])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] roots;
        try { roots = Directory.GetDirectories(goalsFolder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new GoalBuildRootReclaimResult([], [$"{goalsFolder}: {ex.Message}"]);
        }
        foreach (var root in roots.OrderBy(path => path, StringComparer.Ordinal))
        {
            if (reclaimed.Count >= maxReclaims)
                break;
            var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (!storageRoot.ContainsPath(canonical) ||
                storedPrefixes.Contains(Path.GetFileName(canonical)) ||
                !TryReadLease(canonical, out var lease) ||
                !SamePath(lease.RepositoryRoot, owningRepositoryRoot) ||
                storedGoalIds.Contains(lease.GoalId) ||
                ownedRoots.ReadRegisteredPaths([canonical]).Contains(canonical))
                continue;

            var inspection = _inspectOwner(lease.ProcessId, lease.StartedAt);
            var size = BuildRootReclaimTarget.MeasureTree(canonical);
            var observation = inspection.Evidence;
            void Record(BuildRootReclaimOutcome outcome, string reason) =>
                targets.Add(new(canonical, BuildRootReclaimTarget.OrphanGoalReclaimer, observation,
                    "orphan-goal unreferenced", outcome, reason, size.Files, size.Bytes));

            if (inspection.ProtectsRoot)
            {
                Record(BuildRootReclaimOutcome.Kept, "owner-live");
                continue;
            }
            if (!TryReadLease(canonical, out var currentLease))
            {
                Record(BuildRootReclaimOutcome.Kept, "lease-unreadable");
                continue;
            }
            var currentInspection = _inspectOwner(currentLease.ProcessId, currentLease.StartedAt);
            observation = currentInspection.Evidence;
            if (currentLease != lease || currentInspection != inspection || currentInspection.ProtectsRoot)
            {
                Record(BuildRootReclaimOutcome.Kept, currentLease != lease ? "lease-changed" : "owner-changed");
                continue;
            }
            try
            {
                Directory.Delete(canonical, recursive: true);
                reclaimed.Add(canonical);
                Record(BuildRootReclaimOutcome.Reclaimed, "unreferenced");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add($"{canonical}: {ex.Message}");
                Record(BuildRootReclaimOutcome.Failed, "removal-failed");
            }
        }

        return new GoalBuildRootReclaimResult(reclaimed, failures) { Targets = targets.AsReadOnly() };
    }

    private readonly record struct GoalLease(
        string Content, string GoalId, int ProcessId, DateTimeOffset? StartedAt, string? RepositoryRoot);

    private static bool TryReadLease(string root, out GoalLease snapshot)
    {
        snapshot = default;
        var folder = Path.Combine(root, "lease");
        var path = Path.Combine(folder, "lease.json");
        try
        {
            if (IsReparsePointOrMissing(root) || IsReparsePointOrMissing(folder) ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return false;
            var content = File.ReadAllText(path);
            using var document = JsonDocument.Parse(content);
            var lease = document.RootElement;
            if (!lease.TryGetProperty("goalId", out var id) || id.ValueKind != JsonValueKind.String ||
                id.GetString() is not { Length: 32 } goalId || !goalId.All(Uri.IsHexDigit) ||
                !string.Equals(goalId[..8], Path.GetFileName(root), StringComparison.OrdinalIgnoreCase) ||
                !lease.TryGetProperty("ownerProcessId", out var pid) || !pid.TryGetInt32(out var processId) || processId <= 0 ||
                !TerminalBuildRootRetention.TryReadOwnerStartTime(lease, out var startedAt))
                return false;
            var repositoryRoot = lease.TryGetProperty("repositoryRoot", out var repo) && repo.ValueKind == JsonValueKind.String
                ? repo.GetString()
                : null;
            snapshot = new(content, goalId, processId, startedAt, repositoryRoot);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool SamePath(string? left, string right)
    {
        if (string.IsNullOrWhiteSpace(left))
            return false;
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsReparsePointOrMissing(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
