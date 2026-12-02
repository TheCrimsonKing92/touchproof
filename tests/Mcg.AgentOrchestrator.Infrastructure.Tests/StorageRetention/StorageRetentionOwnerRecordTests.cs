using System.Globalization;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class StorageRetentionOwnerRecordTests
{
    private const string GoalId = RetentionReclaimFixture.CompletedId;
    private const string FirstAttempt = "first";
    private const string SecondAttempt = "second";
    private const int Age = 30;
    private const string Trx = """
        <TestRun><ResultSummary><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
        <Results><UnitTestResult testName="Example.Passes" outcome="Passed" /></Results></TestRun>
        """;

    [Theory]
    [InlineData("malformed", ".trx", false)]
    [InlineData("unsupported-format", ".log", false)]
    [InlineData("identity-mismatch", ".trx", false)]
    [InlineData("conflicting", ".trx", false)]
    [InlineData("conflicting", ".trx", true)]
    public void AgedArtifactWithFaultIsRetainedOnceAndReportedByReason(string fault, string extension, bool preReview)
    {
        using var fixture = new RetentionReclaimFixture();
        var (goal, goalDirectory, artifact) = PrepareAgedAttempt(fixture, extension, preReview);
        var recordDirectory = Path.GetDirectoryName(artifact)!;
        var firstOwner = new AcceptanceArtifactOwnerRecord.Owner(GoalId, FirstAttempt, goalDirectory);
        AcceptanceTestRunPreparation.Prepare([artifact], firstOwner);
        var firstRecord = Assert.Single(Directory.GetFiles(recordDirectory, "*.artifact-owner.json"));
        var firstBytes = File.ReadAllBytes(firstRecord);
        if (fault is "conflicting" or "malformed")
        {
            AcceptanceTestRunPreparation.Prepare([artifact], firstOwner with { AttemptId = SecondAttempt });
            Assert.Equal(2, Directory.GetFiles(recordDirectory, "*.artifact-owner.json").Length);
            Assert.Equal(firstBytes, File.ReadAllBytes(firstRecord));
        }

        switch (fault)
        {
            case "malformed":
                File.WriteAllText(firstRecord, "{");
                break;
            case "unsupported-format":
            case "identity-mismatch":
                var record = JsonNode.Parse(firstBytes)!.AsObject();
                if (fault == "unsupported-format")
                    record["schemaVersion"] = 2;
                else
                    record["artifactIdentity"] = "different-artifact.trx";
                File.WriteAllText(firstRecord, record.ToJsonString());
                break;
        }

        WriteAgedArtifact(artifact);
        foreach (var file in Directory.EnumerateFiles(recordDirectory))
            File.SetLastWriteTimeUtc(file, RetentionReclaimFixture.Now.AddDays(-Age).UtcDateTime);
        var artifactBytes = File.ReadAllBytes(artifact);
        var reason = "artifact-owner-record-" + fault;

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, goal);

        var decision = Assert.Single(result.Decisions, decision => decision.Path == artifact);
        Assert.Equal(EvidenceRetentionAction.RetainedUndecidable, decision.Action);
        Assert.Equal(EvidenceOwnershipSource.RecordedAtCreation, decision.OwnershipSource);
        Assert.Equal(reason, decision.Reason);
        Assert.Equal(artifactBytes, File.ReadAllBytes(artifact));
        Assert.False(File.Exists(artifact + ".test-identities.json"));
        Assert.Equal(fault is "conflicting" or "malformed" ? 2 : 1,
            Directory.GetFiles(recordDirectory, "*.artifact-owner.json").Length);
        Assert.Equal(artifactBytes.LongLength, result.RetainedBytesByReason[reason]);
        var receipt = RunEventMaintenanceCadence.FormatArtifactRetentionReceipt(result);
        var reasons = Assert.Single(receipt.Split(' '), field => field.StartsWith("reasons=", StringComparison.Ordinal));
        var retainedBytes = Assert.Single(receipt.Split(' '),
            field => field.StartsWith("retainedBytesByReason=", StringComparison.Ordinal));
        Assert.Contains(reason + ":1", reasons["reasons=".Length..].Split(','));
        Assert.Contains(reason + ":" + artifactBytes.LongLength.ToString(CultureInfo.InvariantCulture),
            retainedBytes["retainedBytesByReason=".Length..].Split(','));

        var snapshot = StorageHealthSnapshot.Parse(File.ReadAllBytes(
            Path.Combine(fixture.OrchestratorDirectory, StorageHealthSnapshotWriter.FileName)));
        Assert.NotNull(snapshot);
        var row = Assert.Single(snapshot.HeldAcceptanceEvidence!, row => row.Reason == reason);
        Assert.Equal(new AcceptanceHeldEvidenceRow("RetainedUndecidable", reason, 1, artifactBytes.LongLength, 0), row);
    }

    [Theory]
    [InlineData(".trx")]
    [InlineData(".log")]
    public void SameAgedAttemptWithoutOwnerRecordsCanBeReclaimedAsAUnit(string extension)
    {
        using var fixture = new RetentionReclaimFixture();
        var (goal, _, artifact) = PrepareAgedAttempt(fixture, extension, preReview: false);
        WriteAgedArtifact(artifact);

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, goal);

        Assert.False(File.Exists(artifact));
        Assert.Contains(result.Decisions, decision => decision.Path == Path.GetDirectoryName(artifact) &&
            decision.Action == EvidenceRetentionAction.Deleted && decision.Reason == "terminal-goal-attempt-past-age");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AgedAttemptWithSelfOwnedRecordIsReclaimedAsAUnit(bool flat)
    {
        using var fixture = new RetentionReclaimFixture();
        var payload = flat
            ? fixture.WriteFlatAttempt(GoalId, FirstAttempt, 1, Age)
            : fixture.WriteAttempt(GoalId, FirstAttempt, 1, Age);
        var goalDirectory = Path.Combine(fixture.AttemptRoot(), GoalId);
        var artifact = Path.Combine(Path.GetDirectoryName(payload)!, FirstAttempt + ".case.trx");
        WriteAgedRecordedArtifact(artifact, goalDirectory, FirstAttempt);
        var goal = fixture.Goal(GoalId, GoalStatus.Completed) with { TerminalAt = RetentionReclaimFixture.Now };

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, goal);

        var unit = flat ? artifact : Path.GetDirectoryName(artifact)!;
        Assert.Contains(result.Decisions, decision => decision.Path == unit &&
            decision.AttemptId == FirstAttempt && decision.Action == EvidenceRetentionAction.Deleted &&
            decision.Reason == "terminal-goal-attempt-past-age");
        Assert.False(File.Exists(artifact));
        Assert.False(File.Exists(Path.Combine(goalDirectory, FirstAttempt + ".attempt.json")));
        if (!flat)
            Assert.False(Directory.Exists(unit));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AgedArtifactRecordedByAnotherAttemptUsesThatOwnersRetentionPolicy(bool flat)
    {
        using var fixture = new RetentionReclaimFixture();
        var payload = flat
            ? fixture.WriteFlatAttempt(GoalId, FirstAttempt, 1, Age, failed: true)
            : fixture.WriteAttempt(GoalId, FirstAttempt, 1, Age);
        fixture.WriteFlatAttempt(GoalId, SecondAttempt, 2, days: 0);
        var goalDirectory = Path.Combine(fixture.AttemptRoot(), GoalId);
        var artifact = Path.Combine(Path.GetDirectoryName(payload)!, FirstAttempt + ".case.trx");
        WriteAgedRecordedArtifact(artifact, goalDirectory, SecondAttempt);
        var goal = fixture.Goal(GoalId, GoalStatus.Completed) with { TerminalAt = RetentionReclaimFixture.Now };

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, goal);

        Assert.True(File.Exists(artifact));
        Assert.Contains(result.Decisions, decision => decision.Path == artifact &&
            decision.AttemptId == SecondAttempt && decision.Action == EvidenceRetentionAction.Preserved &&
            decision.Reason == "final-attempt" && decision.OwnershipSource == EvidenceOwnershipSource.RecordedAtCreation);
    }

    [Fact]
    public void FreshRecordedArtifactKeepsUnrecordedTrxInItsAttemptUnit()
    {
        using var fixture = new RetentionReclaimFixture();
        var (goal, goalDirectory, artifact) = PrepareAgedAttempt(fixture, ".trx", preReview: false);
        AcceptanceTestRunPreparation.Prepare([artifact], new AcceptanceArtifactOwnerRecord.Owner(GoalId, FirstAttempt, goalDirectory));
        var unrecorded = Path.Combine(Path.GetDirectoryName(artifact)!, FirstAttempt + ".unrecorded.trx");
        WriteAgedArtifact(unrecorded);
        File.WriteAllText(artifact, Trx);
        File.SetLastWriteTimeUtc(artifact, RetentionReclaimFixture.Now.UtcDateTime);

        var result = FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null, goal);

        Assert.True(File.Exists(unrecorded));
        Assert.Contains(result.Decisions, decision => decision.Path == unrecorded &&
            decision.Action == EvidenceRetentionAction.Preserved && decision.Reason == "terminal-attempt-unit-retained");
    }

    private static (StorageRetentionGoal Goal, string GoalDirectory, string Artifact) PrepareAgedAttempt(
        RetentionReclaimFixture fixture, string extension, bool preReview)
    {
        var payload = fixture.WriteAttempt(GoalId, FirstAttempt, 1, Age);
        fixture.WriteFlatAttempt(GoalId, SecondAttempt, 2, Age);
        var goalDirectory = Path.Combine(fixture.AttemptRoot(), GoalId);
        var artifact = Path.Combine(Path.GetDirectoryName(payload)!, FirstAttempt + ".case" + extension);
        if (preReview)
        {
            var reviewRoot = Directory.CreateDirectory(fixture.AttemptRoot("pre-review-evidence-attempts")).FullName;
            var reviewGoal = Path.Combine(reviewRoot, GoalId);
            Directory.Move(goalDirectory, reviewGoal);
            artifact = Path.Combine(reviewGoal, Path.GetRelativePath(goalDirectory, artifact));
            goalDirectory = reviewGoal;
        }
        var goal = fixture.Goal(GoalId, GoalStatus.Completed) with { TerminalAt = RetentionReclaimFixture.Now.AddDays(-Age) };
        return (goal, goalDirectory, artifact);
    }

    private static void WriteAgedArtifact(string artifact)
    {
        File.WriteAllText(artifact, Trx);
        File.SetLastWriteTimeUtc(artifact, RetentionReclaimFixture.Now.AddDays(-Age).UtcDateTime);
    }

    private static void WriteAgedRecordedArtifact(string artifact, string goalDirectory, string attemptId)
    {
        AcceptanceArtifactOwnerRecord.Publish(new(GoalId, attemptId, goalDirectory), artifact);
        WriteAgedArtifact(artifact);
        var sidecar = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(artifact)!, "*.artifact-owner.json"));
        File.SetLastWriteTimeUtc(sidecar, RetentionReclaimFixture.Now.AddDays(-Age).UtcDateTime);
    }
}
