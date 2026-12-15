using System.Text.Json;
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

        for (var refusal = 1; refusal <= 2; refusal++)
        {
            fixture.SuccessorCommit = refusal == 1 ? Successor : OtherCommit;
            Assert.Equal(0, await fixture.RunAsync(drain));
            Assert.False(fixture.SuccessorLaunched);
            Assert.Equal(0, fixture.SetupCalls);
            Assert.True(fixture.Record.IsSet());
            AssertRecordedDiagnostics(fixture.Record, fixture.SuccessorCommit, fixture.UtcNow);
            var events = fixture.Events.Where(line => line.StartsWith(RecordedEvent, StringComparison.Ordinal)).ToArray();
            Assert.Equal(refusal, events.Length);
            Assert.Contains($"successor={fixture.SuccessorCommit} reason={reason}", events[^1], StringComparison.Ordinal);
            Assert.Contains(fixture.Events, line => line.Contains($"phase=schema-upgrade reason={reason} ", StringComparison.Ordinal) &&
                line.Contains("detail=Exited child's relaunch log does not prove quiescence. recovery=", StringComparison.Ordinal));
        }
    }

    [Xunit.Fact]
    public async Task RecordedCommit_DifferentQuiescedSuccessorAppliesAndClearsRecord()
    {
        using var fixture = new Fixture();
        Assert.Equal(0, await fixture.RunAsync(BusyDrain));
        Assert.True(fixture.Record.IsSet());
        AssertRecordedDiagnostics(fixture.Record, Successor, fixture.UtcNow);
        Assert.False(fixture.SuccessorLaunched);

        fixture.SuccessorCommit = OtherCommit;
        Assert.Equal(0, await fixture.RunAsync(QuietDrain));

        Assert.Equal(1, fixture.SetupCalls);
        Assert.True(fixture.SuccessorLaunched);
        Assert.False(fixture.Record.IsSet());
        Assert.Contains(fixture.Events, line => line.Contains("path=quiesced result=applied", StringComparison.Ordinal));
        var cleared = Assert.Single(fixture.Events, line => line.StartsWith(ClearedEvent, StringComparison.Ordinal));
        Assert.Contains($"successor={OtherCommit}", cleared, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public async Task ExpandOnlyPlan_AppliesOnlineAndLeavesFlagClear(bool previouslySet)
    {
        using var fixture = new Fixture { Expand = true };
        if (previouslySet)
            fixture.Record.Set(OtherCommit, fixture.UtcNow);

        Assert.Equal(0, await fixture.RunAsync(BusyDrain));

        Assert.Equal(1, fixture.SetupCalls);
        Assert.True(fixture.SuccessorLaunched);
        Assert.Contains(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE_ONLINE ", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Events, line => line.StartsWith(RecordedEvent, StringComparison.Ordinal));
        Assert.False(fixture.Record.IsSet());
        Assert.Equal(previouslySet ? 1 : 0,
            fixture.Events.Count(line => line.StartsWith(ClearedEvent, StringComparison.Ordinal)));
    }

    [Xunit.Fact]
    public async Task UnchangedSchemaStep_ClearsFlagBeforeSuccessorLaunch()
    {
        using var fixture = new Fixture { StoresCurrent = true };
        fixture.Record.Set(OtherCommit, fixture.UtcNow);

        Assert.Equal(0, await fixture.RunAsync(BusyDrain));

        Assert.Equal(0, fixture.SetupCalls);
        Assert.True(fixture.SuccessorLaunched);
        Assert.False(fixture.FlagSetAfterSchemaStep);
        Assert.False(fixture.Record.IsSet());
        Assert.Contains(fixture.Events, line => line.Contains("path=unchanged result=unchanged", StringComparison.Ordinal));
        Assert.Single(fixture.Events, line => line.StartsWith(ClearedEvent, StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Events, line => line.StartsWith(RecordedEvent, StringComparison.Ordinal));
    }

    [Xunit.Theory]
    [Xunit.InlineData("held-lock", "quiescence", false)]
    [Xunit.InlineData("plan-unavailable", "plan-unavailable", false)]
    [Xunit.InlineData("backup", "backup", false)]
    [Xunit.InlineData("held-lock", "quiescence", true)]
    [Xunit.InlineData("plan-unavailable", "plan-unavailable", true)]
    [Xunit.InlineData("backup", "backup", true)]
    public async Task UnrelatedHandoffFailure_PreservesFlag(string failure, string expectedReason, bool previouslySet)
    {
        using var fixture = new Fixture { PlanUnavailable = failure == "plan-unavailable" };
        var recordedAt = fixture.UtcNow;
        if (previouslySet)
            fixture.Record.Set(OtherCommit, recordedAt);
        if (failure == "backup")
            File.WriteAllText(Path.Combine(fixture.StateDirectory, "backups"), "blocks backup directory creation");
        using var heldLease = failure == "held-lock" ? ConductorLoopLease.Acquire(fixture.StateDirectory) : null;

        Assert.Equal(0, await fixture.RunAsync(QuietDrain));

        Assert.Equal(0, fixture.SetupCalls);
        Assert.False(fixture.SuccessorLaunched);
        Assert.Contains(fixture.Events, line => line.Contains($"phase=schema-upgrade reason={expectedReason} ", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Events, line => line.StartsWith(RecordedEvent, StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Events, line => line.StartsWith(ClearedEvent, StringComparison.Ordinal));
        Assert.Equal(previouslySet, fixture.Record.IsSet());
        if (previouslySet)
            AssertRecordedDiagnostics(fixture.Record, OtherCommit, recordedAt);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false, "LOOP_HANDOFF_QUIESCENCE_RECORD_FAILED ", "schema-upgrade")]
    [Xunit.InlineData(true, "LOOP_HANDOFF_QUIESCENCE_CLEAR_FAILED ", "stage")]
    public async Task PersistenceFailure_ReportsFailureAndFallsBack(bool storesCurrent, string failureEvent, string phase)
    {
        using var fixture = new Fixture { StoresCurrent = storesCurrent };
        Directory.CreateDirectory(fixture.Record.Path);

        Assert.Equal(0, await fixture.RunAsync(BusyDrain));

        Assert.False(fixture.SuccessorLaunched);
        Assert.Equal(0, fixture.SetupCalls);
        var failed = Assert.Single(fixture.Events, line => line.StartsWith(failureEvent, StringComparison.Ordinal));
        Assert.Contains($"successor={Successor}", failed, StringComparison.Ordinal);
        Assert.Contains(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_FAILED ", StringComparison.Ordinal) &&
            line.Contains($"phase={phase} ", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Events, line => line.StartsWith(RecordedEvent, StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Events, line => line.StartsWith(ClearedEvent, StringComparison.Ordinal));
        Assert.True(Directory.Exists(fixture.Record.Path));
    }

    [Xunit.Fact]
    public void Record_IsLazyIdempotentAndScopedToTheContinuityDirectory()
    {
        using var fixture = new Fixture();
        var reader = fixture.Record;
        var writer = QuiescenceRequiredCommitRecord.ForContinuityDirectory(Path.GetDirectoryName(reader.Path)!);
        Assert.Equal(reader.Path, writer.Path);
        Assert.False(reader.IsSet());
        Assert.False(writer.Clear());
        Assert.False(File.Exists(reader.Path));

        writer.Set(Successor, fixture.UtcNow);
        Assert.True(reader.IsSet());
        AssertRecordedDiagnostics(reader, Successor, fixture.UtcNow);
        using var other = new Fixture();
        Assert.False(other.Record.IsSet());

        Assert.True(writer.Clear());
        Assert.False(writer.Clear());
        Assert.False(reader.IsSet());
        Assert.False(File.Exists(reader.Path));
    }

    [Xunit.Fact]
    public void Set_ReplacesAnUnreadableRecordAndPublishesOnlyTheFlag()
    {
        using var fixture = new Fixture();
        var record = fixture.Record;
        var directory = Path.GetDirectoryName(record.Path)!;
        Directory.CreateDirectory(directory);
        File.WriteAllText(record.Path, "{");
        Assert.Throws<InvalidDataException>(() => record.IsSet());

        record.Set(OtherCommit, fixture.UtcNow.ToOffset(TimeSpan.FromHours(-6)));

        Assert.True(record.IsSet());
        AssertRecordedDiagnostics(record, OtherCommit, fixture.UtcNow);
        Assert.Equal(record.Path, Assert.Single(Directory.EnumerateFileSystemEntries(directory)));
    }

    private static void AssertRecordedDiagnostics(QuiescenceRequiredCommitRecord record, string commit, DateTimeOffset utcNow)
    {
        using var contents = JsonDocument.Parse(File.ReadAllText(record.Path));
        Assert.Equal(1, contents.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(commit, contents.RootElement.GetProperty("commit").GetString());
        var recordedAt = contents.RootElement.GetProperty("recordedAtUtc").GetDateTimeOffset();
        Assert.Equal(TimeSpan.Zero, recordedAt.Offset);
        Assert.Equal(utcNow, recordedAt);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("quiescence-handoff-").FullName;
        private int _version = 1;
        internal bool Expand { get; init; }
        internal bool PlanUnavailable { get; init; }
        internal bool StoresCurrent { get => _version == 2; init => _version = value ? 2 : 1; }
        internal string SuccessorCommit { get; set; } = Successor;
        internal DateTimeOffset UtcNow { get; private set; } = DateTimeOffset.UnixEpoch;
        internal string StateDirectory { get; }
        private string ContinuityDirectory => Path.Combine(StateDirectory, "continuity");
        private string SuccessorDll => Path.Combine(_root, "successor", "Mcg.AgentOrchestrator.App.dll");
        private const string Store = "state-migrations";
        private string StorePath => Path.Combine(StateDirectory, "state.db");
        internal QuiescenceRequiredCommitRecord Record => QuiescenceRequiredCommitRecord.ForOrchestratorDirectory(StateDirectory);
        internal List<string> Events { get; } = [];
        internal int SetupCalls { get; private set; }
        internal bool SuccessorLaunched { get; private set; }
        internal bool FlagSetAfterSchemaStep { get; private set; }

        internal Fixture() => StateDirectory = Directory.CreateDirectory(Path.Combine(_root, ".orchestrator")).FullName;

        internal Task<int> RunAsync(string drain)
        {
            SuccessorLaunched = false;
            UtcNow = UtcNow.AddSeconds(1);
            var upgrade = new ConductorHandoffSchemaUpgrade(StateDirectory, _root, RunSetupCommand);
            var supervisor = new ConductorContinuitySupervisor(new ChildHost(this, drain), new RecordingEvents(),
                timeProvider: new FixedTime(UtcNow), schemaUpgrade: upgrade, stageSuccessorWithHook: (hook, token) =>
                {
                    hook(SuccessorDll, SuccessorCommit, token);
                    FlagSetAfterSchemaStep = Record.IsSet();
                    Assert.Equal(2, _version);
                    return new(Path.GetDirectoryName(SuccessorDll)!, SuccessorDll, SuccessorCommit, SuccessorCommit, "fixture self-check passed");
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

    private sealed class FixedTime(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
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
