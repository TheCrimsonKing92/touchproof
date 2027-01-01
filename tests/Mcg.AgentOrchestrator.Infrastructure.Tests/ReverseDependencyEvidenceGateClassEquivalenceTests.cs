using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ReverseDependencyEvidenceGateClassEquivalenceTests
{
    [Fact]
    public void Read_returns_the_committed_pre_change_class_list()
    {
        using var fixture = new GateClassFixture(44, GateClassFixture.Checks);
        Assert.Equal(["Alpha", "Beta", "DeltaX", "Widget"],
            ReverseDependencyEvidenceGateClasses.Read(fixture.Root, ["src/Example.cs"], null));
    }

    [Fact]
    public void Class_matcher_matches_the_pre_change_linear_matcher()
    {
        static bool Matches(string name, string pattern) =>
            pattern.StartsWith('*') && pattern.EndsWith('*')
                ? name.Contains(pattern.Trim('*'), StringComparison.OrdinalIgnoreCase)
                : name.Equals(pattern, StringComparison.Ordinal);

        static void Compare(Func<string, bool> matcher, string[] included, string[] excluded)
        {
            foreach (var name in new[] { "Alpha", "alpha", "Widget", "WidgetSkip", "WidgetOther", "Foo*", "FooBar", "Other" })
            {
                var expected = (included.Length == 0 || included.Any(pattern => Matches(name, pattern))) &&
                    excluded.All(pattern => !Matches(name, pattern));
                Assert.Equal(expected, matcher(name));
            }
        }

        var lane = new AcceptanceTestLane("sample",
            "FullyQualifiedName=Alpha|FullyQualifiedName~widget&FullyQualifiedName!=WidgetSkip&FullyQualifiedName!~other");
        Compare(AcceptanceLaneMembership.CreateClassMatcher(lane), ["Alpha", "*widget*"], ["WidgetSkip", "*other*"]);
        Compare(AcceptanceLaneMembership.CreateClassMatcher(["Foo*", "*id*"], ["Widget"]), ["Foo*", "*id*"], ["Widget"]);
        Compare(AcceptanceLaneMembership.CreateClassMatcher(["*"], ["Foo*"]), ["*"], ["Foo*"]);
    }
}

internal sealed class GateClassFixture : IDisposable
{
    internal static string[][] Checks =>
    [
        ["--filter", "FullyQualifiedName=Alpha"],
        ["--filter", "FullyQualifiedName~widget", "--filter", "FullyQualifiedName!=WidgetSkip", "--filter-not-class", "*other"],
        ["--filter-class", "bETA", "--filter-class", "Delta?", "--filter-not-class", "delta"],
        ["--filter", "FullyQualifiedName=gamma"]
    ];

    internal string Root { get; } = InfrastructureTestSupport.CreateTempDirectory();

    internal GateClassFixture(int noiseCount, params string[][] checks)
    {
        var config = Directory.CreateDirectory(Path.Combine(Root, "config"));
        var manifest = new
        {
            engine = new { balancedLanePool = new { historyWindow = 1, defaultClassSecondsWhenNoHistory = 3 } },
            checks = checks.Select((arguments, index) => new
            {
                name = $"check{index + 1}", type = "dotnet-test", project = "tests/One.Tests/One.Tests.csproj", arguments
            })
        };
        File.WriteAllText(Path.Combine(config.FullName, "acceptance-manifest.json"), JsonSerializer.Serialize(manifest));
        var project = Directory.CreateDirectory(Path.Combine(Root, "tests", "One.Tests"));
        File.WriteAllText(Path.Combine(project.FullName, "One.Tests.csproj"), "<Project />");
        string[] names = ["Alpha", "Beta", "Widget", "WidgetSkip", "WidgetOther", "Gamma", "Delta", "DeltaX"];
        File.WriteAllLines(Path.Combine(project.FullName, "Classes.cs"),
            names.Concat(Enumerable.Range(1, noiseCount).Select(i => $"Noise{i}"))
                .Select(name => $"public class {name} {{ [Fact] public void Works() {{}} }}"));
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
