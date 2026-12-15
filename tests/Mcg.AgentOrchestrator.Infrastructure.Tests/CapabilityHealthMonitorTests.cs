using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each test owns its collaboration store, run events, conduct log and clock.
public sealed class CapabilityHealthMonitorTests : IDisposable
{
    private static readonly JsonSerializerOptions EventJson = new(JsonSerializerDefaults.Web);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("capability-health-");
    private DateTimeOffset _now = new(2026, 12, 14, 8, 0, 0, TimeSpan.Zero);
    private string EventsPath => Path.Combine(_root.FullName, "conduct-events.jsonl");

    [Fact]
    public async Task SustainedBreach_RaisesOnceAndRestorationResolvesOnce()
    {
        var breached = true;
        var bar = new CapabilityBar("fixture", "Provides a result.", _ => breached
            ? CapabilityBarResult.Breached("result overdue")
            : CapabilityBarResult.Clear("result delivered"));
        var items = CollaborationItemStore.ForDirectory(_root.FullName);
        var monitor = CreateMonitor([bar], () => items);

        Assert.Equal(1, NextEvaluation(monitor));
        Assert.Equal(0, NextEvaluation(monitor));
        Assert.Equal(0, NextEvaluation(monitor));
        var raised = Assert.Single(await items.ListAsync());
        Assert.Equal(CollaborationItemType.Decision, raised.Type);
        Assert.Equal(CollaborationItemStatus.Raised, raised.Status);
        Assert.Equal("capability-health:fixture", raised.CorrelationKey);
        Assert.Contains("Provides a result.", raised.Body);
        AssertEvent(Assert.Single(ReadEvents()), "CAPABILITY_DEGRADED capability=fixture evidence=result overdue", "decision");

        // A new monitor discovers the already-open item without replaying the degradation.
        monitor = CreateMonitor([bar], () => items);
        Assert.Equal(0, NextEvaluation(monitor));
        Assert.Single(ReadEvents());
        breached = false;
        monitor = CreateMonitor([bar], () => items);
        Assert.Equal(1, NextEvaluation(monitor));
        Assert.Equal(0, NextEvaluation(monitor));

        var resolved = Assert.Single(await items.ListAsync());
        Assert.Equal(raised.Id, resolved.Id);
        Assert.Equal(CollaborationItemStatus.Resolved, resolved.Status);
        Assert.Collection(ReadEvents(),
            degraded => AssertEvent(degraded, "CAPABILITY_DEGRADED capability=fixture evidence=result overdue", "decision"),
            restored => AssertEvent(restored, "CAPABILITY_RESTORED capability=fixture evidence=result delivered", "outcome"));
    }

    [Fact]
    public async Task TransitionWriteFailsBeforeStaging_RetriesDegradationAndRestoration()
    {
        var breached = true;
        var failWrite = true;
        var bar = new CapabilityBar("fixture", "Provides a result.", _ => breached
            ? CapabilityBarResult.Breached("result overdue")
            : CapabilityBarResult.Clear("result delivered"));
        var items = CollaborationItemStore.ForDirectory(_root.FullName);
        var progress = new List<string>();
        var writer = new ConductEventLogWriter(EventsPath, beforeRequiredEventDrain: () =>
        {
            if (failWrite)
                throw new IOException("cannot stage transition");
        });
        var monitor = new CapabilityHealthMonitor([bar], () => items, writer, () => _now, progress.Add);

        Assert.Equal(1, NextEvaluation(monitor));
        var degradedAt = _now;
        var raised = Assert.Single(await items.ListAsync());
        Assert.Equal(CollaborationItemStatus.Raised, raised.Status);
        Assert.Empty(ReadEvents());
        Assert.StartsWith("CAPABILITY_HEALTH_EVENT_WRITE_FAILED CAPABILITY_DEGRADED", Assert.Single(progress));

        failWrite = false;
        Assert.Equal(0, NextEvaluation(monitor));
        var degraded = Assert.Single(ReadEvents());
        AssertEvent(degraded, "CAPABILITY_DEGRADED capability=fixture evidence=result overdue", "decision");
        Assert.Equal(degradedAt, degraded.Timestamp);
        Assert.Equal(raised.Id, Assert.Single(await items.ListAsync()).Id);

        breached = false;
        failWrite = true;
        Assert.Equal(1, NextEvaluation(monitor));
        var restoredAt = _now;
        var resolved = Assert.Single(await items.ListAsync());
        Assert.Equal(raised.Id, resolved.Id);
        Assert.Equal(CollaborationItemStatus.Resolved, resolved.Status);
        Assert.Single(ReadEvents());
        Assert.Equal(2, progress.Count);
        Assert.StartsWith("CAPABILITY_HEALTH_EVENT_WRITE_FAILED CAPABILITY_RESTORED", progress[1]);

        failWrite = false;
        Assert.Equal(0, NextEvaluation(monitor));
        Assert.Equal(0, NextEvaluation(monitor));
        Assert.Collection(ReadEvents(),
            first => Assert.Equal(degraded, first),
            restored =>
            {
                AssertEvent(restored, "CAPABILITY_RESTORED capability=fixture evidence=result delivered", "outcome");
                Assert.Equal(restoredAt, restored.Timestamp);
            });
        Assert.Equal(resolved.Id, Assert.Single(await items.ListAsync()).Id);
    }

    [Fact]
    public void StagedDegradationDrainedByAnotherWriter_RestorationDoesNotDuplicateIt()
    {
        var breached = true;
        var bar = new CapabilityBar("fixture", "Provides a result.", _ => breached
            ? CapabilityBarResult.Breached("result overdue")
            : CapabilityBarResult.Clear("result delivered"));
        var items = CollaborationItemStore.ForDirectory(_root.FullName);
        var progress = new List<string>();
        var writer = new ConductEventLogWriter(EventsPath);
        var monitor = new CapabilityHealthMonitor([bar], () => items, writer, () => _now, progress.Add);

        // Block the active append after staging.
        writer.Append("fixture", null, "seed log", _now);
        using (new FileStream(EventsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(1, NextEvaluation(monitor));
            Assert.Single(progress);
            Assert.Single(Directory.GetFiles(Path.Combine(_root.FullName,
                ConductEventLogWriter.PendingEventsDirectoryName), "*.jsonl"));
        }

        new ConductEventLogWriter(EventsPath).Append("fixture", null, "drain staged event", _now);
        AssertEvent(Assert.Single(ReadEvents(), record => record.EventKind == "capability-health"),
            "CAPABILITY_DEGRADED capability=fixture evidence=result overdue", "decision");

        breached = false;
        Assert.Equal(1, NextEvaluation(monitor));
        Assert.Equal(0, NextEvaluation(monitor));
        Assert.Collection(ReadEvents().Where(record => record.EventKind == "capability-health"),
            degraded => AssertEvent(degraded, "CAPABILITY_DEGRADED capability=fixture evidence=result overdue", "decision"),
            restored => AssertEvent(restored, "CAPABILITY_RESTORED capability=fixture evidence=result delivered", "outcome"));
    }

    [Fact]
    public void TransitionsAppendWhileRetainedArchiveIsUnreadable()
    {
        var breached = true;
        var bar = new CapabilityBar("fixture", "Provides a result.", _ => breached
            ? CapabilityBarResult.Breached("result overdue")
            : CapabilityBarResult.Clear("result delivered"));
        var monitor = CreateMonitor([bar], () => CollaborationItemStore.ForDirectory(_root.FullName));
        var archive = Path.Combine(_root.FullName, "conduct-events-20261214070000.jsonl");
        File.WriteAllText(archive, JsonSerializer.Serialize(new ConductEventRecord(_now.AddHours(-1),
            "fixture", null, "retained history"), EventJson) + Environment.NewLine);
        using var lockedArchive = File.Open(archive, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.ThrowsAny<IOException>(() => File.ReadAllText(archive));

        Assert.Equal(1, NextEvaluation(monitor));
        breached = false;
        Assert.Equal(1, NextEvaluation(monitor));
        Assert.Collection(ReadEvents(),
            degraded => AssertEvent(degraded, "CAPABILITY_DEGRADED capability=fixture evidence=result overdue", "decision"),
            restored => AssertEvent(restored, "CAPABILITY_RESTORED capability=fixture evidence=result delivered", "outcome"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrackedAppend_SeparatesOversizedTailBeforeAppendOrRotation(bool rotate)
    {
        var oversizedTail = "{\"eventKind\":\"fixture\",\"detail\":\"" + new string('x', 65_536);
        File.WriteAllText(EventsPath, oversizedTail);
        var writer = new ConductEventLogWriter(EventsPath, maxBytes: rotate ? 1 : long.MaxValue,
            utcNow: () => _now);
        var delivery = new ConductEventLogWriter.TrackedRequiredEvent("transition-id");
        const string detail = "CAPABILITY_DEGRADED capability=fixture evidence=result overdue";

        Assert.True(writer.AppendTrackedRequired(delivery, "capability-health", detail, _now));
        Assert.True(writer.AppendTrackedRequired(delivery, "capability-health", detail, _now));

        var lines = File.ReadAllLines(EventsPath);
        if (rotate)
        {
            Assert.Single(lines);
            var archive = Assert.Single(Directory.GetFiles(_root.FullName, "conduct-events-*.jsonl"));
            Assert.Equal(oversizedTail + "\n", File.ReadAllText(archive));
        }
        else
        {
            Assert.Equal(2, lines.Length);
            Assert.Equal(oversizedTail, lines[0]);
        }
        AssertEvent(JsonSerializer.Deserialize<ConductEventRecord>(lines[^1], EventJson)!, detail, "decision");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedTrackedAppend_AnotherWriterCompletesItExactlyOnce(bool fullPayloadWritten)
    {
        var writer = new ConductEventLogWriter(EventsPath);
        writer.Append("fixture", null, "earlier event", _now);
        var delivery = new ConductEventLogWriter.TrackedRequiredEvent("transition-id");
        const string detail = "CAPABILITY_DEGRADED capability=fixture evidence=result overdue";
        using (File.Open(EventsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(writer.AppendTrackedRequired(delivery, "capability-health", detail, _now));

        var pendingDirectory = Path.Combine(_root.FullName, ConductEventLogWriter.PendingEventsDirectoryName);
        var pending = Assert.Single(Directory.GetFiles(pendingDirectory, "*.jsonl"));
        var payload = Encoding.UTF8.GetBytes(File.ReadAllText(pending).TrimEnd('\r', '\n') + Environment.NewLine);
        var intentPath = Path.Combine(pendingDirectory, "conduct-events.jsonl.tracked-append.json");
        var offset = new FileInfo(EventsPath).Length;
        File.WriteAllText(intentPath, JsonSerializer.Serialize(
            new { pendingFileName = Path.GetFileName(pending), offset }, EventJson));
        using (var stream = File.Open(EventsPath, FileMode.Append))
            stream.Write(payload.AsSpan(0, fullPayloadWritten ? payload.Length : payload.Length / 2));

        new ConductEventLogWriter(EventsPath).Append("fixture", null, "later event", _now);
        Assert.True(writer.AppendTrackedRequired(delivery, "capability-health", detail, _now));

        Assert.Collection(ReadEvents(),
            earlier => Assert.Equal("earlier event", earlier.Detail),
            degraded => AssertEvent(degraded, detail, "decision"),
            later => Assert.Equal("later event", later.Detail));
        Assert.False(File.Exists(pending));
        Assert.False(File.Exists(intentPath));
    }

    [Fact]
    public async Task ThrowAndUnreadableStore_EscalateOnThirdEvaluationAndRestore()
    {
        var path = Path.Combine(_root.FullName, "run-events.db");
        File.WriteAllText(path, "invalid SQLite database contents");
        var throws = true;
        var healthyEvaluations = 0;
        var throwing = new CapabilityBar("throwing", "Produces a result.", _ => throws
            ? throw new InvalidOperationException("probe failed\r\nmore evidence")
            : CapabilityBarResult.Clear("probe recovered"));
        var unreadable = MainFullVerificationFreshnessBar.Create(path, 21600);
        var healthy = new CapabilityBar("healthy", "Produces a result.", _ =>
        {
            healthyEvaluations++;
            return CapabilityBarResult.Clear("result delivered");
        });
        var items = CollaborationItemStore.ForDirectory(_root.FullName);
        var monitor = CreateMonitor([throwing, unreadable, healthy], () => items);

        for (var round = 1; round <= 2; round++)
        {
            Assert.Equal(0, NextEvaluation(monitor));
            Assert.Equal(round, healthyEvaluations);
            Assert.Empty(await items.ListAsync());
            Assert.Empty(ReadEvents());
        }

        Assert.Equal(2, NextEvaluation(monitor));
        Assert.Equal(3, healthyEvaluations);
        var raised = await items.ListAsync();
        Assert.Equal(2, raised.Count);
        Assert.All(raised, item => Assert.Equal(CollaborationItemStatus.Raised, item.Status));
        Assert.Contains(raised, item => item.CorrelationKey == "capability-health:throwing" &&
            item.Body.Contains("Evidence: unevaluable: InvalidOperationException: probe failed more evidence", StringComparison.Ordinal));
        Assert.Contains(raised, item => item.CorrelationKey == "capability-health:main-full-verification" &&
            item.Body.Contains("Evidence: unevaluable: SqliteException:", StringComparison.Ordinal));
        Assert.Collection(ReadEvents(),
            degraded => AssertEvent(degraded,
                "CAPABILITY_DEGRADED capability=throwing evidence=unevaluable: InvalidOperationException: probe failed more evidence", "decision"),
            degraded =>
            {
                Assert.StartsWith("CAPABILITY_DEGRADED capability=main-full-verification evidence=unevaluable: SqliteException:", degraded.Detail);
                Assert.Equal("decision", degraded.Operator);
            });

        Assert.Equal(0, NextEvaluation(monitor));
        Assert.Equal(4, healthyEvaluations);
        Assert.Equal(2, ReadEvents().Length);

        throws = false;
        File.Delete(path);
        _ = new SqliteRunEventStore(path);
        new MainFullVerificationStore(path).Write("completed",
            new("fresh-main", _now.AddHours(-1), 21600, CompletedAt: _now, Result: new("passed")), _now);
        Assert.Equal(2, NextEvaluation(monitor));
        Assert.Equal(0, NextEvaluation(monitor));
        Assert.Equal(6, healthyEvaluations);
        var resolved = await items.ListAsync();
        Assert.Equal(2, resolved.Count);
        Assert.All(resolved, item => Assert.Equal(CollaborationItemStatus.Resolved, item.Status));
        var events = ReadEvents();
        Assert.Equal(4, events.Length);
        AssertEvent(events[2], "CAPABILITY_RESTORED capability=throwing evidence=probe recovered", "outcome");
        Assert.StartsWith("CAPABILITY_RESTORED capability=main-full-verification evidence=commit=fresh-main", events[3].Detail);
        Assert.Equal("outcome", events[3].Operator);
    }

    [Fact]
    public void SweepNames_PlacesCapabilityHealthBeforeProgramHealth()
    {
        Assert.Equal("capability-health", CapabilityHealthMonitor.StepName);
        Assert.Equal(new[] { "capability-health", "program-health" }, ConductorTickStepLedger.SweepNames.TakeLast(2));
    }

    [Theory]
    [InlineData("CAPABILITY_DEGRADED capability=fixture", "decision")]
    [InlineData("CAPABILITY_RESTORED capability=fixture", "outcome")]
    [InlineData("CAPABILITY_DEGRADED_EXTRA", null)]
    [InlineData("CAPABILITY_RESTORED_EXTRA", null)]
    public void Classifier_RecognizesExactTransitionTokens(string detail, string? expected) =>
        Assert.Equal(expected, ConductEventOperatorClassifier.Classify("capability-health", detail));

    [Fact]
    public void TicksBeforeAndAfterDueTime_DoNotReadStores()
    {
        var reads = 0;
        var opens = 0;
        var attentionConnections = 0;
        var bar = new CapabilityBar("counted", "Produces a result.", _ =>
        {
            reads++;
            return CapabilityBarResult.Clear("result delivered");
        });
        var items = CollaborationItemStore.ForDirectory(_root.FullName);
        var itemPath = Path.Combine(_root.FullName, "collaboration-items.db");
        void ObserveConnection(string operation, string path)
        {
            if (operation == "CollaborationItemStore.Open" && path == itemPath)
                attentionConnections++;
        }

        var monitor = CreateMonitor([bar], () => { opens++; return items; });

        SqliteStoreConnectionPolicy.ConnectionOpenedForDiagnostics += ObserveConnection;
        try
        {
            for (var tick = 0; tick < 10; tick++)
            {
                _now = _now.AddSeconds(50);
                monitor.Evaluate();
            }
            Assert.Equal((0, 0, 0), (reads, opens, attentionConnections));
            Assert.Empty(ReadEvents());

            _now = _now.AddSeconds(100);
            monitor.Evaluate();
            Assert.Equal((1, 1, 1), (reads, opens, attentionConnections));

            _now = _now.AddSeconds(1);
            monitor.Evaluate();
            Assert.Equal((1, 1, 1), (reads, opens, attentionConnections));

            _now = _now.AddSeconds(599);
            monitor.Evaluate();
            Assert.Equal((2, 1, 1), (reads, opens, attentionConnections));
            Assert.Empty(ReadEvents());
        }
        finally
        {
            SqliteStoreConnectionPolicy.ConnectionOpenedForDiagnostics -= ObserveConnection;
        }
    }

    private CapabilityHealthMonitor CreateMonitor(
        IReadOnlyList<CapabilityBar> bars, Func<CollaborationItemStore> openItems) =>
        new(bars, openItems, new ConductEventLogWriter(EventsPath), () => _now,
            failure => throw new InvalidOperationException(failure));

    private int NextEvaluation(CapabilityHealthMonitor monitor)
    {
        _now = _now.AddMinutes(10);
        return monitor.Evaluate();
    }

    private ConductEventRecord[] ReadEvents() => File.Exists(EventsPath)
        ? File.ReadLines(EventsPath).Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, EventJson)!).ToArray()
        : [];

    private static void AssertEvent(ConductEventRecord record, string detail, string classification)
    {
        Assert.Equal("capability-health", record.EventKind);
        Assert.Equal(detail, record.Detail);
        Assert.Equal(classification, record.Operator);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
