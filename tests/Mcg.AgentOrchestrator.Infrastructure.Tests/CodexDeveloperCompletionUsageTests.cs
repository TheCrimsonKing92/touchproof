using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its worktree, logs, database and fake build host.
public sealed class CodexDeveloperCompletionUsageTests
{
    private const string TerminalUsage =
        """{"type":"turn.completed","usage":{"input_tokens":4000000000,"cached_input_tokens":3000000000,"output_tokens":7}}""";

    [Theory]
    [InlineData(false, CompletionBuildEvidencePhase.Success)]
    [InlineData(true, CompletionBuildEvidencePhase.Success)]
    [InlineData(false, CompletionBuildEvidencePhase.CompilerFailure)]
    public void Refresh_PendingBuildAndFinishingPass_RecordTerminalUsage(
        bool withReceipt, CompletionBuildEvidencePhase finalPhase)
    {
        var fixture = CreateFixture(withReceipt: withReceipt);
        var runner = fixture.Runner();
        var attemptAt = fixture.Task.LastDispatch!.DispatchedAt;
        var outputPath = fixture.Task.LastProcess!.StandardOutputPath;
        WriteCodexStream(outputPath, TerminalUsage);

        var pending = runner.RefreshLatestProcessWithOutcome(fixture.Kernel, fixture.GoalId, fixture.TaskId);

        Assert.True(pending.PendingBuildEvidence!.IsPending);
        Assert.Null(pending.Verification);
        Assert.Equal(attemptAt, pending.PendingBuildEvidence.DispatchAt);
        Assert.Equal(outputPath, pending.PendingBuildEvidence.WorkerProcess.StandardOutputPath);
        // The pending outcome used to drop usage before either persistence route ran.
        AssertCounts(RecordedUsage(fixture, attemptAt), 4_000_000_000L, 3_000_000_000L, 7);

        fixture.Release(finalPhase, receipt: finalPhase == CompletionBuildEvidencePhase.Success);
        var completed = runner.RefreshLatestProcessWithOutcome(fixture.Kernel, fixture.GoalId, fixture.TaskId);

        Assert.Null(completed.PendingBuildEvidence);
        Assert.Equal(finalPhase == CompletionBuildEvidencePhase.Success, completed.Verification!.Succeeded);
        Assert.Equal(finalPhase, fixture.Task.CompletionBuildEvidence!.Phase);
        Assert.Equal(outputPath, completed.ProcessRecord.StandardOutputPath);
        AssertCounts(RecordedUsage(fixture, attemptAt), 4_000_000_000L, 3_000_000_000L, 7);
    }

    [Fact]
    public void Refresh_FinishingWithoutSidecar_RetainsReceiptlessUsage()
    {
        var fixture = CreateFixture();
        var runner = fixture.Runner();
        var attemptAt = fixture.Task.LastDispatch!.DispatchedAt;
        var outputPath = fixture.Task.LastProcess!.StandardOutputPath;
        WriteCodexStream(outputPath, TerminalUsage);

        var pending = runner.RefreshLatestProcessWithOutcome(fixture.Kernel, fixture.GoalId, fixture.TaskId);

        Assert.True(pending.PendingBuildEvidence!.IsPending);
        AssertCounts(RecordedUsage(fixture, attemptAt), 4_000_000_000L, 3_000_000_000L, 7);

        File.Delete(outputPath + ".jsonl");
        fixture.Release();
        var completed = runner.RefreshLatestProcessWithOutcome(fixture.Kernel, fixture.GoalId, fixture.TaskId);

        Assert.Null(completed.PendingBuildEvidence);
        Assert.True(completed.Verification!.Succeeded);
        Assert.Null(completed.ProviderUsage);
        Assert.Equal(outputPath, completed.ProcessRecord.StandardOutputPath);
        AssertCounts(RecordedUsage(fixture, attemptAt), 4_000_000_000L, 3_000_000_000L, 7);
    }

    [Fact]
    public void Refresh_DirectCompletion_RecordsValidZeroCounts()
    {
        var fixture = CreateFixture(ProviderKind.OpenAICodexLuna);
        var attemptAt = fixture.Task.LastDispatch!.DispatchedAt;
        WriteCodexStream(fixture.Task.LastProcess!.StandardOutputPath,
            """{"type":"turn.completed","usage":{"input_tokens":0,"cached_input_tokens":0,"output_tokens":0}}""");
        fixture.WriteReceipt(["src/Feature/Feature.csproj"]);

        var completed = fixture.Runner().RefreshLatestProcessWithOutcome(fixture.Kernel, fixture.GoalId, fixture.TaskId);

        Assert.Null(completed.PendingBuildEvidence);
        Assert.True(completed.Verification!.Succeeded);
        Assert.Equal(0, fixture.Launches);
        AssertCounts(RecordedUsage(fixture, attemptAt), 0, 0, 0);
    }

    [Theory]
    [InlineData(ProviderKind.OpenAICodexCli, true, "", "unsupported")]
    [InlineData(ProviderKind.OpenAICodexCli, true, """{"type":"turn.completed","usage":"not-an-object"}""", "malformed")]
    [InlineData(ProviderKind.OpenAICodexOssCli, true, TerminalUsage, "unsupported")]
    [InlineData(ProviderKind.OpenAICodexCli, false, TerminalUsage, "unsupported")]
    public void Refresh_MissingMalformedOrUngatedUsage_RecordsUnknown(
        ProviderKind provider, bool json, string terminalEvent, string reason)
    {
        var fixture = CreateFixture(provider, json, withReceipt: true);
        var attemptAt = fixture.Task.LastDispatch!.DispatchedAt;
        WriteCodexStream(fixture.Task.LastProcess!.StandardOutputPath, terminalEvent);
        fixture.WriteReceipt(["src/Feature/Feature.csproj"]);

        var completed = fixture.Runner().RefreshLatestProcessWithOutcome(fixture.Kernel, fixture.GoalId, fixture.TaskId);

        Assert.NotNull(completed.Verification);
        AssertUnknown(RecordedUsage(fixture, attemptAt), reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Refresh_ConflictingLaunchTimeOrOutputPath_RecordsUnknown(bool wrongTime)
    {
        var fixture = CreateFixture();
        var runner = fixture.Runner();
        var process = fixture.Task.LastProcess!;
        var attemptAt = fixture.Task.LastDispatch!.DispatchedAt;
        WriteCodexStream(process.StandardOutputPath, TerminalUsage);

        var pending = runner.RefreshLatestProcessWithOutcome(fixture.Kernel, fixture.GoalId, fixture.TaskId);

        Assert.True(pending.PendingBuildEvidence!.IsPending);
        AssertCounts(RecordedUsage(fixture, attemptAt), 4_000_000_000L, 3_000_000_000L, 7);

        WriteLaunch(fixture, wrongTime ? attemptAt.AddTicks(1) : attemptAt,
            wrongTime ? process.StandardOutputPath : Path.Combine(fixture.Root, "other.out.log"));
        fixture.Release();

        var completed = runner.RefreshLatestProcessWithOutcome(fixture.Kernel, fixture.GoalId, fixture.TaskId);

        Assert.NotNull(completed.Verification);
        Assert.Null(completed.ProviderUsage);
        AssertUnknown(RecordedUsage(fixture, attemptAt), "unresolved-attempt");
    }

    [Fact]
    public void Refresh_UnreadableLaunchRecord_RecognizesRawCodexResultAndRecordsUnknown()
    {
        var fixture = CreateFixture();
        var outputPath = fixture.Task.LastProcess!.StandardOutputPath;
        var attemptAt = fixture.Task.LastDispatch!.DispatchedAt;
        WriteCodexStream(outputPath, TerminalUsage, rawStdout: true);
        File.WriteAllText(outputPath[..^".out.log".Length] + ".dispatch.json", "{");
        fixture.WriteReceipt(["src/Feature/Feature.csproj"]);

        var completed = fixture.Runner().RefreshLatestProcessWithOutcome(fixture.Kernel, fixture.GoalId, fixture.TaskId);

        Assert.Null(completed.PendingBuildEvidence);
        Assert.True(completed.Verification!.Succeeded);
        Assert.True(completed.Verification.WorkerResultPresent);
        AssertUnknown(RecordedUsage(fixture, attemptAt), "unresolved-attempt");
    }

    [Fact]
    public void Refresh_AmbiguousAttemptTime_DoesNotAttributeUsageToEitherHistoryEntry()
    {
        var fixture = CreateFixture();
        var goal = fixture.Kernel.ExportSnapshot().Goals.Single();
        var task = goal.Tasks.Single();
        var dispatch = Assert.Single(task.DispatchHistory!);
        fixture.Kernel.ReplaceGoalWithSnapshot(goal with { Tasks = [task with { DispatchHistory = [dispatch, dispatch] }] });
        WriteCodexStream(fixture.Task.LastProcess!.StandardOutputPath, TerminalUsage);
        fixture.WriteReceipt(["src/Feature/Feature.csproj"]);

        var completed = fixture.Runner().RefreshLatestProcessWithOutcome(fixture.Kernel, fixture.GoalId, fixture.TaskId);

        Assert.NotNull(completed.Verification);
        Assert.Null(completed.ProviderUsage);
        Assert.Equal("unresolved-attempt", completed.ProviderUsageUnavailableReason);
        Assert.Equal(2, fixture.Task.DispatchHistory.Count);
        Assert.All(fixture.Task.DispatchHistory, candidate =>
            Assert.Equal("not-recorded", ContextUsageFigures.MissingReasonCode(ContextUsageFigures.RecordedUsage(candidate))));
    }

    private static CompletionBuildEvidenceFixture CreateFixture(
        ProviderKind provider = ProviderKind.OpenAICodexCli, bool json = true, bool withReceipt = false)
    {
        var unknown = ProviderUsageValue.Unknown("not-yet-reported");
        var fixture = new CompletionBuildEvidenceFixture(workerProviderKind: provider,
            command: json ? "codex exec --json prompt" : "codex exec prompt",
            contextReceipt: withReceipt
                ? new WorkerContextPackageReceipt("ctxpkg-v1-sha256:" + new string('a', 64), [], unknown, unknown, unknown)
                : null);
        WriteLaunch(fixture, fixture.Task.LastDispatch!.DispatchedAt, fixture.Task.LastProcess!.StandardOutputPath);
        return fixture;
    }

    private static void WriteLaunch(CompletionBuildEvidenceFixture fixture, DateTimeOffset attemptAt, string outputPath)
    {
        var process = fixture.Task.LastProcess!;
        DispatchProcessHost.WriteParameters(process.StandardOutputPath[..^".out.log".Length] + ".dispatch.json",
            new DispatchProcessHost.DispatchRunParameters(process.Command, process.WorkingDirectory, outputPath,
                process.StandardErrorPath, process.ExitCodePath, null, DisableSharedCompilation: true,
                WorkerTaskId: fixture.TaskId.Value, DispatchAttemptAt: attemptAt));
    }

    private static void WriteCodexStream(string outputPath, string terminalEvent, bool rawStdout = false)
    {
        var workerResult = File.ReadAllText(outputPath);
        var message = JsonSerializer.Serialize(new { type = "item.completed", item = new { type = "agent_message", text = workerResult } });
        var streamPath = rawStdout ? outputPath : outputPath + ".jsonl";
        File.WriteAllLines(streamPath, string.IsNullOrEmpty(terminalEvent) ? [message] : [message, terminalEvent]);
    }

    private static DispatchProviderUsage RecordedUsage(CompletionBuildEvidenceFixture fixture, DateTimeOffset attemptAt)
    {
        var dispatch = Assert.Single(fixture.Task.DispatchHistory, candidate => candidate.DispatchedAt == attemptAt);
        return Assert.IsType<DispatchProviderUsage>(ContextUsageFigures.RecordedUsage(dispatch));
    }

    private static void AssertCounts(DispatchProviderUsage usage, long input, long cached, long output)
    {
        Assert.Equal(ProviderUsageValue.Reported(input), usage.InputTokens);
        Assert.Equal(ProviderUsageValue.Reported(cached), usage.CachedInputTokens);
        Assert.Equal(ProviderUsageValue.Reported(output), usage.OutputTokens);
    }

    private static void AssertUnknown(DispatchProviderUsage usage, string reason)
    {
        Assert.Equal(ProviderUsageValue.Unknown(reason), usage.InputTokens);
        Assert.Equal(ProviderUsageValue.Unknown(reason), usage.CachedInputTokens);
        Assert.Equal(ProviderUsageValue.Unknown(reason), usage.OutputTokens);
    }
}
