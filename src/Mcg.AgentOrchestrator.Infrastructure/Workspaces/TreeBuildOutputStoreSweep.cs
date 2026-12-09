namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class TreeBuildOutputStoreSweep(DotnetBuildStorageRoot storageRoot, TimeProvider clock)
{
    internal const int MaxEntriesPerSweep = 100;
    internal const string EventName = "SWEEP_TREE_OUTPUT_STORE_RETENTION";

    internal TreeBuildOutputStoreSweepResult Run(long budgetBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budgetBytes);
        string[] repositoryPaths;
        try
        {
            var directory = TreeBuildOutputStore.StoreDirectory(storageRoot.RootPath);
            TreeBuildOutputStore.CheckDirectoryPath(directory);
            repositoryPaths = Directory.GetDirectories(directory);
        }
        catch (DirectoryNotFoundException)
        {
            return new(0, budgetBytes, 0, 0, 0);
        }
        catch (Exception error) when (TreeBuildOutputStore.IsCacheFailure(error))
        {
            return new(0, budgetBytes, 0, 0, 1);
        }

        long storedBytes = 0;
        var skippedStores = new HashSet<TreeBuildOutputStore>();
        var candidates = new List<(string Repository, TreeBuildOutputStore Store, TreeBuildOutputStore.EntrySize Entry)>();
        foreach (var repository in repositoryPaths)
        {
            var store = new TreeBuildOutputStore(repository, clock);
            var entries = store.TryListEntrySizes(out var skipped);
            if (skipped) skippedStores.Add(store);
            if (entries is null) continue;
            foreach (var entry in entries)
            {
                storedBytes += entry.Bytes;
                if (!entry.HasLinks) candidates.Add((repository, store, entry));
            }
        }

        if (storedBytes <= budgetBytes) return new(storedBytes, budgetBytes, 0, 0, skippedStores.Count);

        long bytes = 0;
        var reclaimed = 0;
        foreach (var (_, store, entry) in candidates.OrderBy(candidate => candidate.Entry.LastWriteTimeUtc)
                     .ThenBy(candidate => candidate.Repository, StringComparer.Ordinal)
                     .ThenBy(candidate => candidate.Entry.Path, StringComparer.Ordinal))
        {
            if (storedBytes <= budgetBytes || reclaimed == MaxEntriesPerSweep) break;
            if (!store.TryRemoveEntry(entry))
            {
                skippedStores.Add(store);
                continue;
            }
            reclaimed++;
            bytes += entry.Bytes;
            storedBytes -= entry.Bytes;
        }
        return new(storedBytes, budgetBytes, reclaimed, bytes, skippedStores.Count);
    }
}

internal readonly record struct TreeBuildOutputStoreSweepResult(
    long StoredBytes, long BudgetBytes, int Reclaimed, long Bytes, int Skipped)
{
    internal string SummaryLine
    {
        get
        {
            var reason = Bytes > 0 ? FormattableString.Invariant($"tree-output-store:{Bytes}") : "none";
            return FormattableString.Invariant(
                $"{TreeBuildOutputStoreSweep.EventName} stored-bytes={StoredBytes} size-budget-bytes={BudgetBytes} reclaimed={Reclaimed} bytes={Bytes} skipped={Skipped} reclaimed-bytes-by-reason={reason}");
        }
    }
}
