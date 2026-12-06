using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed record GroupedGateCoverage(
    GoalId GoalId,
    string CohortId,
    string ReceiptId,
    bool Landed);
