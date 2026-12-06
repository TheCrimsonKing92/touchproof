using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Observation of a completed selection decision, never an input to scheduling.
internal sealed record AcceptanceGateLanePlan(string SchemaVersion, string AttemptId,
    IReadOnlyList<string> Scheduled, IReadOnlyList<AcceptanceGateLaneSkip> Skipped,
    AcceptanceBalancedLaneLayout? BalancedLayout = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcceptanceSelectedExecutionRecord? SelectedExecution { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AcceptanceClassOverlapRemoval>? ClassOverlapRemovals { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AcceptanceObligationRetainedCheck>? ObligationRetainedChecks { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AcceptanceObligationUnresolvedSelector>? ObligationUnresolvedSelectors { get; init; }
    public IReadOnlyDictionary<string, string> TestSettings { get; init; } = AcceptanceDeclaredTestSettings.Empty;
    public IReadOnlyList<AcceptanceHostTestSettings.Binding> LaneTestSettings { get; init; } = [];
    internal const string CurrentSchemaVersion = "gate-lane-plan.v1";
    internal const string ArtifactSuffix = ".lane-plan.json";
    internal static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly JsonSerializerOptions EventTargetJsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
    internal string FormatEventTarget() => FormatEventTarget(ToJson());

    internal AcceptanceGateLanePlan WithObligationRetainedChecks(IReadOnlyList<AcceptanceObligationRetainedCheck> retained,
        IReadOnlyList<GoalAcceptanceVerifier.AcceptanceManifestCheck> dispatched,
        IReadOnlyList<AcceptanceObligationUnresolvedSelector>? unresolved = null)
    {
        if (retained.Count == 0 && unresolved is not { Count: > 0 }) return this;

        var scheduled = retained.Where(item => dispatched.Any(check => check.Name == item.CheckName &&
            check.Project == item.Project && check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase))).ToArray();
        var undispatched = retained.SelectMany(item => item.Selectors)
            .Except(scheduled.SelectMany(item => item.Selectors), StringComparer.Ordinal)
            .Select(selector => new AcceptanceObligationUnresolvedSelector(selector, "retained-check-not-dispatched"));
        var unresolvedSelectors = (unresolved ?? []).Concat(undispatched)
            .DistinctBy(item => item.Selector, StringComparer.Ordinal)
            .OrderBy(item => item.Selector, StringComparer.Ordinal).ToArray();
        return this with
        {
            Scheduled = Scheduled.Concat(scheduled.Select(item => item.CheckName)).Distinct(StringComparer.Ordinal).ToArray(),
            ObligationRetainedChecks = scheduled.Length > 0 ? scheduled : null,
            ObligationUnresolvedSelectors = unresolvedSelectors.Length > 0 ? unresolvedSelectors : null
        };
    }

    internal string FormatEventTarget(string json)
    {
        var planBytes = Encoding.UTF8.GetBytes(json);
        var digest = Convert.ToHexStringLower(SHA256.HashData(planBytes));
        var selectedClassCount = SelectedExecution?.ExecutedClassCount?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        var attempt = JsonSerializer.Serialize(AttemptId, EventTargetJsonOptions);
        var scheduled = JsonSerializer.Serialize(Scheduled, EventTargetJsonOptions);
        return FormattableString.Invariant($"GATE_LANE_PLAN schema={SchemaVersion} attempt={attempt} scheduled={scheduled} skipped={Skipped.Count} selected_classes={selectedClassCount} plan_bytes={planBytes.Length} sha256={digest}");
    }
}

internal sealed record AcceptanceClassOverlapRemoval(string Project, string ClassName, string RemovedFrom, string RetainedIn);

internal sealed record AcceptanceObligationRetainedCheck(string CheckName, string Project,
    IReadOnlyList<string> Selectors, IReadOnlyList<string> Classes)
{
    public string Reason => "gate-test-obligation-selector";
}

internal sealed record AcceptanceObligationUnresolvedSelector(string Selector, string Reason)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ClosestCandidateClassNames { get; init; }
}
