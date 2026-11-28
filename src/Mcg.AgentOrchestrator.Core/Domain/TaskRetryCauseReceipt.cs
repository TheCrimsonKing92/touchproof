using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.Core;

public sealed record TaskRetryCauseReceipt(TaskRetryCauseKind Cause);

[JsonConverter(typeof(JsonStringEnumConverter<TaskRetryCauseKind>))]
public enum TaskRetryCauseKind
{
    FindingEvidenceOnDemand = 1,
    ReviewFindingContractRepair = 2
}
