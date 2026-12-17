using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: all time is passed as values and file fixtures use private directories.
public sealed class ActivationAdmissionProbeTrackerTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static string Probe(string phase, string id = "a", int waiting = 2) =>
        new ActivationAdmissionProbeLine(1, phase, phase == "none" ? "none" : id, waiting).Format();

    [Xunit.Fact]
    public void OneAttempt_AllThreePhases_Satisfies()
    {
        var tracker = new ActivationAdmissionProbeTracker();
        Assert.Equal(ActivationAdmissionProbeState.Pending, tracker.Observe(Probe("admitted"), Start).State);
        Assert.Equal(ActivationAdmissionProbeState.Pending, tracker.Observe(Probe("terminal"), Start).State);
        Assert.Equal(ActivationAdmissionProbeState.Satisfied, tracker.Observe(Probe("released"), Start).State);
        Assert.Equal(ActivationAdmissionProbeState.Satisfied, tracker.Evaluate(Start.AddDays(1)).State);
    }

    [Xunit.Fact]
    public void EmptyQueue_ThirdHealthyTick_Skips()
    {
        var tracker = new ActivationAdmissionProbeTracker();
        tracker.Observe(Probe("none", waiting: 0), Start);
        for (var tick = 1; tick <= 3; tick++)
            Assert.Equal(tick == 3 ? ActivationAdmissionProbeState.Skipped : ActivationAdmissionProbeState.Pending,
                tracker.Observe($"TICK_END tick={tick} activation=true", Start).State);
        Assert.Equal("no-verified-goal-waiting", tracker.Evaluate(Start).SkipReason);
    }

    [Xunit.Fact]
    public void WaitingContinuously_AdmissionDeadline_Trips()
    {
        var tracker = new ActivationAdmissionProbeTracker();
        tracker.Observe(Probe("none"), Start);
        Assert.Equal(Start + AcceptanceAdmissionPathSet.AdmissionTimeout, tracker.NextDeadline);
        var verdict = tracker.Observe("other output", Start + AcceptanceAdmissionPathSet.AdmissionTimeout);
        Assert.Equal(ActivationAdmissionProbeState.Tripped, verdict.State);
        Assert.Equal(ConductorActivationRevertReason.ProbeNotAdmitted, verdict.Reason);
        Assert.Equal("admission-timeout", verdict.Rule);
    }

    [Xunit.Fact]
    public void AdmittedWithoutRelease_StallDeadline_TripsOnPoll()
    {
        var tracker = new ActivationAdmissionProbeTracker();
        tracker.Observe(Probe("admitted"), Start);
        tracker.Observe(Probe("terminal"), Start.AddMinutes(1));
        Assert.Equal(Start + AcceptanceAdmissionPathSet.ProgressStallWindow, tracker.NextDeadline);
        var verdict = tracker.Evaluate(Start + AcceptanceAdmissionPathSet.ProgressStallWindow);
        Assert.Equal(ActivationAdmissionProbeState.Tripped, verdict.State);
        Assert.Equal(ConductorActivationRevertReason.ProbeNotCompleted, verdict.Reason);
    }

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void AdmittedAttempt_FreshHeartbeatAndOneLaneCompletion_SatisfiesBeforeTerminal(bool heartbeatFirst)
    {
        var tracker = new ActivationAdmissionProbeTracker();
        tracker.Observe(Probe("admitted"), Start);
        var first = Start.AddMinutes(1);
        var second = first + AcceptanceAdmissionPathSet.ProgressStallWindow;
        Assert.Equal(ActivationAdmissionProbeState.Pending, tracker.ObserveProgress(new("other-attempt", first, 1), first).State);

        var firstProgress = heartbeatFirst ? new ActivationAdmissionProbeProgress("a", first, 0) : new("a", Start, 1);
        Assert.Equal(ActivationAdmissionProbeState.Pending, tracker.ObserveProgress(firstProgress, first).State);
        var secondProgress = heartbeatFirst ? new ActivationAdmissionProbeProgress("a", null, 1) : new("a", second, 0);
        var verdict = tracker.ObserveProgress(secondProgress, second);

        Assert.Equal(ActivationAdmissionProbeState.Satisfied, verdict.State);
        Assert.Equal("heartbeat-and-lane", verdict.Rule);
        Assert.Equal("admitted", tracker.DecisionLine?.Phase);
        Assert.Equal(verdict, tracker.Evaluate(Start.AddDays(1)));
    }

    [Xunit.Fact]
    public void ProgressingAttempt_NinetySimulatedMinutes_NeverTrips()
    {
        var tracker = new ActivationAdmissionProbeTracker();
        tracker.Observe(Probe("admitted"), Start);
        foreach (var minute in Enumerable.Range(1, 18).Select(step => step * 5).Append(61).Order())
        {
            var now = Start.AddMinutes(minute);
            tracker.ObserveProgress(new("a", now, 0), now);
            Assert.Equal(ActivationAdmissionProbeState.Pending, tracker.Evaluate(now).State);
        }
    }

    [Xunit.Fact]
    public void AdmittedAttempt_NoHeartbeatOrLaneCompletionForStallWindow_TripsProbeNotCompleted()
    {
        var tracker = new ActivationAdmissionProbeTracker();
        tracker.Observe(Probe("admitted"), Start);
        var deadline = Start + AcceptanceAdmissionPathSet.ProgressStallWindow;
        Assert.Equal(ActivationAdmissionProbeState.Pending, tracker.Evaluate(deadline.AddSeconds(-1)).State);

        var verdict = tracker.Evaluate(deadline);

        Assert.Equal(ActivationAdmissionProbeState.Tripped, verdict.State);
        Assert.Equal(ConductorActivationRevertReason.ProbeNotCompleted, verdict.Reason);
        Assert.Equal("stalled-attempt", verdict.Rule);
    }

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void AdmittedAttempt_RepeatedProgressDoesNotExtendDeadline(bool heartbeat)
    {
        var tracker = new ActivationAdmissionProbeTracker();
        tracker.Observe(Probe("admitted"), Start);
        var progressAt = Start.AddMinutes(1);
        var progress = heartbeat ? new ActivationAdmissionProbeProgress("a", progressAt, 0) : new("a", null, 1, progressAt);
        tracker.ObserveProgress(progress, Start.AddMinutes(2));
        var deadline = progressAt + AcceptanceAdmissionPathSet.ProgressStallWindow;
        Assert.Equal(deadline, tracker.NextDeadline);
        Assert.Equal(ActivationAdmissionProbeState.Pending, tracker.ObserveProgress(progress, deadline.AddSeconds(-1)).State);
        Assert.Equal(ConductorActivationRevertReason.ProbeNotCompleted, tracker.ObserveProgress(progress, deadline).Reason);
    }

    [Xunit.Fact]
    public void TerminalAndReleasedWithoutLaneCompletion_StillSatisfies()
    {
        var tracker = new ActivationAdmissionProbeTracker();
        tracker.Observe(Probe("admitted"), Start);
        Assert.Equal(ActivationAdmissionProbeState.Pending, tracker.Observe(Probe("terminal"), Start.AddMinutes(1)).State);

        var verdict = tracker.Observe(Probe("released"), Start + AcceptanceAdmissionPathSet.ProgressStallWindow);

        Assert.Equal(ActivationAdmissionProbeState.Satisfied, verdict.State);
        Assert.Equal("terminal-released", verdict.Rule);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void ProgressReader_UsesOnlyArtifactsOfTheAdmittedAttempt(bool grouped)
    {
        const string goal = "abcdef01000000000000000000000000";
        const string soloAttempt = "abcdef01-0-20261216114835564-11111111111111111111111111111111";
        const string groupedAttempt = "22222222222222222222222222222222";
        const string innerAttempt = "abcdef01-gate-20261216114835565-33333333333333333333333333333333";
        var state = CreateTempDirectory();
        try
        {
            var attempt = grouped ? groupedAttempt : soloAttempt;
            var directory = Path.Combine(state, "acceptance-gate-attempts", goal);
            Directory.CreateDirectory(directory);
            var prefix = Path.Combine(directory, grouped ? innerAttempt : soloAttempt);
            var progressAt = Start.AddMinutes(1);
            var heartbeat = new GateHeartbeatSnapshot(goal, "test", "lane", null, null, null, "running",
                Start, progressAt, progressAt, 0, 0, 0);
            var heartbeatPath = prefix + ".lane.gate-heartbeat.json";
            GateHeartbeatArtifacts.Write(heartbeatPath, heartbeat);
            GateHeartbeatArtifacts.Write(prefix + ".heartbeat.json", heartbeat with { LastProgressAt = Start.AddMinutes(2) });
            GateHeartbeatArtifacts.Write(Path.Combine(directory, innerAttempt + "-sibling.lane.gate-heartbeat.json"),
                heartbeat with { LastProgressAt = Start.AddMinutes(2) });
            const string trx = "<TestRun><Results><UnitTestResult testName='Fixture.Tests.Case' duration='00:00:02' outcome='Passed'/></Results></TestRun>";
            File.WriteAllText(prefix + ".lane.trx", trx);
            File.SetLastWriteTimeUtc(prefix + ".lane.trx", progressAt.UtcDateTime);
            File.WriteAllText(prefix + ".lane-run-1.trx", trx);

            var now = Start.AddMinutes(2);
            if (grouped)
            {
                Assert.Null(ConductorContinuitySupervisor.ReadActivationProbeProgress(state, attempt, now));
                var outerDirectory = Path.Combine(state, "grouped-gate-attempts", attempt);
                Directory.CreateDirectory(outerDirectory);
                File.WriteAllText(Path.Combine(outerDirectory, attempt + ".out.log"),
                    $"PHASE_PROGRESS goal=abcdef01 phase=test elapsed_ms=60000 target=lane child_pid=1 output_bytes=0 heartbeat=\"{heartbeatPath}\" ts={progressAt:O}");
            }

            Assert.Equal(new ActivationAdmissionProbeProgress(attempt, progressAt, 1, progressAt),
                ConductorContinuitySupervisor.ReadActivationProbeProgress(state, attempt, now));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(state);
        }
    }

    [Xunit.Fact]
    public void AdmissionBeforeDeadline_StopsWaitingClock()
    {
        var tracker = new ActivationAdmissionProbeTracker();
        tracker.Observe(Probe("none"), Start);
        tracker.Observe(Probe("admitted"), Start.AddMinutes(5).AddSeconds(-1));
        Assert.Equal(ActivationAdmissionProbeState.Pending, tracker.Evaluate(Start.AddMinutes(6)).State);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void ReleaseWithoutFullSequence_DoesNotSatisfy(bool admitted)
    {
        var tracker = new ActivationAdmissionProbeTracker();
        if (admitted) tracker.Observe(Probe("admitted"), Start);
        Assert.Equal(ActivationAdmissionProbeState.Pending, tracker.Observe(Probe("released"), Start).State);
    }

    [Xunit.Fact]
    public void DifferentAttempt_CannotBorrowTerminalPhase()
    {
        var tracker = new ActivationAdmissionProbeTracker();
        tracker.Observe(Probe("admitted"), Start);
        tracker.Observe(Probe("terminal"), Start);
        tracker.Observe(Probe("admitted", "b"), Start);
        Assert.Equal(ActivationAdmissionProbeState.Pending, tracker.Observe(Probe("released", "b"), Start).State);
    }

    [Xunit.Fact]
    public void QueueClears_ResetsContinuousWait()
    {
        var tracker = new ActivationAdmissionProbeTracker();
        tracker.Observe(Probe("none"), Start);
        tracker.Observe(Probe("none", waiting: 0), Start.AddMinutes(4));
        tracker.Observe(Probe("none"), Start.AddMinutes(5));
        Assert.Equal(ActivationAdmissionProbeState.Pending, tracker.Evaluate(Start.AddMinutes(9)).State);
    }

    [Xunit.Fact]
    public void AbandonedAttempt_NextAttemptGetsItsOwnClock()
    {
        var tracker = new ActivationAdmissionProbeTracker();
        tracker.Observe(Probe("admitted"), Start);
        tracker.Observe(Probe("none"), Start.AddMinutes(59));
        tracker.Observe(Probe("admitted", "b"), Start.AddMinutes(59));
        Assert.Equal(ActivationAdmissionProbeState.Pending, tracker.Evaluate(Start.AddMinutes(61)).State);
    }

    [Xunit.Fact]
    public void OldBuildWithoutProbe_ThirdTick_SkipsWithDistinctReason()
    {
        var tracker = new ActivationAdmissionProbeTracker();
        for (var tick = 1; tick <= 3; tick++) tracker.Observe($"TICK_END tick={tick} activation=true", Start);
        Assert.Equal("probe-line-absent", tracker.Evaluate(Start).SkipReason);
    }

    [Xunit.Fact]
    public void StampedLine_ParsesAndMalformedLine_IsIgnored()
    {
        var line = Probe("admitted") + " ts=2026-10-16T00:00:00Z";
        Assert.True(ActivationAdmissionProbeLine.TryParse(line, out var sample));
        Assert.Equal("a", sample.Attempt);
        Assert.Null(sample.Rule);
        var decided = sample with { Verdict = ActivationAdmissionProbeState.Satisfied, Rule = "heartbeat-and-lane" };
        Assert.True(ActivationAdmissionProbeLine.TryParse(decided.Format(), out var parsed));
        Assert.Equal(decided, parsed);
        Assert.False(ActivationAdmissionProbeLine.TryParse(Probe("bogus"), out _));
        Assert.False(ActivationAdmissionProbeLine.TryParse("ACTIVATION_ADMISSION_PROBE tick=bad", out _));
    }
}
