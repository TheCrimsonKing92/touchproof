namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record OwnedRunRootForeignRowReconcileResult(int ExaminedCount, int ReconciledCount);

internal sealed class OwnedRunRootForeignRowReconciler(
    IOwnedRunRootStore store,
    DotnetBuildStorageRoot storageRoot,
    TimeProvider timeProvider,
    IOwnedRunRootProcessInspector processInspector,
    IOwnedRunRootFileSystem fileSystem)
{
    public OwnedRunRootForeignRowReconcileResult Reconcile(int maxRows)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);
        var now = timeProvider.GetUtcNow();
        var entries = store.ReadForeignBatch(storageRoot, maxRows);
        var reconciled = 0;
        foreach (var entry in entries)
        {
            var path = entry.CanonicalPath;
            if (!Path.IsPathFullyQualified(path) || storageRoot.ContainsPath(path) ||
                entry.ReleasedAt is null ||
                processInspector.Inspect(entry.Owner).Liveness != OwnedRunRootOwnerLiveness.Gone ||
                !fileSystem.IsDirectoryAbsent(path))
            {
                continue;
            }

            store.MarkRemoved(path, now);
            reconciled++;
        }

        return new OwnedRunRootForeignRowReconcileResult(entries.Count, reconciled);
    }
}
