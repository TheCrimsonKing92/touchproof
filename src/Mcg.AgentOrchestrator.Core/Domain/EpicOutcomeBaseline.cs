namespace Mcg.AgentOrchestrator.Core;

public sealed record EpicOutcomeBaseline(decimal Value, int Count, DateTimeOffset FirstStartedAt,
    DateTimeOffset LastStartedAt, IReadOnlyList<string> SourceAttemptIds, DateTimeOffset ComputedAt);
