using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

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
