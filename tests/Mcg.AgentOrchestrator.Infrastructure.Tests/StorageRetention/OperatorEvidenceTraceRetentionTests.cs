using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Xunit;

// Parallel-safe: each test owns its fixture tree, including any links and locks.
public sealed class OperatorEvidenceTraceRetentionTests : IDisposable
{
    private readonly RetentionReclaimFixture fixture = new();
    private static DateTimeOffset Now => RetentionReclaimFixture.Now;
    private string Root => Path.Combine(fixture.OrchestratorDirectory, "operator-evidence");

    public void Dispose() => fixture.Dispose();

    [Fact]
    public void RanksTracesAndReclaimsTracesPastAgeOutsideNewestTwo()
    {
        var first = Write("first.etl", 1, 11);
        var second = Write("second.etl", 2, 13);
        var nested = Write("nested/third.ETL", 8, 17);
        var oldest = Write("fourth.etl", 20, 19);

        var decisions = Sweep();

        Assert.Equal(4, decisions.Count);
        AssertDecision(decisions, first, EvidenceRetentionAction.Preserved, "newest");
        AssertDecision(decisions, second, EvidenceRetentionAction.Preserved, "newest");
        AssertDecision(decisions, nested, EvidenceRetentionAction.Deleted, "past-age", 17, 17);
        AssertDecision(decisions, oldest, EvidenceRetentionAction.Deleted, "past-age", 19, 19);
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.False(File.Exists(nested));
        Assert.False(File.Exists(oldest));
    }

    [Fact]
    public void PreservesTraceWithinAgeRankedBelowNewestTwo()
    {
        Write("first.etl", 1);
        Write("second.etl", 2);
        var third = Write("third.etl", 5);
        var boundary = Write("boundary.etl", 7);

        var decisions = Sweep();

        AssertDecision(decisions, third, EvidenceRetentionAction.Preserved, "within-age");
        AssertDecision(decisions, boundary, EvidenceRetentionAction.Preserved, "within-age");
        Assert.True(File.Exists(third));
        Assert.True(File.Exists(boundary));
    }

    [Fact]
    public void LeavesNonTraceFilesAndSourceWrittenSubtreesUntouched()
    {
        Write("first.etl", 1);
        Write("second.etl", 2);
        var untouched = new List<string> { Write("notes.txt", 30) };
        foreach (var folder in new[] { "control-receipts", "efficiency-outcomes", "checkpoint-conflicts" })
        {
            untouched.Add(Write(Path.Combine(folder, "record.json"), 30));
            untouched.Add(Write(Path.Combine(folder, "trace.etl"), 30));
        }

        var decisions = Sweep();

        Assert.Equal(2, decisions.Count);
        foreach (var path in untouched)
        {
            Assert.True(File.Exists(path), path);
            Assert.DoesNotContain(decisions, decision => decision.Path == path);
        }
    }

    [Fact]
    public void PreservesReparsePointTrace()
    {
        var target = Write("target.bin", 30, 23);
        var link = Path.Combine(Root, "link.etl");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // DirectoryLinkCapability is not linked into the storage retention test project.
            Assert.Skip($"capability-unavailable:directory-link: {ex.Message}");
        }
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);

        var decisions = Sweep();

        Assert.Single(decisions);
        AssertDecision(decisions, link, EvidenceRetentionAction.Preserved, "reparse-point");
        Assert.True(File.Exists(link));
        Assert.Equal(new byte[23], File.ReadAllBytes(target));
    }

    [Fact]
    public void DefersLockedTraceWithAttemptedBytes()
    {
        Write("first.etl", 1);
        Write("second.etl", 2);
        var locked = Write("locked.etl", 30, 29);
        using var stream = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);

        var decisions = Sweep();

        AssertDecision(decisions, locked, EvidenceRetentionAction.DeferredLocked, "locked", 29);
        Assert.True(File.Exists(locked));
    }

    [Fact]
    public void MissingOperatorEvidenceDirectoryAddsNoDecision()
    {
        Assert.False(Directory.Exists(Root));
        Assert.Empty(Sweep());
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void FullRetentionSweepIncludesOperatorEvidenceTraceDecision()
    {
        var goal = fixture.Goal("11111111", GoalStatus.Completed) with { TerminalAt = Now.AddDays(-4) };
        Write("first.etl", 1);
        Write("second.etl", 2);
        var aged = Write("aged.etl", 20, 31);

        var result = StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory,
            fixture.ExecutionDirectory, [goal], Now, mtpResultsRoot: Path.Combine(fixture.ExecutionDirectory, "empty-mtp"),
            storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(fixture.ExecutionDirectory).Writer,
            hostSharedCacheOwnership: new(false, null));

        Assert.DoesNotContain(result.Decisions, decision => decision.Action == EvidenceRetentionAction.Failed);
        AssertDecision(result.Decisions, aged, EvidenceRetentionAction.Deleted, "past-age", 31, 31);
        Assert.False(File.Exists(aged));
    }

    private string Write(string name, int days, int bytes = 1)
    {
        var path = Path.GetFullPath(Path.Combine(Root, name));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, Now.AddDays(-days).UtcDateTime);
        return path;
    }

    private List<EvidenceRetentionDecision> Sweep()
    {
        var decisions = new List<EvidenceRetentionDecision>();
        OperatorEvidenceTraceRetention.Sweep(fixture.OrchestratorDirectory, Now, decisions);
        return decisions;
    }

    private static void AssertDecision(IEnumerable<EvidenceRetentionDecision> decisions, string path,
        EvidenceRetentionAction action, string reason, long attempted = 0, long reclaimed = 0)
    {
        var decision = Assert.Single(decisions, item => item.Path == path);
        Assert.Equal(EvidenceArtifactFamily.OperatorEvidenceTraces, decision.Family);
        Assert.Equal(action, decision.Action);
        Assert.Equal("operator-evidence-trace-" + reason, decision.Reason);
        Assert.Equal(attempted, decision.BytesAttempted);
        Assert.Equal(reclaimed, decision.BytesReclaimed);
    }
}
