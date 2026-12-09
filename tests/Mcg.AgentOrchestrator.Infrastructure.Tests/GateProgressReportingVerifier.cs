using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

internal sealed class GateProgressReportingVerifier(
    string logPath,
    IReadOnlyList<AcceptanceVerificationResult> results) : IGoalAcceptanceVerifier
{
    internal List<ConductEventRecord[]> EventsAfterProgress { get; } = [];
    internal List<AcceptanceGateProgress> Progresses { get; } = [];

    public Task<AcceptanceVerificationResult> RunOwnedAsync(
        string worktreePath,
        GoalId? goalId,
        IReadOnlyList<string>? changedFiles,
        int? stableSlotIndex,
        DotnetBuildEnvironmentLease? stableSlotLease,
        IAcceptanceAttemptExecutionOwner executionOwner)
    {
        var index = EventsAfterProgress.Count;
        Assert.True(index < results.Count, "The gate ran more attempts than the fixture supplies.");
        var now = DateTimeOffset.UtcNow;
        var progress = new AcceptanceGateProgress(
            GoalId: goalId?.Value,
            Phase: "controlled-progress",
            CurrentTarget: "gate-progress-fixture",
            SlotIndex: stableSlotIndex,
            ProcessId: Environment.ProcessId,
            ChildProcessId: null,
            StartedAt: now,
            LastObservedAt: now,
            LastProgressAt: now,
            Elapsed: TimeSpan.Zero,
            OutputBytes: 0,
            HeartbeatPath: "fixture-heartbeat.json");
        var context = (IAcceptanceRunExecutionContext)executionOwner;
        Assert.False(string.IsNullOrWhiteSpace(context.RunId));
        Progresses.Add(progress with { ExecutionId = context.RunId });
        context.ReportProgress(progress);
        EventsAfterProgress.Add(ReadEvents(logPath));
        return Task.FromResult(results[index]);
    }

    public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(
        string worktreePath,
        GoalId? goalId,
        string request,
        IAcceptanceFocusedVerificationOwner executionOwner,
        int? stableSlotIndex = null,
        DotnetBuildEnvironmentLease? stableSlotLease = null,
        bool runBaselineArm = false) =>
        throw new NotSupportedException("Focused evidence is not used by the progress fixture.");

    internal static ConductEventRecord[] ReadEvents(string path) =>
        (File.Exists(path) ? File.ReadAllLines(path) : [])
        .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(
            line, new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
        .ToArray();
}
