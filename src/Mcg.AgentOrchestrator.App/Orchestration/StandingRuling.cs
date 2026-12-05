using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum StandingRulingStatus
{
    Active,
    Superseded,
    Retired
}

internal sealed record StandingRulingScope(
    IReadOnlyList<string> ForkKinds,
    IReadOnlyList<string>? TopicKeys,
    string Description);

internal sealed record StandingRuling(
    string Id,
    string QuestionPattern,
    string Decision,
    StandingRulingScope Scope,
    string SourceAnswerId,
    string SourceGoalId,
    string DecidedBy,
    DateTimeOffset RecordedAt,
    [property: JsonRequired] StandingRulingStatus Status = StandingRulingStatus.Active,
    string? StatusReason = null,
    string? SupersededById = null,
    DateTimeOffset? StatusChangedAt = null);
