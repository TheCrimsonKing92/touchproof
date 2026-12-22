using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class LiveProgressEvidenceReclaimTests
{
    private const string AttemptId = "lane-attempt";
    private const string AcceptanceRoot = "acceptance-gate-attempts";
    private const string PreReviewRoot = "pre-review-evidence-attempts";
    private const string Stream = "trx-stream-lane.bin";
    private static readonly DateTimeOffset Now = RetentionReclaimFixture.Now;
    private static TimeSpan StaleAge => AcceptanceCheckTimeouts.DefaultTimeout + TimeSpan.FromHours(1);

    [Theory]
    [InlineData(GoalStatus.Active, RetentionReclaimFixture.ActiveId, AcceptanceRoot)]
    [InlineData(GoalStatus.Failed, RetentionReclaimFixture.FailedId, AcceptanceRoot)]
    [InlineData(GoalStatus.Completed, RetentionReclaimFixture.CompletedId, PreReviewRoot)]
    public void SweepReclaimsStaleStreamFromKilledLane(GoalStatus status, string goalId, string familyDirectory)
    {
        using var fixture = new RetentionReclaimFixture();
        var directory = Path.Combine(fixture.AttemptRoot(familyDirectory), goalId);
        WriteAttempt(directory, goalId, running: true);
        var path = WriteProgress(directory, $"{AttemptId}.receipts/mtp/{Stream}", StaleAge);
        var length = new FileInfo(path).Length;

        var result = fixture.Run(goals: fixture.Goal(goalId, status));

        Assert.False(File.Exists(path));
        var decision = Assert.Single(result.Decisions, item => item.Path == path);
        Assert.Equal(EvidenceRetentionAction.Deleted, decision.Action);
        Assert.Equal("live-progress-stale-unheld", decision.Reason);
        Assert.Equal(AttemptId, decision.AttemptId);
        Assert.Equal(goalId, decision.GoalId);
        Assert.Equal(familyDirectory == AcceptanceRoot
            ? EvidenceArtifactFamily.AcceptanceGateAttempts : EvidenceArtifactFamily.PreReviewEvidenceAttempts, decision.Family);
        Assert.Equal(length, decision.BytesReclaimed);
        Assert.Equal(length, result.Decisions.Sum(item => item.BytesReclaimed));
        Assert.Equal(1, result.AcceptanceArtifactsDeleted);
    }

    [Fact]
    public void SweepReclaimsFreshHeartbeatOfReconciledAttempt()
    {
        using var fixture = new RetentionReclaimFixture();
        var goalId = RetentionReclaimFixture.ActiveId;
        var directory = Path.Combine(fixture.AttemptRoot(), goalId);
        WriteAttempt(directory, goalId, running: false);
        var path = WriteProgress(directory, AttemptId + ".heartbeat.json", TimeSpan.Zero);
        var length = new FileInfo(path).Length;

        var result = fixture.Run(goals: fixture.Goal(goalId, GoalStatus.Active));

        Assert.False(File.Exists(path));
        var decision = Assert.Single(result.Decisions, item => item.Path == path);
        Assert.Equal(EvidenceRetentionAction.Deleted, decision.Action);
        Assert.Equal("live-progress-attempt-reconciled", decision.Reason);
        Assert.Equal(AttemptId, decision.AttemptId);
        Assert.Equal(goalId, decision.GoalId);
        Assert.Equal(EvidenceArtifactFamily.AcceptanceGateAttempts, decision.Family);
        Assert.Equal(length, result.Decisions.Sum(item => item.BytesReclaimed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SweepPreservesStaleGateHeartbeatAsRetainedEvidence(bool attemptPrefixed)
    {
        using var fixture = new RetentionReclaimFixture();
        var goalId = RetentionReclaimFixture.ActiveId;
        var directory = Path.Combine(fixture.AttemptRoot(PreReviewRoot), goalId);
        const string dottedAttemptId = "lane.attempt";
        WriteAttempt(directory, goalId, running: false, attemptId: dottedAttemptId);
        var fileName = attemptPrefixed
            ? Path.GetFileName(GoalAcceptanceVerifier.ResolveGateHeartbeatPathForTests(
                "infra-tests", directory, invocationOrdinal: 2, attemptResultsPrefix: Path.Combine(directory, dottedAttemptId)))
            : GateHeartbeatArtifacts.FileName;
        var path = WriteProgress(directory, fileName, StaleAge);

        var result = fixture.Run(goals: fixture.Goal(goalId, GoalStatus.Active));

        Assert.Equal(GateAttemptFileKinds.Lifetime.RetainedEvidence, GateAttemptFileKinds.Classify(path)?.Retention);
        Assert.True(File.Exists(path));
        Assert.DoesNotContain(result.Decisions, item => item.Path == path);
        var decision = Assert.Single(result.Decisions, item => item.Path == directory);
        Assert.Equal(EvidenceRetentionAction.Preserved, decision.Action);
        Assert.Equal("unfinished-goal-evidence-unreducible-past-age-limit", decision.Reason);
        Assert.Equal(0L, result.Decisions.Sum(item => item.BytesReclaimed));
    }

    [Fact]
    public void SweepKeepsYoungRunningStreamWithOneLiveDecision()
    {
        using var fixture = new RetentionReclaimFixture();
        var goalId = RetentionReclaimFixture.ActiveId;
        var directory = Path.Combine(fixture.AttemptRoot(), goalId);
        WriteAttempt(directory, goalId, running: true);
        var path = WriteProgress(directory, $"{AttemptId}.receipts/mtp/{Stream}", TimeSpan.Zero);

        var result = fixture.Run(goals: fixture.Goal(goalId, GoalStatus.Active));

        Assert.True(File.Exists(path));
        var decision = Assert.Single(result.Decisions, item => item.Path == path);
        Assert.Equal(EvidenceRetentionAction.Preserved, decision.Action);
        Assert.Equal("live-progress-invocation-live", decision.Reason);
        Assert.Equal(AttemptId, decision.AttemptId);
        Assert.Equal(0L, decision.BytesReclaimed);
    }

    [Fact]
    public void SweepWithOnlyRunningAttemptLiveProgressReportsCompleted()
    {
        using var fixture = new RetentionReclaimFixture();
        var goalId = RetentionReclaimFixture.ActiveId;
        var directory = Path.Combine(fixture.AttemptRoot(), goalId);
        WriteAttempt(directory, goalId, running: true);
        var stream = WriteProgress(directory, $"{AttemptId}.receipts/mtp/{Stream}", TimeSpan.Zero);
        var heartbeat = WriteProgress(directory, AttemptId + ".heartbeat.json", StaleAge);
        using var held = new FileStream(heartbeat, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        var result = fixture.Run(goals: fixture.Goal(goalId, GoalStatus.Active));

        Assert.Contains(" status=completed ", RunEventMaintenanceCadence.FormatArtifactRetentionReceipt(result),
            StringComparison.Ordinal);
        Assert.True(File.Exists(stream));
        Assert.True(File.Exists(heartbeat));
        var freshDecision = Assert.Single(result.Decisions, item => item.Path == stream);
        var heldDecision = Assert.Single(result.Decisions, item => item.Path == heartbeat);
        Assert.Equal(EvidenceRetentionAction.Preserved, freshDecision.Action);
        Assert.Equal(EvidenceRetentionAction.Preserved, heldDecision.Action);
        Assert.StartsWith("live-progress-invocation-live; live-progress-held-by:", heldDecision.Reason);
        Assert.Contains($"{Environment.ProcessId}:", heldDecision.Reason);
    }

    [Fact]
    public void SweepKeepsHeldStreamEvenWhenWholeTerminalAttemptCouldBeDeleted()
    {
        using var fixture = new RetentionReclaimFixture();
        var goalId = RetentionReclaimFixture.CompletedId;
        var directory = Path.Combine(fixture.AttemptRoot(), goalId);
        WriteAttempt(directory, goalId, running: false);
        var path = WriteProgress(directory, $"{AttemptId}.receipts/mtp/{Stream}", TimeSpan.FromDays(30));
        var goal = fixture.Goal(goalId, GoalStatus.Completed) with { TerminalAt = Now.AddDays(-30) };
        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        var result = fixture.Run(goals: goal);

        Assert.True(File.Exists(path));
        var decision = Assert.Single(result.Decisions, item => item.Path == path);
        Assert.Equal(EvidenceRetentionAction.DeferredLocked, decision.Action);
        Assert.StartsWith("live-progress-held-by:", decision.Reason);
        Assert.Contains($"{Environment.ProcessId}:", decision.Reason);
        Assert.Equal(goalId, decision.GoalId);
        Assert.Equal(EvidenceArtifactFamily.AcceptanceGateAttempts, decision.Family);
        Assert.Equal(0L, decision.BytesReclaimed);
    }

    [Fact]
    public void EvaluateDoesNotAgeOutRunningStreamAtTimeoutAndNamesKnownHolder()
    {
        using var fixture = new RetentionReclaimFixture();
        var goalId = RetentionReclaimFixture.ActiveId;
        var directory = Path.Combine(fixture.AttemptRoot(), goalId);
        WriteAttempt(directory, goalId, running: true);
        var timeout = TimeSpan.FromMinutes(25);
        var path = WriteProgress(directory, $"{AttemptId}.receipts/mtp/{Stream}", timeout);

        var unheld = LiveProgressEvidenceReclaim.Evaluate(path, directory, EvidenceArtifactFamily.AcceptanceGateAttempts,
            goalId, Now, timeout, _ => new FileHandleHolderObservation([], null));
        var held = LiveProgressEvidenceReclaim.Evaluate(path, directory, EvidenceArtifactFamily.AcceptanceGateAttempts,
            goalId, Now.AddSeconds(1), timeout, _ => new FileHandleHolderObservation([new(123, "fixture")], null));
        var unavailable = LiveProgressEvidenceReclaim.Evaluate(path, directory, EvidenceArtifactFamily.AcceptanceGateAttempts,
            goalId, Now.AddSeconds(1), timeout, _ => FileHandleHolderObservation.Failed("fixture-unavailable"));

        Assert.NotNull(unheld);
        Assert.Equal(EvidenceRetentionAction.Preserved, unheld.Action);
        Assert.Equal("live-progress-invocation-live", unheld.Reason);
        Assert.NotNull(held);
        Assert.Equal(EvidenceRetentionAction.Preserved, held.Action);
        Assert.Contains("123:fixture", held.Reason);
        Assert.NotNull(unavailable);
        Assert.Equal(EvidenceRetentionAction.RetainedUndecidable, unavailable.Action);
        Assert.Equal("live-progress-liveness-evidence-unavailable", unavailable.Reason);
    }

    [Fact]
    public void EvaluatePreservesFreshRunningProgressWithoutProbingHolders()
    {
        using var fixture = new RetentionReclaimFixture();
        var goalId = RetentionReclaimFixture.ActiveId;
        var directory = Path.Combine(fixture.AttemptRoot(), goalId);
        WriteAttempt(directory, goalId, running: true);
        var path = WriteProgress(directory, AttemptId + ".heartbeat.json", TimeSpan.Zero);
        var probed = false;

        var decision = LiveProgressEvidenceReclaim.Evaluate(path, directory, EvidenceArtifactFamily.AcceptanceGateAttempts,
            goalId, Now, AcceptanceCheckTimeouts.DefaultTimeout, _ =>
            {
                probed = true;
                return FileHandleHolderObservation.Failed("fixture-unavailable");
            });

        Assert.NotNull(decision);
        Assert.Equal(EvidenceRetentionAction.Preserved, decision.Action);
        Assert.Equal("live-progress-invocation-live", decision.Reason);
        Assert.False(probed);
    }

    private static void WriteAttempt(string directory, string goalId, bool running, string attemptId = AttemptId)
    {
        Directory.CreateDirectory(directory);
        var metadata = Path.Combine(directory, attemptId + ".attempt.json");
        File.WriteAllText(metadata, JsonSerializer.Serialize(new
        {
            attemptId,
            goalId,
            ordinal = 1,
            startedAt = Now.AddDays(-30),
            outcome = running ? 0 : 1,
            reconciledAt = running ? (DateTimeOffset?)null : Now.AddDays(-30)
        }));
        File.SetLastWriteTimeUtc(metadata, Now.AddDays(-30).UtcDateTime);
    }

    private static string WriteProgress(string directory, string relativePath, TimeSpan age)
    {
        var path = Path.GetFullPath(Path.Combine(directory, relativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3, 4]);
        File.SetLastWriteTimeUtc(path, (Now - age).UtcDateTime);
        return path;
    }
}
