using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

public sealed class UnchangedCandidatePolicyTests
{
    [Xunit.Fact]
    public void PriorVerdictHoldsWithOriginalReasonAndOffset()
    {
        var reason = HoldReason();
        var facts = UnchangedCandidateFacts.From(new GoalId("goal-123"), reason);

        var decision = UnchangedCandidatePolicy.Evaluate(facts);

        Assert.Equal("goal-123", facts.GoalId);
        Assert.Equal("Reviewer", facts.Role);
        Assert.Equal("task-1", facts.PriorVerdictTaskId);
        Assert.Equal("2026-10-07T09:15:30.0000000+05:30", facts.PriorVerdictAt);
        Assert.Equal("passed", facts.PriorVerdict);
        Assert.Equal(reason.CandidateIdentity.Canonical, facts.CandidateIdentity);
        Assert.Equal(UnchangedCandidateAction.Hold, decision.Action);
        Assert.Equal(1, decision.DiscriminatingRung);
        Assert.Equal("unchanged-candidate", decision.DiscriminatingEvidence);
        Assert.Equal(reason.Render(), decision.Reason);

        var record = decision.ToRecord();
        Assert.Equal("unchanged-candidate", record.Stage);
        Assert.Equal("Hold", record.Action);
        Assert.Equal(1, record.Rung);
        Assert.Equal("unchanged-candidate", record.DiscriminatingEvidence);
        Assert.Equal(reason.Render(), record.Reason);
    }

    [Xunit.Fact]
    public void EmptyPriorVerdictProceeds()
    {
        var decision = UnchangedCandidatePolicy.Evaluate(new UnchangedCandidateFacts("goal-123"));

        Assert.Equal(UnchangedCandidateAction.Proceed, decision.Action);
        Assert.Equal(0, decision.DiscriminatingRung);
        Assert.Equal("proceed", decision.DiscriminatingEvidence);
    }

    [Xunit.Fact]
    public void RecordedFactsHaveFixedNamesAndEmptyDefaults()
    {
        var facts = new UnchangedCandidateFacts("goal-123").ToRecordedFacts();

        Assert.Equal(new[]
        {
            "goalId", "role", "priorVerdictTaskId", "priorVerdictAt", "priorVerdict", "candidateIdentity"
        }, facts.Select(fact => fact.Name));
        Assert.Equal("goal-123", facts[0].Value);
        Assert.All(facts.Skip(1), fact => Assert.Equal("", fact.Value));
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void RecordedFactsReplayTheSameDecision(bool hasVerdict)
    {
        var facts = hasVerdict
            ? UnchangedCandidateFacts.From(new GoalId("goal-123"), HoldReason())
            : new UnchangedCandidateFacts("goal-123");
        var original = UnchangedCandidatePolicy.Evaluate(facts).ToRecord();

        var restored = UnchangedCandidateFacts.FromRecordedFacts(original.Facts);
        var replay = UnchangedCandidatePolicy.Evaluate(restored).ToRecord();

        Assert.Equal(facts, restored);
        Assert.Equal(original.Stage, replay.Stage);
        Assert.Equal(original.Action, replay.Action);
        Assert.Equal(original.Rung, replay.Rung);
        Assert.Equal(original.DiscriminatingEvidence, replay.DiscriminatingEvidence);
        Assert.Equal(original.Reason, replay.Reason);
        Assert.Equal(original.Facts.ToArray(), replay.Facts.ToArray());
        Assert.Equal(facts, UnchangedCandidateFacts.FromRecordedFacts(original.Facts.Reverse().ToArray()));
    }

    [Xunit.Fact]
    public void ReviewerNeedsWorkWithRoutedFindingIdsRoutesToDeveloperRetry()
    {
        var facts = UnchangedCandidateFacts.From(new GoalId("goal-123"), HoldReason() with { PriorVerdict = "needs-work" })
            .WithRoutedFindingIds(["second", "first"]);

        var record = UnchangedCandidatePolicy.Evaluate(facts).ToRecord();

        Assert.Equal("Route", record.Action);
        Assert.Equal(2, record.Rung);
        Assert.Equal("developer-retry-new-source-finding", record.DiscriminatingEvidence);
        Assert.Contains("exit=developer-retry cause=NewSourceFinding", record.Reason, StringComparison.Ordinal);
        Assert.Equal(7, record.Facts.Count);
        Assert.Equal("[\"first\",\"second\"]", Assert.Single(record.Facts, fact => fact.Name == "routedFindingIds").Value);
    }

    [Xunit.Fact]
    public void RouteRecordedFactsRoundTripRoutedFindingIds()
    {
        var facts = UnchangedCandidateFacts.From(new GoalId("goal-123"), HoldReason() with { PriorVerdict = "needs-work" })
            .WithRoutedFindingIds(["second", "first,with-comma"]);
        var record = UnchangedCandidatePolicy.Evaluate(facts).ToRecord();

        var restored = UnchangedCandidateFacts.FromRecordedFacts(record.Facts.Reverse().ToArray());
        var replay = UnchangedCandidatePolicy.Evaluate(restored).ToRecord();

        Assert.Equal(facts, restored);
        Assert.Equal("Route", replay.Action);
        Assert.Equal(record.Reason, replay.Reason);
        Assert.Equal(record.Facts.ToArray(), replay.Facts.ToArray());
    }

    [Xunit.Fact]
    public void HistoricalSixFactReviewerNeedsWorkReplaysAsHold()
    {
        var verdict = HoldReason() with { PriorVerdict = "needs-work" };
        PolicyDecisionFact[] historical =
        [
            new("goalId", "goal-123"),
            new("role", "Reviewer"),
            new("priorVerdictTaskId", "task-1"),
            new("priorVerdictAt", "2026-10-07T09:15:30.0000000+05:30"),
            new("priorVerdict", "needs-work"),
            new("candidateIdentity", verdict.CandidateIdentity.Canonical)
        ];

        var record = UnchangedCandidatePolicy.Evaluate(UnchangedCandidateFacts.FromRecordedFacts(historical)).ToRecord();

        Assert.Equal("Hold", record.Action);
        Assert.Equal(1, record.Rung);
        Assert.Equal(verdict.Render(), record.Reason);
        Assert.Equal(historical, record.Facts.ToArray());
    }

    [Xunit.Theory]
    [Xunit.InlineData("Tester", "needs-work", "Hold")]
    [Xunit.InlineData("Reviewer", "passed", "Hold")]
    [Xunit.InlineData("Reviewer", "", "Proceed")]
    public void RoutedIdsWithoutReviewerNeedsWorkKeepExistingDecision(string role, string verdict, string expected)
    {
        var facts = new UnchangedCandidateFacts("goal-123") { Role = role, PriorVerdict = verdict };
        var original = UnchangedCandidatePolicy.Evaluate(facts).ToRecord();
        var record = UnchangedCandidatePolicy.Evaluate(facts.WithRoutedFindingIds(["source-finding"])).ToRecord();

        Assert.Equal(expected, record.Action);
        Assert.Equal(original.Reason, record.Reason);
        Assert.Equal(original.Facts.ToArray(), record.Facts.ToArray());
    }

    [Xunit.Theory]
    [Xunit.InlineData("Tester", "needs-work")]
    [Xunit.InlineData("Reviewer", "passed")]
    [Xunit.InlineData("Reviewer", "")]
    public void ReplayRejectsRoutedIdsForNonRouteVerdicts(string role, string verdict)
    {
        var facts = new UnchangedCandidateFacts("goal-123") { Role = role, PriorVerdict = verdict };
        var invalid = facts.ToRecordedFacts().Append(new PolicyDecisionFact("routedFindingIds", "[\"first\"]")).ToArray();

        Assert.Throws<InvalidOperationException>(() => UnchangedCandidateFacts.FromRecordedFacts(invalid));
    }

    [Xunit.Theory]
    [Xunit.InlineData("missing")]
    [Xunit.InlineData("duplicate")]
    [Xunit.InlineData("misspelled")]
    [Xunit.InlineData("extra")]
    [Xunit.InlineData("null-value")]
    [Xunit.InlineData("empty-route")]
    [Xunit.InlineData("invalid-route")]
    [Xunit.InlineData("duplicate-id")]
    public void InvalidRecordedFactsFailLoudly(string invalidShape)
    {
        var facts = UnchangedCandidateFacts.From(new GoalId("goal-123"), HoldReason() with { PriorVerdict = "needs-work" })
            .ToRecordedFacts();
        var invalid = invalidShape switch
        {
            "missing" => facts.Take(5).ToArray(),
            "duplicate" => facts.Select(fact => fact.Name == "goalId" ? fact with { Name = "role" } : fact).ToArray(),
            "misspelled" => facts.Select(fact => fact.Name == "priorVerdictAt" ? fact with { Name = "priorVerdictAT" } : fact).ToArray(),
            "extra" => facts.Append(new PolicyDecisionFact("extra", "")).ToArray(),
            "null-value" => facts.Select(fact => fact.Name == "role" ? fact with { Value = null! } : fact).ToArray(),
            "empty-route" => facts.Append(new PolicyDecisionFact("routedFindingIds", "[]")).ToArray(),
            "invalid-route" => facts.Append(new PolicyDecisionFact("routedFindingIds", "not-json")).ToArray(),
            "duplicate-id" => facts.Append(new PolicyDecisionFact("routedFindingIds", "[\"first\",\"first\"]")).ToArray(),
            _ => throw new InvalidOperationException($"Unknown invalid shape '{invalidShape}'.")
        };

        Assert.Throws<InvalidOperationException>(() => UnchangedCandidateFacts.FromRecordedFacts(invalid));
    }

    private static UnchangedCandidateHoldReason HoldReason() => new(
        AgentRole.Reviewer, new TaskId("task-1"),
        new DateTimeOffset(2026, 10, 7, 9, 15, 30, TimeSpan.FromHours(5.5)),
        "passed", new CandidateIdentity("patch", "base", "manifest"));
}
