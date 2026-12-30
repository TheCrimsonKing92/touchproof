using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class SoloRepairCheckTimingTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Staging_emits_one_event_matching_the_receipt_even_for_partial_or_missing_splits(
        bool runBaseline, bool interruptBaseline)
    {
        using var scenario = new SoloRepairGateFixture("different-host");
        var request = scenario.Request(runBaseline);
        scenario.Verifier.Report = (context, arm) =>
        {
            var candidate = arm == FindingEvidenceArm.Candidate;
            var total = TimeSpan.FromMilliseconds(candidate ? 35 : 68);
            var partial = !candidate && interruptBaseline;
            var stamp = DateTimeOffset.UnixEpoch;
            var breakdown = new AcceptanceGatePhaseBreakdown("arm", "measured", total, total,
                total, TimeSpan.Zero, candidate
                    ? [new("build", TimeSpan.FromMilliseconds(13)), new("test", TimeSpan.FromMilliseconds(19))]
                    : [new("build", TimeSpan.FromMilliseconds(43))]);
            context.ReportProgress(new(request.GoalId, FocusedEvidenceExecution.ArmTimingPhase, arm.ToString(), null,
                null, null, stamp, stamp, stamp, total, 0, string.Empty, PhaseBreakdown: breakdown,
                Outcome: partial ? "partial" : "executed", Executor: Environment.MachineName));
            if (partial) throw new InvalidOperationException("Fixture interrupted the baseline after its build.");
        };

        var result = scenario.Run(request);
        Assert.Equal(interruptBaseline ? "unresolved" : runBaseline ? "introduced" : "failed", result.Outcome);
        Assert.Equal(result.Outcome, scenario.Run(request).Outcome);
        var timing = Assert.IsType<SoloRepairCheckTiming>(scenario.ReadEnvelope().Timing);
        Assert.Equal(Environment.MachineName, timing.Host);
        Assert.True(double.TryParse(timing.LeaseWaitMs, CultureInfo.InvariantCulture, out _));
        Assert.True(double.TryParse(timing.PreparationMs, CultureInfo.InvariantCulture, out _));
        Assert.False(timing.Shared);
        Assert.Equal(new SoloRepairArmTiming("35", "13", "19", "executed"), timing.Candidate);
        Assert.Equal(runBaseline
            ? new SoloRepairArmTiming("68", "43", "unknown", interruptBaseline ? "partial" : "executed")
            : new SoloRepairArmTiming("unknown", "unknown", "unknown", "not-executed"), timing.Baseline);

        using var entry = Assert.Single(File.ReadLines(scenario.Workspace.ConductEventsLogPath)
            .Where(line => line.Contains(SoloRepairCheckRunner.TimingEvent, StringComparison.Ordinal))
            .Select(line => JsonDocument.Parse(line)));
        Assert.Equal(SoloRepairCheckRunner.TimingEvent, entry.RootElement.GetProperty("eventKind").GetString());
        var detail = entry.RootElement.GetProperty("detail").GetString();
        Assert.Equal($"SOLO_REPAIR_CHECK_TIMING request={request.Key} host={timing.Host} lease_wait_ms={timing.LeaseWaitMs} " +
            $"preparation_ms={timing.PreparationMs} shared=false candidate=executed candidate_total_ms=35 candidate_build_ms=13 " +
            $"candidate_test_ms=19 baseline={timing.Baseline.Status} baseline_total_ms={timing.Baseline.TotalMs} " +
            $"baseline_build_ms={timing.Baseline.BuildMs} baseline_test_ms=unknown", detail);
    }

    [Fact]
    public void Completed_check_does_not_republish_timing_after_log_rotation()
    {
        using var scenario = new SoloRepairGateFixture("different-host");
        var request = scenario.Request();
        Assert.Equal("introduced", scenario.Run(request).Outcome);

        var log = scenario.Workspace.ConductEventsLogPath;
        var original = Assert.Single(File.ReadLines(log), IsTimingEvent);
        var generationPrefix = Path.Combine(Path.GetDirectoryName(log)!, Path.GetFileNameWithoutExtension(log));
        var oldGeneration = $"{generationPrefix}-20000101000000.log";
        File.Move(log, oldGeneration);
        for (var index = 1; index <= ConductEventLogWriter.DefaultRotatedGenerationCount; index++)
            File.WriteAllText($"{generationPrefix}-200001010000{index:00}.log", "{\"eventKind\":\"fixture\"}\n");
        Assert.DoesNotContain(oldGeneration,
            ConductEventLogGenerations.RequiredEventFiles(log, ConductEventLogWriter.DefaultRotatedGenerationCount));

        Assert.Equal("introduced", scenario.Run(request).Outcome);

        Assert.Equal([FindingEvidenceArm.Candidate, FindingEvidenceArm.Baseline], scenario.Verifier.Arms);
        Assert.Equal(original, Assert.Single(ConductEventLogGenerations.NewestFirst(log)
            .SelectMany(path => ConductEventLogGenerations.ReadFileLines(path)), IsTimingEvent));

        static bool IsTimingEvent(string line) => line.Contains(SoloRepairCheckRunner.TimingEvent, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Staged_timing_publication_recovers_without_rerunning_or_duplicating(bool reconcileBeforeRetry)
    {
        using var scenario = new SoloRepairGateFixture("different-host");
        var request = scenario.Request();
        var log = scenario.Workspace.ConductEventsLogPath;
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        var pending = Path.Combine(Path.GetDirectoryName(log)!, ConductEventLogWriter.PendingEventsDirectoryName);
        File.WriteAllText(pending, "pending directory temporarily unavailable");

        Assert.Throws<IOException>(() => scenario.Run(request));
        Assert.NotNull(scenario.Store.ReadCheckExecution(request.Key)?.Timing);
        File.Delete(pending);

        if (reconcileBeforeRetry)
        {
            var pair = new SoloRepairAttributionPair(scenario.Goal.Id.Value,
                SoloBaselineRepairStore.AttributionFindingKey(request.Finding), request.CheckoutSha, request.BaselineSha);
            var observation = new SoloRepairAttributionEvent.WaitObserved(pair, Guid.NewGuid(), "Recover staged timing",
                new(request.Key, request.ProofIdentity, MovedPair: false));
            var outcome = SoloBaselineRepairTransitions.Apply(scenario.Store, observation, TimeProvider.System);
            Assert.Equal("introduced", outcome.Reconciled?.Outcome);
            Assert.Null(scenario.Store.ReadCheckExecution(request.Key));
            Assert.NotNull(scenario.Store.ReadVerifiedCheck(request.Key, request.ProofIdentity)?.Timing);
            Assert.DoesNotContain(File.Exists(log) ? File.ReadLines(log) : [],
                line => line.Contains(SoloRepairCheckRunner.TimingEvent, StringComparison.Ordinal));
        }

        Assert.Equal("introduced", scenario.Run(request).Outcome);
        Assert.Equal("introduced", scenario.Run(request).Outcome);
        Assert.Equal([FindingEvidenceArm.Candidate, FindingEvidenceArm.Baseline], scenario.Verifier.Arms);
        Assert.Single(File.ReadLines(log), line => line.Contains(SoloRepairCheckRunner.TimingEvent, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Attribution_retries_timing_after_the_recovered_pass_settles_without_a_runner_retry()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var (goal, finding, context) = await SoloRepairWorkflowTests.RecordUnmovedPairFailure(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var key = SoloBaselineRepairStore.AttributionKey(goal.Id.Value, finding, context.CandidateSha, context.MainSha);
        var identity = SoloBaselineRepairStore.FocusedProofIdentity(key, finding, context.CandidateSha, context.MainSha, true, true);
        var request = new SoloRepairCheckRequest(key, finding, context.CandidateSha, context.MainSha, true, true, identity, goal.Id.Value);
        var verifier = new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root)
        {
            Finding = finding, AttributionCandidatePass = true, AttributionBaselinePass = true
        };

        var log = workspace.ConductEventsLogPath;
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        var pending = Path.Combine(Path.GetDirectoryName(log)!, ConductEventLogWriter.PendingEventsDirectoryName);
        File.WriteAllText(pending, "pending directory temporarily unavailable");
        Assert.Throws<IOException>(() => SoloRepairCheckRunner.Run(workspace, store, verifier,
            (_, _) => AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(workspace.OrchestratorDirectory), request));
        Assert.NotNull(store.ReadCheckExecution(key)?.Timing);

        const string testSource = "tests/Sample.Tests/SoloTests.cs";
        var coordinator = SoloRepairWorkflowTests.UnmovedPairCoordinator(fixture, workspace, verifier, context,
            readRecheckScope: (_, _, _) => new(true, [testSource], ReverseDependencyTestSelection.Resolved(["SoloTests"]),
                new Dictionary<string, IReadOnlyList<string>> { ["Sample.Tests.SoloTests"] = [testSource] })
                { Reason = "resolved" });
        var policy = ConductorAutonomyPolicy.Permissive with { MaxCriterionRetries = 0 };
        var prefix = goal.Id.Value[..8];
        Assert.Throws<IOException>(() => coordinator.TryAdvance(goal, prefix, policy, pass: Guid.NewGuid()));
        Assert.Null(store.ReadCheckExecution(key));
        Assert.Equal("passed", store.ReadVerifiedCheck(key, identity)?.Outcome);
        Assert.DoesNotContain(File.Exists(log) ? File.ReadLines(log) : [],
            line => line.Contains(SoloRepairCheckRunner.TimingEvent, StringComparison.Ordinal));
        File.Delete(pending);

        coordinator.TryAdvance(goal, prefix, policy, pass: Guid.NewGuid());
        coordinator.TryAdvance(goal, prefix, policy, pass: Guid.NewGuid());
        Assert.Equal((finding.Request!, finding.Candidate), Assert.Single(verifier.FocusedRuns));
        using var entry = JsonDocument.Parse(Assert.Single(File.ReadLines(log), line =>
            line.Contains(SoloRepairCheckRunner.TimingEvent, StringComparison.Ordinal)));
        Assert.Equal($"{SoloRepairCheckRunner.TimingEvent}:{key}", entry.RootElement.GetProperty("event_id").GetString());
    }

    [Fact]
    public void Mtp_timeout_receipts_supply_the_measured_arm_splits()
    {
        var elapsed = TimeSpan.FromSeconds(20);
        var test = new AcceptanceCheckResult("test", false, 1, null, DurationMilliseconds: 10_500,
            CompletionDecision: new(false, "timed-out", true, 1, null, null, "unknown"));
        test = test with { ResultSummary = AcceptancePhaseElapsedSummary.Combine(test, null, 7_500) };
        var phase = Assert.IsType<AcceptanceGatePhaseBreakdown>(FocusedEvidenceExecution.ReadArmPhaseBreakdown([test], elapsed));
        Assert.Equal(elapsed, phase.TotalDuration);
        Assert.Equal([new("build", TimeSpan.FromSeconds(7)), new("test", TimeSpan.FromSeconds(10))], phase.Phases);

        var build = new AcceptanceCheckResult("build", false, 1, null, DurationMilliseconds: 9_500,
            FailureClassification: AcceptanceFailureClassifications.BuildPhaseTimeout);
        phase = Assert.IsType<AcceptanceGatePhaseBreakdown>(FocusedEvidenceExecution.ReadArmPhaseBreakdown([build], elapsed));
        Assert.Equal(new AcceptanceGatePhaseDuration("build", TimeSpan.FromMilliseconds(9_500)), Assert.Single(phase.Phases));
        Assert.Null(FocusedEvidenceExecution.ReadArmPhaseBreakdown([test with { ResultSummary = null }], elapsed));
    }

    [Fact]
    public void Batch_preparation_failure_stages_shared_timing_for_each_member()
    {
        using var scenario = new SoloRepairGateFixture("different-host");
        var template = scenario.Request();
        var invalidCheckout = new string('0', 40);
        var members = new[] { "first-batch-member", "second-batch-member" }.Select(key =>
        {
            var request = template with
            {
                Key = key, CheckoutSha = invalidCheckout,
                ProofIdentity = SoloBaselineRepairStore.FocusedProofIdentity(key, template.Finding, invalidCheckout,
                    template.BaselineSha, true, true)
            };
            return new SoloRepairCheckBatch.Member(request, template.Finding.Project!, []);
        }).ToArray();
        var batch = new SoloRepairCheckBatch(scenario.Goal.Id.Value, members);
        SoloRepairCheckRunner.RunBatch(scenario.Workspace, scenario.Store, scenario.Verifier,
            (_, _) => AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(scenario.Workspace.OrchestratorDirectory), batch);

        Assert.Empty(scenario.Verifier.Arms);
        var events = File.ReadLines(scenario.Workspace.ConductEventsLogPath)
            .Where(line => line.Contains(SoloRepairCheckRunner.TimingEvent, StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, events.Length);
        var timings = new List<SoloRepairCheckTiming>();
        foreach (var member in members)
        {
            var path = Path.Combine(scenario.Store.ResultDirectory(member.Request.Key), "focused-result.json");
            var envelope = JsonSerializer.Deserialize<SoloRepairVerifierResult>(File.ReadAllBytes(path))!;
            Assert.Equal("unresolved", envelope.Receipt.Outcome);
            var timing = Assert.IsType<SoloRepairCheckTiming>(envelope.Timing);
            Assert.True(timing.Shared);
            Assert.True(double.TryParse(timing.PreparationMs, CultureInfo.InvariantCulture, out _));
            Assert.Equal("not-executed", timing.Candidate.Status);
            Assert.Equal("not-executed", timing.Baseline.Status);
            Assert.Single(events, line => line.Contains($"request={member.Request.Key} ", StringComparison.Ordinal));
            timings.Add(timing);
        }
        Assert.Equal(timings[0], timings[1]);
    }
}
