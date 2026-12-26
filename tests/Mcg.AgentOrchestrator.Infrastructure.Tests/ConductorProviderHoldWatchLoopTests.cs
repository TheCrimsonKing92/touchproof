using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: private workspace/kernel, fixed clock and AsyncLocal output capture.
public sealed class ConductorProviderHoldWatchLoopTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void Run_StandaloneProbeDefersWhileGateIsLive()
    {
        using var workspace = new ConductorVerbStartTests.Fixture();
        var calls = 0;
        var gates = 1;
        var fixture = new WatchFixture(workspace.Workspace, exhausted: true,
            probe: (kernel, _) =>
            {
                calls++;
                var source = kernel.Goals.Single(goal => goal.Status == GoalStatus.Failed);
                kernel.RecordTaskNote(source.Id, source.Tasks.Single().Id, "Fixture standalone probe checkpoint");
                return [source.Id];
            }, gates: () => gates);
        fixture.Run(1);
        Assert.Equal(0, calls);
        gates = 0;
        fixture.Run(1);
        Assert.Equal(1, calls);
        Assert.Contains(fixture.Source.Id, fixture.Persisted);
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(System.Text.Json.JsonException))]
    [InlineData(typeof(InvalidDataException))]
    public void Run_GateCountThrows_DefersProbeAndCompletesTick(Type exceptionType)
    {
        using var workspace = new ConductorVerbStartTests.Fixture();
        var calls = 0;
        var gateReads = 0;
        var failure = (Exception)Activator.CreateInstance(exceptionType, "fixture gate read failure")!;
        var fixture = new WatchFixture(workspace.Workspace, exhausted: true,
            probe: (_, _) =>
            {
                calls++;
                return [];
            }, gates: () =>
            {
                gateReads++;
                throw failure;
            });

        var text = fixture.Run(1);

        Assert.Equal(1, gateReads);
        Assert.Equal(0, calls);
        Assert.Contains("LOOP_JANITORIAL_FAILED tick=1 phase=count-provider-hold-probe-gates", text);
        Assert.Contains($"exception={exceptionType.Name}", text);
        Assert.Single(ProviderUsageHoldView.Read(fixture.Kernel.ProviderHoldScope, fixture.Clock.UtcNow));
    }

    [Fact]
    public void Run_RepeatedHeldTicksAndSuccessfulVerification_AnnounceOnceEach()
    {
        using var workspace = new ConductorVerbStartTests.Fixture();
        var fixture = new WatchFixture(workspace.Workspace, exhausted: true);
        fixture.Run(2);
        var placed = Assert.Single(fixture.Events());
        Assert.Equal("provider-hold-placed", placed.EventKind);
        Assert.Equal(fixture.Source.Id.Value, placed.GoalId);
        fixture.Succeed(verifiedSuccess: true);
        fixture.Run(1);
        var events = fixture.Events();
        Assert.Equal(new[] { "provider-hold-placed", "provider-hold-restored" }, events.Select(evt => evt.EventKind));
    }

    [Fact]
    public void Run_UnverifiedSuccess_RetainsHoldWithoutRestoration()
    {
        using var workspace = new ConductorVerbStartTests.Fixture();
        var fixture = new WatchFixture(workspace.Workspace, exhausted: true);
        fixture.Run(2);
        var placed = Assert.Single(fixture.Events());
        Assert.Equal("provider-hold-placed", placed.EventKind);
        fixture.Succeed();
        fixture.Run(1);
        Assert.Equal("provider-hold-placed", Assert.Single(fixture.Events()).EventKind);
        Assert.Single(ProviderUsageHoldView.Read(fixture.Kernel.ProviderHoldScope, fixture.Clock.UtcNow));
    }

    [Fact]
    public void Run_WithoutExhaustion_MatchesInertWatchBytes()
    {
        using var workspace = new ConductorVerbStartTests.Fixture();
        var fixture = new WatchFixture(workspace.Workspace, exhausted: false);
        ConductorProviderHoldWatch.Attach(fixture.Loop, new ConductorProviderHoldWatch(null));
        var before = fixture.Bytes();
        fixture.Run(2);
        var baseline = SplitConductRecords(fixture.Bytes()[before.Length..]);
        Assert.NotEmpty(baseline.NonTimingBytes);
        Assert.NotEmpty(baseline.TimingFields);
        fixture.Restart();
        before = fixture.Bytes();
        fixture.Run(2);
        var active = SplitConductRecords(fixture.Bytes()[before.Length..]);
        Assert.Equal(baseline.NonTimingBytes, active.NonTimingBytes);
        Assert.NotEmpty(active.TimingFields);
        Assert.Equal(baseline.TimingFields.Count, active.TimingFields.Count);
        foreach (var (expected, actual) in baseline.TimingFields.Zip(active.TimingFields))
        {
            Assert.Equal(expected.Properties, actual.Properties);
            Assert.NotEmpty(expected.DetailFields);
            Assert.Equal(expected.DetailFields, actual.DetailFields);
        }

        Assert.NotEmpty(baseline.MeasurementFields);
        Assert.Equal(baseline.MeasurementFields.Count, active.MeasurementFields.Count);
        foreach (var (expected, actual) in baseline.MeasurementFields.Zip(active.MeasurementFields))
        {
            Assert.Equal(expected.Properties, actual.Properties);
            Assert.NotEmpty(expected.DetailFields);
            Assert.Equal(expected.DetailFields, actual.DetailFields);
        }

        Assert.Empty(fixture.Events());
    }

    [Fact]
    public void SplitConductRecords_SourceCacheSizeValuesDiffer_KeepsBytesAndFieldNamesEqual()
    {
        var baseline = SplitConductRecords(CreateConductRecordStream(entries: 116, estimatedBytes: 5120));
        var active = SplitConductRecords(CreateConductRecordStream(entries: 121, estimatedBytes: 5440));

        Assert.NotEmpty(baseline.NonTimingBytes);
        Assert.Equal(baseline.NonTimingBytes, active.NonTimingBytes);
        var expected = Assert.Single(baseline.MeasurementFields);
        var actual = Assert.Single(active.MeasurementFields);
        Assert.Equal(new[] { "eventKind", "detail" }, expected.Properties);
        Assert.Equal(new[] { "tick", "identifier_pool_entries", "identifier_pool_estimated_bytes" }, expected.DetailFields);
        Assert.Equal(expected.Properties, actual.Properties);
        Assert.Equal(expected.DetailFields, actual.DetailFields);
    }

    [Fact]
    public void SplitConductRecords_OtherNonTimingValueDiffers_ReportsBytesDifferent()
    {
        var baseline = SplitConductRecords(CreateConductRecordStream(entries: 116, estimatedBytes: 5120, loadCount: 1));
        var active = SplitConductRecords(CreateConductRecordStream(entries: 116, estimatedBytes: 5120, loadCount: 2));

        Assert.NotEqual<byte>(baseline.NonTimingBytes, active.NonTimingBytes);
    }

    private static byte[] CreateConductRecordStream(int entries, int estimatedBytes, int loadCount = 1) =>
        Encoding.UTF8.GetBytes($$"""
            {"eventKind":"{{ConductEventLogWriter.TickLoadCountersKind}}","detail":"tick=1 count={{loadCount}}"}
            {"eventKind":"{{SourceCacheSizeDiagnostics.EventKind}}","detail":"tick=1 identifier_pool_entries={{entries}} identifier_pool_estimated_bytes={{estimatedBytes}}"}
            {"eventKind":"phase-timing","detail":"tick=1 elapsed_ms=5"}
            """ + "\n");

    // Growing the shared identifier pool between fixture runs changed only identifier_pool_entries
    // and identifier_pool_estimated_bytes in source-cache-sizes. The process-wide
    // reverse_dependency_index, focused_evidence_parsed_roots, acceptance_test_class_sources,
    // focused_evidence_declaration_facts, and identifier_pool caches each emit _entries and
    // _estimated_bytes fields.
    private static (
        byte[] NonTimingBytes,
        List<(string[] Properties, string[] DetailFields)> TimingFields,
        List<(string[] Properties, string[] DetailFields)> MeasurementFields)
        SplitConductRecords(byte[] bytes)
    {
        using var nonTimingBytes = new MemoryStream();
        var timingFields = new List<(string[] Properties, string[] DetailFields)>();
        var measurementFields = new List<(string[] Properties, string[] DetailFields)>();
        for (var start = 0; start < bytes.Length;)
        {
            var newline = Array.IndexOf(bytes, (byte)'\n', start);
            var end = newline < 0 ? bytes.Length : newline + 1;
            var record = bytes.AsMemory(start, end - start);
            using var json = JsonDocument.Parse(record);
            var root = json.RootElement;
            var eventKind = root.GetProperty("eventKind");
            if (eventKind.ValueEquals("phase-timing"))
            {
                timingFields.Add(ReadFieldNames(root));
            }
            else if (eventKind.ValueEquals("tick-pass"))
            {
                var tokens = root.GetProperty("detail").GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var fields = new List<string> { tokens[0] };
                foreach (var token in tokens.Skip(1))
                {
                    var parts = token.Split('=', 2);
                    var name = parts[0];
                    if (name is "tick" or "mode" or "reason")
                    {
                        fields.Add(token);
                    }
                    else if (name == "steps" && parts[1] != "none")
                    {
                        // Keep ordered step identities and call counts across independent runs.
                        var steps = parts[1].Split(',').Select(entry =>
                        {
                            var values = entry.Split(':');
                            return $"{values[0]}:{values[3]}";
                        });
                        fields.Add("steps=" + string.Join(",", steps));
                    }
                    else
                    {
                        fields.Add(name == "steps" ? token : name);
                    }
                }

                timingFields.Add((ReadFieldNames(root).Properties, fields.ToArray()));
            }
            else if (eventKind.ValueEquals(SourceCacheSizeDiagnostics.EventKind))
            {
                measurementFields.Add(ReadFieldNames(root));
            }
            else
            {
                nonTimingBytes.Write(record.Span);
            }

            start = end;
        }

        return (nonTimingBytes.ToArray(), timingFields, measurementFields);
    }

    private static (string[] Properties, string[] DetailFields) ReadFieldNames(JsonElement root)
    {
        var properties = root.EnumerateObject().Select(property => property.Name).ToArray();
        var detailFields = root.GetProperty("detail").GetString()!.Split(' ')
            .Select(token => token.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .Select(parts => parts[0]).ToArray();
        return (properties, detailFields);
    }

    [Fact]
    public void Observe_NoHeldOrAnnouncedBindings_CreatesNoLog()
    {
        using var workspace = new ConductorVerbStartTests.Fixture();
        var writer = new ConductEventLogWriter(workspace.Workspace.ConductEventsLogPath);
        var watch = new ConductorProviderHoldWatch(writer);
        var now = DateTimeOffset.Parse("2026-10-17T11:09:00Z");
        Assert.False(File.Exists(writer.CurrentPath));
        watch.ObserveTick([], now);
        watch.ObserveTick([], now.AddMinutes(1));
        Assert.False(File.Exists(writer.CurrentPath));
        Assert.Null(ConductorProviderHoldWatch.For(new ConductorBatchLoop(), null));
    }

    [Fact]
    public void Observe_WriterFailure_ReportsDiagnosticAndDoesNotThrow()
    {
        using var workspace = new ConductorVerbStartTests.Fixture();
        var fixture = new WatchFixture(workspace.Workspace, exhausted: true);
        var failing = new ConductEventLogWriter(Path.Combine(workspace.Workspace.LogDirectory, "failing.log"),
            beforeAppendCommit: () => throw new IOException("fixture write failure"));
        var watch = new ConductorProviderHoldWatch(failing);
        var error = InfrastructureTestSupport.CaptureConsoleError(() => watch.ObserveTick(fixture.Kernel.ProviderHoldScope, fixture.Clock.UtcNow));
        Assert.Equal("PROVIDER_HOLD_WATCH_FAILED exception=IOException message=fixture_write_failure" + Environment.NewLine, error);
        Assert.False(File.Exists(failing.CurrentPath));
    }

    private sealed class ClockSource : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.Parse("2026-10-17T11:09:00Z");
    }

    private sealed class WatchFixture
    {
        private readonly OrchestratorWorkspace _workspace;
        private readonly Goal _held;
        private readonly ConductorDriver _driver;
        private readonly Func<AgentOrchestratorKernel, DateTimeOffset, IReadOnlyList<GoalId>>? _probe;
        private readonly Func<int>? _gates;
        internal readonly ClockSource Clock = new();
        internal readonly AgentOrchestratorKernel Kernel;
        internal readonly Goal Source;
        internal readonly ConductEventLogWriter Writer;
        internal readonly HashSet<GoalId> Persisted = [];
        internal ConductorBatchLoop Loop { get; private set; }

        internal WatchFixture(OrchestratorWorkspace workspace, bool exhausted,
            Func<AgentOrchestratorKernel, DateTimeOffset, IReadOnlyList<GoalId>>? probe = null, Func<int>? gates = null)
        {
            _probe = probe;
            _gates = gates;
            _workspace = workspace;
            Kernel = new(Clock);
            var agent = ProviderHoldAgentSubstitutionTests.Scenario.Agent("xai-tester", "xAI", "grok-cli", "grok-4.7");
            Source = Kernel.CreateGoal("Source", [new TaskSpec(TaskId.New(), "Verify source", AgentRole.Tester)]);
            Kernel.ActivateGoal(Source.Id, [agent]);
            var task = Source.Tasks.Single();
            var started = Clock.UtcNow.AddMinutes(-2);
            Kernel.RecordTaskDispatch(Source.Id, task.Id, new("grok-cli", "fixture", workspace.ExecutionDirectory, started,
                ProviderName: "xAI", AssignedAgentId: agent.Id.Value));
            if (exhausted)
            {
                const string stderr = "API error (status 402 Payment Required): Grok Build usage balance exhausted";
                var kind = WorkerProviderCatalog.Default().ResolveProfile("grok-cli").ParseOutcome(new(1, "", stderr));
                Kernel.RecordTaskVerification(Source.Id, task.Id, new("fixture", workspace.ExecutionDirectory, 1, "", stderr,
                    Clock.UtcNow.AddMinutes(-1), ProviderFailureKind: kind, DispatchStartedAt: started));
                Kernel.ReportTaskProgress(Source.Id, task.Id, WorkTaskStatus.Failed, "Fixture provider failure.");
                Kernel.EscalateTaskFailure(Source.Id, task.Id, "Fixture provider failure.");
                Assert.Equal(GoalStatus.Failed, Source.Status);
                Assert.Single(ProviderUsageHoldView.Read(Kernel.ProviderHoldScope, Clock.UtcNow));
            }
            _held = InfrastructureTestSupport.MarkGoalRefined(Kernel,
                Kernel.CreateGoal("Held work", [new TaskSpec(TaskId.New(), "Verify held work", AgentRole.Tester)]));
            Kernel.ActivateGoal(_held.Id, [agent]);
            _driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true), getRunningCount: () => 2,
                dispatchAndStart: _ => throw new InvalidOperationException("The worker cap must prevent dispatch."),
                hasGateReadyGoal: () => false, utcNow: () => Clock.UtcNow);
            Writer = new ConductEventLogWriter(workspace.ConductEventsLogPath, utcNow: () => Clock.UtcNow);
            Loop = NewLoop();
        }

        internal void Succeed(bool verifiedSuccess = false)
        {
            Clock.UtcNow = Clock.UtcNow.AddMinutes(1);
            var task = Source.Tasks.Single();
            Kernel.RecordTaskVerification(Source.Id, task.Id, new("fixture", _workspace.ExecutionDirectory, 0, "Success", "",
                Clock.UtcNow, DispatchStartedAt: task.LastDispatch!.DispatchedAt,
                CompletionVerdictVerifiedSuccess: verifiedSuccess));
            if (verifiedSuccess) Assert.Empty(ProviderUsageHoldView.Read(Kernel.ProviderHoldScope, Clock.UtcNow));
            else Assert.Single(ProviderUsageHoldView.Read(Kernel.ProviderHoldScope, Clock.UtcNow));
        }

        internal void Restart() => Loop = NewLoop();
        private ConductorBatchLoop NewLoop() => new(conductEventLogWriter: Writer, utcNow: () => Clock.UtcNow, workspace: _workspace,
            providerHoldProbe: _probe, countLiveGroupedGates: _gates);
        internal string Run(int ticks) => InfrastructureTestSupport.CaptureConsole(() =>
        {
            var summary = Loop.Run(Kernel, _driver, ConductorAutonomyPolicy.Conservative with { MaxConcurrentPaidWorkers = 2 },
                Path.Combine(_workspace.RootDirectory, "stop"), onlyGoalId: _held.Id.Value, maxIterations: ticks,
                watchInterval: TimeSpan.FromSeconds(1), sleepFunc: _ => false,
                persistGoalTick: (_, ids) => Persisted.UnionWith(ids));
            Assert.Equal(ticks, summary.Ticks);
            Assert.Equal(ticks, summary.Held);
        });

        internal byte[] Bytes() => File.Exists(Writer.CurrentPath) ? File.ReadAllBytes(Writer.CurrentPath) : [];
        internal IReadOnlyList<OwnerConductEvent> Events() => !File.Exists(Writer.CurrentPath) ? [] :
            File.ReadAllLines(Writer.CurrentPath).Select(line => ConductEventFileSource.TryParse(line, out var evt) ? evt : null)
                .OfType<OwnerConductEvent>().Where(evt => evt.EventKind.StartsWith("provider-hold-", StringComparison.Ordinal)).ToArray();
    }
}
