using Mcg.AgentOrchestrator.App.OwnerConsole;

public sealed class OwnerOperatorEscalationRoutingTests
{
    private static readonly DateTimeOffset EscalatedAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string EscalationPhrase = "11111111 escalated: needs a rebase.";
    private static readonly OwnerConductEvent[] History =
    [
        new(EscalatedAt.AddSeconds(-10), "loop-relaunch", "55555555", "LOOP_RELAUNCH_SCHEDULED"),
        new(EscalatedAt, "goal-escalation", "11111111", "reason=needs_a_rebase"),
        new(EscalatedAt.AddSeconds(1), "owner-hold-cleared", "11111111", "")
    ];

    [Theory]
    [InlineData(-1, false, 1)]
    [InlineData(0, false, 2)]
    [InlineData(-1, true, 2)]
    public void UnhandledEscalationAppearsAtTheBoundOrWhenStopped(int secondsFromBound, bool stopped, int expectedCount)
    {
        var bound = OwnerConsoleLoopOptions.Default.OperatorEscalationBound;
        var now = (EscalatedAt + bound).AddSeconds(secondsFromBound);
        var lines = OwnerActivityNarrator.Narrate(History[..^1], _ => "Search", routing: new(now, bound, stopped));

        Assert.Equal(expectedCount, lines.Count);
        Assert.Contains(lines, line => line.Phrase == "Landed: Search (55555555)");
        if (expectedCount == 1)
            Assert.DoesNotContain(lines, IsEscalation);
        else
            Assert.Equal(EscalationPhrase, Assert.Single(lines, IsEscalation).Phrase);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void HandledEscalationStaysHidden(bool pastBound, bool stopped)
    {
        var bound = OwnerConsoleLoopOptions.Default.OperatorEscalationBound;
        var now = EscalatedAt + (pastBound ? bound + bound : TimeSpan.FromSeconds(1));
        var lines = OwnerActivityNarrator.Narrate(History, _ => "Search", routing: new(now, bound, stopped));

        Assert.Equal("Landed: Search (55555555)", Assert.Single(lines).Phrase);
        Assert.DoesNotContain(lines, IsEscalation);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(10, true)]
    public void QuestionsAndLandingStayVisible(int boundMultiplier, bool stopped)
    {
        OwnerConductEvent[] events =
        [
            new(EscalatedAt, "goal-escalation", "22222222", "author-owner-question recipient=owner question=Ship it?"),
            new(EscalatedAt, "goal-escalation", "33333333", "author-owner-question reason=Resolve spec clarification before dispatching planner work"),
            new(EscalatedAt, "loop-relaunch", "44444444", "LOOP_RELAUNCH_SCHEDULED")
        ];
        var bound = OwnerConsoleLoopOptions.Default.OperatorEscalationBound;
        var lines = OwnerActivityNarrator.Narrate(events, _ => "Search",
            routing: new(EscalatedAt + bound * boundMultiplier, bound, stopped));

        Assert.Equal(3, lines.Count);
        Assert.Contains(lines, line => line.Phrase == "22222222 question for you: Ship it?");
        Assert.Contains(lines, line => line.Phrase == "33333333 question for the Author: Resolve spec clarification before dispatching planner work.");
        Assert.Contains(lines, line => line.Phrase == "Landed: Search (44444444)");
    }

    [Fact]
    public async Task BuilderUsesDefaultAndOverriddenEscalationBounds()
    {
        var defaults = OwnerConsoleLoopOptions.Default;
        Assert.Equal(TimeSpan.FromMinutes(30), defaults.OperatorEscalationBound);
        var shorter = defaults with { OperatorEscalationBound = TimeSpan.FromMinutes(5) };
        var clock = new OwnerConsoleTestClock { Now = EscalatedAt + shorter.OperatorEscalationBound };
        var harness = new OwnerConsoleHarness(clock);
        var inputs = new OwnerConsoleViewInputs(clock.Now, EscalatedAt, History[..^1], 1);
        var token = TestContext.Current.CancellationToken;

        var standard = await Builder().BuildAsync(inputs, token);
        var overridden = await Builder(shorter).BuildAsync(inputs, token);

        Assert.Single(standard.Activity);
        Assert.DoesNotContain(standard.Activity, IsEscalation);
        Assert.Equal(2, overridden.Activity.Length);
        Assert.Equal(EscalationPhrase, Assert.Single(overridden.Activity, IsEscalation).Phrase);

        OwnerConsoleViewModelBuilder Builder(OwnerConsoleLoopOptions? options = null) =>
            new(harness.State, harness.Questions, harness.Liveness, new NoEpics(), clock, options: options);
    }

    private static bool IsEscalation(OwnerConsoleActivityItem line) =>
        line.Kind == "goal-escalation" && line.GoalPrefix == "11111111";

    private sealed class NoEpics : IOwnerGoalEpicLookup
    {
        public Task<string> GetTitleAsync(string goalId, CancellationToken cancellationToken) => Task.FromResult("");
    }
}
