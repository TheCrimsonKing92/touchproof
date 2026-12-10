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

    public GoalBuildRootReclaimResult Reclaim(IReadOnlySet<string> storedGoalIds, int maxReclaims,
        GoalBuildRootIndex index, IReadOnlyList<GoalBuildRootIndexRow> selected, IGoalBuildRootFileSystem files)
    {
        ArgumentNullException.ThrowIfNull(storedGoalIds);
        ArgumentOutOfRangeException.ThrowIfNegative(maxReclaims);
        var reclaimed = new List<string>();
        var failures = new List<string>();
        var targets = new List<BuildRootReclaimTarget>();
        var storedPrefixes = storedGoalIds.Where(id => id.Length >= 8)
            .Select(id => id[..8]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in selected.OrderBy(row => row.RootPath, StringComparer.Ordinal))
        {
            if (reclaimed.Count >= maxReclaims)
                break;
            var root = row.RootPath;
            if (!GoalBuildRootIndex.IsGoalRoot(storageRoot, root) ||
                !GoalBuildRootIndex.SamePath(row.RepositoryRoot, owningRepositoryRoot) ||
                storedPrefixes.Contains(Path.GetFileName(root)))
                continue;

            var size = row.LastKnownSize?.TargetSize ?? default;
            var observation = "lease unreadable";
            void Record(BuildRootReclaimOutcome outcome, string reason) =>
                targets.Add(new(root, BuildRootReclaimTarget.OrphanGoalReclaimer, observation,
                    "orphan-goal unreferenced", outcome, reason, size.Files, size.Bytes));

            var lease = files.ReadLease(root);
            if (lease is null || !row.Matches(lease) || ownedRoots.ReadRegisteredPaths([root]).Contains(root))
            {
                Record(BuildRootReclaimOutcome.Kept, lease is null ? "lease-unreadable" :
                    !row.Matches(lease) ? "lease-changed" : "registered-owned-root");
                continue;
            }
            var inspection = _inspectOwner(lease.ProcessId, lease.StartedAt);
            observation = inspection.Evidence;
            if (inspection.ProtectsRoot)
            {
                Record(BuildRootReclaimOutcome.Kept, "owner-live");
                continue;
            }

            var measured = files.Measure(root);
            size = measured.TargetSize;
            index.RecordSize(row, measured);
            var keptReason = "lease-changed";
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
                    if (current != lease || ownedRoots.ReadRegisteredPaths([root]).Contains(root))
                        return false;
                    var owner = _inspectOwner(current.ProcessId, current.StartedAt);
                    observation = owner.Evidence;
                    if (owner != inspection || owner.ProtectsRoot)
                    {
                        keptReason = "owner-changed";
                        return false;
                    }
                    Directory.Delete(root, recursive: true);
                    return true;
                }))
                {
                    Record(BuildRootReclaimOutcome.Kept, keptReason);
                    continue;
                }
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
