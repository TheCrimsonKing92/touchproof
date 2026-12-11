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
    Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection>? inspectOwner = null,
    Action<string>? deleteDetachedRoot = null)
{
    private readonly Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection> _inspectOwner =
        inspectOwner ?? TerminalBuildRootOwnerIdentity.Inspect;
    private readonly Action<string> _deleteDetachedRoot =
        deleteDetachedRoot ?? (path => Directory.Delete(path, recursive: true));

    public GoalBuildRootReclaimResult Reclaim(IReadOnlySet<string> storedGoalIds, int maxReclaims,
        GoalBuildRootIndex index, IReadOnlyList<GoalBuildRootIndexRow> selected, IGoalBuildRootFileSystem files,
        Action<GoalBuildRootIndexRow>? defer = null)
    {
        ArgumentNullException.ThrowIfNull(storedGoalIds);
        ArgumentOutOfRangeException.ThrowIfNegative(maxReclaims);
        var reclaimed = new List<string>();
        var failures = new List<string>();
        var targets = new List<BuildRootReclaimTarget>();
        var storedPrefixes = storedGoalIds.Where(id => id.Length >= 8)
            .Select(id => id[..8]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reclaimFolder = Path.Combine(storageRoot.RootPath, "goal-root-reclaim");
        foreach (var row in selected.OrderBy(row => row.RootPath, StringComparer.Ordinal))
        {
            var root = row.RootPath;
            if (!GoalBuildRootIndex.IsGoalRoot(storageRoot, root) ||
                !GoalBuildRootIndex.SamePath(row.RepositoryRoot, owningRepositoryRoot) ||
                storedPrefixes.Contains(Path.GetFileName(root)))
                continue;
            if (reclaimed.Count >= maxReclaims)
            {
                defer?.Invoke(row);
                continue;
            }

            var size = row.LastKnownSize?.TargetSize ?? default;
            var observation = "lease unreadable";
            void Record(BuildRootReclaimOutcome outcome, string reason) =>
                targets.Add(new(root, BuildRootReclaimTarget.OrphanGoalReclaimer, observation,
                    "orphan-goal unreferenced", outcome, reason, size.Files, size.Bytes));

            var lease = files.ReadLease(root);
            if (lease is null || !row.HasOwner || !row.Matches(lease) || ownedRoots.ReadRegisteredPaths([root]).Contains(root))
            {
                Record(BuildRootReclaimOutcome.Kept, lease is null || !row.HasOwner ? "lease-unreadable" :
                    !row.Matches(lease) ? "lease-changed" : "registered-owned-root");
                continue;
            }
            var inspection = _inspectOwner(lease.ProcessId, lease.StartedAt);
            observation = inspection.Evidence;
            var measured = files.Measure(root);
            size = measured.TargetSize;
            index.RecordSize(row, measured);
            if (inspection.ProtectsRoot)
            {
                Record(BuildRootReclaimOutcome.Kept, "owner-live");
                continue;
            }

            var keptReason = "lease-changed";
            var detachedRoot = Path.Combine(reclaimFolder, $"{Path.GetFileName(root)}-{Guid.NewGuid():N}");
            try
            {
                if (!index.WithCurrent(row, () =>
                {
                    var current = files.ReadLease(root);
                    if (current is null)
                    {
                        keptReason = "lease-unreadable";
                        return false;
                    }
                    var owner = _inspectOwner(current.ProcessId, current.StartedAt);
                    observation = owner.Evidence;
                    if (current != lease)
                        return false;
                    if (ownedRoots.ReadRegisteredPaths([root]).Contains(root))
                    {
                        keptReason = "registered-owned-root";
                        return false;
                    }
                    if (owner != inspection || owner.ProtectsRoot)
                    {
                        keptReason = "owner-changed";
                        return false;
                    }
                    if ((Directory.CreateDirectory(reclaimFolder).Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Goal build root reclaim folder is outside storage.");
                    Directory.Move(root, detachedRoot);
                    return true;
                }))
                {
                    Record(BuildRootReclaimOutcome.Kept, keptReason);
                    continue;
                }
                // The move excludes competing ownership assignments. Recursive deletion can run after commit.
                _deleteDetachedRoot(detachedRoot);
                index.Remove(row);
                reclaimed.Add(root);
                Record(BuildRootReclaimOutcome.Reclaimed, "unreferenced");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add($"{root}: {ex.Message}");
                Record(BuildRootReclaimOutcome.Failed, "removal-failed");
            }
        }
        return new GoalBuildRootReclaimResult(reclaimed, failures) { Targets = targets.AsReadOnly() };
    }
}
