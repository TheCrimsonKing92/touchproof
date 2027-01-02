using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum RemoteLaneOutcomeCode
{
    Accepted, TransportUnavailable, Unreachable, LeaseExpired, LaneTimeout,
    BindingMismatchCommit, BindingMismatchTree, BindingMismatchMain, BindingMismatchFilter,
    BindingMismatchExecutor, BindingMismatchManifest, TrxIncomplete, RemoteRed,
    LateAfterFallback, NotEligibleExclusiveResource, UnexpectedNotExecuted,
    CancelledAfterGrace, ShadowSkippedNoExecutor, ExecutorBusy, OfferSkippedNoExecutor,
    ShadowPreemptRequested, PreemptedByGate, ExecutorToolsMismatch, ExecutorToolsUnverified, BindingMismatchTestSettings,
    SupersededByLocal, DiscardedAfterDecision
}

internal sealed record RemoteLaneBinding(
    string ExecutorId, string Lane, string Commit, string Tree, string Main, string Filter, string Manifest);
internal sealed record RemoteExecutorHealthRecord(
    DateTimeOffset ObservedAt, string ExecutorId, string GateAttemptId, string Lane,
    RemoteLaneOutcomeCode Outcome, string? FaultOwner, RemoteLaneBinding Expected,
    RemoteLaneBinding? Observed, string? Reason = null, int Version = 1,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RemoteLaneAttemptDetail? Attempt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? EvidenceShadow = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? GoalId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RemoteExecutedCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? RemoteFailingTests = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? RemoteDurationSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? LocalDurationSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LocalVerdict = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Agree = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<RemoteExecutorOccupancyEntry>? Occupancy = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? RemoteTestHostCpuSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? RemoteTestHostPeakWorkingSetBytes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? RemoteAvailableMemoryMbMin = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RemoteResourceSamples = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RemoteLanePhaseTimings? Phases = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RemoteLaneTestHostBudgetDecision? TestHostBudget = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? LocalFailingTests = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Agreement = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AgreementReason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RemoteLaneAdmissionRecord? Admission = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? PlannedSeconds = null)
{
    [JsonPropertyName("ignored_trx")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? IgnoredTrx { get; init; }
}

internal static class RemoteExecutorHealthLedger
{
    internal const string FileName = "remote-executor-health.jsonl";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter<RemoteLaneOutcomeCode>(JsonNamingPolicy.KebabCaseLower) }
    };
    internal static string ResolveStorePath(string worktreePath) => Path.Combine(
        AcceptancePartitionVerdictCache.ResolveHostStateRoot(worktreePath), ".orchestrator", FileName);
    internal static void Append(string path, RemoteExecutorHealthRecord record)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            SharedJsonlFile.AppendLine(path, JsonSerializer.Serialize(record, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    internal static IReadOnlyList<RemoteExecutorHealthRecord> ReadAll(string path) =>
        SharedJsonlFile.ReadLines(path).Select(line => JsonSerializer.Deserialize<RemoteExecutorHealthRecord>(line, JsonOptions))
            .OfType<RemoteExecutorHealthRecord>().ToArray();

    internal static RemoteExecutorHealthRecord? TryParse(string line)
    {
        try { return JsonSerializer.Deserialize<RemoteExecutorHealthRecord>(line, JsonOptions); }
        catch (JsonException) { return null; }
    }
}
