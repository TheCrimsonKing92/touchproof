using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.Core;

public enum DriverSurface { ClaudeCode = 1, CodexDesktop, CodexCli }

public enum DriverUsageCoverage { Unavailable, Partial, Complete }

public sealed record DriverUsageInterval(DateTimeOffset From, DateTimeOffset To)
{
    public bool Overlaps(DriverUsageInterval other) => From < other.To && other.From < To;
    public static DriverUsageInterval? Intersect(DriverUsageInterval left, DriverUsageInterval right)
    {
        var from = left.From > right.From ? left.From : right.From;
        var to = left.To < right.To ? left.To : right.To;
        return from < to ? new(from, to) : null;
    }
}

public sealed record DriverSessionAssociation(string Context, string DriverSessionId, DriverSurface Surface,
    string SourceSessionId, string SourcePath, string? ReportedModel, DriverUsageInterval Interval,
    string? ParentSourceSessionId, string Basis = "explicit operator intent", bool MixedActivity = false)
{
    [JsonIgnore]
    public bool IsValid => !string.IsNullOrWhiteSpace(Context) && !string.IsNullOrWhiteSpace(DriverSessionId) &&
        !string.IsNullOrWhiteSpace(SourceSessionId) && !string.IsNullOrWhiteSpace(SourcePath) &&
        Path.IsPathFullyQualified(SourcePath) && Enum.IsDefined(Surface) && Interval is { } && Interval.From < Interval.To &&
        !string.Equals(SourceSessionId, ParentSourceSessionId, StringComparison.OrdinalIgnoreCase);

    public bool HasSameSource(DriverSessionAssociation other) =>
        (Surface == DriverSurface.ClaudeCode) == (other.Surface == DriverSurface.ClaudeCode) &&
        string.Equals(SourceSessionId, other.SourceSessionId, StringComparison.OrdinalIgnoreCase);
}

public sealed record DriverTokenCounts(long? Input, long? CachedInput, long? CacheWrite, long? Output, long? Reasoning)
{
    public static DriverTokenCounts Unknown { get; } = new(null, null, null, null, null);
    [JsonIgnore]
    public bool HasValues => Input.HasValue || CachedInput.HasValue || CacheWrite.HasValue || Output.HasValue || Reasoning.HasValue;
    [JsonIgnore]
    public bool HasNegativeValue => Input < 0 || CachedInput < 0 || CacheWrite < 0 || Output < 0 || Reasoning < 0;
    public long? FreshInput(DriverSurface surface) => surface == DriverSurface.ClaudeCode ? Input :
        CachedInput <= Input ? Input - CachedInput : null;
    public long? Combined(DriverSurface surface) => surface == DriverSurface.ClaudeCode
        ? Sum(Sum(Sum(Input, CachedInput), CacheWrite), Output)
        : CacheWrite is null or 0 && CachedInput <= Input ? Sum(Input, Output) : null;

    public DriverTokenCounts Add(DriverTokenCounts other) => new(Sum(Input, other.Input), Sum(CachedInput, other.CachedInput),
        Sum(CacheWrite, other.CacheWrite), Sum(Output, other.Output), Sum(Reasoning, other.Reasoning));

    public DriverTokenCounts Delta(DriverTokenCounts previous) => new(Input - previous.Input, CachedInput - previous.CachedInput,
        CacheWrite - previous.CacheWrite, Output - previous.Output, Reasoning - previous.Reasoning);

    public bool AgreesWith(DriverTokenCounts other) => Compatible(Input, other.Input) && Compatible(CachedInput, other.CachedInput) &&
        Compatible(CacheWrite, other.CacheWrite) && Compatible(Output, other.Output) && Compatible(Reasoning, other.Reasoning);

    public DriverTokenCounts Merge(DriverTokenCounts other) => new(Input ?? other.Input, CachedInput ?? other.CachedInput,
        CacheWrite ?? other.CacheWrite, Output ?? other.Output, Reasoning ?? other.Reasoning);

    private static bool Compatible(long? left, long? right) => !left.HasValue || !right.HasValue || left == right;
    private static long? Sum(long? left, long? right) => left.HasValue && right.HasValue && left <= long.MaxValue - right ? left + right : null;
}

public sealed record DriverUsageObservation(string RecordKey, long Line, DateTimeOffset Timestamp, TimeSpan Precision,
    string? Model, DriverTokenCounts Tokens, bool Cumulative = false, DriverTokenCounts? LastUsage = null,
    bool ContinuityBroken = false, string? Limitation = null, bool ModelTransition = false);

public sealed record DriverUsageCollection(IReadOnlyList<DriverUsageObservation> Observations, IReadOnlyList<string> Limitations,
    string? ParentSourceSessionId = null, string? Originator = null, string? SourceVersion = null, bool SourceChanged = false);

public sealed record DriverUsageSegment(string? Model, DriverUsageInterval Span, TimeSpan Precision, DriverTokenCounts Tokens,
    bool CacheWriteOverlapUnknown = false);
public sealed record DriverUsageGap(DriverUsageInterval Span, string Reason);
public sealed record DriverSessionUsage(string AssociationId, DriverSessionAssociation Association, DriverUsageCoverage Coverage,
    IReadOnlyList<DriverUsageSegment> Segments, IReadOnlyList<DriverUsageGap> Gaps, IReadOnlyList<string> Limitations,
    string? Originator = null, string? SourceVersion = null, string? ObservedParent = null);

public sealed record DriverUsageLandingLink(string DriverSessionId, string GoalId, DateTimeOffset FirstIntentAt);
public sealed record DriverUsageLanding(string GoalId, DateTimeOffset LandedAt, string? Commit, IReadOnlyList<string> DriverSessionIds)
{
    public IReadOnlyList<string> AmbiguousDriverSessionIds { get; init; } = [];
}

public sealed record DriverUsageReport(string Context, DriverUsageInterval Window, DriverUsageCoverage Coverage,
    IReadOnlyList<DriverSessionUsage> Sessions, IReadOnlyList<DriverUsageGap> RegistrationGaps,
    IReadOnlyList<DriverUsageLanding> Landings, IReadOnlyList<string> LandingLimitations);
