using System.Security.AccessControl;
using System.Security.Principal;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each pass owns its storage root, registry, cache, and walker observers.
public sealed class TerminalBuildRootRetentionCachedSizeTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("retention-cache-");
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private DotnetBuildStorageRoot Storage => new(Path.Combine(_temp.FullName, "isolated"));

    [Fact]
    public void BudgetPass_UnchangedCache_SkipsNonTerminalWalkAndMeasuresReclaimedRootOnce()
    {
        AssertBudgetPass(invalidateNonTerminal: false);
    }

    [Fact]
    public void BudgetPass_InvalidatedNonTerminalCache_WalksNonTerminalRootOnce()
    {
        AssertBudgetPass(invalidateNonTerminal: true);
    }

    [Fact]
    public void BudgetPass_StaleCacheAndIncompleteLiveMeasurement_KeepsRootWithExistingReason()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows directory ACLs.");
        if (!OperatingSystem.IsWindows()) return;

        var terminal = CreateRoot("22222222000000000000000000000000", GoalStatus.Completed);
        var denied = Directory.CreateDirectory(Path.Combine(terminal.Path, "denied"));
        File.WriteAllBytes(Path.Combine(denied.FullName, "payload.bin"), new byte[32]);

        var traversals = new List<string>();
        var enumerations = new List<string>();
        var walker = new DirectorySizeWalker(traversals.Add, enumerations.Add);
        using var cache = new BuildRootRetainedByteCache(walker);
        var measure = cache.ForStorage(Storage);
        Assert.NotNull(measure);
        var cached = measure(terminal.Path);
        Assert.True(cached.Complete);
        Assert.True(cached.Bytes > 0);
        traversals.Clear();
        enumerations.Clear();

        var access = denied.GetAccessControl(AccessControlSections.Access);
        var original = access.GetSecurityDescriptorBinaryForm();
        using var identity = WindowsIdentity.GetCurrent();
        access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ListDirectory,
            AccessControlType.Deny));
        var reclaimFolder = Path.Combine(Storage.RootPath, "goal-root-reclaim");
        try
        {
            denied.SetAccessControl(access);
            Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(denied.FullName));

            // Model an in-flight watcher notification with the real, previously cached sample.
            var result = Retention(path =>
            {
                Assert.Equal(terminal.Path, path);
                return cached;
            }, walker).Run([terminal.Fact], retentionDays: 0, maxReclaims: 1, maxBytes: 0);

            Assert.Equal(terminal.Path, Assert.Single(traversals));
            Assert.Contains(denied.FullName, enumerations);
            Assert.Empty(result.ReclaimedRoots);
            Assert.Equal(0, result.ReclaimedCount);
            Assert.Equal(0L, result.BytesReclaimed);
            Assert.True(Directory.Exists(denied.FullName));
            if (Directory.Exists(reclaimFolder))
                Assert.Empty(Directory.EnumerateFileSystemEntries(reclaimFolder));
            var kept = Assert.Single(result.Targets);
            Assert.Equal(BuildRootReclaimOutcome.Kept, kept.Outcome);
            Assert.Equal("not-eligible", kept.Reason);
            Assert.Equal(cached.TargetSize, (kept.FileCount, kept.ByteCount));
            Assert.Equal(cached.Bytes, result.RetainedBytes.GoalRootBytes);
        }
        finally
        {
            access.SetSecurityDescriptorBinaryForm(original, AccessControlSections.Access);
            var detached = new DirectoryInfo(Path.Combine(reclaimFolder,
                $"{Path.GetFileName(terminal.Path)}-{Now.UtcTicks}", denied.Name));
            if (denied.Exists) denied.SetAccessControl(access);
            else if (detached.Exists) detached.SetAccessControl(access);
        }
    }

    private void AssertBudgetPass(bool invalidateNonTerminal)
    {
        var active = CreateRoot("11111111000000000000000000000000", GoalStatus.Active);
        var terminal = CreateRoot("22222222000000000000000000000000", GoalStatus.Completed);
        var activeDirectories = TreeDirectories(active.Path);
        var terminalDirectories = TreeDirectories(terminal.Path);

        var traversals = new List<string>();
        var enumerations = new List<string>();
        var walker = new DirectorySizeWalker(traversals.Add, enumerations.Add);
        using var cache = new BuildRootRetainedByteCache(walker);
        var measure = cache.ForStorage(Storage);
        Assert.NotNull(measure);
        var activeSample = measure(active.Path);
        var terminalSample = measure(terminal.Path);
        Assert.True(activeSample.Complete);
        Assert.True(terminalSample.Complete);
        Assert.True(activeSample.Bytes > 0);
        Assert.True(terminalSample.Bytes > 0);
        Assert.Equal(new[] { active.Path, terminal.Path }, traversals);

        const int addedBytes = 19;
        if (invalidateNonTerminal)
        {
            var originalWriteTime = Directory.GetLastWriteTimeUtc(active.Path);
            File.WriteAllBytes(Path.Combine(active.Path, "cache-invalidated.bin"), new byte[addedBytes]);
            // Invalidate synchronously even if the file system watcher has not delivered an event.
            Directory.SetLastWriteTimeUtc(active.Path, originalWriteTime.AddMinutes(-5));
            Assert.NotEqual(originalWriteTime, Directory.GetLastWriteTimeUtc(active.Path));
        }
        traversals.Clear();
        enumerations.Clear();

        var result = Retention(measure, walker).Run([active.Fact, terminal.Fact],
            retentionDays: 0, maxReclaims: 1, maxBytes: 0);

        string[] expectedTraversals = invalidateNonTerminal ? [active.Path, terminal.Path] : [terminal.Path];
        Assert.Equal(expectedTraversals, traversals);
        var expectedDirectories = invalidateNonTerminal
            ? activeDirectories.Concat(terminalDirectories)
            : terminalDirectories;
        Assert.Equal(expectedDirectories.Order(StringComparer.Ordinal), enumerations.Order(StringComparer.Ordinal));
        Assert.Equal(terminal.Path, Assert.Single(result.ReclaimedRoots));
        Assert.True(Directory.Exists(active.Path));
        Assert.False(Directory.Exists(terminal.Path));
        Assert.Equal(1, result.Skipped[TerminalBuildRootSkipReason.GoalNotTerminal]);
        var reclaimed = Assert.Single(result.Targets);
        Assert.Equal(BuildRootReclaimOutcome.Reclaimed, reclaimed.Outcome);
        Assert.Equal("size-budget", reclaimed.Reason);
        Assert.Equal(terminalSample.TargetSize, (reclaimed.FileCount, reclaimed.ByteCount));
        var retainedBytes = activeSample.Bytes + (invalidateNonTerminal ? addedBytes : 0);
        Assert.Equal(retainedBytes, result.RetainedBytes.GoalRootBytes);
        Assert.Equal(retainedBytes, result.RetainedBytes.NotTerminalBytes);
    }

    private static string[] TreeDirectories(string root) =>
        [root, .. Directory.GetDirectories(root, "*", SearchOption.AllDirectories)];

    private (string Path, StoredGoalRetentionFact Fact) CreateRoot(string id, GoalStatus status)
    {
        var root = DotnetBuildEnvironmentManager.CreateAttempt(new GoalId(id), "acceptance",
            storageRoot: Storage, repositoryRoot: Path.Combine(_temp.FullName, "repo")).RootPath;
        var nested = Directory.CreateDirectory(Path.Combine(root, "nested", "deep"));
        File.WriteAllBytes(Path.Combine(nested.FullName, "payload.bin"), new byte[64]);
        return (root, new(id, status, Now));
    }

    private TerminalBuildRootRetention Retention(
        Func<string, TerminalBuildRootRetainedBytes.Measurement> measure, DirectorySizeWalker walker)
    {
        var database = Path.Combine(_temp.FullName, "state.db");
        StateDbMigrations.EnsureUpToDate(database);
        return new(Storage, new OwnedRunRootRegistry(database),
            TerminalBuildRootOwnerIdentity.FromRunningProbe(_ => false), new FixedTimeProvider(), measure, walker);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
