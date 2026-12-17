using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: pure classifier decision table.
public sealed class ConductEventOperatorClassifierTestsBoardFillDraft
{
    [Theory]
    [InlineData("board-fill-draft", @"BOARD_FILL_DRAFT backlog=0dc0ef04 outcome=stale checks=4/4 draft=C:\d\a.md verified=1/1 fileable=false depends=none reasons=main moved", null)]
    [InlineData("board-fill-draft", @"BOARD_FILL_DRAFT backlog=0dc0ef04 outcome=draft checks=4/4 draft=C:\d\a.md verified=0/1 fileable=false depends=none reasons=premise contradicted", null)]
    [InlineData("board-fill-draft", "BOARD_FILL_DRAFT fileable=false reasons=earlier round had fileable=true", null)]
    [InlineData("board-fill-draft", "BOARD_FILL_DRAFT fileable=true reasons=none", "decision")]
    [InlineData("board-fill-draft", "BOARD_FILL_DRAFT reasons=earlier round had fileable=false", "decision")]
    [InlineData("board-fill-draft", "BOARD_FILL_DRAFT fileable=true fileable=false reasons=none", "decision")]
    [InlineData("board-fill-draft", "BOARD_FILL_DRAFT fileable=false fileable=false reasons=none", "decision")]
    [InlineData("board-fill-draft", "BOARD_FILL_DRAFT fileable=maybe reasons=none", "decision")]
    [InlineData("board-fill-draft", "BOARD_FILL_DRAFT fileable=False reasons=none", "decision")]
    [InlineData("board-fill-draft", "BOARD_FILL_DRAFT fileable= reasons=none", "decision")]
    [InlineData("board-fill-draft", "BOARD_BELOW_TARGET count=3 target=9", "decision")]
    [InlineData("board-fill-draft", "BOARD_TARGET_RECOVERED count=9 target=9", "outcome")]
    [InlineData("board-fill-filed", "BOARD_FILL_FILED outcome=refused", "decision")]
    [InlineData("other", "BOARD_FILL_DRAFT fileable=true reasons=none", null)]
    [InlineData("other", "BOARD_FILL_DRAFT fileable=false reasons=none", null)]
    [InlineData("board-fill-draft", " BOARD_FILL_DRAFT fileable=true reasons=none", null)]
    public void Typed_fileable_field_gates_decision(string kind, string detail, string? expected) =>
        Assert.Equal(expected, ConductEventOperatorClassifier.Classify(kind, detail));
}
