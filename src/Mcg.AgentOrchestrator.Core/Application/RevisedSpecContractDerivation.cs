namespace Mcg.AgentOrchestrator.Core;

internal sealed record RevisedSpecContract(
    string BehavioralContract,
    IReadOnlyList<RefinedSpecDecision> Decisions);

internal static class RevisedSpecContractDerivation
{
    internal static RevisedSpecContract Derive(string revisedBrief) =>
        new(AcceptanceCriteriaParser.RemoveDeclaredSection(revisedBrief).Trim(), []);
}
