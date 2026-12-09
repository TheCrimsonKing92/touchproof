using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its kernel, fixture data and temporary SQLite database.
public sealed class TaskResourceKernelTimeTests
{
    [Theory]
    [InlineData(37L, "37")]
    [InlineData(0L, "0")]
    [InlineData(null, "unknown")]
    public async Task SavedTask_ReloadsKernelTimeAndFormatsWorkerResource(long? kernelMs, string expected)
    {
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var db = Path.Combine(root, "state.db");
            var kernel = new AgentOrchestratorKernel();
            var task = CreateTask(root, kernelMs);
            var goal = kernel.CreateGoal("Persist resource accounting", [task]);
            await InfrastructureTestSupport.CreateMigratedStateRepository(db).SaveAsync(kernel);
            var reloaded = await new SqliteOrchestratorStateRepository(db).LoadGoalsAsync([goal.Id]);

            var saved = Assert.Single(reloaded.ExportGoalSnapshot(goal.Id).Tasks);
            Assert.Equal(kernelMs, Assert.IsType<TaskProcessResourceAccountingSnapshot>(saved.LastProcess?.ResourceAccounting).KernelMilliseconds);
            var restored = Assert.Single(Assert.Single(reloaded.Goals).Tasks);
            var accounting = Assert.IsType<TaskProcessResourceAccounting>(restored.LastProcess?.ResourceAccounting);
            Assert.Equal(kernelMs, accounting.KernelMilliseconds);
            Assert.EndsWith($" io_bytes=128 accounting_source=snapshot reaped=true kernel_ms={expected}",
                BackgroundDispatchRunner.FormatResourceReceipt(goal.Id, restored.Id, accounting));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    [Fact]
    public void LegacySnapshotWithoutKernelProperty_RestoresUnknown()
    {
        var task = CreateTask(".", kernelMs: 37);
        var json = JsonNode.Parse(JsonSerializer.Serialize(task.ToSnapshot()))!;
        json["LastProcess"]!["ResourceAccounting"] = JsonNode.Parse(
            """{"CpuMilliseconds":120,"PeakMemoryBytes":4096,"IoBytes":128,"Reaped":true,"AccountingSource":"snapshot"}""");
        var legacy = Assert.IsType<TaskSnapshot>(json.Deserialize<TaskSnapshot>());
        var restored = TaskSpec.FromSnapshot(legacy);

        Assert.Null(Assert.IsType<TaskProcessResourceAccountingSnapshot>(legacy.LastProcess?.ResourceAccounting).KernelMilliseconds);
        var accounting = Assert.IsType<TaskProcessResourceAccounting>(restored.LastProcess?.ResourceAccounting);
        Assert.Null(accounting.KernelMilliseconds);
        Assert.Equal(128L, accounting.IoBytes);
        Assert.EndsWith(" reaped=true kernel_ms=unknown",
            BackgroundDispatchRunner.FormatResourceReceipt(GoalId.New(), restored.Id, accounting));
    }

    [Theory]
    [InlineData(37L, "37")]
    [InlineData(0L, "0")]
    [InlineData(null, "unknown")]
    public void GateResource_AppendsMeasuredOrUnknownKernelTime(long? kernelMs, string expected)
    {
        var result = new GoalAcceptanceVerifier.CommandResult(0, "",
            ResourceAccounting: new TaskProcessResourceAccounting(120, 4096, 128, KernelMilliseconds: kernelMs));
        var receipt = $"RESOURCE phase=gate cpu_ms=120 peak_mem_bytes=4096 io_bytes=128 accounting_source=live kernel_ms={expected}";
        Assert.Equal(receipt, AcceptanceCommandResultSummary.ManagedDotnet(result, null, transientCompilerLockRetried: false));
        Assert.Equal(receipt, AcceptanceCommandResultSummary.GenericCommand(result, null));
    }

    [Fact]
    public void GateResource_ExpectedUnavailableAccountingShowsUnknown()
    {
        var result = new GoalAcceptanceVerifier.CommandResult(0, "", ResourceAccountingExpected: true);
        Assert.Equal("RESOURCE phase=gate cpu_ms=0 peak_mem_bytes=0 io_bytes=0 accounting_source=accounting-unavailable kernel_ms=unknown",
            AcceptanceCommandResultSummary.GenericCommand(result, null));
        Assert.Equal("existing summary",
            AcceptanceCommandResultSummary.GenericCommand(result with { ResourceAccountingExpected = false }, "existing summary"));
    }

    [Fact]
    public void ResourceReaders_KeepLegacyAccountingAndIgnoreKernelExtensionInBookkeeping()
    {
        const string fields = "cpu_ms=120 peak_mem_bytes=4096 io_bytes=128 accounting_source=snapshot";
        const string ordinaryNote = "Follow up on the measured contention.";
        string[] suffixes = ["", " kernel_ms=37", " kernel_ms=unknown"];
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Check accounting", AgentRole.Developer);
        var goal = kernel.CreateGoal("Preserve resource reader compatibility", [task]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        kernel.RetryTask(goal.Id, task.Id, "Recheck the resource readers.", RetryCause.NewTestFinding);
        var baseline = GateLaneReceipt.FromSummary("lane", 1, TimeSpan.Zero, $"RESOURCE phase=gate {fields}",
            GateLoadSample.Available(4096));
        Assert.Equal(GateLoadSample.Available(120), baseline.CpuMilliseconds);
        Assert.Equal(GateLoadSample.Available(4096), baseline.PeakMemoryBytes);
        Assert.Equal(GateLoadSample.Available(128), baseline.IoBytes);
        Assert.Equal("snapshot", baseline.AccountingSource);

        var workerLines = new List<string>();
        foreach (var suffix in suffixes)
        {
            var gateLine = $"RESOURCE phase=gate {fields}{suffix}";
            var parsed = GateLaneReceipt.FromSummary("lane", 1, TimeSpan.Zero, $"earlier summary; {gateLine}; trailing detail",
                GateLoadSample.Available(4096));
            Assert.Equal(baseline.CpuMilliseconds, parsed.CpuMilliseconds);
            Assert.Equal(baseline.PeakMemoryBytes, parsed.PeakMemoryBytes);
            Assert.Equal(baseline.IoBytes, parsed.IoBytes);
            Assert.Equal(baseline.AccountingSource, parsed.AccountingSource);

            var workerLine = $"RESOURCE goal=12345678 task=abcdefgh {fields}{suffix}";
            workerLines.Add(workerLine);
            Assert.True(EmptyOutputDispatchEvidence.IsRunnerBookkeepingLine(workerLine));
            kernel.RecordTaskNote(goal.Id, task.Id, workerLine);
        }
        Assert.False(EmptyOutputDispatchEvidence.IsRunnerBookkeepingLine(ordinaryNote));
        kernel.RecordTaskNote(goal.Id, task.Id, ordinaryNote);
        foreach (var line in workerLines)
            Assert.Contains(kernel.GetTimeline(goal.Id), entry => entry.Kind == ProgressKind.TaskNote && entry.Message == line);
        const string heading = "## Accumulated retry/review feedback";
        const string footer = "<!-- ACCUMULATED_RETRY_FEEDBACK_END -->";
        var brief = kernel.BuildTaskBrief(goal.Id, task.Id).Content;
        var start = brief.IndexOf(heading, StringComparison.Ordinal);
        Assert.True(start >= 0, "The brief has no accumulated retry feedback heading.");
        var end = brief.IndexOf(footer, start, StringComparison.Ordinal);
        Assert.True(end > start, "The accumulated retry feedback section has no closing marker.");
        var feedback = brief[start..end];
        Assert.Contains(ordinaryNote, feedback, StringComparison.Ordinal);
        foreach (var line in workerLines)
            Assert.DoesNotContain(line, feedback, StringComparison.Ordinal);
    }

    private static TaskSpec CreateTask(string workingDirectory, long? kernelMs)
    {
        var task = new TaskSpec(TaskId.New(), "Record resource accounting", AgentRole.Developer);
        task.RecordProcess(new TaskProcessRecord(42, "fixture", workingDirectory, "out", "err", "exit",
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(1), 0,
            ResourceAccounting: new TaskProcessResourceAccounting(120, 4096, 128, Reaped: true,
                AccountingSource: "snapshot", KernelMilliseconds: kernelMs)));
        return task;
    }
}
