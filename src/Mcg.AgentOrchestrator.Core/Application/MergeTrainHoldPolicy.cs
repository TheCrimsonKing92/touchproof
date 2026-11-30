namespace Mcg.AgentOrchestrator.Core;

public enum MergeTrainHoldAction { Hold }

public sealed record MergeTrainHoldFacts(
    string Cause, string TrainId, string Detail, string LandingOutcome = "", string LandingMessage = "")
{
    public IReadOnlyList<PolicyDecisionFact> ToRecordedFacts() => Array.AsReadOnly<PolicyDecisionFact>(
    [
        new("cause", Cause), new("trainId", TrainId), new("detail", Detail),
        new("landingOutcome", LandingOutcome), new("landingMessage", LandingMessage)
    ]);

    public static MergeTrainHoldFacts FromRecordedFacts(IReadOnlyList<PolicyDecisionFact> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.Count != 5)
            throw new InvalidOperationException("Merge train hold replay requires exactly five named facts.");

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var fact in facts)
            if (!values.TryAdd(fact.Name, fact.Value))
                throw new InvalidOperationException($"Duplicate merge train hold fact '{fact.Name}'.");
        string Read(string name) => values.TryGetValue(name, out var value) ? value
            : throw new InvalidOperationException($"Missing merge train hold fact '{name}'.");

        var restored = new MergeTrainHoldFacts(Read("cause"), Read("trainId"), Read("detail"),
            Read("landingOutcome"), Read("landingMessage"));
        MergeTrainHoldPolicy.ValidateAndDescribe(restored);
        return restored;
    }
}

public sealed record MergeTrainHoldDecision(
    MergeTrainHoldAction Action, int DiscriminatingRung, string DiscriminatingEvidence,
    string Reason, MergeTrainHoldFacts Facts)
{
    public PolicyDecisionRecord ToRecord() => new(MergeTrainHoldPolicy.StageName, Action.ToString(),
        DiscriminatingRung, DiscriminatingEvidence, Reason, Facts.ToRecordedFacts());
}

/// <summary>Attributes a merge train hold to the condition observed by the conductor.</summary>
public static class MergeTrainHoldPolicy
{
    public const string StageName = "merge-train-hold";
    public const string StableSlotLeaseUnavailable = "stable-slot-lease-unavailable";
    public const string PostGateReceiptInvalidated = "post-gate-receipt-invalidated";
    public const string PostGateBranchChanged = "post-gate-branch-changed";
    public const string LandingDidNotAdvanceMain = "landing-did-not-advance-main";
    public const string CohortGateInFlight = "cohort-gate-in-flight";

    public static MergeTrainHoldDecision Evaluate(MergeTrainHoldFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var (rung, reason) = ValidateAndDescribe(facts);
        return new(MergeTrainHoldAction.Hold, rung, facts.Cause, $"{reason} {facts.Detail}", facts);
    }

    internal static (int Rung, string Reason) ValidateAndDescribe(MergeTrainHoldFacts facts)
    {
        var description = facts.Cause switch
        {
            StableSlotLeaseUnavailable => (1, "Merge train held: stable acceptance slot lease was not acquired."),
            PostGateReceiptInvalidated => (2, "Merge train held: post-gate Ready projection invalidated the receipt."),
            PostGateBranchChanged => (3, "Merge train held: a goal branch changed after the gate."),
            LandingDidNotAdvanceMain => (4, "Merge train held: landing did not advance main."),
            CohortGateInFlight => (5, "Merge train held: cohort gate is in flight."),
            _ => throw new InvalidOperationException($"Invalid merge train hold cause '{facts.Cause}'.")
        };

        if (facts.Detail is null || facts.LandingMessage is null)
            throw new InvalidOperationException("Merge train hold detail and landing message must be recorded as strings.");
        if (string.IsNullOrWhiteSpace(facts.TrainId) &&
            (facts.Cause != CohortGateInFlight || facts.TrainId != ""))
            throw new InvalidOperationException("Merge train hold requires a train identity once materialized.");
        if (facts.Cause == LandingDidNotAdvanceMain)
        {
            if (string.IsNullOrWhiteSpace(facts.LandingOutcome) || facts.LandingOutcome == "Advanced")
                throw new InvalidOperationException("Failed merge train landing hold requires a non-advancing landing outcome.");
        }
        else if (facts.LandingOutcome != "" || facts.LandingMessage != "")
        {
            throw new InvalidOperationException("Only a failed merge train landing hold can record landing facts.");
        }

        return description;
    }
}
