using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Xunit;

// Parallel-safe: all backup and junction paths belong to private fixture roots.
public sealed class PreUpgradeBackupRetentionTests
{
    [Fact]
    public void KeepsNewestTwoOldDirectoriesAndBreaksTiesByOrdinalName()
    {
        using var fixture = new RetentionReclaimFixture();
        var stamp = RetentionReclaimFixture.Now.AddDays(-30);
        var third = CreateBackup(fixture, stamp, "z");
        var second = CreateBackup(fixture, stamp, "b");
        var first = CreateBackup(fixture, stamp, "A");
        Directory.SetLastWriteTimeUtc(third, RetentionReclaimFixture.Now.UtcDateTime);
        Directory.SetLastWriteTimeUtc(first, stamp.AddDays(-1).UtcDateTime);

        var decisions = Sweep(fixture);

        Assert.Collection(decisions,
            decision => AssertDecision(decision, first, EvidenceRetentionAction.Preserved, "pre-upgrade-backup-newest"),
            decision => AssertDecision(decision, second, EvidenceRetentionAction.Preserved, "pre-upgrade-backup-newest"),
            decision => AssertDecision(decision, third, EvidenceRetentionAction.Deleted, "pre-upgrade-backup-past-age"));
        Assert.True(Directory.Exists(first));
        Assert.True(Directory.Exists(second));
        Assert.False(Directory.Exists(third));
    }

    [Fact]
    public void ReclaimsPastAgeDirectoryAndCountsNestedFileBytes()
    {
        using var fixture = new RetentionReclaimFixture();
        var pastAge = CreateReclaimableBackup(fixture);
        var nested = Directory.CreateDirectory(Path.Combine(pastAge, "nested"));
        File.WriteAllBytes(Path.Combine(pastAge, "state.db"), new byte[19]);
        File.WriteAllBytes(Path.Combine(nested.FullName, "run-events.db"), new byte[23]);

        var decisions = Sweep(fixture);

        Assert.Equal(3, decisions.Count);
        var deleted = Assert.Single(decisions, decision => decision.Action == EvidenceRetentionAction.Deleted);
        AssertDecision(deleted, pastAge, EvidenceRetentionAction.Deleted, "pre-upgrade-backup-past-age", 42);
        Assert.False(Directory.Exists(pastAge));
    }

    [Fact]
    public void PreservesYoungerThanThreeDaysAndReclaimsAtExactBoundary()
    {
        using var fixture = new RetentionReclaimFixture();
        var now = RetentionReclaimFixture.Now;
        var newest = CreateBackup(fixture, now.AddDays(2));
        var next = CreateBackup(fixture, now.AddDays(1));
        var future = CreateBackup(fixture, now.AddSeconds(1));
        var recent = CreateBackup(fixture, now.AddDays(-3).AddSeconds(1));
        var boundary = CreateBackup(fixture, now.AddDays(-3));

        var decisions = Sweep(fixture, now.ToOffset(TimeSpan.FromHours(5)));

        Assert.Collection(decisions,
            decision => AssertDecision(decision, newest, EvidenceRetentionAction.Preserved, "pre-upgrade-backup-newest"),
            decision => AssertDecision(decision, next, EvidenceRetentionAction.Preserved, "pre-upgrade-backup-newest"),
            decision => AssertDecision(decision, future, EvidenceRetentionAction.Preserved, "pre-upgrade-backup-within-age"),
            decision => AssertDecision(decision, recent, EvidenceRetentionAction.Preserved, "pre-upgrade-backup-within-age"),
            decision => AssertDecision(decision, boundary, EvidenceRetentionAction.Deleted, "pre-upgrade-backup-past-age"));
        Assert.True(Directory.Exists(future));
        Assert.True(Directory.Exists(recent));
        Assert.False(Directory.Exists(boundary));
    }

    [Fact]
    public void DefersLockedDirectoryAndLeavesAllContents()
    {
        using var fixture = new RetentionReclaimFixture();
        var pastAge = CreateReclaimableBackup(fixture);
        var older = CreateBackup(fixture, RetentionReclaimFixture.Now.AddDays(-20));
        var nested = Directory.CreateDirectory(Path.Combine(pastAge, "nested"));
        var unlocked = Path.Combine(pastAge, "state.db");
        var locked = Path.Combine(nested.FullName, "run-events.db");
        File.WriteAllBytes(unlocked, new byte[7]);
        File.WriteAllBytes(locked, new byte[13]);

        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var decisions = Sweep(fixture);

            Assert.Equal(4, decisions.Count);
            var deferred = Assert.Single(decisions, decision => decision.Path == pastAge);
            AssertDecision(deferred, pastAge, EvidenceRetentionAction.DeferredLocked, "pre-upgrade-backup-locked");
            Assert.NotNull(deferred.FailureExceptionType);
            Assert.Equal(20, deferred.BytesAttempted);
            Assert.True(File.Exists(unlocked));
            Assert.True(File.Exists(locked));
            AssertDecision(Assert.Single(decisions, decision => decision.Path == older), older,
                EvidenceRetentionAction.Deleted, "pre-upgrade-backup-past-age");
            Assert.False(Directory.Exists(older));
        }
    }

    [Fact]
    public void PreservesNonmatchingEntriesAndUnreadableStamps()
    {
        using var fixture = new RetentionReclaimFixture();
        Assert.Empty(Sweep(fixture));

        var backups = Directory.CreateDirectory(BackupsPath(fixture));
        var file = Path.Combine(backups.FullName, "pre-upgrade-20260101T000000Z-file");
        File.WriteAllText(file, "loose file");
        var nonmatching = new[] { "Pre-upgrade-20260101T000000Z-upper", "pre-upgrade-20260101T000000Z-", "manual" }
            .Select(name => Directory.CreateDirectory(Path.Combine(backups.FullName, name)).FullName).ToArray();
        var unreadable = Directory.CreateDirectory(Path.Combine(backups.FullName, "pre-upgrade-20261341T000000Z-unreadable"));

        var decisions = Sweep(fixture);

        Assert.Equal(5, decisions.Count);
        foreach (var path in nonmatching.Append(file))
            AssertDecision(Assert.Single(decisions, decision => decision.Path == path), path,
                EvidenceRetentionAction.Preserved, "pre-upgrade-backup-nonmatching");
        AssertDecision(Assert.Single(decisions, decision => decision.Path == unreadable.FullName), unreadable.FullName,
            EvidenceRetentionAction.Preserved, "pre-upgrade-backup-stamp-unreadable");
        Assert.Equal("loose file", File.ReadAllText(file));
        Assert.All(nonmatching.Append(unreadable.FullName), path => Assert.True(Directory.Exists(path), path));
    }

    [Fact]
    public async Task ReclaimsNestedJunctionWithoutTouchingItsTarget()
    {
        using var fixture = new RetentionReclaimFixture();
        var pastAge = CreateReclaimableBackup(fixture);
        var link = Path.Combine(pastAge, "junction");
        var (target, targetFile) = CreateJunctionTarget(fixture);
        File.WriteAllBytes(Path.Combine(pastAge, "state.db"), new byte[11]);

        await CreateJunction(link, target);
        var decisions = Sweep(fixture);

        AssertDecision(Assert.Single(decisions, decision => decision.Path == pastAge), pastAge,
            EvidenceRetentionAction.Deleted, "pre-upgrade-backup-past-age", 11);
        Assert.False(Directory.Exists(link));
        Assert.False(Directory.Exists(pastAge));
        Assert.True(Directory.Exists(target));
        Assert.Equal("outside backups", File.ReadAllText(targetFile));
    }

    [Fact]
    public async Task PreservesTopLevelJunctionAndExcludesItFromRanking()
    {
        using var fixture = new RetentionReclaimFixture();
        var old = CreateReclaimableBackup(fixture);
        var link = BackupPath(fixture, RetentionReclaimFixture.Now.AddDays(-4), "junction");
        var (target, targetFile) = CreateJunctionTarget(fixture);

        try
        {
            await CreateJunction(link, target);
            var decisions = Sweep(fixture);

            Assert.Equal(4, decisions.Count);
            Assert.Equal(2, decisions.Count(decision => decision.Reason == "pre-upgrade-backup-newest"));
            AssertDecision(Assert.Single(decisions, decision => decision.Path == link), link,
                EvidenceRetentionAction.Preserved, "pre-upgrade-backup-reparse-point");
            AssertDecision(Assert.Single(decisions, decision => decision.Path == old), old,
                EvidenceRetentionAction.Deleted, "pre-upgrade-backup-past-age");
            Assert.True(Directory.Exists(link));
            Assert.Equal("outside backups", File.ReadAllText(targetFile));
        }
        finally
        {
            if (new DirectoryInfo(link).LinkTarget is not null)
                Directory.Delete(link);
        }
    }

    [Fact]
    public void MaintenanceRunLeavesNewestTwoAndCountsReclaimedBytes()
    {
        using var baseline = new RetentionReclaimFixture();
        using var fixture = new RetentionReclaimFixture();
        foreach (var candidate in new[] { baseline, fixture })
            candidate.WriteAgedFile(Path.Combine(candidate.LogDirectory, "operator-loop-old.out.log"), 30);

        var now = RetentionReclaimFixture.Now;
        var newest = CreateBackup(fixture, now.AddDays(-5));
        var next = CreateBackup(fixture, now.AddDays(-6));
        var old = CreateBackup(fixture, now.AddDays(-8));
        var oldest = CreateBackup(fixture, now.AddDays(-10));
        File.WriteAllBytes(Path.Combine(old, "state.db"), new byte[29]);
        File.WriteAllBytes(Path.Combine(oldest, "state.db"), new byte[31]);

        var baselineResult = RunMaintenance(baseline);
        var result = RunMaintenance(fixture);

        Assert.Equal(new[] { next, newest }, Directory.GetFileSystemEntries(BackupsPath(fixture)).Order(StringComparer.Ordinal));
        var backups = result.Decisions.Where(decision => decision.Family == EvidenceArtifactFamily.BackupCopies).ToArray();
        Assert.Collection(backups,
            decision => AssertDecision(decision, newest, EvidenceRetentionAction.Preserved, "pre-upgrade-backup-newest"),
            decision => AssertDecision(decision, next, EvidenceRetentionAction.Preserved, "pre-upgrade-backup-newest"),
            decision => AssertDecision(decision, old, EvidenceRetentionAction.Deleted, "pre-upgrade-backup-past-age", 29),
            decision => AssertDecision(decision, oldest, EvidenceRetentionAction.Deleted, "pre-upgrade-backup-past-age", 31));
        Assert.Equal(60, backups.Sum(decision => decision.BytesReclaimed));
        Assert.Equal(baselineResult.Decisions.Sum(d => d.BytesReclaimed) + 60, result.Decisions.Sum(d => d.BytesReclaimed));
        Assert.Equal(OtherDecisions(baseline, baselineResult), OtherDecisions(fixture, result));
    }

    [Fact]
    public void RegistryDescribesThePreUpgradeBackupPolicy()
    {
        var entry = Assert.IsType<OrchestratorArtifactRegistry.Entry>(OrchestratorArtifactRegistry.Classify("backups"));
        Assert.Equal(OrchestratorArtifactRegistry.RetentionKind.KeepDays, entry.Retention);
        Assert.Equal(TimeSpan.FromDays(3), entry.RetentionAge);
        Assert.Equal("pre-upgrade-<UTC stamp>-<commit> directories keep the newest 2 and any younger than 3 days; older directories are reclaimed by PreUpgradeBackupRetention; other entries are not swept.", entry.Note);
    }

    private static string BackupsPath(RetentionReclaimFixture fixture) => Path.Combine(fixture.OrchestratorDirectory, "backups");

    private static string BackupPath(RetentionReclaimFixture fixture, DateTimeOffset stamp, string commit) =>
        Path.Combine(BackupsPath(fixture), $"pre-upgrade-{stamp.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}-{commit}");

    private static string CreateBackup(RetentionReclaimFixture fixture, DateTimeOffset stamp, string commit = "commit") =>
        Directory.CreateDirectory(BackupPath(fixture, stamp, commit)).FullName;

    private static string CreateReclaimableBackup(RetentionReclaimFixture fixture)
    {
        CreateBackup(fixture, RetentionReclaimFixture.Now.AddDays(-5));
        CreateBackup(fixture, RetentionReclaimFixture.Now.AddDays(-6));
        return CreateBackup(fixture, RetentionReclaimFixture.Now.AddDays(-10));
    }

    private static (string Directory, string File) CreateJunctionTarget(RetentionReclaimFixture fixture)
    {
        var target = Directory.CreateDirectory(Path.Combine(fixture.ExecutionDirectory, "outside"));
        var targetFile = Path.Combine(target.FullName, "outside.txt");
        File.WriteAllText(targetFile, "outside backups");
        return (target.FullName, targetFile);
    }

    private static async Task CreateJunction(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("mklink /J requires Windows.");
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            WorkingDirectory = target,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "/d", "/c", "mklink", "/J", link, target }
        };
        start.Environment.Clear();
        start.Environment["SystemRoot"] = Path.GetDirectoryName(Environment.SystemDirectory)!;
        try
        {
            var result = await CliChildProcessRunner.RunAsync(start);
            Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        }
        catch (Win32Exception ex) { Assert.Skip($"mklink /J could not start: {ex.Message}"); }
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
    }

    private static List<EvidenceRetentionDecision> Sweep(RetentionReclaimFixture fixture, DateTimeOffset? now = null)
    {
        var decisions = new List<EvidenceRetentionDecision>();
        PreUpgradeBackupRetention.Sweep(fixture.OrchestratorDirectory, now ?? RetentionReclaimFixture.Now, decisions);
        return decisions;
    }

    private static StorageRetentionResult RunMaintenance(RetentionReclaimFixture fixture) =>
        StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory, fixture.ExecutionDirectory,
            [fixture.Goal(RetentionReclaimFixture.CompletedId, GoalStatus.Completed)], RetentionReclaimFixture.Now,
            mtpResultsRoot: Path.Combine(fixture.ExecutionDirectory, "empty-mtp"),
            storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(
                fixture.ExecutionDirectory, fixture.RecordStorageHealthMeasurement).Writer,
            hostSharedCacheOwnership: new(false, null));

    private static void AssertDecision(EvidenceRetentionDecision decision, string path,
        EvidenceRetentionAction action, string reason, long reclaimed = 0)
    {
        Assert.Equal(EvidenceArtifactFamily.BackupCopies, decision.Family);
        Assert.Equal(path, decision.Path);
        Assert.Null(decision.GoalId);
        Assert.Equal(EvidenceOwnerResolution.Unrecorded, decision.OwnerResolution);
        Assert.Equal(action, decision.Action);
        Assert.Equal(reason, decision.Reason);
        Assert.Equal(reclaimed, decision.BytesReclaimed);
        if (action == EvidenceRetentionAction.Deleted) Assert.Equal(reclaimed, decision.BytesAttempted);
    }

    private static (EvidenceArtifactFamily Family, EvidenceRetentionAction Action, string Path, string Reason)[] OtherDecisions(
        RetentionReclaimFixture fixture, StorageRetentionResult result) =>
        result.Decisions.Where(decision => decision.Family != EvidenceArtifactFamily.BackupCopies)
            .Select(decision => (decision.Family, decision.Action, Path.GetRelativePath(fixture.ExecutionDirectory, decision.Path), decision.Reason))
            .ToArray();
}
