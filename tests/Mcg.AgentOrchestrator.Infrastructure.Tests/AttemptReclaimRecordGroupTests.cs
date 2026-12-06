using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

public sealed class AttemptReclaimRecordGroupTests
{
    private const string GoalId = RetentionReclaimFixture.CompletedId;
    private const string AttemptId = "old";
    private const int AgeDays = 30;

    [Xunit.Fact]
    public void PayloadRemovalFailureKeepsWholeRecordGroupAndRetainsAttempt()
    {
        using var fixture = new RetentionReclaimFixture();
        var (payload, _, recordGroup) = WriteUnit(fixture);
        var payloadDirectory = Path.GetDirectoryName(payload)!;
        using var locked = new FileStream(payload, FileMode.Open, FileAccess.Read, FileShare.None);

        var (decisions, retained) = Reclaim(fixture);

        Assert.Contains(decisions, decision => decision.Path == payloadDirectory &&
            decision.Action == EvidenceRetentionAction.DeferredLocked && decision.Reason == "attempt-delete-failed");
        Assert.Contains(AttemptId, retained);
        Assert.All(recordGroup, path => Assert.True(File.Exists(path), path));
        Assert.DoesNotContain(decisions, decision => recordGroup.Contains(decision.Path));
    }

    [Xunit.Fact]
    public void CleanReclaimRemovesPayloadThenRecordGroupWithAttemptRecordLast()
    {
        using var fixture = new RetentionReclaimFixture();
        var (payload, flatPayload, recordGroup) = WriteUnit(fixture);
        var payloadDirectory = Path.GetDirectoryName(payload)!;

        var (decisions, retained) = Reclaim(fixture);

        Assert.Empty(retained);
        Assert.False(Directory.Exists(payloadDirectory));
        Assert.False(File.Exists(flatPayload));
        Assert.All(recordGroup, path => Assert.False(File.Exists(path), path));

        var deletedPaths = decisions.Where(decision => decision.Action == EvidenceRetentionAction.Deleted)
            .Select(decision => decision.Path).ToArray();
        Assert.Equal(new[] { payloadDirectory, flatPayload }, deletedPaths.Take(2));
        Assert.Equal(recordGroup.Order(StringComparer.Ordinal), deletedPaths.Skip(2).Order(StringComparer.Ordinal));
        Assert.Equal(recordGroup[^1], deletedPaths[^1]);
    }

    private static (string Payload, string FlatPayload, string[] RecordGroup) WriteUnit(RetentionReclaimFixture fixture)
    {
        var payload = fixture.WriteAttempt(GoalId, AttemptId, 1, AgeDays);
        var directory = Path.Combine(fixture.AttemptRoot(), GoalId);
        var metadata = Path.Combine(directory, AttemptId + ".attempt.json");
        var lease = fixture.WriteAgedFile(metadata + ".holder.json", AgeDays);
        var settlement = fixture.WriteAgedFile(metadata + ".holder-settled.json", AgeDays);
        var metadataLock = fixture.WriteAgedFile(metadata + ".lock", AgeDays);
        var leaseLock = fixture.WriteAgedFile(lease + ".lock", AgeDays);
        var settlementLock = fixture.WriteAgedFile(settlement + ".lock", AgeDays);
        var flatPayload = fixture.WriteAgedFile(Path.Combine(directory, AttemptId + ".extra.attempt.json.holder.json"), AgeDays);
        return (payload, flatPayload, [lease, settlement, metadataLock, leaseLock, settlementLock, metadata]);
    }

    private static (List<EvidenceRetentionDecision> Decisions, HashSet<string> Retained) Reclaim(RetentionReclaimFixture fixture)
    {
        var directory = Path.Combine(fixture.AttemptRoot(), GoalId);
        Assert.True(StorageRetentionMaintenance.TryReadAttemptIdentities(directory, GoalId, out var attempts, out var reason), reason);
        var decisions = new List<EvidenceRetentionDecision>();
        var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        StorageRetentionMaintenance.ReclaimTerminalGoalAttempts(directory, EvidenceArtifactFamily.AcceptanceGateAttempts,
            fixture.Goal(GoalId, GoalStatus.Completed), attempts, RetentionReclaimFixture.Now,
            StorageRetentionReclaimOptions.Default, decisions, retained, new HashSet<string>(StringComparer.Ordinal),
            // Put record sidecars before flat payload in the input to exercise the order independently of the filesystem.
            buildOwnership: (root, entries, identities) => StorageRetentionAttemptEntryOwnership.Build(
                root, entries.OrderBy(entry => entry.Name, StringComparer.Ordinal), identities));
        return (decisions, retained);
    }
}
