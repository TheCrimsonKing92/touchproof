using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class ConductorBatchLoopTestsConductEvents : ConductorBatchLoopTests
{
    public ConductorBatchLoopTestsConductEvents(ITestOutputHelper output)
        : base(output)
    {
    }

    [Fact]
    public void TickLoadCountersDoNotDrainPendingEvents()
    {
        var root = CreateTempDirectory("mcg-tick-counters");
        var logPath = Path.Combine(root, ConductEventLogWriter.CurrentFileName);
        var drainCalls = 0;
        var writer = new ConductEventLogWriter(logPath, beforeRequiredEventDrain: () => drainCalls++);
        var previousWriter = ConductorBatchLoop.CurrentConductEventLogWriter.Value;
        const string line = "TICK_LOAD_COUNTERS tick=1 goal_snapshot_deserialized_utf8_bytes=0 goal_snapshot_serialized_utf8_bytes=0";
        try
        {
            ConductorBatchLoop.CurrentConductEventLogWriter.Value = writer;
            _ = AsyncLocalConsoleRouter.Capture(() => ConductorBatchLoop.EmitProgress(line));
        }
        finally
        {
            ConductorBatchLoop.CurrentConductEventLogWriter.Value = previousWriter;
        }

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var record = JsonSerializer.Deserialize<ConductEventRecord>(Assert.Single(File.ReadLines(logPath)), options);
        Assert.Equal("tick-load-counters", record!.EventKind);
        Assert.Equal(line, record.Detail);
        Assert.Equal(0, drainCalls);
        writer.Append("phase-timing", goalId: null, "regular progress");
        Assert.Equal(1, drainCalls);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task TickReceiptIsDeliveredWhileConductEventGateIsHeld()
    {
        var root = CreateTempDirectory("mcg-tick-receipt");
        var logPath = Path.Combine(root, ConductEventLogWriter.CurrentFileName);
        var gateHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseGate = new ManualResetEventSlim();
        var gateOwner = new ConductEventLogWriter(logPath, beforeAppendCommit: () =>
        {
            gateHeld.SetResult();
            releaseGate.Wait();
        });
        var tickWriter = new ConductEventLogWriter(logPath);
        var append = Task.Run(() => gateOwner.Append("phase-timing", null, "regular progress"));
        Task<(BatchTickSummary? Receipt, string Output)>? publish = null;

        try
        {
            await TestHangGuard.WaitAsync(gateHeld.Task, "the other writer acquired the conduct event gate");
            publish = Task.Run(() =>
            {
                ConductorBatchLoop.CurrentConductEventLogWriter.Value = tickWriter;
                using var snapshotBytes = GoalSnapshotByteAccounting.Begin();
                BatchTickSummary? receipt = null;
                var output = AsyncLocalConsoleRouter.Capture(() =>
                    ConductorTickPusher.Publish(new BatchTickSummary(7, 0, 0, 0, 0, 0, WatchSleeping: false),
                        snapshotBytes, tick => receipt = tick, pendingReadWork: true));
                return (receipt, output);
            });

            var (receipt, output) = await TestHangGuard.WaitAsync(publish, "tick receipt delivery while the gate is held");
            Assert.NotNull(receipt);
            Assert.Equal(7, receipt.Tick);
            Assert.Null(receipt.GoalSnapshotDeserializedUtf8Bytes);
            Assert.Equal(0, receipt.GoalSnapshotSerializedUtf8Bytes);
            Assert.Contains("TICK_LOAD_COUNTERS tick=7 goal_snapshot_deserialized_utf8_bytes=unknown " +
                "goal_snapshot_serialized_utf8_bytes=0", output, StringComparison.Ordinal);
        }
        finally
        {
            releaseGate.Set();
            await TestHangGuard.WaitAsync(append, "the other writer finished after gate release");
            if (publish is not null)
                await TestHangGuard.WaitAsync(publish, "tick publisher finished after gate release");
        }

        var record = JsonSerializer.Deserialize<ConductEventRecord>(Assert.Single(File.ReadLines(logPath)),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("phase-timing", record!.EventKind);
    }

    [Xunit.Fact(DisplayName = "ConductEvents_shared_stream_receives_events_from_sequential_loop_instances")]
    public void ConductEventsSharedStreamReceivesEventsFromSequentialLoopInstances()
    {
        var root = CreateTempDirectory("mcg-conduct-events");
        var logPath = Path.Combine(root, ".orchestrator", "logs", ConductEventLogWriter.CurrentFileName);
        var writer = new ConductEventLogWriter(logPath);
        var driver = MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            getRunningCount: () => ConductorAutonomyPolicy.Conservative.MaxConcurrentPaidWorkers);

        string output = AsyncLocalConsoleRouter.Capture(() =>
        {
            var (firstKernel, _) = SimpleGoal("first conduct event stream goal");
            new ConductorBatchLoop(conductEventLogWriter: writer).Run(
                firstKernel, driver, ConductorAutonomyPolicy.Conservative, NoStopPath(), maxIterations: 1);

            var (secondKernel, _) = SimpleGoal("second conduct event stream goal");
            new ConductorBatchLoop(conductEventLogWriter: writer).Run(
                secondKernel, driver, ConductorAutonomyPolicy.Conservative, NoStopPath(), maxIterations: 1);
        });

        Assert.Contains("GOAL goal=", output, StringComparison.Ordinal);

        var records = File.ReadAllLines(logPath)
            .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
            .ToArray();

        Assert.True(records.Count(record => record.EventKind == "loop-start") >= 2);
        Assert.Contains(records, record => record.EventKind == "goal" && record.GoalId is not null);
    }

    [Xunit.Fact(DisplayName = "ConductEvents_required_rollback_survives_transient_stream_write_failure")]
    public void ConductEventsRequiredRollbackSurvivesTransientStreamWriteFailure()
    {
        var root = CreateTempDirectory("mcg-conduct-events-required");
        var logPath = Path.Combine(root, ".orchestrator", "logs", ConductEventLogWriter.CurrentFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        var writer = new ConductEventLogWriter(logPath);

        bool appendedImmediately;
        using (var streamLock = new FileStream(
            logPath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.Read))
        {
            appendedImmediately = writer.AppendRequired(
                "loop-relaunch-rollback",
                "goal1234",
                "LOOP_RELAUNCH_ROLLBACK goal=goal1234 phase=self-check rolledBack=true continuing=true");
        }

        Assert.False(appendedImmediately);
        Assert.Single(Directory.GetFiles(
            Path.Combine(Path.GetDirectoryName(logPath)!, ConductEventLogWriter.PendingEventsDirectoryName),
            $"{Path.GetFileName(logPath)}.pending-*.jsonl"));

        writer.Append("loop-stop", null, "LOOP_STOP tick=2 reason=test");

        var records = File.ReadAllLines(logPath)
            .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(
                line,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
            .ToArray();
        Assert.Contains(records, record =>
            record.EventKind == "loop-relaunch-rollback" &&
            record.GoalId == "goal1234" &&
            record.Detail.Contains("continuing=true", StringComparison.Ordinal));
        Assert.Contains(records, record => record.EventKind == "loop-stop");
        Assert.Empty(Directory.GetFiles(
            Path.Combine(Path.GetDirectoryName(logPath)!, ConductEventLogWriter.PendingEventsDirectoryName),
            $"{Path.GetFileName(logPath)}.pending-*.jsonl"));
    }

    [Xunit.Fact(DisplayName = "ConductEvents_migrates_and_drains_legacy_parent_pending_events")]
    public void ConductEventsMigratesAndDrainsLegacyParentPendingEvents()
    {
        var root = CreateTempDirectory("mcg-conduct-events-legacy-pending");
        var logDirectory = Path.Combine(root, ".orchestrator", "logs");
        var logPath = Path.Combine(logDirectory, ConductEventLogWriter.CurrentFileName);
        Directory.CreateDirectory(logDirectory);
        var legacyPendingPath = Path.Combine(
            logDirectory,
            $"{Path.GetFileName(logPath)}.pending-{Guid.NewGuid():N}.jsonl");
        File.WriteAllText(
            legacyPendingPath,
            JsonSerializer.Serialize(
                new ConductEventRecord(
                    DateTimeOffset.Parse("2026-07-27T12:00:00Z"),
                    "legacy-required",
                    "goal1234",
                    "LEGACY_REQUIRED goal=goal1234"),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)) + Environment.NewLine);

        var writer = new ConductEventLogWriter(logPath);
        writer.Append("loop-stop", null, "LOOP_STOP tick=1 reason=test");

        var records = File.ReadAllLines(logPath)
            .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(
                line,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
            .ToArray();
        Assert.Contains(records, record => record.EventKind == "legacy-required" && record.GoalId == "goal1234");
        Assert.Contains(records, record => record.EventKind == "loop-stop");
        Assert.False(File.Exists(legacyPendingPath));
        Assert.Empty(Directory.GetFiles(
            Path.Combine(logDirectory, ConductEventLogWriter.PendingEventsDirectoryName),
            $"{Path.GetFileName(logPath)}.pending-*.jsonl"));
    }

    [Xunit.Fact(DisplayName = "ConductEvents_migrates_legacy_pending_events_for_each_log_name")]
    public void ConductEventsMigratesLegacyPendingEventsForEachLogName()
    {
        var root = CreateTempDirectory("mcg-conduct-events-legacy-pending-names");
        var logDirectory = Path.Combine(root, ".orchestrator", "logs");
        Directory.CreateDirectory(logDirectory);
        var firstLogPath = Path.Combine(logDirectory, "first-events.log");
        var secondLogPath = Path.Combine(logDirectory, "second-events.log");

        static string WriteLegacyPending(string logDirectory, string logPath, string eventKind)
        {
            var pendingPath = Path.Combine(
                logDirectory,
                $"{Path.GetFileName(logPath)}.pending-{Guid.NewGuid():N}.jsonl");
            File.WriteAllText(
                pendingPath,
                JsonSerializer.Serialize(
                    new ConductEventRecord(
                        DateTimeOffset.Parse("2026-07-27T12:00:00Z"),
                        eventKind,
                        null,
                        eventKind),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)) + Environment.NewLine);
            return pendingPath;
        }

        var firstPendingPath = WriteLegacyPending(logDirectory, firstLogPath, "first-legacy");
        var secondPendingPath = WriteLegacyPending(logDirectory, secondLogPath, "second-legacy");

        var firstWriter = new ConductEventLogWriter(firstLogPath);
        var secondWriter = new ConductEventLogWriter(secondLogPath);
        firstWriter.Append("first-current", null, "first-current");
        secondWriter.Append("second-current", null, "second-current");

        Assert.Contains("\"eventKind\":\"first-legacy\"", File.ReadAllText(firstLogPath), StringComparison.Ordinal);
        Assert.Contains("\"eventKind\":\"second-legacy\"", File.ReadAllText(secondLogPath), StringComparison.Ordinal);
        Assert.False(File.Exists(firstPendingPath));
        Assert.False(File.Exists(secondPendingPath));
    }

    [Xunit.Fact(DisplayName = "ConductEvents_parallel_required_writers_drain_each_event_exactly_once")]
    public async Task ConductEventsParallelRequiredWritersDrainEachEventExactlyOnce()
    {
        var root = CreateTempDirectory("mcg-conduct-events-parallel-required");
        var logPath = Path.Combine(root, ".orchestrator", "logs", ConductEventLogWriter.CurrentFileName);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseDrain = new ManualResetEventSlim();

        void BeforeDrain(TaskCompletionSource entered)
        {
            entered.TrySetResult();
            releaseDrain.Wait();
        }

        var firstWriter = new ConductEventLogWriter(logPath, beforeRequiredEventDrain: () => BeforeDrain(firstEntered));
        var secondWriter = new ConductEventLogWriter(logPath, beforeRequiredEventDrain: () => BeforeDrain(secondEntered));
        var first = Task.Factory.StartNew(
            () => firstWriter.AppendRequired(
                "gate-progress",
                "goal0001",
                "PHASE_PROGRESS goal=goal0001 phase=infrastructure-shard target=first"),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var second = Task.Factory.StartNew(
            () => secondWriter.AppendRequired(
                "gate-progress",
                "goal0002",
                "PHASE_PROGRESS goal=goal0002 phase=infrastructure-shard target=second"),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        bool[] verdicts;
        try
        {
            await TestHangGuard.WaitAsync(Task.WhenAll(firstEntered.Task, secondEntered.Task),
                "both required writers entering the drain before release");
        }
        finally
        {
            releaseDrain.Set();
            verdicts = await TestHangGuard.WaitAsync(Task.WhenAll(first, second), "both required writers finishing");
        }

        Assert.True(verdicts[0], $"Expected gate-progress/goal0001 append to succeed, observed {verdicts[0]}.");
        Assert.True(verdicts[1], $"Expected gate-progress/goal0002 append to succeed, observed {verdicts[1]}.");

        var records = File.ReadAllLines(logPath)
            .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(
                line,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
            .ToArray();
        AssertEachEventRecordedExactlyOnce(records, ("gate-progress", "goal0001"), ("gate-progress", "goal0002"));
        var pending = Directory.GetFiles(
            Path.Combine(Path.GetDirectoryName(logPath)!, ConductEventLogWriter.PendingEventsDirectoryName),
            $"{Path.GetFileName(logPath)}.pending-*.jsonl");
        Assert.True(pending.Length == 0, $"Expected no pending files after drain, observed [{string.Join(", ", pending)}].");
    }

    [Xunit.Fact(DisplayName = "ConductEvents_exactly_once_check_rejects_duplicated_and_dropped_events")]
    public void ConductEventsExactlyOnceCheckRejectsDuplicatedAndDroppedEvents()
    {
        var first = new ConductEventRecord(DateTimeOffset.UnixEpoch, "gate-progress", "goal0001", "first");
        var second = new ConductEventRecord(DateTimeOffset.UnixEpoch, "gate-progress", "goal0002", "second");
        (string Kind, string? GoalId)[] expected = [("gate-progress", "goal0001"), ("gate-progress", "goal0002")];

        AssertEachEventRecordedExactlyOnce([second, first], expected);
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertEachEventRecordedExactlyOnce([second, first, first], expected));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertEachEventRecordedExactlyOnce([second], expected));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertEachEventRecordedExactlyOnce([first, first], expected));
    }

    private static void AssertEachEventRecordedExactlyOnce(
        ConductEventRecord[] records, params (string Kind, string? GoalId)[] expected)
    {
        var observed = string.Join(", ", records.Select(record => (record.EventKind, record.GoalId)));
        Assert.True(records.Length == expected.Length,
            $"Expected {expected.Length} records [{string.Join(", ", expected)}], observed {records.Length} [{observed}].");
        foreach (var (kind, goalId) in expected)
        {
            var count = records.Count(record => record.EventKind == kind && record.GoalId == goalId);
            Assert.True(count == 1, $"Expected one ({kind}, {goalId}), observed {count} in [{observed}].");
        }
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds, DisplayName = "ConductEvents_required_lifecycle_staging_honors_cross_process_gate")]
    public async Task ConductEventsRequiredLifecycleStagingHonorsCrossProcessGate()
    {
        var root = CreateTempDirectory("mcg-conduct-events-cross-process-required");
        var logPath = Path.Combine(root, ".orchestrator", "logs", ConductEventLogWriter.CurrentFileName);
        var beforeDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new ConductEventLogWriter(logPath, beforeRequiredEventDrain: () => beforeDrain.TrySetResult());
        var record = new ConductEvidenceLifecycleEvent(
            DateTimeOffset.UtcNow,
            "EVIDENCE_END",
            "goal-cross-process",
            "goal-cross-process",
            "attempt-cross-process",
            1,
            "evidence:attempt-cross-process:end",
            DurationSeconds: 1d,
            Outcome: "passed",
            TestsExecuted: 1);
        var gateOwned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseGate = new ManualResetEventSlim();
        // Mutex ownership is thread-affine across the test's asynchronous observations.
        var owner = Task.Factory.StartNew(() =>
        {
            using var gate = new Mutex(false, ConductEventLogWriter.RequiredEventMutexName(logPath));
            gate.WaitOne();
            try
            {
                gateOwned.TrySetResult();
                releaseGate.Wait();
            }
            finally
            {
                gate.ReleaseMutex();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        Task<bool>? append = null;
        try
        {
            await TestHangGuard.WaitAsync(gateOwned.Task, "cross-process gate acquisition");
            append = Task.Factory.StartNew(() => writer.AppendRequired(record),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await TestHangGuard.WaitAsync(beforeDrain.Task, "lifecycle writer reaching the required-event gate");
            var pendingDirectory = Path.Combine(
                Path.GetDirectoryName(logPath)!,
                ConductEventLogWriter.PendingEventsDirectoryName);
            var pending = Directory.Exists(pendingDirectory) ? Directory.GetFiles(pendingDirectory) : Array.Empty<string>();
            Assert.True(pending.Length == 0,
                $"Expected no pending files while the cross-process gate was held, observed [{string.Join(", ", pending)}].");
        }
        finally
        {
            releaseGate.Set();
            await TestHangGuard.WaitAsync(owner, "cross-process gate release");
            if (append is not null)
            {
                var verdict = await TestHangGuard.WaitAsync(append, "lifecycle append after gate release");
                Assert.True(verdict, $"Expected lifecycle append for {record.EventId} to succeed, observed {verdict}.");
            }
        }

        var lines = File.ReadAllLines(logPath);
        Assert.True(lines.Length == 1, $"Expected one lifecycle record, observed {lines.Length}.");
        using var document = JsonDocument.Parse(lines[0]);
        var eventId = document.RootElement.TryGetProperty("event_id", out var id) ? id.ToString() : "<missing>";
        Assert.True(eventId == record.EventId, $"Expected event_id {record.EventId}, observed {eventId}.");
    }

    [Xunit.Fact(DisplayName = "ConductEvents_parallel_append_and_required_write_serialize_forced_rotation")]
    public async Task ConductEventsParallelAppendAndRequiredWriteSerializeForcedRotation()
    {
        var root = CreateTempDirectory("mcg-conduct-events-parallel-rotation");
        var logPath = Path.Combine(root, ".orchestrator", "logs", ConductEventLogWriter.CurrentFileName);
        var timestamp = DateTimeOffset.Parse("2026-07-25T18:00:00Z");
        new ConductEventLogWriter(logPath, maxBytes: 0, utcNow: () => timestamp).Append(
            "seed",
            null,
            new string('x', 128));

        var appendCommitReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseAppendCommit = new ManualResetEventSlim();
        var requiredDrainAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var appendWriter = new ConductEventLogWriter(
            logPath,
            maxBytes: 32,
            utcNow: () => timestamp,
            beforeAppendCommit: () =>
            {
                appendCommitReached.TrySetResult();
                releaseAppendCommit.Wait();
            });
        var requiredWriter = new ConductEventLogWriter(
            logPath,
            maxBytes: 32,
            utcNow: () => timestamp,
            beforeRequiredEventDrain: () => requiredDrainAttempted.TrySetResult());

        var append = Task.Factory.StartNew(
            () => appendWriter.Append("gate-total", "goal0001", "GATE_TOTAL goal=goal0001 durationMs=100"),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task<bool>? required = null;
        try
        {
            await TestHangGuard.WaitAsync(appendCommitReached.Task, "append reaching the forced-rotation commit");
            required = Task.Factory.StartNew(
                () => requiredWriter.AppendRequired(
                    "gate-progress",
                    "goal0002",
                    "PHASE_PROGRESS goal=goal0002 phase=infrastructure-shard target=required"),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await TestHangGuard.WaitAsync(requiredDrainAttempted.Task, "required drain attempt during the held commit");
            Assert.False(required.IsCompleted,
                $"Expected gate-progress/goal0002 to remain blocked during rotation, observed completion with status {required.Status}.");
        }
        finally
        {
            releaseAppendCommit.Set();
            await TestHangGuard.WaitAsync(append, "forced-rotation append finishing");
            if (required is not null)
            {
                var verdict = await TestHangGuard.WaitAsync(required, "required write finishing after rotation");
                Assert.True(verdict, $"Expected gate-progress/goal0002 append after rotation to succeed, observed {verdict}.");
            }
        }

        var records = Directory.GetFiles(Path.GetDirectoryName(logPath)!, "conduct-events*.log")
            .SelectMany(File.ReadAllLines)
            .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(
                line,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
            .ToArray();
        AssertEachEventRecordedExactlyOnce(records, ("seed", null), ("gate-total", "goal0001"), ("gate-progress", "goal0002"));
        var pending = Directory.GetFiles(
            Path.Combine(Path.GetDirectoryName(logPath)!, ConductEventLogWriter.PendingEventsDirectoryName),
            $"{Path.GetFileName(logPath)}.pending-*.jsonl");
        Assert.True(pending.Length == 0, $"Expected no pending files after rotation, observed [{string.Join(", ", pending)}].");
    }

    [Xunit.Fact(DisplayName = "ConductEvents_shared_stream_records_escalation_reason")]
    public void ConductEventsSharedStreamRecordsEscalationReason()
    {
        var root = CreateTempDirectory("mcg-conduct-events-escalation");
        var logPath = Path.Combine(root, ".orchestrator", "logs", ConductEventLogWriter.CurrentFileName);
        var writer = new ConductEventLogWriter(logPath);
        var kernel = new AgentOrchestratorKernel();
        var goal = CreateVerifiedSimpleGoal(kernel, "escalation event stream goal");
        var driver = MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            runAcceptance: _ => false);

        new ConductorBatchLoop(conductEventLogWriter: writer).Run(
            kernel,
            driver,
            ConductorAutonomyPolicy.Conservative,
            NoStopPath(),
            maxIterations: 1,
            maxVerifyRetries: 0);

        var records = File.ReadAllLines(logPath)
            .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
            .ToArray();

        Assert.Contains(records, record =>
            record.EventKind == "goal-escalation" &&
            record.GoalId == goal.Id.Value[..8] &&
            record.Detail.Contains("reason=Acceptance_verification_failed", StringComparison.Ordinal));
    }

    [Xunit.Fact(DisplayName = "ConductEvents_shared_stream_distinguishes_task_failure_rules")]
    public void ConductEventsSharedStreamDistinguishesTaskFailureRules()
    {
        var root = CreateTempDirectory("mcg-conduct-events-task-failure-rules");
        var logPath = Path.Combine(root, ".orchestrator", "logs", ConductEventLogWriter.CurrentFileName);
        var writer = new ConductEventLogWriter(logPath);
        var kernel = new AgentOrchestratorKernel();
        var testsFailureGoal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(
            kernel,
            DefaultAgents(),
            "Worker-declared failing tests");
        var testsFailureTask = testsFailureGoal.Tasks.Single();
        var testsFailureOutput = string.Join(Environment.NewLine,
            "WORKER_RESULT:",
            "files: none",
            "commands: dotnet test",
            "tests: fail - focused suites reported green but worker declared a blocking finding",
            "commit: none",
            "blockers: none",
            "model_fit: fixture/model - adequate - deterministic fixture",
            "skills: none",
            "confidence: high",
            "END_WORKER_RESULT");
        kernel.RecordTaskDispatch(
            testsFailureGoal.Id,
            testsFailureTask.Id,
            new TaskDispatchRecord("codex-cli", "codex exec tests", "C:\\repo", DateTimeOffset.UtcNow));
        kernel.RecordDispatchExecutionResult(
            testsFailureGoal.Id,
            testsFailureTask.Id,
            new TaskVerificationRecord(
                "codex exec tests",
                "C:\\repo",
                0,
                testsFailureOutput,
                string.Empty,
                DateTimeOffset.UtcNow,
                WorkerResultPresent: true));

        var exitFailureGoal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(
            kernel,
            DefaultAgents(),
            "Nonzero process exit");
        var exitFailureTask = exitFailureGoal.Tasks.Single();
        kernel.RecordTaskDispatch(
            exitFailureGoal.Id,
            exitFailureTask.Id,
            new TaskDispatchRecord("local", "exit 42", "C:\\repo", DateTimeOffset.UtcNow));
        kernel.RecordDispatchExecutionResult(
            exitFailureGoal.Id,
            exitFailureTask.Id,
            new TaskVerificationRecord(
                "exit 42",
                "C:\\repo",
                42,
                string.Empty,
                "failed",
                DateTimeOffset.UtcNow));

        var summary = new ConductorBatchLoop(conductEventLogWriter: writer).Run(
            kernel,
            MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true)),
            ConductorAutonomyPolicy.Conservative,
            NoStopPath(),
            maxIterations: 1);

        Assert.Equal(2, summary.Escalated);
        var escalations = File.ReadAllLines(logPath)
            .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
            .Where(record => record.EventKind == "goal-escalation")
            .ToArray();
        var testsFailure = Assert.Single(escalations.Where(record => record.GoalId == testsFailureGoal.Id.Value[..8]));
        var exitFailure = Assert.Single(escalations.Where(record => record.GoalId == exitFailureGoal.Id.Value[..8]));
        Assert.Contains("succeeded-worker-result-failing-tests", testsFailure.Detail, StringComparison.Ordinal);
        Assert.Contains("unknown-failure", exitFailure.Detail, StringComparison.Ordinal);
        Assert.NotEqual(testsFailure.Detail, exitFailure.Detail);
    }

    [Xunit.Fact(DisplayName = "ConductEvents_rollover_preserves_stable_current_filename")]
    public void ConductEventsRolloverPreservesStableCurrentFilename()
    {
        var root = CreateTempDirectory("mcg-conduct-events-rollover");
        var logPath = Path.Combine(root, ".orchestrator", "logs", ConductEventLogWriter.CurrentFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        File.WriteAllText(logPath, new string('x', 128));

        var writer = new ConductEventLogWriter(
            logPath,
            maxBytes: 32,
            utcNow: () => DateTimeOffset.Parse("2026-07-13T02:30:00Z"));

        writer.Append("loop-stop", null, "LOOP_STOP tick=0 reason=test");

        Assert.True(File.Exists(logPath));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(logPath)!, "conduct-events-*.log"));
        var current = JsonSerializer.Deserialize<ConductEventRecord>(
            File.ReadAllText(logPath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal("loop-stop", current.EventKind);
    }

    [Xunit.Fact]
    public void ConductEventsRotationKeepsGenerationsForRetentionSweep()
    {
        var root = CreateTempDirectory("mcg-conduct-events-bounded-rollover");
        var logPath = Path.Combine(root, ".orchestrator", "logs", ConductEventLogWriter.CurrentFileName);
        var tick = 0;
        var writer = new ConductEventLogWriter(
            logPath,
            maxBytes: 1,
            utcNow: () => DateTimeOffset.Parse("2026-07-13T02:30:00Z").AddSeconds(tick++),
            rotatedGenerationCount: 3);

        for (var index = 0; index < 7; index++)
        {
            writer.Append("bounded-rollover", null, $"event={index}");
        }

        Assert.Equal(6, Directory.GetFiles(Path.GetDirectoryName(logPath)!, "conduct-events-*.log").Length);
        Assert.True(File.Exists(logPath));
    }
}
