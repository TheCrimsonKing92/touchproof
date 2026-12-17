using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class ConductorActivationDeliberateStopOutcomeTests
{
    private const string CandidateCommit = "head-candidate";
    private const string StagedCommit = "head-staged";
    private const int HealthyTicks = 3;

    [Fact]
    public async Task DeliberateStopMeetingAdoptionBarRecordsAdopted()
    {
        using var scenario = new Scenario(restartRequested: true, stageNext: false);
        var firstRead = true;
        var result = await scenario.RunAsync((attempt, now) =>
        {
            // The regular adoption check sees Pending. Only the final stop observation sees progress.
            if (!firstRead) return new(attempt, now, LaneCompletions: 1);
            firstRead = false;
            scenario.Clock.Now += TimeSpan.FromSeconds(1);
            return null;
        });

        Assert.Equal(0, result);
        var adopted = Assert.Single(scenario.ActivationEvents, evt => evt.Status == "adopted");
        Assert.Same(adopted, Assert.Single(scenario.ActivationEvents));
        Assert.Same(adopted, Assert.Single(scenario.ActivationEventsAtNextLaunch));
        Assert.Contains($"adoptedCommit={CandidateCommit} ", adopted.Detail, StringComparison.Ordinal);
        Assert.Contains("detail=healthyTicks=3 stop=deliberate", adopted.Detail, StringComparison.Ordinal);
        using var payload = JsonDocument.Parse(adopted.PayloadJson!);
        Assert.Equal(CandidateCommit, payload.RootElement.GetProperty("adoptedBuild").GetProperty("commitSha").GetString());
        Assert.Contains(scenario.ConductLines, line => line.Contains("verdict=Satisfied rule=heartbeat-and-lane", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, true, StagedCommit)]
    [InlineData(true, false, CandidateCommit)]
    [InlineData(false, false, "none")]
    public async Task DeliberateStopWithPendingProbeRecordsSupersededOnceBeforeNextLaunch(
        bool restartRequested, bool stageNext, string expectedSuccessor)
    {
        using var scenario = new Scenario(restartRequested, stageNext);

        var result = await scenario.RunAsync((_, _) => null);

        Assert.Equal(0, result);
        Assert.Equal(restartRequested ? 3 : 2, scenario.Requests.Count);
        var superseded = Assert.Single(scenario.ActivationEvents);
        Assert.Equal("superseded", superseded.Status);
        Assert.StartsWith($"ACTIVATION_SUPERSEDED supersededCommit={CandidateCommit} ", superseded.Detail);
        Assert.Contains($"successorCommit={expectedSuccessor} ", superseded.Detail, StringComparison.Ordinal);
        Assert.Contains($"detail=successor={expectedSuccessor} probe=pending ticks=3 required=3 admission=healthy unmet=probe",
            superseded.Detail, StringComparison.Ordinal);
        Assert.Equal(0, scenario.MainReverts);
        if (restartRequested)
        {
            Assert.Equal(scenario.Build(expectedSuccessor).AppDllPath, scenario.Requests[2].CommandPrefix![1]);
            Assert.Same(superseded, Assert.Single(scenario.ActivationEventsAtNextLaunch));
        }
    }

    private sealed class Scenario(bool restartRequested, bool stageNext) : IConductorSupervisorProcessHost, IRunEventStore, IDisposable
    {
        private readonly string _root = SharedTestSupport.CreateTempDirectory();
        private readonly List<RunEventAppend> _events = [];

        internal ManualClock Clock { get; } = new();
        internal List<ConductorSupervisorProcessRequest> Requests { get; } = [];
        internal List<string> ConductLines { get; } = [];
        internal IEnumerable<RunEventAppend> ActivationEvents => _events.Where(evt => evt.Operation == "activation");
        internal RunEventAppend[] ActivationEventsAtNextLaunch { get; private set; } = [];
        internal int MainReverts { get; private set; }

        internal Task<int> RunAsync(Func<string, DateTimeOffset, ActivationAdmissionProbeProgress?> readProgress)
        {
            var workspace = OrchestratorWorkspace.ForDirectory(_root, _root, "default", new(_root, _root));
            var candidate = Build(CandidateCommit);
            var next = stageNext ? Build(StagedCommit) : null;
            var stageCount = 0;
            var supervisor = new ConductorContinuitySupervisor(this, this, timeProvider: Clock,
                stageSuccessor: _ => ++stageCount == 1 ? candidate : next!,
                appendConductEvent: (_, _, line) => ConductLines.Add(line),
                activationHealthyTicks: HealthyTicks,
                activationDelay: (_, _) => throw new InvalidOperationException("The stopped child needs no activation deadline."),
                changedPathsBetween: (_, _) => ["src/Mcg.AgentOrchestrator.App/Orchestration/AcceptanceHolderLease.cs"],
                inspectStores: () => [new("fixture-store", "fixture.db", 1, 1)],
                verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"))
            {
                ActivationProbeProgressReader = readProgress,
                ActivationRevertWorkspaceFactory = () => workspace,
                RevertFailedActivation = (_, _, _) =>
                {
                    MainReverts++;
                    return new(ActivationFailedMainRevert.Outcome.NotApplicable);
                }
            };
            return supervisor.RunAsync(["conduct", "--loop"], _root, Path.Combine(_root, "continuity"),
                "default", "default", cancellationToken: TestContext.Current.CancellationToken);
        }

        internal ConductorPreparedSuccessor Build(string commit)
        {
            var directory = Path.Combine(_root, commit);
            return new(directory, Path.Combine(directory, "Mcg.AgentOrchestrator.App.dll"), commit, commit,
                "LOOP_START selfCheck=true");
        }

        public Task<ConductorSupervisorProcessResult> RunAsync(
            ConductorSupervisorProcessRequest request, CancellationToken cancellationToken)
        {
            var index = Requests.Count;
            Requests.Add(request);
            ConductorContinuityExitArtifact artifact;
            switch (index)
            {
                case 0:
                    artifact = new("max-duration", 1, 1, true);
                    break;
                case 1:
                    request.OnStandardOutputLine!("LOOP_READY lock=acquired");
                    request.OnStandardOutputLine("LOOP_START tick=0");
                    request.OnStandardOutputLine("ACTIVATION_ADMISSION_PROBE tick=1 phase=admitted attempt=att-1 waiting=0");
                    for (var tick = 1; tick <= HealthyTicks; tick++)
                        request.OnStandardOutputLine($"TICK_END tick={tick} activation=true");
                    artifact = new("self-relaunch-handoff", HealthyTicks, 1, restartRequested);
                    break;
                case 2:
                    ActivationEventsAtNextLaunch = ActivationEvents.ToArray();
                    artifact = new("stop-file", 1, 0, false);
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected child launch {index + 1}.");
            }

            ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, artifact);
            return Task.FromResult(new ConductorSupervisorProcessResult(0, 500 + index));
        }

        public Task<RunEventRecord> AppendAsync(RunEventAppend evt, CancellationToken cancellationToken = default)
        {
            _events.Add(evt);
            return Task.FromResult(new RunEventRecord(_events.Count, evt.EventId ?? Guid.NewGuid().ToString("N"),
                evt.OccurredAt ?? Clock.GetUtcNow(), evt.EventType, evt.GoalId, evt.Operation,
                evt.Status, evt.Detail, evt.PayloadJson));
        }

        public Task<IReadOnlyList<RunEventRecord>> ReadSinceAsync(long afterSequence = 0,
            string? goalId = null, int maxCount = 500, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RunEventRecord>>([]);

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);
    }

    private sealed class ManualClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
