using Mcg.AgentOrchestrator.App.Orchestration;
using ProcessOutput = Mcg.AgentOrchestrator.App.Orchestration.ConductorHandoffSchemaUpgrade.ProcessOutput;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: the runner is injected and each fixture owns its state and relaunch log.
public sealed class ConductorHandoffPlanRetryTests
{
    private const string ShmDenial = "Error: Access to the path 'C:\\x y\\.orchestrator\\operator-intents.db-shm' is denied.";

    [Xunit.Fact]
    public void TransientShmDenial_ThenCurrentPlan_RetriesOnceAndProceedsUnchanged()
    {
        using var fixture = new Fixture("LOOP_RELAUNCH_DETACH active=1");
        var outcome = fixture.Execute((attempt, _) => attempt == 1 ? new(1, "", ShmDenial) : fixture.CurrentPlan);

        Assert.Equal(2, fixture.PlanCalls);
        Assert.Equal(0, fixture.SetupCalls);
        Assert.Equal("unchanged", outcome.Result);
        Assert.NotNull(outcome.Before);
        Assert.Null(outcome.PlanExitCode);
        Assert.Null(outcome.PlanStderr);

        var record = QuiescenceRequiredCommitRecord.ForOrchestratorDirectory(fixture.StateDirectory);
        var events = new List<string>();
        record.ObserveHandoff(outcome, Fixture.Commit, 1, DateTimeOffset.UnixEpoch, events.Add);
        Assert.False(record.IsSet());
        Assert.Empty(events);
    }

    [Xunit.Fact]
    public void PersistentShmDenial_StopsAtThreeAttemptsAndCarriesLastFailure()
    {
        using var fixture = new Fixture();
        var outcome = fixture.Execute((attempt, _) => new(attempt, "", $"{ShmDenial} Attempt {attempt}."));

        Assert.Equal(3, fixture.PlanCalls);
        Assert.Equal(0, fixture.SetupCalls);
        Assert.True(outcome.Failed);
        Assert.False(outcome.SetupStarted);
        Assert.Equal("plan-unavailable", outcome.Reason);
        Assert.Equal("Successor setup plan is unavailable. The stores requiring backup could not be determined.", outcome.Detail);
        Assert.Equal(3, outcome.PlanExitCode);
        Assert.Equal($"{ShmDenial} Attempt 3.", outcome.PlanStderr);
    }

    [Xunit.Theory]
    [Xunit.InlineData("The process cannot access the file \"C:\\state folder\\store.db-WAL\" because it is being used by another process.")]
    [Xunit.InlineData("sharing violation (/var/state with spaces/store.db-shm)")]
    [Xunit.InlineData("Permission denied: [ /var/state with spaces/store.db-wal ]")]
    [Xunit.InlineData("Permission denied: [/var/state.v2 archive/store.db-wal]")]
    [Xunit.InlineData("Sharing violation (C:\\state.v2 archive\\store.db-shm)")]
    [Xunit.InlineData("Permission denied: ['/var/state.db archive/store.db-wal']")]
    [Xunit.InlineData("Permission denied: /var/state/store.db-wal.")]
    [Xunit.InlineData("Permission denied: /var/state/store.db-wal|last opened backups/store.db")]
    [Xunit.InlineData("Permission denied: backups/store.db-wal")]
    [Xunit.InlineData("Opening '/var/state/store.db': '/var/state with spaces/store.db-wal': Permission denied.")]
    public void SidecarSharingDiagnostics_AreRetried(string stderr)
    {
        using var fixture = new Fixture();
        var outcome = fixture.Execute((attempt, _) => attempt == 1 ? new(1, "", stderr) : fixture.CurrentPlan);

        Assert.Equal(2, fixture.PlanCalls);
        Assert.Equal("unchanged", outcome.Result);
        Assert.NotNull(outcome.Before);
    }

    [Xunit.Theory]
    [Xunit.InlineData(1, "", "database is locked: /var/state/store.db-wal", true)]
    [Xunit.InlineData(0, "not a setup plan", "", true)]
    [Xunit.InlineData(0, "not a setup plan", ShmDenial, true)]
    [Xunit.InlineData(1, "", "Permission denied: /var/state/store.db", true)]
    [Xunit.InlineData(1, "", "Permission denied: /var/state/store.db-shmoo", true)]
    [Xunit.InlineData(1, "", "Permission denied: /var/state/store.db-shm.bak", true)]
    [Xunit.InlineData(1, "", "Permission denied: /var/state/store.db-shm/other.db", true)]
    [Xunit.InlineData(1, "", "Access to the path '/var/state/store.db' is denied. Last opened: '/var/state/store.db-wal'", true)]
    [Xunit.InlineData(1, "", "Permission denied: /var/state/store.db. Last opened: /var/state/store.db-wal", true)]
    [Xunit.InlineData(1, "", "Permission denied: /var/state/store.db while inspecting backups/store.db-wal", true)]
    [Xunit.InlineData(1, "", "Permission denied: [/var/state/store.db while inspecting backups/store.db-wal]", true)]
    [Xunit.InlineData(1, "", "Permission denied: [C:\\state\\store.db | last opened backups\\store.db-wal]", true)]
    [Xunit.InlineData(1, "", "Permission denied: /var/state/store.db|backups/store.db-wal", true)]
    [Xunit.InlineData(1, "", "sharing violation (/var/state/store.db while inspecting backups/store.db-wal)", true)]
    [Xunit.InlineData(1, "", "Permission denied: '/var/state/store.db-wal (old)'", true)]
    [Xunit.InlineData(1, "", "Permission denied: /var/state/store.db\nOther context: /var/state/store.db-shm", true)]
    [Xunit.InlineData(1, "", ShmDenial, false)]
    public void NonRetryablePlanOutputs_MakeOneCall(int exitCode, string stdout, string stderr, bool terminationConfirmed)
    {
        using var fixture = new Fixture();
        var outcome = fixture.Execute((_, _) => new(exitCode, stdout, stderr, terminationConfirmed));

        Assert.Equal(1, fixture.PlanCalls);
        Assert.True(outcome.Failed);
        Assert.Equal("plan-unavailable", outcome.Reason);
        Assert.Equal(exitCode, outcome.PlanExitCode);
        Assert.Equal(stderr.Replace('\n', ' '), outcome.PlanStderr);
    }

    [Xunit.Fact]
    public void TimedOutPlanWithSharingDiagnostic_MakesOneCall()
    {
        using var fixture = new Fixture();
        var deadlineFired = false;
        var outcome = fixture.Execute((_, token) =>
        {
            deadlineFired = token.IsCancellationRequested;
            return new(1, "", ShmDenial);
        }, setupTimeout: TimeSpan.Zero);

        Assert.True(deadlineFired);
        Assert.Equal(1, fixture.PlanCalls);
        Assert.Equal("plan-unavailable", outcome.Reason);
        Assert.Equal(1, outcome.PlanExitCode);
    }

    [Xunit.Fact]
    public void UnobservedExitCode_IsNeitherRetriedNorReported()
    {
        using var fixture = new Fixture();
        var outcome = fixture.Execute((_, _) => new(-1, "", ShmDenial) { ExitCodeObserved = false });

        Assert.Equal(1, fixture.PlanCalls);
        Assert.Equal("plan-unavailable", outcome.Reason);
        Assert.Null(outcome.PlanExitCode);
        Assert.Equal(ShmDenial, outcome.PlanStderr);
    }

    [Xunit.Fact]
    public void RunnerExceptionAfterSharingFailure_PreservesPreviousOutput()
    {
        using var fixture = new Fixture();
        var outcome = fixture.Execute((attempt, _) => attempt == 1
            ? new(7, "", ShmDenial)
            : throw new InvalidOperationException("Runner returned no process output."));

        Assert.Equal(2, fixture.PlanCalls);
        Assert.Equal("plan-unavailable", outcome.Reason);
        Assert.Equal(7, outcome.PlanExitCode);
        Assert.Equal(ShmDenial, outcome.PlanStderr);
    }

    [Xunit.Fact]
    public void RunnerExceptionOnFirstAttempt_LeavesDiagnosticsUnavailable()
    {
        using var fixture = new Fixture();
        var outcome = fixture.Execute((_, _) => throw new InvalidOperationException("Runner returned no process output."));

        Assert.Equal(1, fixture.PlanCalls);
        Assert.Equal("plan-unavailable", outcome.Reason);
        Assert.Null(outcome.PlanExitCode);
        Assert.Null(outcome.PlanStderr);
    }

    [Xunit.Fact]
    public void CallerCancellationStopsAnOtherwiseRetryableFailure()
    {
        using var fixture = new Fixture();
        using var caller = new CancellationTokenSource();

        Assert.ThrowsAny<OperationCanceledException>(() => fixture.Execute((_, _) =>
        {
            caller.Cancel();
            return new(1, "", ShmDenial);
        }, cancellationToken: caller.Token));
        Assert.Equal(1, fixture.PlanCalls);
    }

    [Xunit.Fact]
    public void PlanStderr_CollapsesLineBreakRunsAndPreservesOtherWhitespace()
    {
        using var fixture = new Fixture();
        var outcome = fixture.Execute((_, _) => new(1, "", "  a\r\n\r\nb\u0085\u2028\u2029c\t d\n"));

        Assert.Equal("a b c\t d", outcome.PlanStderr);
    }

    [Xunit.Fact]
    public void PlanStderr_TruncatesWithoutSplittingSurrogates()
    {
        using var fixture = new Fixture();
        var prefix = new string('a', 2046);
        var outcome = fixture.Execute((_, _) => new(1, "", prefix + "\U0001F642" + new string('b', 3000)));

        Assert.Equal(prefix + "…", outcome.PlanStderr);
    }

    private sealed class Fixture : IDisposable
    {
        internal const string Commit = "0123456789abcdef0123456789abcdef01234567";
        private readonly string _root = Directory.CreateTempSubdirectory("handoff-plan-retry-").FullName;
        private readonly string _stdoutPath;
        internal string StateDirectory { get; }
        internal int PlanCalls { get; private set; }
        internal int SetupCalls { get; private set; }
        internal ProcessOutput CurrentPlan => new(0,
            $"a: recorded 2; required 2; action current ({Path.Combine(StateDirectory, "a.db")})", "");

        internal Fixture(string drainLog = "LOOP_RELAUNCH_DRAIN active=0 liveGates=0")
        {
            StateDirectory = Directory.CreateDirectory(Path.Combine(_root, ".orchestrator")).FullName;
            _stdoutPath = Path.Combine(_root, "retained.out.log");
            File.WriteAllText(_stdoutPath, drainLog);
        }

        internal ConductorHandoffSchemaUpgrade.Outcome Execute(Func<int, CancellationToken, ProcessOutput> plan,
            TimeSpan? setupTimeout = null, CancellationToken cancellationToken = default)
        {
            var upgrade = new ConductorHandoffSchemaUpgrade(StateDirectory, _root, (_, arguments, token) =>
            {
                if (arguments.Contains("--plan"))
                    return plan(++PlanCalls, token);
                SetupCalls++;
                return new(1, "", "Unexpected setup call.");
            }, setupTimeout: setupTimeout, planRetryDelay: TimeSpan.Zero);
            return upgrade.Execute("successor.dll", Commit, [], previousChildExited: true, _stdoutPath, cancellationToken);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
