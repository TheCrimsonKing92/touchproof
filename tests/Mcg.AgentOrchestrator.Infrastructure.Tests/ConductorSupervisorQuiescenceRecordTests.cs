using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each fixture owns its continuity directory and uses an injected process host.
public sealed class ConductorSupervisorQuiescenceRecordTests
{
    private const string Successor = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string OtherCommit = "cccccccccccccccccccccccccccccccccccccccc";
    private const string BusyDrain = "LOOP_RELAUNCH_DRAIN active=0 liveGates=1";
    private const string QuietDrain = "LOOP_RELAUNCH_DRAIN active=0 liveGates=0";
    private const string RecordedEvent = "LOOP_HANDOFF_QUIESCENCE_REQUIRED_RECORDED ";
    private const string ClearedEvent = "LOOP_HANDOFF_QUIESCENCE_REQUIRED_CLEARED ";

    [Xunit.Theory]
    [Xunit.InlineData(BusyDrain, "quiescence")]
    [Xunit.InlineData(QuietDrain + "\nLOOP_RELAUNCH_DETACH active=1", "detached-workers")]
    public async Task QuiescenceRefusal_RecordsSuccessorCommitAndEmitsOneEvent(string drain, string reason)
    {
        using var fixture = new Fixture();
        var record = fixture.Record;
        record.Record(OtherCommit);

        for (var refusal = 1; refusal <= 2; refusal++)
        {
            Assert.Equal(0, await fixture.RunAsync(drain));
            Assert.False(fixture.SuccessorLaunched);
            Assert.Equal(0, fixture.SetupCalls);
            Assert.True(fixture.Record.Contains(Successor));
            Assert.True(fixture.Record.Contains(OtherCommit));
            var events = fixture.Events.Where(line => line.StartsWith(RecordedEvent, StringComparison.Ordinal)).ToArray();
            Assert.Equal(refusal, events.Length);
            Assert.Contains($"successor={Successor} reason={reason}", events[^1], StringComparison.Ordinal);
            Assert.Contains(fixture.Events, line => line.Contains("phase=schema-upgrade reason=" + reason, StringComparison.Ordinal));
        }
    }

    [Xunit.Fact]
    public async Task RecordedCommit_QuiescedHandoffAppliesAndClearsRecord()
    {
        using var fixture = new Fixture();
        fixture.Record.Record(OtherCommit);
        Assert.Equal(0, await fixture.RunAsync(BusyDrain));
        Assert.True(fixture.Record.Contains(Successor));
        Assert.False(fixture.SuccessorLaunched);

        Assert.Equal(0, await fixture.RunAsync(QuietDrain));

        Assert.Equal(1, fixture.SetupCalls);
        Assert.True(fixture.SuccessorLaunched);
        Assert.False(fixture.Record.Contains(Successor));
        Assert.True(fixture.Record.Contains(OtherCommit));
        Assert.Contains(fixture.Events, line => line.Contains("path=quiesced result=applied", StringComparison.Ordinal));
        var cleared = Assert.Single(fixture.Events, line => line.StartsWith(ClearedEvent, StringComparison.Ordinal));
        Assert.Contains($"successor={Successor}", cleared, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public async Task ExpandOnlyPlan_AppliesOnlineAndRecordsNothing()
    {
        using var fixture = new Fixture { Expand = true };

        Assert.Equal(0, await fixture.RunAsync(BusyDrain));

        Assert.Equal(1, fixture.SetupCalls);
        Assert.True(fixture.SuccessorLaunched);
        Assert.Contains(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE_ONLINE ", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Events, line => line.StartsWith(RecordedEvent, StringComparison.Ordinal));
        Assert.False(File.Exists(fixture.Record.Path));
    }

    [Xunit.Theory]
    [Xunit.InlineData("held-lock", "quiescence")]
    [Xunit.InlineData("plan-unavailable", "plan-unavailable")]
    [Xunit.InlineData("backup", "backup")]
    public async Task UnrelatedHandoffFailure_RecordsNothing(string failure, string expectedReason)
    {
        using var fixture = new Fixture { PlanUnavailable = failure == "plan-unavailable" };
        if (failure == "backup")
            File.WriteAllText(Path.Combine(fixture.StateDirectory, "backups"), "blocks backup directory creation");
        using var heldLease = failure == "held-lock" ? ConductorLoopLease.Acquire(fixture.StateDirectory) : null;

        Assert.Equal(0, await fixture.RunAsync(QuietDrain));

        Assert.Equal(0, fixture.SetupCalls);
        Assert.False(fixture.SuccessorLaunched);
        Assert.Contains(fixture.Events, line => line.Contains($"phase=schema-upgrade reason={expectedReason} ", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Events, line => line.StartsWith(RecordedEvent, StringComparison.Ordinal));
        Assert.False(File.Exists(fixture.Record.Path));
    }

    [Xunit.Theory]
    [Xunit.InlineData(BusyDrain, "LOOP_HANDOFF_QUIESCENCE_RECORD_FAILED ", false)]
    [Xunit.InlineData(QuietDrain, "LOOP_HANDOFF_QUIESCENCE_CLEAR_FAILED ", true)]
    public async Task PersistenceFailure_PreservesHandoffOutcome(string drain, string failureEvent, bool applied)
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.Record.Path)!);
        File.WriteAllText(fixture.Record.Path, "{");

        Assert.Equal(0, await fixture.RunAsync(drain));

        Assert.Equal(applied, fixture.SuccessorLaunched);
        Assert.Equal(applied ? 1 : 0, fixture.SetupCalls);
        var failed = Assert.Single(fixture.Events, line => line.StartsWith(failureEvent, StringComparison.Ordinal));
        Assert.Contains($"successor={Successor}", failed, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Events, line => line.StartsWith(RecordedEvent, StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Events, line => line.StartsWith(ClearedEvent, StringComparison.Ordinal));
        Assert.Equal("{", File.ReadAllText(fixture.Record.Path));
    }

    [Xunit.Fact]
    public void Record_IsLazyIdempotentAndScopedToTheContinuityDirectory()
    {
        using var fixture = new Fixture();
        var reader = fixture.Record;
        var writer = QuiescenceRequiredCommitRecord.ForContinuityDirectory(Path.GetDirectoryName(reader.Path)!);
        Assert.Equal(reader.Path, writer.Path);
        Assert.False(reader.Contains(Successor));
        Assert.False(writer.Clear(Successor));
        Assert.False(File.Exists(reader.Path));

        writer.Record(Successor.ToUpperInvariant());
        writer.Record(OtherCommit);
        writer.Record(Successor);
        Assert.True(reader.Contains(Successor));
        Assert.True(writer.Clear(Successor));
        Assert.False(writer.Clear(Successor));
        Assert.False(reader.Contains(Successor));
        Assert.True(reader.Contains(OtherCommit));

        using var other = new Fixture();
        Assert.False(other.Record.Contains(OtherCommit));
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task ConcurrentRecordAndClear_PreserveUnrelatedEntries()
    {
        using var fixture = new Fixture();
        var unchanged = new string('d', 40);
        fixture.Record.Record(Successor);
        fixture.Record.Record(unchanged);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var record = Task.Run(async () =>
        {
            await start.Task;
            fixture.Record.Record(OtherCommit);
        });
        var clear = Task.Run(async () =>
        {
            await start.Task;
            Assert.True(fixture.Record.Clear(Successor));
        });
        start.SetResult();

        await Task.WhenAll(record, clear);

        Assert.False(fixture.Record.Contains(Successor));
        Assert.True(fixture.Record.Contains(OtherCommit));
        Assert.True(fixture.Record.Contains(unchanged));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("quiescence-handoff-").FullName;
        private int _version = 1;
        internal bool Expand { get; init; }
        internal bool PlanUnavailable { get; init; }
        internal string StateDirectory { get; }
        private string ContinuityDirectory => Path.Combine(StateDirectory, "continuity");
        private string SuccessorDll => Path.Combine(_root, "successor", "Mcg.AgentOrchestrator.App.dll");
        private const string Store = "state-migrations";
        private string StorePath => Path.Combine(StateDirectory, "state.db");
        internal QuiescenceRequiredCommitRecord Record => QuiescenceRequiredCommitRecord.ForOrchestratorDirectory(StateDirectory);
        internal List<string> Events { get; } = [];
        internal int SetupCalls { get; private set; }
        internal bool SuccessorLaunched { get; private set; }

        internal Fixture() => StateDirectory = Directory.CreateDirectory(Path.Combine(_root, ".orchestrator")).FullName;

        internal Task<int> RunAsync(string drain)
        {
            SuccessorLaunched = false;
            var upgrade = new ConductorHandoffSchemaUpgrade(StateDirectory, _root, RunSetupCommand);
            var supervisor = new ConductorContinuitySupervisor(new ChildHost(this, drain), new RecordingEvents(),
                schemaUpgrade: upgrade, stageSuccessorWithHook: (hook, token) =>
                {
                    hook(SuccessorDll, Successor, token);
                    Assert.Equal(2, _version);
                    return new(Path.GetDirectoryName(SuccessorDll)!, SuccessorDll, Successor, Successor, "fixture self-check passed");
                },
                inspectStores: () => [new(Store, StorePath, _version, 1)],
                appendConductEvent: (_, _, detail) => Events.Add(detail),
                dotnetPath: "dotnet-fixture", activationHealthyTicks: 3,
                verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"));
            return supervisor.RunAsync(["conduct", "--loop"], _root, ContinuityDirectory, "fixture", "tenant");
        }

        private ConductorHandoffSchemaUpgrade.ProcessOutput RunSetupCommand(string dll, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(SuccessorDll, dll);
            Assert.Equal(new[] { "conductor", "setup" }, arguments.Take(2));
            if (arguments.Contains("--plan"))
            {
                if (PlanUnavailable)
                    return new(1, "unavailable", "");
                var action = _version == 2 ? "current" : "migrate";
                var compatibility = _version == 2 ? "" : Expand ? " compatibility 2:expand" : " compatibility 2:breaking";
                var classification = Expand ? "Expand" : "Breaking";
                return new(0, $"{Store}: recorded {_version}; required 2; action {action} ({StorePath}){compatibility}\n" +
                    $"state-schema-compatibility={classification}", "");
            }
            SetupCalls++;
            _version = 2;
            return new(0, "setup finished", "");
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);

        private sealed class ChildHost(Fixture fixture, string drain) : IConductorSupervisorProcessHost
        {
            private int _launches;

            public Task<ConductorSupervisorProcessResult> RunAsync(ConductorSupervisorProcessRequest request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (++_launches == 1)
                {
                    File.WriteAllText(request.StdoutPath, drain);
                    ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, new("self-relaunch", 1, 1, true));
                    return Task.FromResult(new ConductorSupervisorProcessResult(0, 100));
                }

                Assert.Equal(2, _launches);
                fixture.SuccessorLaunched = request.CommandPrefix is not null;
                if (fixture.SuccessorLaunched)
                {
                    request.OnStandardOutputLine!("LOOP_READY lock=acquired");
                    request.OnStandardOutputLine("LOOP_START tick=0");
                    for (var tick = 1; tick <= 3; tick++)
                        request.OnStandardOutputLine($"TICK_END tick={tick} activation=true");
                }
                ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, new("stop-file", 3, 1, false));
                return Task.FromResult(new ConductorSupervisorProcessResult(0, 101));
            }
        }
    }

    private sealed class RecordingEvents : IRunEventStore
    {
        public Task<RunEventRecord> AppendAsync(RunEventAppend evt, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RunEventRecord(1, evt.EventId ?? "fixture", evt.OccurredAt ?? DateTimeOffset.MinValue,
                evt.EventType, evt.GoalId, evt.Operation, evt.Status, evt.Detail, evt.PayloadJson));

        public Task<IReadOnlyList<RunEventRecord>> ReadSinceAsync(long afterSequence = 0, string? goalId = null,
            int maxCount = 500, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RunEventRecord>>([]);
    }
}
