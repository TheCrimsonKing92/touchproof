using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: each run uses its own temporary cache roots and storage-health entries.
public sealed class HostSharedCacheOwnershipTests
{
    private const string SkipReason = "host-shared-cache-owned-by-other-workspace";
    private static readonly DateTimeOffset Now = RetentionReclaimFixture.Now;

    [Fact]
    public void NonOwner_OverBudgetHostCaches_PreservesEveryEntryAndReclaimsNothing()
    {
        using var fixture = new RetentionReclaimFixture();
        var home = OrchestratorHome.Resolve(Path.Combine(fixture.ExecutionDirectory, "other-home"), _ => null);

        var (result, staleRelaunchCache, toolEntries) = RunWithSeededCaches(fixture, home);

        AssertCachesPreserved(result, staleRelaunchCache, toolEntries);
    }

    [Fact]
    public void NonOwner_ReportsOneSkipDecisionPerClassNamingOwnerRoot()
    {
        using var fixture = new RetentionReclaimFixture();
        var ownerRoot = Path.Combine(fixture.ExecutionDirectory, "other-home");
        var home = OrchestratorHome.Resolve(ownerRoot, _ => null);

        var (result, _, _) = RunWithSeededCaches(fixture, home);

        AssertSkipped(result, EvidenceArtifactFamily.RelaunchBuildCaches, ownerRoot);
        AssertSkipped(result, EvidenceArtifactFamily.WorkerBuildScopeToolCaches, ownerRoot);
    }

    [Fact]
    public void UnknownHomeSourceRoot_ReportsOwnerNoneAndEvictsNothing()
    {
        using var fixture = new RetentionReclaimFixture();
        var home = OrchestratorHome.ForInstallRoot(fixture.ExecutionDirectory);

        var (result, staleRelaunchCache, toolEntries) = RunWithSeededCaches(fixture, home);

        AssertSkipped(result, EvidenceArtifactFamily.RelaunchBuildCaches, "none");
        AssertSkipped(result, EvidenceArtifactFamily.WorkerBuildScopeToolCaches, "none");
        AssertCachesPreserved(result, staleRelaunchCache, toolEntries);
    }

    [Fact]
    public void Owner_IdenticalCaches_EvictsStaleRelaunchAndSurplusToolEntries()
    {
        using var fixture = new RetentionReclaimFixture();
        var home = OrchestratorHome.Resolve(fixture.ExecutionDirectory, _ => null);

        var (result, staleRelaunchCache, toolEntries) = RunWithSeededCaches(fixture, home);

        Assert.False(Directory.Exists(staleRelaunchCache));
        var relaunchDecision = Assert.Single(result.Decisions,
            row => row.Family == EvidenceArtifactFamily.RelaunchBuildCaches);
        AssertEvicted(relaunchDecision, staleRelaunchCache, "relaunch-build-cache-evicted");

        Assert.All(toolEntries[..8], entry => Assert.True(File.Exists(Path.Combine(entry, "payload.txt")), entry));
        var surplus = toolEntries[8..];
        Assert.All(surplus, entry => Assert.False(Directory.Exists(entry), entry));
        var toolDecisions = result.Decisions.Where(row => row.Family == EvidenceArtifactFamily.WorkerBuildScopeToolCaches)
            .ToArray();
        Assert.Equal(surplus.Length + 1, toolDecisions.Length);
        var totals = Assert.Single(toolDecisions, row => row.Reason == "worker-build-scope-tool-cache-sweep-totals");
        Assert.Equal(Path.GetDirectoryName(toolEntries[0]), totals.Path);
        Assert.Equal(totals.TotalBytesBefore - toolDecisions.Sum(row => row.BytesReclaimed), totals.TotalBytesAfter);
        foreach (var entry in surplus)
            AssertEvicted(Assert.Single(toolDecisions, row => row.Path == entry), entry,
                "worker-build-scope-tool-cache-evicted");
    }

    [Fact]
    public void NonOwner_AgedUnattributedMtpRun_PreservesRunAndReportsOneSkipDecision()
    {
        using var fixture = new RetentionReclaimFixture();
        var ownerRoot = Path.Combine(fixture.ExecutionDirectory, "other-home");
        var home = OrchestratorHome.Resolve(ownerRoot, _ => null);
        var mtpResultsRoot = Path.Combine(fixture.ExecutionDirectory, "mtp-results");
        var run = WriteAgedUnattributedMtpRun(mtpResultsRoot);

        var (result, _, _) = RunWithSeededCaches(fixture, home, mtpResultsRoot);

        Assert.True(Directory.Exists(run), run);
        AssertSkipped(result, EvidenceArtifactFamily.MtpTestRuns, ownerRoot);
    }

    [Fact]
    public void Owner_IdenticalAgedUnattributedMtpRun_ReclaimsRun()
    {
        using var fixture = new RetentionReclaimFixture();
        var home = OrchestratorHome.Resolve(fixture.ExecutionDirectory, _ => null);
        var mtpResultsRoot = Path.Combine(fixture.ExecutionDirectory, "mtp-results");
        var run = WriteAgedUnattributedMtpRun(mtpResultsRoot);

        var (result, _, _) = RunWithSeededCaches(fixture, home, mtpResultsRoot);

        Assert.False(Directory.Exists(run), run);
        var decision = Assert.Single(result.Decisions, row => row.Family == EvidenceArtifactFamily.MtpTestRuns);
        AssertEvicted(decision, run, "mtp-unattributed-past-age-bound");
    }

    private static string WriteAgedUnattributedMtpRun(string mtpResultsRoot)
    {
        var directory = Path.Combine(mtpResultsRoot, "aged-unattributed-run");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, ".mtp-run-ownership.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            attemptId = "unowned",
            machineName = Environment.MachineName,
            createdAt = Now.AddHours(-50)
        }));
        File.WriteAllBytes(Path.Combine(directory, "payload.bin"), new byte[128]);
        return directory;
    }

    private static (StorageRetentionResult Result, string StaleRelaunchCache, string[] ToolEntries) RunWithSeededCaches(
        RetentionReclaimFixture fixture, OrchestratorHome home, string? mtpResultsRoot = null)
    {
        var relaunchParent = Path.Combine(fixture.ExecutionDirectory, "relaunch-caches");
        var staleRelaunchCache = Path.Combine(relaunchParent, "1111111111111111");
        fixture.WriteAgedFile(Path.Combine(staleRelaunchCache, "payload.txt"), days: 3);

        var toolRoot = Path.Combine(fixture.ExecutionDirectory, "tool-cache");
        var toolEntries = new string[10];
        for (var index = 0; index < toolEntries.Length; index++)
        {
            var entry = Path.Combine(toolRoot, index.ToString("x64"));
            var ageInDays = index < 8 ? 5 : 10;
            fixture.WriteAgedFile(Path.Combine(entry, "payload.txt"), ageInDays);
            Directory.SetLastWriteTimeUtc(entry, Now.AddDays(-ageInDays).UtcDateTime);
            toolEntries[index] = entry;
        }

        var result = StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory,
            fixture.ExecutionDirectory, [], Now,
            mtpResultsRoot: mtpResultsRoot ?? Path.Combine(fixture.ExecutionDirectory, "empty-mtp"),
            storageHealthSnapshotWriter: new StorageHealthSnapshotWriter(entries: []),
            workerBuildScopeToolCacheRoot: toolRoot,
            hostSharedCacheOwnership: HostSharedCacheOwnership.Resolve(home, fixture.ExecutionDirectory),
            relaunchBuildCacheParent: relaunchParent);

        Assert.False(result.Failed);
        return (result, staleRelaunchCache, toolEntries);
    }

    private static void AssertCachesPreserved(StorageRetentionResult result, string staleRelaunchCache,
        string[] toolEntries)
    {
        Assert.True(File.Exists(Path.Combine(staleRelaunchCache, "payload.txt")), staleRelaunchCache);
        Assert.All(toolEntries, entry => Assert.True(File.Exists(Path.Combine(entry, "payload.txt")), entry));
        Assert.All(result.Decisions.Where(row =>
                row.Family is EvidenceArtifactFamily.RelaunchBuildCaches or EvidenceArtifactFamily.WorkerBuildScopeToolCaches),
            row => Assert.Equal(0L, row.BytesReclaimed));
    }

    private static void AssertSkipped(StorageRetentionResult result, EvidenceArtifactFamily family, string owner)
    {
        var decision = Assert.Single(result.Decisions, row => row.Family == family);
        Assert.Equal(EvidenceRetentionAction.Preserved, decision.Action);
        Assert.Equal(SkipReason, decision.Reason);
        Assert.Equal(owner, decision.Path);
        Assert.Equal(0L, decision.BytesReclaimed);
    }

    private static void AssertEvicted(EvidenceRetentionDecision decision, string path, string reason)
    {
        Assert.Equal(path, decision.Path);
        Assert.Equal(EvidenceRetentionAction.Deleted, decision.Action);
        Assert.Equal(reason, decision.Reason);
        Assert.True(decision.BytesReclaimed > 0);
    }
}
