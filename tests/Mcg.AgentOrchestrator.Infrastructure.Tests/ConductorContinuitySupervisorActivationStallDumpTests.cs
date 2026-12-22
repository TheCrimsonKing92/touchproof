using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class ConductorContinuitySupervisorActivationStallDumpTests
{
    private const int CandidatePid = 4242;
    private static readonly TimeSpan ActivationTimeout = TimeSpan.FromMinutes(10);

    [Fact]
    public async Task FirstTickOutputSilenceStallCapturesDumpBeforeRevert()
    {
        using var scenario = new Scenario();
        await scenario.RunAsync(CandidateOutcome.FirstTickStall);

        AssertCapturedRevert(scenario);
        Assert.Contains("first-tick result=expired expired-limit=silence", scenario.Reverted.Detail,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task TickGapStallAfterHealthyTickCapturesDumpBeforeRevert()
    {
        using var scenario = new Scenario();
        await scenario.RunAsync(CandidateOutcome.TickGapStall);

        AssertCapturedRevert(scenario);
        Assert.Contains("reason=TickStall detail=lastHealthyTick=1", scenario.Reverted.Detail,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureRunsBeforeCandidateCancellation(bool afterHealthyTick)
    {
        using var scenario = new Scenario();
        await scenario.RunAsync(afterHealthyTick ? CandidateOutcome.TickGapStall : CandidateOutcome.FirstTickStall);

        Assert.Equal(["capture", "cancel"], scenario.CandidateActions);
        AssertCapturedRevert(scenario);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NotCapturedOrThrowingCaptureStillReverts(bool afterHealthyTick, bool throws)
    {
        using var scenario = new Scenario();
        await scenario.RunAsync(afterHealthyTick ? CandidateOutcome.TickGapStall : CandidateOutcome.FirstTickStall,
            () => throws ? throw new InvalidOperationException("scripted capture failure")
                : ConductorDumpCaptureResult.NotCaptured("tool-missing"));

        var reason = throws ? "error=InvalidOperationException" : "tool-missing";
        Assert.Contains($"dump=not-captured reason={reason} reason=TickStall detail=", scenario.Reverted.Detail,
            StringComparison.Ordinal);
        Assert.Equal([(CandidatePid, scenario.LogDirectory)], scenario.CaptureCalls);
        Assert.Single(scenario.Events, evt => evt.Operation == "activation" && evt.Status == "restored");
    }

    [Fact]
    public async Task SelfExitedCandidateRevertsWithoutDumpAttempt()
    {
        using var scenario = new Scenario();
        await scenario.RunAsync(CandidateOutcome.SelfExited);

        Assert.Contains("reason=SuccessorExited detail=exit=3", scenario.Reverted.Detail, StringComparison.Ordinal);
        Assert.Empty(scenario.CaptureCalls);
        Assert.DoesNotContain("dump=", scenario.Reverted.Detail, StringComparison.Ordinal);
    }

    private static void AssertCapturedRevert(Scenario scenario)
    {
        var reverted = scenario.Reverted;
        Assert.Equal([(CandidatePid, scenario.LogDirectory)], scenario.CaptureCalls);
        Assert.StartsWith("ACTIVATION_REVERTED ", reverted.Detail, StringComparison.Ordinal);
        Assert.Contains($"dump=captured path={scenario.DumpPath} reason=TickStall detail=", reverted.Detail,
            StringComparison.Ordinal);
        using var payload = JsonDocument.Parse(reverted.PayloadJson!);
        Assert.Equal("TickStall", payload.RootElement.GetProperty("reason").GetString());
        const string detailField = " detail=";
        var detailStart = reverted.Detail.IndexOf(detailField, StringComparison.Ordinal) + detailField.Length;
        Assert.Equal(reverted.Detail[detailStart..], payload.RootElement.GetProperty("detail").GetString());
    }

    private enum CandidateOutcome { FirstTickStall, TickGapStall, SelfExited }

    private sealed class Scenario : IConductorSupervisorProcessHost, IConductorDiagnosticDumpCapture, IRunEventStore, IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mcg-activation-stall-dump-");
        private readonly ManualClock _clock = new();
        private readonly TaskCompletionSource<ConductorSupervisorProcessResult> _candidateExit =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CandidateOutcome _outcome;
        private Func<ConductorDumpCaptureResult>? _capture;
        private ConductorSupervisorProcessRequest? _candidate;
        private int _launches;

        internal string LogDirectory => Path.Combine(_root.FullName, "logs");
        internal string DumpPath => Path.Combine(LogDirectory, "scripted activation.dmp");
        internal List<(int? Pid, string OutputDirectory)> CaptureCalls { get; } = [];
        internal List<string> CandidateActions { get; } = [];
        internal List<RunEventAppend> Events { get; } = [];
        internal RunEventAppend Reverted =>
            Assert.Single(Events, evt => evt.Operation == "activation" && evt.Status == "reverted");

        internal async Task RunAsync(CandidateOutcome outcome, Func<ConductorDumpCaptureResult>? capture = null)
        {
            _outcome = outcome;
            _capture = capture;
            var root = _root.FullName;
            var workspace = OrchestratorWorkspace.ForDirectory(root, root, "default", new(root, root));
            var successor = Path.Combine(root, "candidate");
            var supervisor = new ConductorContinuitySupervisor(this, this,
                timeProvider: _clock, delay: (_, _) => Task.CompletedTask,
                verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"),
                inspectStores: () => [new("fixture-store", "fixture.db", 1, 1)],
                stageSuccessor: _ => new(successor, Path.Combine(successor, "Mcg.AgentOrchestrator.App.dll"),
                    "head-next", "head-next", "LOOP_START selfCheck=true"),
                dotnetPath: "dotnet-test", activationHealthyTicks: 3, activationStallTimeout: ActivationTimeout,
                tickStallBudget: TimeSpan.FromHours(1), activationDelay: AdvanceActivationDeadline,
                changedPathsBetween: (_, _) => [], dumpCapture: this)
            {
                ActivationRevertWorkspaceFactory = () => workspace,
                RevertFailedActivation = (_, _, _) => new(ActivationFailedMainRevert.Outcome.Held, Reason: "fixture")
            };
            var token = TestContext.Current.CancellationToken;
            var exit = await supervisor.RunAsync(["conduct", "--loop"], root, root,
                "default", "default", cancellationToken: token).WaitAsync(token);
            Assert.Equal(0, exit);
            Assert.Equal(3, _launches);
        }

        public Task<ConductorSupervisorProcessResult> RunAsync(
            ConductorSupervisorProcessRequest request, CancellationToken cancellationToken)
        {
            switch (_launches++)
            {
                case 0:
                    ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, new("max-duration", 1, 1, true));
                    return Task.FromResult(new ConductorSupervisorProcessResult(0, 100));
                case 1:
                    request.OnStandardOutputLine!("LOOP_READY lock=acquired");
                    if (_outcome == CandidateOutcome.SelfExited)
                    {
                        request.OnProcessStarted!(CandidatePid);
                        request.OnStandardOutputLine("LOOP_START tick=0");
                        _clock.Advance(ActivationTimeout);
                        return Task.FromResult(new ConductorSupervisorProcessResult(3, CandidatePid));
                    }
                    _candidate = request;
                    cancellationToken.Register(() =>
                    {
                        CandidateActions.Add("cancel");
                        _candidateExit.TrySetResult(new(-1, CandidatePid));
                    });
                    return _candidateExit.Task;
                case 2:
                    Assert.Null(request.CommandPrefix);
                    request.OnStandardOutputLine!("LOOP_READY lock=acquired");
                    request.OnStandardOutputLine("LOOP_START tick=0");
                    for (var tick = 1; tick <= 3; tick++)
                        request.OnStandardOutputLine($"TICK_END tick={tick} activation=true");
                    ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, new("stop-file", 3, 0, false));
                    return Task.FromResult(new ConductorSupervisorProcessResult(0, 102));
                default:
                    throw new InvalidOperationException("Unexpected extra child launch.");
            }
        }

        private Task AdvanceActivationDeadline(TimeSpan duration, CancellationToken cancellationToken)
        {
            if (_candidate is { } candidate)
            {
                _candidate = null;
                candidate.OnProcessStarted!(CandidatePid);
                candidate.OnStandardOutputLine!("LOOP_START tick=0");
                if (_outcome == CandidateOutcome.TickGapStall)
                    candidate.OnStandardOutputLine("TICK_END tick=1 activation=true");
            }
            else
            {
                _clock.Advance(duration);
            }
            return Task.CompletedTask;
        }

        public Task<ConductorDumpCaptureResult> CaptureAsync(
            int? processId, string outputDirectory, CancellationToken cancellationToken)
        {
            CandidateActions.Add("capture");
            CaptureCalls.Add((processId, outputDirectory));
            return Task.FromResult(_capture?.Invoke() ?? new ConductorDumpCaptureResult(true, DumpPath, "captured"));
        }

        public Task<RunEventRecord> AppendAsync(RunEventAppend evt, CancellationToken cancellationToken = default)
        {
            Events.Add(evt);
            return Task.FromResult(new RunEventRecord(Events.Count, evt.EventId ?? Guid.NewGuid().ToString("N"),
                evt.OccurredAt ?? _clock.GetUtcNow(), evt.EventType, evt.GoalId, evt.Operation,
                evt.Status, evt.Detail, evt.PayloadJson));
        }

        public Task<IReadOnlyList<RunEventRecord>> ReadSinceAsync(long afterSequence = 0,
            string? goalId = null, int maxCount = 500, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RunEventRecord>>([]);

        public void Dispose() => _root.Delete(recursive: true);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan duration) => _now += duration;
    }
}
