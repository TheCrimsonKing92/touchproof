using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: pure classifier decision table.
public sealed class ConductEventOperatorClassifierTestsInvariantBreach
{
    [Theory]
    [InlineData("invariant-breach", "INVARIANT_BREACH kind=x", "decision")]
    [InlineData("invariant-breach", "INVARIANT_CLEARED kind=x", "outcome")]
    [InlineData("invariant-breach", " INVARIANT_BREACH kind=x", null)]
    [InlineData("invariant-breach", " INVARIANT_CLEARED kind=x", null)]
    [InlineData("invariant-breach", "INVARIANT_BREACH_EXTRA kind=x", null)]
    [InlineData("invariant-breach", "INVARIANT_CLEARED_EXTRA kind=x", null)]
    [InlineData("other", "INVARIANT_BREACH kind=x", null)]
    [InlineData("other", "INVARIANT_CLEARED kind=x", null)]
    [InlineData("invariant-breach", "INVARIANT_BREACH kind=finished-unreconciled record=a since=2026-12-13T03:14:00Z evidence=attempt finished", null)]
    [InlineData("invariant-breach", "INVARIANT_CLEARED kind=finished-unreconciled record=a", null)]
    [InlineData("invariant-breach", "INVARIANT_BREACH kind=gate-idle-while-ready record=a", "decision")]
    [InlineData("invariant-breach", "INVARIANT_CLEARED kind=gate-idle-while-ready record=a", "outcome")]
    [InlineData("invariant-breach", "INVARIANT_BREACH kind=repeated-refusal record=a", "decision")]
    [InlineData("invariant-breach", "INVARIANT_CLEARED kind=repeated-refusal record=a", "outcome")]
    [InlineData("invariant-breach", "INVARIANT_BREACH kind=relaunch-without-activation record=a", "decision")]
    [InlineData("invariant-breach", "INVARIANT_CLEARED kind=relaunch-without-activation record=a", "outcome")]
    [InlineData("invariant-breach", "INVARIANT_BREACH kind=generation-behind-main record=a", "decision")]
    [InlineData("invariant-breach", "INVARIANT_CLEARED kind=generation-behind-main record=a", "outcome")]
    [InlineData("invariant-breach", "INVARIANT_BREACH", "decision")]
    [InlineData("invariant-breach", "INVARIANT_CLEARED record=a", "outcome")]
    [InlineData("invariant-breach", "INVARIANT_BREACH kind=finished-unreconciled-extra record=a", "decision")]
    [InlineData("invariant-breach", "INVARIANT_CLEARED kind=finished-unreconciled-extra record=a", "outcome")]
    [InlineData("invariant-breach", "INVARIANT_BREACH kind=repeated-refusal record=finished-unreconciled", "decision")]
    [InlineData("invariant-breach", "INVARIANT_CLEARED kind=repeated-refusal record=finished-unreconciled", "outcome")]
    [InlineData("invariant-breach", "INVARIANT_BREACH kind=repeated-refusal record=a evidence=observed kind=finished-unreconciled elsewhere", "decision")]
    [InlineData("invariant-breach", "INVARIANT_CLEARED kind=repeated-refusal record=a evidence=observed kind=finished-unreconciled elsewhere", "outcome")]
    [InlineData("invariant-breach", "INVARIANT_BREACH kind=repeated-refusal record=a reason=finished-unreconciled", "decision")]
    [InlineData("invariant-breach", "INVARIANT_CLEARED kind=repeated-refusal record=a reason=finished-unreconciled", "outcome")]
    [InlineData("invariant-breach", "INVARIANT_BREACH record=a kind=finished-unreconciled", "decision")]
    [InlineData("invariant-breach", "INVARIANT_CLEARED record=a kind=finished-unreconciled", "outcome")]
    [InlineData("invariant-breach", "INVARIANT_BREACH kind=Finished-Unreconciled record=a", "decision")]
    [InlineData("invariant-breach", "INVARIANT_CLEARED kind=Finished-Unreconciled record=a", "outcome")]
    [InlineData("invariant-breach", "INVARIANT_BREACH kind= record=a", "decision")]
    [InlineData("invariant-breach", "INVARIANT_CLEARED kind= record=a", "outcome")]
    public void Classify_ExactTransitionToken_ReturnsExpectedClass(string kind, string detail, string? expected) =>
        Assert.Equal(expected, ConductEventOperatorClassifier.Classify(kind, detail));
}
