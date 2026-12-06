using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using CategoryTotal = Mcg.AgentOrchestrator.App.Orchestration.AcceptanceArtifactOwnerBackfill.CategoryTotal;

public sealed class AcceptanceArtifactOwnerBackfillTests
{
    private const string GoalId = RetentionReclaimFixture.FailedId;

    [Fact]
    public void UniqueDeclarationPublishesOneRecord()
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = GoalDirectory(fixture);
        var artifact = fixture.WriteAgedFile(Path.Combine(directory, "nested", "legacy.log"), days: 0);
        var metadata = WriteAttempt(directory, "declaring", 1, "nested/../nested/LEGACY.log", "nested/legacy.log");
        var attempts = ReadAttempts(directory);
        Assert.Equal(EvidenceOwnershipSource.Declared, Resolve(attempts, directory, artifact).Source);
        var bytes = File.ReadAllBytes(artifact);

        var result = AcceptanceArtifactOwnerBackfill.Run(directory, GoalId, attempts, [artifact, artifact, metadata]);

        Assert.Equal(new AcceptanceArtifactOwnerBackfill.Result(1, 0, 0, 0, 0), result);
        var recordPath = Assert.Single(Records(directory));
        Assert.Equal(Path.GetDirectoryName(artifact), Path.GetDirectoryName(recordPath));
        using var record = JsonDocument.Parse(File.ReadAllBytes(recordPath));
        Assert.Equal(GoalId, record.RootElement.GetProperty("goalId").GetString());
        Assert.Equal("declaring", record.RootElement.GetProperty("attemptId").GetString());
        Assert.Equal("nested/legacy.log", record.RootElement.GetProperty("artifactIdentity").GetString());
        Assert.Equal(bytes, File.ReadAllBytes(artifact));
        var owner = Resolve(attempts, directory, artifact);
        Assert.Equal("declaring", owner.Attempt?.AttemptId);
        Assert.Equal(EvidenceOwnershipSource.RecordedAtCreation, owner.Source);
        Assert.False(owner.Ambiguous);
        Assert.Null(owner.RecordFault);
    }

    [Fact]
    public void SharedAndInferredArtifactsKeepTheirBytesAndDecisions()
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = GoalDirectory(fixture);
        var shared = fixture.WriteAgedFile(Path.Combine(directory, "shared.log"), days: 0);
        var nameOnly = fixture.WriteAgedFile(Path.Combine(directory, "legacy.console.log"), days: 0);
        var directoryLayout = fixture.WriteAgedFile(Path.Combine(directory, "first", "first-console.log"), days: 0);
        WriteAttempt(directory, "first", 1, shared);
        WriteAttempt(directory, "second", 2, shared);
        WriteAttempt(directory, "legacy", 3);
        var attempts = ReadAttempts(directory);
        Assert.True(AttemptDirectoryGoalOwner.TryResolve(fixture.AttemptRoot(), directoryLayout, GoalId, out var segment));
        Assert.Equal("first", segment);
        var artifacts = new[] { shared, nameOnly, directoryLayout };
        var originalOwners = artifacts.Select(path => Resolve(attempts, directory, path)).ToArray();
        Assert.True(originalOwners[0].Ambiguous);
        Assert.Equal("legacy", originalOwners[1].Attempt?.AttemptId);
        Assert.Equal(EvidenceOwnershipSource.InferredFromName, originalOwners[1].Source);
        Assert.Equal(EvidenceOwnershipSource.Unresolved, originalOwners[2].Source);
        var originalBytes = artifacts.Select(File.ReadAllBytes).ToArray();
        var before = Sweep(fixture);

        var result = AcceptanceArtifactOwnerBackfill.Run(directory, GoalId, attempts, artifacts);
        var after = Sweep(fixture);

        Assert.Equal(new AcceptanceArtifactOwnerBackfill.Result(0, 0, 1, 2, 0), result);
        Assert.Empty(Records(directory));
        for (var i = 0; i < artifacts.Length; i++)
        {
            Assert.Equal(originalBytes[i], File.ReadAllBytes(artifacts[i]));
            Assert.Equal(originalOwners[i], Resolve(attempts, directory, artifacts[i]));
            Assert.Equal(Decision(before, artifacts[i]), Decision(after, artifacts[i]));
        }
        Assert.Equal("artifact-owner-ambiguous", Decision(after, shared).Reason);
        Assert.Equal(EvidenceRetentionAction.RetainedUndecidable, Decision(after, shared).Action);
        Assert.Equal("artifact-owner-unresolved", Decision(after, directoryLayout).Reason);
        Assert.Equal(EvidenceRetentionAction.RetainedUndecidable, Decision(after, directoryLayout).Action);
        Assert.Equal(EvidenceOwnershipSource.InferredFromName, Decision(after, nameOnly).OwnershipSource);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingRecordsTakePrecedenceOverUniqueDeclaration(bool conflicting)
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = GoalDirectory(fixture);
        var artifact = fixture.WriteAgedFile(Path.Combine(directory, "legacy.log"), days: 0);
        WriteAttempt(directory, "other", 1);
        WriteAttempt(directory, "declaring", 2, artifact);
        WriteAttempt(directory, "recorded", 3);
        var attempts = ReadAttempts(directory);
        Assert.Equal("declaring", Resolve(attempts, directory, artifact).Attempt?.AttemptId);
        var recorded = new AcceptanceArtifactOwnerRecord.Owner(GoalId, "recorded", directory);
        AcceptanceTestRunPreparation.Prepare([artifact], recorded);
        if (conflicting)
            AcceptanceTestRunPreparation.Prepare([artifact], recorded with { AttemptId = "other" });
        fixture.WriteAgedFile(artifact, days: 0);
        var originalPaths = Records(directory);
        Assert.Equal(conflicting ? 2 : 1, originalPaths.Length);
        var originalBytes = originalPaths.Select(File.ReadAllBytes).ToArray();
        var before = Resolve(attempts, directory, artifact);

        var result = AcceptanceArtifactOwnerBackfill.Run(directory, GoalId, attempts, [artifact, .. originalPaths]);

        Assert.Equal(new AcceptanceArtifactOwnerBackfill.Result(0, 1, 0, 0, 0), result);
        Assert.Equal(originalPaths, Records(directory));
        for (var i = 0; i < originalPaths.Length; i++)
            Assert.Equal(originalBytes[i], File.ReadAllBytes(originalPaths[i]));
        var after = Resolve(attempts, directory, artifact);
        Assert.Equal(before, after);
        Assert.Equal(EvidenceOwnershipSource.RecordedAtCreation, after.Source);
        var decision = Decision(Sweep(fixture), artifact);
        Assert.Equal(EvidenceOwnershipSource.RecordedAtCreation, decision.OwnershipSource);
        if (conflicting)
        {
            Assert.Null(after.Attempt);
            Assert.Equal("artifact-owner-record-conflicting", after.RecordFault);
            Assert.Null(decision.AttemptId);
            Assert.Equal(EvidenceRetentionAction.RetainedUndecidable, decision.Action);
            Assert.Equal(after.RecordFault, decision.Reason);
        }
        else
        {
            Assert.Null(after.RecordFault);
            Assert.Equal("recorded", after.Attempt?.AttemptId);
            Assert.Equal("recorded", decision.AttemptId);
            Assert.Equal(EvidenceRetentionAction.Preserved, decision.Action);
        }
    }

    [Fact]
    public void InterruptedCommitCanBeRetriedWithoutRewritingRecord()
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = GoalDirectory(fixture);
        var artifact = fixture.WriteAgedFile(Path.Combine(directory, "legacy.log"), days: 0);
        var leftover = Path.Combine(directory, ".artifact-owner-leftover.tmp");
        WriteAttempt(directory, "declaring", 1, artifact, leftover);
        var attempts = ReadAttempts(directory);

        var interrupted = AcceptanceArtifactOwnerBackfill.Run(directory, GoalId, attempts, [artifact], (temporary, final) =>
        {
            Assert.NotEmpty(File.ReadAllBytes(temporary));
            Assert.False(File.Exists(final));
            File.Move(temporary, leftover);
            throw new IOException("Interrupted before committing owner record.");
        });

        Assert.Equal(new AcceptanceArtifactOwnerBackfill.Result(0, 0, 0, 0, 1), interrupted);
        Assert.True(File.Exists(leftover));
        Assert.Empty(Records(directory));
        Assert.False(new AcceptanceArtifactOwnerRecord.ReadScope(directory, GoalId).HasCommittedRecords(artifact));

        var retried = AcceptanceArtifactOwnerBackfill.Run(directory, GoalId, attempts, [artifact, leftover]);
        Assert.Equal(new AcceptanceArtifactOwnerBackfill.Result(1, 0, 0, 0, 0), retried);
        var record = Assert.Single(Records(directory));
        var bytes = File.ReadAllBytes(record);

        var repeated = AcceptanceArtifactOwnerBackfill.Run(directory, GoalId, attempts, [artifact, leftover, record]);
        Assert.Equal(new AcceptanceArtifactOwnerBackfill.Result(0, 1, 0, 0, 0), repeated);
        Assert.Equal(record, Assert.Single(Records(directory)));
        Assert.Equal(bytes, File.ReadAllBytes(record));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TerminalSweepContinuesAfterOnePublicationFails(bool blockPublication)
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = GoalDirectory(fixture);
        var unique = fixture.WriteAgedFile(Path.Combine(directory, "unique.log"), days: 0);
        var shared = fixture.WriteAgedFile(Path.Combine(directory, "shared.log"), days: 0);
        var blocked = fixture.WriteAgedFile(Path.Combine(directory, "blocked.log"), days: 0);
        WriteAttempt(directory, "earlier", 1, shared);
        WriteAttempt(directory, "final", 2, unique, shared, blocked);
        Assert.Empty(Records(directory));
        if (blockPublication)
        {
            var scratch = Path.Combine(fixture.ExecutionDirectory, "scratch", GoalId);
            Directory.CreateDirectory(scratch);
            AcceptanceArtifactOwnerRecord.Publish(new AcceptanceArtifactOwnerRecord.Owner(GoalId, "final", scratch),
                Path.Combine(scratch, Path.GetFileName(blocked)));
            var name = Path.GetFileName(Assert.Single(Records(scratch)));
            Assert.True(Directory.CreateDirectory(Path.Combine(directory, name)).Exists);
        }

        var first = Sweep(fixture);
        var records = Records(directory);
        Assert.Equal(blockPublication ? 1 : 2, records.Length);
        var ownerRecords = new AcceptanceArtifactOwnerRecord.ReadScope(directory, GoalId);
        Assert.Equal(new AcceptanceArtifactOwnerRecord.ReadResult("final", null), ownerRecords.Read(unique));
        Assert.False(ownerRecords.HasCommittedRecords(shared));
        Assert.Equal(!blockPublication, ownerRecords.HasCommittedRecords(blocked));

        var next = Sweep(fixture);

        Assert.Equal(records, Records(directory));
        foreach (var sweep in new[] { first, next })
        {
            AssertPreserved(sweep, unique, EvidenceOwnershipSource.RecordedAtCreation);
            var undecidable = Decision(sweep, shared);
            Assert.Equal(EvidenceRetentionAction.RetainedUndecidable, undecidable.Action);
            Assert.Equal("artifact-owner-ambiguous", undecidable.Reason);
            Assert.Null(undecidable.AttemptId);
            AssertPreserved(sweep, blocked,
                blockPublication ? EvidenceOwnershipSource.Declared : EvidenceOwnershipSource.RecordedAtCreation);
        }
    }

    [Theory]
    [InlineData(0L, 0L)]
    [InlineData(1L, 4096L)]
    [InlineData(4096L, 4096L)]
    [InlineData(4097L, 8192L)]
    [InlineData(8193L, 12288L)]
    public void AllocatedBytesRoundUpToAllocationUnit(long length, long allocatedBytes)
    {
        Assert.Equal(allocatedBytes, AcceptanceArtifactOwnerBackfill.AllocatedBytes(length));
    }

    [Fact]
    public void HistoricalInventoryReportsAttributableFilesAndAllocatedBytes()
    {
        using var fixture = new RetentionReclaimFixture();
        var (directory, attempts) = BuildHistoricalInventory(fixture);

        var outcome = RunHistoricalInventory(directory, attempts);

        AssertHistoricalTotals(outcome);
    }

    [Fact]
    public void SharedAndConflictingInventoryPathsKeepBytesAndGainNoRecord()
    {
        using var fixture = new RetentionReclaimFixture();
        var (directory, attempts) = BuildHistoricalInventory(fixture);
        var shared = Path.Combine(directory, "shared.log");
        var conflicting = Path.Combine(directory, "conflicting.log");
        var sharedBytes = File.ReadAllBytes(shared);
        var conflictingBytes = File.ReadAllBytes(conflicting);
        var originalRecords = SnapshotRecords(directory);
        Assert.Equal(2, originalRecords.Count);

        var outcome = RunHistoricalInventory(directory, attempts);

        Assert.Equal(sharedBytes, File.ReadAllBytes(shared));
        Assert.Equal(conflictingBytes, File.ReadAllBytes(conflicting));
        AssertRecordsUnchanged(originalRecords);
        var recordReader = new AcceptanceArtifactOwnerRecord.ReadScope(directory, GoalId);
        Assert.False(recordReader.HasCommittedRecords(shared));
        Assert.Equal(5, Records(directory).Length);
        Assert.Equal("first", recordReader.Read(Path.Combine(directory, "nested", "unique-a.log")).AttemptId);
        Assert.Equal("second", recordReader.Read(Path.Combine(directory, "unique-b.log")).AttemptId);
        Assert.Equal("first", recordReader.Read(Path.Combine(directory, "interrupted", "legacy.log")).AttemptId);
        var sharedOwner = Resolve(attempts, directory, shared);
        Assert.Null(sharedOwner.Attempt);
        Assert.True(sharedOwner.Ambiguous);
        var conflictingOwner = Resolve(attempts, directory, conflicting);
        Assert.Null(conflictingOwner.Attempt);
        Assert.Equal("artifact-owner-record-conflicting", conflictingOwner.RecordFault);
        Assert.Equal(new CategoryTotal(1, 8192), outcome.AmbiguousDeclared);
        Assert.Equal(new CategoryTotal(1, 4096), outcome.AlreadyRecorded);
        Assert.Equal(new AcceptanceArtifactOwnerBackfill.ConflictingRecord(conflicting, 4096),
            Assert.Single(outcome.ConflictingRecords));
    }

    [Fact]
    public void HistoricalInventoryRetryAndRepeatRunKeepTotalsWithoutRewritingRecords()
    {
        using var cleanFixture = new RetentionReclaimFixture();
        var (cleanDirectory, cleanAttempts) = BuildHistoricalInventory(cleanFixture);
        var clean = RunHistoricalInventory(cleanDirectory, cleanAttempts);

        using var retryFixture = new RetentionReclaimFixture();
        var (directory, attempts) = BuildHistoricalInventory(retryFixture);
        var legacy = Path.Combine(directory, "interrupted", "legacy.log");
        var leftover = Path.Combine(directory, "interrupted", ".artifact-owner-leftover.tmp");
        var originalRecords = SnapshotRecords(directory);
        var interrupted = AcceptanceArtifactOwnerBackfill.RunInventory(directory, GoalId, attempts, [legacy],
            (temporary, final) =>
            {
                Assert.False(File.Exists(final));
                File.Move(temporary, leftover);
                throw new IOException("Interrupted before committing owner record.");
            });
        Assert.Equal(new CategoryTotal(1, 8192), interrupted.Failed);
        Assert.False(new AcceptanceArtifactOwnerRecord.ReadScope(directory, GoalId).HasCommittedRecords(legacy));
        File.SetLastWriteTimeUtc(leftover, RetentionReclaimFixture.Now.UtcDateTime);
        var leftoverTimestamp = File.GetLastWriteTimeUtc(leftover);
        var leftoverBytes = File.ReadAllBytes(leftover);
        Assert.NotEmpty(leftoverBytes);

        var retry = RunHistoricalInventory(directory, attempts);

        AssertHistoricalTotals(retry);
        Assert.Equal(clean.Published, retry.Published);
        Assert.Equal(clean.AlreadyRecorded, retry.AlreadyRecorded);
        Assert.Equal(clean.AmbiguousDeclared, retry.AmbiguousDeclared);
        Assert.Equal(clean.Undeclared, retry.Undeclared);
        Assert.Equal(clean.Failed, retry.Failed);
        Assert.Equal(clean.Inventory, retry.Inventory);
        Assert.Equal(clean.Attributable, retry.Attributable);
        AssertRecordsUnchanged(originalRecords);
        Assert.Equal(leftoverBytes, File.ReadAllBytes(leftover));
        Assert.Equal(leftoverTimestamp, File.GetLastWriteTimeUtc(leftover));
        var legacyRecord = Assert.Single(Records(Path.GetDirectoryName(legacy)!));
        Assert.Equal(leftoverBytes, File.ReadAllBytes(legacyRecord));
        Assert.Equal("first", new AcceptanceArtifactOwnerRecord.ReadScope(directory, GoalId).Read(legacy).AttemptId);

        // A distinguishable timestamp makes a byte-identical rewrite detectable.
        foreach (var record in Records(directory))
            File.SetLastWriteTimeUtc(record, RetentionReclaimFixture.Now.UtcDateTime);
        var firstRunRecords = SnapshotRecords(directory);

        var repeat = RunHistoricalInventory(directory, attempts);

        Assert.Equal(retry.Inventory, repeat.Inventory);
        Assert.Equal(retry.Attributable, repeat.Attributable);
        Assert.Equal(retry.AmbiguousDeclared, repeat.AmbiguousDeclared);
        Assert.Equal(retry.Undeclared, repeat.Undeclared);
        Assert.Equal(retry.Failed, repeat.Failed);
        Assert.Equal(retry.ConflictingRecords.ToArray(), repeat.ConflictingRecords.ToArray());
        Assert.Equal(new CategoryTotal(0, 0), repeat.Published);
        Assert.Equal(retry.AlreadyRecorded + retry.Published, repeat.AlreadyRecorded);
        Assert.Equal(firstRunRecords.Keys.ToArray(), Records(directory));
        AssertRecordsUnchanged(firstRunRecords);
    }

    [Fact]
    public void HistoricalInventoryContinuesAfterFailedPublication()
    {
        using var fixture = new RetentionReclaimFixture();
        var (directory, attempts) = BuildHistoricalInventory(fixture);
        var blocked = Path.Combine(directory, "blocked.log");
        var paths = Directory.GetFiles(directory, "*", SearchOption.AllDirectories);
        Assert.Contains(blocked, paths);
        var blockedFirst = paths.Prepend(blocked).Distinct(StringComparer.OrdinalIgnoreCase);

        var outcome = AcceptanceArtifactOwnerBackfill.RunInventory(directory, GoalId, attempts, blockedFirst);

        AssertHistoricalTotals(outcome);
        var recordReader = new AcceptanceArtifactOwnerRecord.ReadScope(directory, GoalId);
        Assert.False(recordReader.HasCommittedRecords(blocked));
        Assert.Equal("first", recordReader.Read(Path.Combine(directory, "nested", "unique-a.log")).AttemptId);
    }

    [Fact]
    public void HistoricalInventoryReportNamesAttributableTotalsAndShare()
    {
        using var fixture = new RetentionReclaimFixture();
        var (directory, attempts) = BuildHistoricalInventory(fixture);
        var outcome = RunHistoricalInventory(directory, attempts);
        AssertHistoricalTotals(outcome);

        var report = AcceptanceArtifactOwnerBackfillReport.Render(outcome);

        Assert.Equal(
            [
                "acceptance-artifact-owner-backfill",
                "inventory files=8 allocated-bytes=53248",
                "attributable files=4 allocated-bytes=20480",
                "attributable-share=50.00%",
                "published files=3 allocated-bytes=16384",
                "already-recorded files=1 allocated-bytes=4096",
                "unattributable files=4 allocated-bytes=32768",
                "unattributable ambiguous-declared files=1 allocated-bytes=8192",
                "unattributable undeclared files=2 allocated-bytes=12288",
                "unattributable failed files=1 allocated-bytes=12288",
                "conflicting-records files=1 allocated-bytes=4096",
                $"conflicting-record allocated-bytes=4096 path={Path.Combine(directory, "conflicting.log")}",
                ""
            ],
            report.Split('\n'));
        var empty = AcceptanceArtifactOwnerBackfill.RunInventory(directory, GoalId, attempts, []);
        Assert.Contains("attributable-share=0.00%", AcceptanceArtifactOwnerBackfillReport.Render(empty).Split('\n'));
    }

    [Fact]
    public void SweepRetainsBackfillOutcomeForReport()
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = GoalDirectory(fixture);
        var artifact = fixture.WriteAgedFile(Path.Combine(directory, "unique.log"), days: 0);
        WriteAttempt(directory, "final", 1, artifact);

        var result = Sweep(fixture);

        var entry = Assert.Single(result.AcceptanceArtifactOwnerBackfills);
        Assert.Equal(directory, entry.Key);
        Assert.Equal(new CategoryTotal(1, 4096), entry.Value.Published);
        Assert.Contains("attributable files=1 allocated-bytes=4096",
            AcceptanceArtifactOwnerBackfillReport.Render(entry.Value).Split('\n'));
        AssertPreserved(result, artifact, EvidenceOwnershipSource.RecordedAtCreation);
    }

    private static (string Directory, IReadOnlyCollection<RetentionAttemptIdentity> Attempts) BuildHistoricalInventory(
        RetentionReclaimFixture fixture)
    {
        var directory = GoalDirectory(fixture);
        var uniqueA = WriteArtifact("nested/unique-a.log", 1);
        var uniqueB = WriteArtifact("unique-b.log", 4096);
        var legacy = WriteArtifact("interrupted/legacy.log", 4097);
        var shared = WriteArtifact("shared.log", 5000);
        WriteArtifact("undeclared.log", 10000);
        WriteArtifact("empty.log", 0);
        var conflicting = WriteArtifact("conflicting.log", 100);
        var blocked = WriteArtifact("blocked.log", 8193);
        WriteAttempt(directory, "first", 1, uniqueA, legacy, shared, "interrupted/.artifact-owner-leftover.tmp");
        WriteAttempt(directory, "second", 2, uniqueB, shared, conflicting, blocked);
        WriteAttempt(directory, "recorded", 3);
        WriteAttempt(directory, "other", 4);
        var owner = new AcceptanceArtifactOwnerRecord.Owner(GoalId, "recorded", directory);
        AcceptanceArtifactOwnerRecord.Publish(owner, conflicting);
        AcceptanceArtifactOwnerRecord.Publish(owner with { AttemptId = "other" }, conflicting);
        foreach (var record in Records(directory))
            File.SetLastWriteTimeUtc(record, RetentionReclaimFixture.Now.UtcDateTime);

        var scratch = Path.Combine(fixture.ExecutionDirectory, "scratch", GoalId);
        Directory.CreateDirectory(scratch);
        AcceptanceArtifactOwnerRecord.Publish(owner with { AttemptId = "second", GoalDirectory = scratch },
            Path.Combine(scratch, Path.GetFileName(blocked)));
        var blockedRecordName = Path.GetFileName(Assert.Single(Records(scratch)));
        Directory.CreateDirectory(Path.Combine(directory, blockedRecordName));

        return (directory, ReadAttempts(directory));

        string WriteArtifact(string relativePath, int length)
        {
            var path = Path.GetFullPath(relativePath, directory);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[length]);
            File.SetLastWriteTimeUtc(path, RetentionReclaimFixture.Now.UtcDateTime);
            return path;
        }
    }

    private static AcceptanceArtifactOwnerBackfill.Outcome RunHistoricalInventory(
        string directory, IReadOnlyCollection<RetentionAttemptIdentity> attempts) =>
        AcceptanceArtifactOwnerBackfill.RunInventory(directory, GoalId, attempts,
            Directory.GetFiles(directory, "*", SearchOption.AllDirectories));

    private static void AssertHistoricalTotals(AcceptanceArtifactOwnerBackfill.Outcome outcome)
    {
        Assert.Equal(new CategoryTotal(3, 16384), outcome.Published);
        Assert.Equal(new CategoryTotal(1, 4096), outcome.AlreadyRecorded);
        Assert.Equal(new CategoryTotal(1, 8192), outcome.AmbiguousDeclared);
        Assert.Equal(new CategoryTotal(2, 12288), outcome.Undeclared);
        Assert.Equal(new CategoryTotal(1, 12288), outcome.Failed);
        Assert.Equal(new CategoryTotal(4, 20480), outcome.Attributable);
        Assert.Equal(new CategoryTotal(4, 32768), outcome.Unattributable);
        Assert.Equal(new CategoryTotal(8, 53248), outcome.Inventory);
    }

    private static Dictionary<string, (byte[] Bytes, DateTime Timestamp)> SnapshotRecords(string directory) =>
        Records(directory).ToDictionary(path => path,
            path => (File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path)), StringComparer.Ordinal);

    private static void AssertRecordsUnchanged(Dictionary<string, (byte[] Bytes, DateTime Timestamp)> records)
    {
        foreach (var (path, original) in records)
        {
            Assert.Equal(original.Bytes, File.ReadAllBytes(path));
            Assert.Equal(original.Timestamp, File.GetLastWriteTimeUtc(path));
        }
    }

    private static string GoalDirectory(RetentionReclaimFixture fixture) =>
        Path.Combine(fixture.AttemptRoot(), GoalId);

    private static string WriteAttempt(string directory, string attemptId, int ordinal, params string[] declaredPaths)
    {
        var metadata = Path.Combine(directory, attemptId + ".attempt.json");
        File.WriteAllText(metadata, JsonSerializer.Serialize(new
        {
            attemptId,
            goalId = GoalId,
            ordinal,
            startedAt = RetentionReclaimFixture.Now,
            reconciledAt = RetentionReclaimFixture.Now,
            outcome = 1,
            metadataPath = declaredPaths.Length > 0 ? metadata : null,
            checks = declaredPaths.Select(path => new { stdoutPath = path })
        }));
        File.SetLastWriteTimeUtc(metadata, RetentionReclaimFixture.Now.UtcDateTime);
        return metadata;
    }

    private static IReadOnlyCollection<RetentionAttemptIdentity> ReadAttempts(string directory)
    {
        Assert.True(StorageRetentionMaintenance.AttemptRecordPassCache.TryReadFresh(
            directory, GoalId, out var attempts, out var reason), reason);
        return attempts;
    }

    private static RetentionPathOwner Resolve(
        IReadOnlyCollection<RetentionAttemptIdentity> attempts, string directory, string artifact) =>
        EvidenceRetentionPolicy.ResolveOwner(attempts, artifact, new AcceptanceArtifactOwnerRecord.ReadScope(directory, GoalId));

    private static string[] Records(string directory) =>
        Directory.EnumerateFiles(directory, "*.artifact-owner.json", SearchOption.AllDirectories)
            .Where(AcceptanceArtifactOwnerRecord.IsCommittedPath).Order(StringComparer.Ordinal).ToArray();

    private static StorageRetentionResult Sweep(RetentionReclaimFixture fixture) =>
        FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null,
            fixture.Goal(GoalId, GoalStatus.Failed) with { TerminalAt = RetentionReclaimFixture.Now });

    private static EvidenceRetentionDecision Decision(StorageRetentionResult result, string path) =>
        Assert.Single(result.Decisions, decision => decision.Path == path);

    private static void AssertPreserved(StorageRetentionResult result, string path, EvidenceOwnershipSource source)
    {
        var decision = Decision(result, path);
        Assert.Equal(EvidenceRetentionAction.Preserved, decision.Action);
        Assert.Equal("final", decision.AttemptId);
        Assert.Equal("final-attempt", decision.Reason);
        Assert.Equal(source, decision.OwnershipSource);
    }
}
