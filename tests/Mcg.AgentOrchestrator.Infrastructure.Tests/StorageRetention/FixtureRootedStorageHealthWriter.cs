using System.Globalization;
using Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class FixtureRootedStorageHealthWriter
{
    internal FixtureRootedStorageHealthWriter(
        string fixtureRoot,
        Action<IReadOnlyList<string>, StorageHealthMeasurement.Report>? onMeasurement = null)
    {
        var root = Path.GetFullPath(fixtureRoot);
        Entries = OrchestratorArtifactRegistry.ForStorageHealth(null)
            .Select((entry, index) =>
            {
                if (entry.ExternalRoot is null)
                    return entry;

                var externalRoot = Path.Combine(root, "storage-health-external-roots",
                    index.ToString(CultureInfo.InvariantCulture));
                return entry with { ExternalRoot = () => externalRoot };
            })
            .ToArray();

        // Publish captures exceptions as decisions. Validate here so an invalid fixture fails directly.
        AssertExternalRootsInside(root, Entries);
        Writer = new StorageHealthSnapshotWriter((directory, entries) =>
        {
            var roots = AssertExternalRootsInside(root, entries);
            var report = StorageHealthMeasurement.Build(directory, entries);
            onMeasurement?.Invoke(roots, report);
            return report;
        }, Entries);
    }

    internal IReadOnlyList<OrchestratorArtifactRegistry.Entry> Entries { get; }
    internal StorageHealthSnapshotWriter Writer { get; }

    internal static StorageRetentionResult RunRetentionSweep(
        RetentionReclaimFixture fixture,
        StorageRetentionReclaimOptions? options,
        params StorageRetentionGoal[] goals) =>
        StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory,
            fixture.ExecutionDirectory, goals, RetentionReclaimFixture.Now,
            mtpResultsRoot: Path.Combine(fixture.ExecutionDirectory, "empty-mtp"), reclaimOptions: options,
            storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(fixture.ExecutionDirectory).Writer);

    internal static IReadOnlyList<string> AssertExternalRootsInside(
        string fixtureRoot, IReadOnlyList<OrchestratorArtifactRegistry.Entry> entries)
    {
        var roots = new List<string>();
        foreach (var entry in entries)
        {
            if (entry.ExternalRoot is not { } resolveRoot)
                continue;

            var root = resolveRoot();
            var fullRoot = Path.GetFullPath(root);
            var relative = Path.GetRelativePath(fixtureRoot, fullRoot);
            Assert.True(relative is not ("." or "..") && !Path.IsPathRooted(relative)
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal),
                $"External root '{root}' is outside its fixture '{fixtureRoot}'.");

            var path = Path.GetFullPath(fixtureRoot);
            foreach (var segment in relative.Split(Path.DirectorySeparatorChar))
            {
                path = Path.Combine(path, segment);
                try
                {
                    Assert.False(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint),
                        $"External root '{root}' passes through reparse point '{path}'.");
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // The whole path was checked above. Missing components cannot contain links.
                    break;
                }
            }

            roots.Add(fullRoot);
        }

        return roots;
    }
}

internal sealed record RetentionSweepDirectories(string LogDirectory, string OrchestratorDirectory, string ExecutionDirectory);
