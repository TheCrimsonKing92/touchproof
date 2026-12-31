using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ReverseDependencyEvidenceGateClassPredicateTests
{
    [Fact]
    public void Read_translates_each_filter_once_per_read()
    {
        var filters = new List<string>();
        Func<string, bool> Count(AcceptanceTestLane lane)
        {
            filters.Add(lane.Filter);
            return AcceptanceLaneMembership.CreateClassMatcher(lane);
        }

        foreach (var size in new[] { 44, 96 })
        {
            using var fixture = new GateClassFixture(size, GateClassFixture.Checks);
            filters.Clear();
            var classes = ReverseDependencyEvidenceGateClasses.Read(fixture.Root, ["src/Example.cs"], null, null, Count);
            Assert.Equal(["Alpha", "Beta", "DeltaX", "Widget"], classes);
            Assert.Equal(new[] { "FullyQualifiedName=Alpha", "FullyQualifiedName~widget",
                "FullyQualifiedName!=WidgetSkip", "FullyQualifiedName=gamma" }, filters);
        }
    }

    [Theory]
    [InlineData("Alpha", "--filter-class", "ALPHA", "--filter-class", "Beta", "--filter-not-class", "beTA")]
    [InlineData("Widget", "--filter-class", "widg*", "--filter-not-class", "*Skip", "--filter-not-class", "*OTHER")]
    [InlineData("DeltaX", "--filter-class", "delta?")]
    [InlineData("WidgetSkip", "--filter", "FullyQualifiedName~widget", "--filter", "FullyQualifiedName~SKIP")]
    [InlineData("", "--filter", "FullyQualifiedName=alpha")]
    [InlineData("", "--filter", "FullyQualifiedName=Absent", "--filter-class")]
    [InlineData("", "--filter", "FullyQualifiedName=Absent", "--filter", "invalid")]
    public void Read_preserves_class_selection(string expected, params string[] arguments)
    {
        using var fixture = new GateClassFixture(0, arguments);
        var classes = ReverseDependencyEvidenceGateClasses.Read(fixture.Root, ["src/Example.cs"], null);
        Assert.Equal(expected.Length == 0 ? Array.Empty<string>() : new[] { expected }, classes);
    }

    [Fact]
    public void Read_rejects_an_incomplete_filter_when_reached()
    {
        using var fixture = new GateClassFixture(0, ["--filter-class"]);
        var error = Assert.Throws<InvalidDataException>(() =>
            ReverseDependencyEvidenceGateClasses.Read(fixture.Root, ["src/Example.cs"], null));
        Assert.Equal("Incomplete gate class filter.", error.Message);
    }
}
