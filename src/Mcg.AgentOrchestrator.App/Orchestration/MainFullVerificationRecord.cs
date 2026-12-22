using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record MainFullVerificationRecord(
    string Commit, DateTimeOffset AdmittedAt, int IntervalSeconds, DateTimeOffset? StartedAt = null,
    DateTimeOffset? CompletedAt = null, double? DurationSeconds = null, MainFullVerificationResult? Result = null,
    int Attempt = 1, string? AdmissionMode = null, DateTimeOffset? IntervalBaselineAt = null)
{
    internal const string Idle = "idle";
    internal const string OverduePriority = "overdue-priority";
}

internal sealed record MainFullVerificationResult(
    string Outcome, string? Detail = null, IReadOnlyList<MainFullVerificationFailure>? Failures = null,
    bool FromRunException = false, IReadOnlyList<string>? Unconfirmed = null,
    int ReusedClassCount = 0, IReadOnlyList<string>? ReusedFromAttempts = null, int? ExecutedClassCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ShardOrdinal = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ShardCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ExecutedClasses = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<MainFullVerificationResult>? Shards = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? MissingClasses = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MissingClassCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? UnexpectedClasses = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? UnexpectedClassCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? FullyPassingClasses = null)
{
    internal const string PassedWithUnconfirmed = "passed-with-unconfirmed";
    internal const string Yielded = "yielded";
}

internal sealed record MainFullVerificationFailure(string Test, string? Landing = null, string? Goal = null);
