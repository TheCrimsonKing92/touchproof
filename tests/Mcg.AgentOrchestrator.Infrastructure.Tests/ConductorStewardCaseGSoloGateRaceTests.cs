using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Xunit;

// Parallel-safe: each case owns its attempt directory and clock.
public sealed class ConductorStewardCaseGSoloGateRaceTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Unreconciled_solo_attempt_ended_90_seconds_ago_is_skipped_and_no_attempt_control_triggers(
        bool passed, bool holderSettled)
    {
        using var h = new StewardCaseGHarness(quietMinutes: 45);
        var now = h.Clock.UtcNow;
        var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
            Path.Combine(h.Root, "acceptance-gate-attempts"), "main", h.Root);
        var attempt = WriteAttempt(h, now.AddSeconds(-90), passed, reconciledAt: null);
        var terminalPath = holderSettled
            ? AcceptanceHolderBinding.For(attempt).SettlementPath : attempt.ResultPath;
        File.WriteAllText(terminalPath, "{}");
        // A passed result can be present while its holder still reserves capacity.
        var caseG = new ConductorStewardCaseG(_ => passed && !holderSettled && File.Exists(terminalPath),
            _ => false, _ => false, _ => StewardCaseGHarness.Sha,
            latestSoloAttempt: goal => coordinator.TryReadLatest(goal.Value));

        var persisted = Assert.IsType<ConductorParallelAcceptanceAttempt>(coordinator.TryReadLatest(h.Goal.Id.Value));
        Assert.Equal(attempt.CompletedAt, persisted.CompletedAt);
        Assert.Equal("unreconciled-solo-gate", caseG.GateSkipReason(h.Goal, null, persisted));
        Assert.Empty(caseG.Detect(h.Goal, now));
        Assert.Empty(caseG.Detect(h.Goal, now.AddMinutes(31)));

        File.Delete(terminalPath);
        File.Delete(attempt.MetadataPath);
        Assert.Null(coordinator.TryReadLatest(h.Goal.Id.Value));
        var control = Assert.Single(caseG.Detect(h.Goal, now));
        Assert.Equal(h.QuietSince, control.OccurredAt);
        Assert.Contains("quiet-since-source=timeline", control.Evidence);
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(31, true)]
    [InlineData(45, true)]
    public void Reconciled_attempt_end_sets_quiet_since(int minutesAgo, bool triggers)
    {
        using var h = new StewardCaseGHarness(quietMinutes: 45);
        var now = h.Clock.UtcNow;
        var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
            Path.Combine(h.Root, "acceptance-gate-attempts"), "main", h.Root);
        var caseG = new ConductorStewardCaseG(_ => false, _ => false, _ => false, _ => StewardCaseGHarness.Sha,
            latestSoloAttempt: goal => coordinator.TryReadLatest(goal.Value));
        var timelineTrigger = Assert.Single(caseG.Detect(h.Goal, now));

        var endedAt = now.AddMinutes(-minutesAgo);
        var attempt = WriteAttempt(h, endedAt, passed: true, reconciledAt: now);
        File.WriteAllText(attempt.ResultPath, "{}");
        var persisted = Assert.IsType<ConductorParallelAcceptanceAttempt>(coordinator.TryReadLatest(h.Goal.Id.Value));
        Assert.Equal(endedAt, persisted.CompletedAt);
        Assert.Null(caseG.GateSkipReason(h.Goal, null, persisted));

        var detections = caseG.Detect(h.Goal, now);
        var matchesTimeline = endedAt == h.QuietSince;
        Assert.Equal(matchesTimeline ? null : "not-stranded",
            caseG.Recheck(h.Goal, h.Target, timelineTrigger, now, null));
        if (!triggers)
        {
            Assert.Empty(detections);
            return;
        }

        var trigger = Assert.Single(detections);
        Assert.Equal(endedAt, trigger.OccurredAt);
        Assert.Contains($"quiet-since={endedAt:O}", trigger.EvidenceReferences);
        Assert.Contains(matchesTimeline ? "quiet-since-source=timeline" : "quiet-since-source=attempt-end",
            trigger.Evidence);
        Assert.Null(caseG.Recheck(h.Goal, h.Target, trigger, now, null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void Newer_pre_review_evidence_does_not_supply_case_g_gate_state(bool? soloGateReconciled)
    {
        using var h = new StewardCaseGHarness(quietMinutes: 45);
        var now = h.Clock.UtcNow;
        var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
            Path.Combine(h.Root, "acceptance-gate-attempts"), "main", h.Root);
        var evidence = WriteAttempt(h, now.AddSeconds(-90), passed: true,
            reconciledAt: soloGateReconciled == false ? null : now,
            kind: ConductorParallelAcceptanceAttemptCoordinator.PreReviewEvidenceDispatchKind);
        File.WriteAllText(evidence.ResultPath, "{}");

        var gateEnd = now.AddMinutes(-31);
        if (soloGateReconciled is { } reconciled)
        {
            var gate = WriteAttempt(h, gateEnd, passed: false, reconciledAt: reconciled ? now : null);
            File.WriteAllText(gate.ResultPath, "{}");
        }

        Assert.Equal(evidence.AttemptId, coordinator.TryReadLatest(h.Goal.Id.Value)?.AttemptId);
        var caseG = new ConductorStewardCaseG(_ => false, _ => false, _ => false, _ => StewardCaseGHarness.Sha,
            latestSoloAttempt: goal => coordinator.TryReadLatest(
                goal.Value, ConductorParallelAcceptanceAttemptCoordinator.GateDispatchKind));
        if (soloGateReconciled == false)
        {
            var selected = coordinator.TryReadLatest(h.Goal.Id.Value, ConductorParallelAcceptanceAttemptCoordinator.GateDispatchKind);
            Assert.Equal(gateEnd, selected?.CompletedAt);
            Assert.Equal("unreconciled-solo-gate", caseG.GateSkipReason(h.Goal, null, selected));
            Assert.Empty(caseG.Detect(h.Goal, now));
            return;
        }

        var trigger = Assert.Single(caseG.Detect(h.Goal, now));
        Assert.Equal(soloGateReconciled == true ? gateEnd : h.QuietSince, trigger.OccurredAt);
        Assert.Contains(soloGateReconciled == true ? "quiet-since-source=attempt-end" : "quiet-since-source=timeline",
            trigger.Evidence);
        Assert.Null(caseG.Recheck(h.Goal, h.Target, trigger, now, null));
    }

    private static ConductorParallelAcceptanceAttempt WriteAttempt(StewardCaseGHarness h,
        DateTimeOffset endedAt, bool passed, DateTimeOffset? reconciledAt,
        string kind = ConductorParallelAcceptanceAttemptCoordinator.GateDispatchKind)
    {
        var goalId = h.Goal.Id.Value;
        var directory = Path.Combine(h.Root, "acceptance-gate-attempts", goalId);
        Directory.CreateDirectory(directory);
        var attempt = new ConductorParallelAcceptanceAttempt(
            kind, goalId, goalId[..8], 0, StewardCaseGHarness.Sha, null,
            endedAt.AddMinutes(-35), endedAt, 0,
            passed ? ConductorParallelAcceptanceAttemptOutcome.Passed : ConductorParallelAcceptanceAttemptOutcome.Failed,
            Path.Combine(directory, $"{kind}.out.log"), Path.Combine(directory, $"{kind}.err.log"),
            Path.Combine(directory, $"{kind}.exit.txt"), Path.Combine(directory, $"{kind}.heartbeat.json"),
            Path.Combine(directory, $"{kind}.result.json"), Path.Combine(directory, $"{kind}.attempt.json"),
            CompletedAt: endedAt, ReconciledAt: reconciledAt, Kind: kind);
        File.WriteAllText(attempt.MetadataPath, JsonSerializer.Serialize(attempt));
        return attempt;
    }
}
