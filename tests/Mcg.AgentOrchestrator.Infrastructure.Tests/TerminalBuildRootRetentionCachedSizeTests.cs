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
    private string Db => Path.Combine(_temp.FullName, "state.db");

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
    public void BudgetPasses_NotTerminalRoot_WalkedAtMostOnceAndBytesReportedOnBothPasses()
    {
        var active = CreateRoot("11111111000000000000000000000000", GoalStatus.Active);
        var expectedBytes = TreeBytes(active.Path);
        var traversals = new List<string>();
        var walker = new DirectorySizeWalker(traversals.Add);
        for (var pass = 0; pass < 2; pass++)
        {
            var result = Run(Retention(path => TerminalBuildRootRetainedBytes.Measure(path, walker), walker),
                [active.Fact], pass == 0 ? [active.Path] : []);

            Assert.Empty(result.ReclaimedRoots);
            Assert.Equal(expectedBytes, result.RetainedBytes.NotTerminalBytes);
            Assert.Equal(expectedBytes, result.RetainedBytes.GoalRootBytes);
            Assert.Contains(FormattableString.Invariant($" retained-not-terminal-bytes={expectedBytes} "), result.SummaryLine);
        }

        Assert.Equal(active.Path, Assert.Single(traversals));
    }

    [Fact]
    public void BudgetPasses_TerminalCandidateWalkedLiveBeforeDetach_RegisteredRootNotRewalked()
    {
        var terminal = CreateRoot("11111111000000000000000000000000", GoalStatus.Completed);
        var registered = CreateRoot("22222222000000000000000000000000", GoalStatus.Completed);
        var terminalBytes = TreeBytes(terminal.Path);
        var registeredBytes = TreeBytes(registered.Path);
        var registry = Registry();
        registry.Register(registered.Path, OwnedRunRootPurpose.RunAttempt,
            new SpawnProcessIdentity(999999, Now, Path.Combine(_temp.FullName, "dotnet.exe")),
            registered.Fact.GoalId, null, Now);
        var traversals = new List<(string Root, bool Exists)>();
        var walker = new DirectorySizeWalker(path => traversals.Add((path, Directory.Exists(path))));
        var retention = Retention(path => TerminalBuildRootRetainedBytes.Measure(path, walker), walker, registry);
        var first = Run(retention, [terminal.Fact, registered.Fact], [terminal.Path, registered.Path]);

        Assert.Equal(new[] { (terminal.Path, true), (registered.Path, true), (terminal.Path, true) }, traversals);
        Assert.Equal(terminal.Path, Assert.Single(first.ReclaimedRoots));
        Assert.Equal(terminalBytes, first.BytesReclaimed);
        Assert.False(Directory.Exists(terminal.Path));
        var reclaimed = Assert.Single(first.Targets, target => target.Outcome == BuildRootReclaimOutcome.Reclaimed);
        Assert.Equal("size-budget", reclaimed.Reason);
        Assert.Equal(registeredBytes, first.RetainedBytes.RegisteredOwnerBytes);

        traversals.Clear();
        var second = Run(retention, [terminal.Fact, registered.Fact], [registered.Path]);

        Assert.Empty(traversals);
        Assert.Empty(second.ReclaimedRoots);
        Assert.True(Directory.Exists(registered.Path));
        Assert.Equal(registeredBytes, second.RetainedBytes.RegisteredOwnerBytes);
        Assert.Equal(registeredBytes, second.RetainedBytes.GoalRootBytes);
        var kept = Assert.Single(second.Targets);
        Assert.Equal(BuildRootReclaimOutcome.Kept, kept.Outcome);
        Assert.Equal(registeredBytes, kept.ByteCount);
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
            var result = Run(Retention(path =>
            {
                Assert.Equal(terminal.Path, path);
                return cached;
            }, walker), [terminal.Fact], [terminal.Path]);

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

        var index = GoalBuildRootFixture.IndexExistingRoots(Db, Storage);
        if (!invalidateNonTerminal)
            index.RecordSize(Assert.Single(index.ReadAll(Storage), row => row.RootPath == active.Path), activeSample);
        var result = Run(Retention(measure, walker), [active.Fact, terminal.Fact], [active.Path, terminal.Path]);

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

    private static long TreeBytes(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .Sum(path => new FileInfo(path).Length);

    private (string Path, StoredGoalRetentionFact Fact) CreateRoot(string id, GoalStatus status)
    {
        var root = DotnetBuildEnvironmentManager.CreateAttempt(new GoalId(id), "acceptance",
            storageRoot: Storage, repositoryRoot: Path.Combine(_temp.FullName, "repo")).RootPath;
        var nested = Directory.CreateDirectory(Path.Combine(root, "nested", "deep"));
        File.WriteAllBytes(Path.Combine(nested.FullName, "payload.bin"), new byte[64]);
        return (root, new(id, status, Now));
    }

    private TerminalBuildRootRetention Retention(
        Func<string, TerminalBuildRootRetainedBytes.Measurement>? measure, DirectorySizeWalker walker,
        OwnedRunRootRegistry? registry = null) =>
        new(Storage, registry ?? Registry(), TerminalBuildRootOwnerIdentity.FromRunningProbe(_ => false),
            new FixedTimeProvider(), measure, walker);

    private TerminalBuildRootRetentionResult Run(TerminalBuildRootRetention retention,
        IReadOnlyList<StoredGoalRetentionFact> facts, string[] selectedRoots)
    {
        var index = GoalBuildRootFixture.IndexExistingRoots(Db, Storage);
        return retention.Run(facts, retentionDays: 0, maxReclaims: 1, maxBytes: 0,
            index, index.ReadAll(Storage), selectedRoots.ToHashSet(GoalBuildRootIndex.PathComparer),
            SystemGoalBuildRootFileSystem.Instance);
    }

    private OwnedRunRootRegistry Registry()
    {
        StateDbMigrations.EnsureUpToDate(Db);
        return new(Db);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
