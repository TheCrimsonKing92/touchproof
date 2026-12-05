namespace Mcg.AgentOrchestrator.Core;

public sealed record OperatorCriterionOwnerMapping(int CriterionNumber, string Owner)
{
    public const string Acceptance = "acceptance";
    public const string Operator = "operator";
}
