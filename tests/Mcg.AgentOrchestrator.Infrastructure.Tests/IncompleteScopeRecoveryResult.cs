using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

internal sealed record IncompleteScopeRecoveryResult(
    Goal Goal, TaskSpec Developer, IReadOnlyList<string> Feedback, string BriefSection,
    TaskId? RetriedTask, RetryCause? RetryCause, string? RetryMessage, int Starts);
