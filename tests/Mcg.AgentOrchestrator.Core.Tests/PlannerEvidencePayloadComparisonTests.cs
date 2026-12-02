using Mcg.AgentOrchestrator.Core;
using Xunit;

// Parallel-safe: each test uses its own payloads and goal state.
public sealed class PlannerEvidencePayloadComparisonTests
{
    private const string QuotedNeeded = "per-case 'GitLaunches' output lines";
    private const string UnquotedNeeded = "per-case GitLaunches output lines";

    [Fact]
    public void ObservedGitLaunchesQuotingIsEqual()
    {
        Assert.True(Payload().SemanticallyEquals(Payload() with { Needed = UnquotedNeeded }));
    }

    [Theory]
    [InlineData("one 'two' three", "one two three")]
    [InlineData("one \"two\" three", "one two three")]
    [InlineData("one `two` three", "one two three")]
    [InlineData("one \u00ABtwo\u00BB three", "one two three")]
    [InlineData("one \u2018two\u2019 three", "one two three")]
    [InlineData("one \u201Atwo\u201B three", "one two three")]
    [InlineData("one \u201Ctwo\u201D three", "one two three")]
    [InlineData("one \u201Etwo\u201F three", "one two three")]
    [InlineData("one \u2039two\u203A three", "one two three")]
    [InlineData(" one\t\r\ntwo\u00A0\u2003three ", "one two three")]
    [InlineData("' one ' two '", "one two")]
    [InlineData("it's", "its")]
    [InlineData(" \t'' ", "")]
    public void QuoteOrWhitespaceOnlyDifferenceIsEqualInEachTextField(string formatted, string plain)
    {
        var needed = Payload() with { Needed = formatted };
        Assert.True(needed.SemanticallyEquals(needed with { Needed = plain }));

        var reason = Payload() with { Reason = formatted };
        Assert.True(reason.SemanticallyEquals(reason with { Reason = plain }));
    }

    [Theory]
    [InlineData("one two", "one three")]
    [InlineData("Word", "word")]
    [InlineData("a-b", "ab")]
    [InlineData("height 5\u2032 6\u2033", "height 5 6")]
    [InlineData("caf\u00E9", "cafe\u0301")]
    public void OtherTextDifferencesRemainUnequal(string original, string changed)
    {
        var needed = Payload() with { Needed = original };
        Assert.False(needed.SemanticallyEquals(needed with { Needed = changed }));

        var reason = Payload() with { Reason = original };
        Assert.False(reason.SemanticallyEquals(reason with { Reason = changed }));
    }

    [Fact]
    public void NullTextRemainsDistinctFromEmptyText()
    {
        var needed = Payload() with { Needed = null! };
        Assert.True(needed.SemanticallyEquals(needed with { Needed = null! }));
        Assert.False(needed.SemanticallyEquals(needed with { Needed = "" }));

        var reason = Payload() with { Reason = null! };
        Assert.True(reason.SemanticallyEquals(reason with { Reason = null! }));
        Assert.False(reason.SemanticallyEquals(reason with { Reason = "" }));
    }

    [Fact]
    public void QuoteEquivalentTextStillRequiresMatchingStructuralFields()
    {
        var original = Payload();
        var equivalent = original with { Needed = UnquotedNeeded };
        Assert.True(original.SemanticallyEquals(equivalent));
        Assert.False(original.SemanticallyEquals(equivalent with { Selectors = ["OtherTests"] }));
        Assert.False(original.SemanticallyEquals(equivalent with { Owner = "Acceptance-Gate" }));
        Assert.False(original.SemanticallyEquals(equivalent with { Availability = "existing" }));
        Assert.False(original.SemanticallyEquals(equivalent with { CriterionIndex = 3 }));
        Assert.False(original.SemanticallyEquals(equivalent with { EvidenceKey = "other-key" }));
    }

    [Fact]
    public void RecordingSameIdentityWithDifferentQuotingDoesNotConflict()
    {
        var (goal, original) = CreateObligation();
        goal.RecordGateTestObligation(original);
        goal.RecordGateTestObligation(original with { PlannerEvidence = original.PlannerEvidence! with { Needed = UnquotedNeeded } });

        var saved = Assert.Single(goal.GateTestObligations);
        Assert.Equal(QuotedNeeded, saved.PlannerEvidence!.Needed);
    }

    [Fact]
    public void RecordingSameIdentityWithDifferentSelectorsThrowsConflict()
    {
        var (goal, original) = CreateObligation();
        goal.RecordGateTestObligation(original);
        string[] selectors = ["OtherTests"];
        var changed = original with
        {
            Selectors = selectors,
            PlannerEvidence = original.PlannerEvidence! with { Selectors = selectors }
        };

        var conflict = Assert.Throws<InvalidOperationException>(() => goal.RecordGateTestObligation(changed));
        Assert.Equal("Conflicting stored Planner evidence payload.", conflict.Message);
        Assert.Same(original, Assert.Single(goal.GateTestObligations));
    }

    private static PlannerEvidencePayload Payload() => new(
        2, "landing-repair-budget-after-fix", "post-implementation", "acceptance-gate",
        QuotedNeeded, "Confirm the launch budget", null, null, ["LandingRepairTests"]);

    private static (Goal Goal, GateTestObligation Obligation) CreateObligation()
    {
        var taskId = TaskId.New();
        var goal = new Goal(GoalId.New(), "Verify Planner evidence recording",
            [new TaskSpec(taskId, "Check launch budget", AgentRole.Developer)]);
        var payload = Payload();
        var identity = new PlannerEvidenceIdentity(goal.Id.Value, taskId.Value, goal.AuthoritativeBrief.Version,
            payload.CriterionIndex, payload.EvidenceKey);
        var obligation = new GateTestObligation(identity.StableId, identity.BriefVersion, payload.Selectors!,
            taskId.Value, payload.Needed, DateTimeOffset.UnixEpoch, identity, payload);
        return (goal, obligation);
    }
}
