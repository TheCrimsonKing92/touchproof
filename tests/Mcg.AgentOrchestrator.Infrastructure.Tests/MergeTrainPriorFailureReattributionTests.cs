using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.App.Orchestration.MergeTrainPriorFailureReattribution;

public sealed class MergeTrainPriorFailureReattributionTests
{
    private static readonly GoalId A = new("A");
    private static readonly GoalId B = new("B");
    private static readonly GoalId C = new("C");
    private static readonly HashSet<string> Current = new(StringComparer.Ordinal) { "T" };

    private static Run Red(params GoalId[] members) => new(members.ToHashSet(), Current);

    [Fact]
    public void SoloGateRedForAThenTrainOfAAndBAttributedToB_NamesA()
    {
        Assert.Equal(A, Decide(Current, B, [A, B], [Red(A)]));
        Assert.Equal(A, Decide(Current, B, [A, B], [Red(A), Red(A, C)]));
    }

    [Fact]
    public void EmptyHistory_KeepsB() =>
        Assert.Same(B, Decide(Current, B, [A, B], []));

    [Fact]
    public void TwoCommonMembers_ReturnsNoAttribution() =>
        Assert.Null(Decide(Current, B, [A, B, C], [Red(A, C)]));

    [Fact]
    public void DisjointRunsAcrossCurrentClasses_ReturnNoAttribution()
    {
        var other = new Run(new HashSet<GoalId> { C }, new HashSet<string> { "U" });
        Assert.Null(Decide(new HashSet<string> { "T", "U" }, B, [A, B, C], [Red(A), other]));
    }

    [Fact]
    public void AnyRelevantRunContainingB_KeepsB()
    {
        Assert.Same(B, Decide(Current, B, [A, B], [Red(B)]));
        Assert.Same(B, Decide(Current, B, [A, B, C], [Red(A), Red(C), Red(B)]));
    }

    [Fact]
    public void DifferentClass_KeepsB()
    {
        var unrelated = new Run(new HashSet<GoalId> { A }, new HashSet<string> { "t" });
        Assert.Same(B, Decide(Current, B, [A, B], [unrelated]));
    }

    [Fact]
    public void MissingAttribution_StaysNull() =>
        Assert.Null(Decide(Current, null, [A, B], [Red(A)]));
}
