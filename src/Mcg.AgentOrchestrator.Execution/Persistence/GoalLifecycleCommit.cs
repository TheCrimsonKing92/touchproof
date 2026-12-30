using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Shared by immediate lifecycle writes and the save-time timeline projection.
public sealed record GoalLifecycleCommit(
    GoalId GoalId,
    string EventType,
    DateTimeOffset Timestamp,
    string? TaskId,
    string? Role,
    bool HasOperatorIntent);
