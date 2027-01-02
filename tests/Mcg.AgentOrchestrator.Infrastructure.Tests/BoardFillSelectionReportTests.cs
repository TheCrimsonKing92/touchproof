using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each harness owns its backlog, round store and event log.
public sealed class BoardFillSelectionReportTests
{
    private static readonly BacklogItem Pin = BoardFillReadyItems.Item() with { PinnedAt = BoardFillReadyItems.Now };
    private static readonly BacklogItem Other = BoardFillReadyItems.Item('b');

    [Fact]
    public void UnfileablePinIsNotReportedAsAlreadyDrafted()
    {
        using var h = new BoardFillTestHarness { Items = [Pin, Other] };
        h.Policy = h.Policy with { BoardFillMaxDraftsPerDay = 10 };
        for (var i = 0; i < BoardFillUnfileableDraftRounds.Limit; i++)
        {
            var round = h.Store.Begin(Pin, h.Clock.UtcNow);
            h.Store.Finish(round, h.Draft(), h.Clock.UtcNow);
            h.Store.Assess(round.Id, new(BoardFillAssessmentTestFixture.Verified, [],
                BoardFillAssessmentTestFixture.NoDepends, false, ["structural:cost-goal-outcome-metric"]));
            if (i == 0)
            {
                var history = new BoardFillItemRoundHistory().Build(h.Store.ReadAll().ToArray());
                var reasons = BoardFillSelectionReport.PinnedExclusions(h.Items,
                    new HashSet<string> { Pin.Id }, new Dictionary<string, int>(), history, h.MainHead);
                Assert.DoesNotContain(Pin.Id, reasons.Keys);
            }
        }
        AssertBypass(h, "stopped");
    }

    [Theory]
    [InlineData("draft", "already-drafted")]
    [InlineData("stale", "stale")]
    [InlineData("failed", "failed-rounds")]
    public void RoundHistory(string outcome, string reason)
    {
        using var h = new BoardFillTestHarness { Items = [Pin, Other] };
        Finish(h, Pin, outcome);
        if (outcome == "failed") Finish(h, Pin, outcome);
        AssertBypass(h, reason);
    }

    [Fact]
    public void StoppedAfterMainMoved()
    {
        using var h = new BoardFillTestHarness { Items = [Pin, Other] };
        for (var index = 0; index < BoardFillConsecutiveNonDraftRounds.Limit; index++)
            Finish(h, Pin, "stale");
        h.MoveMain();
        h.Clock.UtcNow = h.Clock.UtcNow.AddHours(2);
        AssertBypass(h, "stopped");
    }

    [Fact]
    public void OwnerGated()
    {
        using var h = new BoardFillTestHarness { Items = [Pin with { Tags = "owner-gated" }, Other] };
        AssertBypass(h, "ineligible:owner-gated");
    }

    [Fact]
    public void MissingDependency()
    {
        var blocked = Pin with { Dependencies = [new(Pin.Id, "missing", BacklogDependencyTargetKind.Goal, Pin.CreatedAt)] };
        using var h = new BoardFillTestHarness { Items = [blocked, Other] };
        AssertBypass(h, "ineligible:%20%5BBlocked:%20missing%20prerequisite%20missing%5D");
    }

    [Fact]
    public void EpicMissing()
    {
        using var h = new BoardFillTestHarness { Items = [Pin, Other], EpicMembership = _ => new HashSet<string> { Other.Id } };
        AssertBypass(h, "epic-missing");
    }

    [Fact]
    public void NearDuplicate()
    {
        var candidate = Pin with { Title = "Fix board fill regression", Body = "See src/BoardFill.cs" };
        var source = candidate with { Id = BoardFillReadyItems.Item('c').Id, PinnedAt = null };
        using var h = new BoardFillTestHarness { Items = [candidate, Other, source] };
        Finish(h, source, "draft");
        AssertBypass(h, $"near-duplicate:item:{source.Id}");
    }

    [Fact]
    public void PinWins()
    {
        using var h = new BoardFillTestHarness { Items = [Other, Pin] };
        h.Host.ServiceTick(h.Kernel);
        Assert.Equal($"BOARD_FILL_SELECTION chosen={Pin.Id} decided-by=pin bypassed=none", Selection(h));
    }

    [Fact]
    public void CoveragePicksLastOfThree()
    {
        var second = Other with { PinnedAt = BoardFillReadyItems.Now.AddMinutes(1) };
        var last = BoardFillReadyItems.Item('c');
        using var h = new BoardFillTestHarness { Items = [last, Pin, second] };
        var host = new ConductorBoardFillHost(h.Store, (_, _) => h.Draft(), () => h.Items,
            (_, _) => BoardFillAssessmentTestFixture.Ready, () => h.Policy,
            new(h.EventsPath, utcNow: () => h.Clock.UtcNow), h.EpicMembership, () => h.Clock.UtcNow,
            programCoverage: () => new(new HashSet<string> { "program" },
                new Dictionary<string, string> { [last.Id] = "program" }, new Dictionary<string, string>()));
        try
        {
            host.ServiceTick(h.Kernel);
            Assert.Equal($"BOARD_FILL_SELECTION chosen={last.Id} decided-by=program-coverage " +
                $"bypassed={Pin.Id}=program-coverage,{second.Id}=program-coverage", Selection(h));
        }
        finally
        {
            host.Stop();
        }
    }

    private static void Finish(BoardFillTestHarness h, BacklogItem item, string outcome)
    {
        var round = h.Store.Begin(item, h.Clock.UtcNow);
        h.Store.Finish(round, h.Draft() with { Kind = outcome }, h.Clock.UtcNow);
        h.Store.MarkReported(round.Id);
    }

    private static void AssertBypass(BoardFillTestHarness h, string reason)
    {
        h.Host.ServiceTick(h.Kernel);
        Assert.Equal($"BOARD_FILL_SELECTION chosen={Other.Id} decided-by=sole-candidate bypassed={Pin.Id}={reason}",
            Selection(h));
    }

    private static string Selection(BoardFillTestHarness h)
    {
        foreach (var line in File.ReadLines(h.EventsPath))
        {
            using var entry = BoardFillTestHarness.Event(line);
            if (entry.RootElement.GetProperty("eventKind").GetString() == "BOARD_FILL_SELECTION")
                return entry.RootElement.GetProperty("detail").GetString()!;
        }
        throw new InvalidOperationException("Missing BOARD_FILL_SELECTION event.");
    }
}
