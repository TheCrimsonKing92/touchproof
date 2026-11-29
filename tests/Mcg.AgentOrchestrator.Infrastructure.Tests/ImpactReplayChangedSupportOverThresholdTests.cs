using static ImpactReplayChangedSupportReferenceScanTests;

public sealed class ImpactReplayChangedSupportOverThresholdTests
{
    [Fact]
    public void CompleteClosureOverThreshold_SelectsClosureClassesWithoutFullRun()
    {
        using var fixture = new SourceFixture();
        fixture.Add("Support.cs", "public abstract class SharedBase { }");
        AddDerivedClasses(fixture);

        var result = fixture.Select(["Support.cs"], threshold: 1);

        Assert.Null(result.AbandonReason);
        var summary = Assert.Single(result.SupportSelections);
        Assert.Equal(3, summary.ClosureCount);
        Assert.True(summary.Complete);
        Assert.False(summary.FullRunTriggered);
        Assert.Equal("support closure class count 3 exceeds threshold 1", Assert.Single(summary.Reasons));
        string[] expected = ["SampleTests.AlphaTests", "SampleTests.BetaTests", "SampleTests.BothTests"];
        Assert.Equal(expected, result.Classes);
        var project = Assert.Single(result.ProjectClasses);
        Assert.Equal("Infrastructure.Tests.csproj", project.Key);
        Assert.Equal(expected, project.Value);
    }

    [Theory]
    [InlineData("truncated", 1, 3, "support closure truncated at 3 declarations", 2)]
    [InlineData("unresolved", 1, 20, "changed support source could not be mapped", null)]
    [InlineData("assembly hook", 1, 20, "support reaches an assembly-wide hook", 3)]
    [InlineData("invalid threshold", 0, 20, "invalid support closure threshold", null)]
    public void IncompleteOrInvalidClosure_KeepsFullRun(
        string scenario, int threshold, int maximumVisited, string reason, int? overThresholdCount)
    {
        using var fixture = new SourceFixture();
        const string support = "public abstract class SharedBase { }";
        fixture.Add("Support.cs", scenario == "assembly hook"
            ? "[assembly: System.CLSCompliant(true)] " + support : support);
        AddDerivedClasses(fixture);
        var changed = "Support.cs";
        if (scenario == "unresolved")
        {
            changed = "Unmapped.cs";
            File.WriteAllText(Path.Combine(fixture.Root, changed), "public class Unmapped { }");
        }

        var result = fixture.Select([changed], threshold: threshold, maximumVisited: maximumVisited);

        var summary = Assert.Single(result.SupportSelections);
        Assert.Equal(changed, summary.Path);
        Assert.True(summary.FullRunTriggered);
        if (overThresholdCount is int count)
        {
            Assert.Equal(count, summary.ClosureCount);
            Assert.Equal(new[] { reason, $"support closure class count {count} exceeds threshold {threshold}" }, summary.Reasons);
        }
        else
        {
            Assert.Equal(reason, Assert.Single(summary.Reasons));
        }
    }

    private static void AddDerivedClasses(SourceFixture fixture)
    {
        fixture.Add("AlphaTests.cs", "namespace SampleTests; public class AlphaTests : SharedBase { }");
        fixture.Add("BetaTests.cs", "namespace SampleTests; public class BetaTests : SharedBase { }");
        fixture.Add("BothTests.cs", "namespace SampleTests; public class BothTests : SharedBase { }");
    }
}
