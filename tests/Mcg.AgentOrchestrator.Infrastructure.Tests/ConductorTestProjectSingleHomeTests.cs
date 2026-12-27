using System.Xml.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// Reads the checkout and uses in-memory project and source fixtures.
[LiveTreeStructural]
public sealed class ConductorTestProjectSingleHomeTests
{
    [Fact]
    public void ConductorLinksDoNotShareTestsWithInfrastructure()
    {
        var root = Path.Combine(InfrastructureTestSupport.FindRepositoryRoot(),
            "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests");
        var conductor = Path.Combine(root, "Conductor");
        var project = XDocument.Load(Path.Combine(conductor, "Mcg.AgentOrchestrator.Infrastructure.Conductor.Tests.csproj"));
        var infrastructure = XDocument.Load(Path.Combine(root, "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"));

        Assert.NotEmpty(CompileItems(project, "Include", conductor));
        Assert.Empty(SharedTests(project, conductor, infrastructure, File.ReadAllText));
    }

    [Theory]
    [InlineData("Xunit.Fact(DisplayName = \"x\")")]
    [InlineData("FactAttribute")]
    [InlineData("Theory")]
    [InlineData("Xunit.TheoryAttribute")]
    [InlineData("global::Xunit.Fact")]
    public void LinkedTestIsRejected(string attribute)
    {
        Assert.Equal("Linked.cs", Assert.Single(CheckFixture($"class C {{ [{attribute}] public void Run() {{ }} }}")));
    }

    [Fact]
    public void AttributeInsideStringIsIgnored()
    {
        Assert.Empty(CheckFixture("""class C { string Source() => "[Xunit.Fact]"; }"""));
    }

    private static IEnumerable<string> CheckFixture(string source)
    {
        var project = XDocument.Parse("""
            <Project><ItemGroup><Compile Include="..\Linked.cs" Link="Linked.cs" /></ItemGroup></Project>
            """);
        return SharedTests(project, Path.GetFullPath("Conductor"), XDocument.Parse("<Project />"), _ => source);
    }

    private static IEnumerable<string> SharedTests(
        XDocument project, string conductor, XDocument infrastructure, Func<string, string> read)
    {
        var root = Path.GetDirectoryName(conductor)!;
        var removed = CompileItems(project, "Remove", conductor).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var included = CompileItems(infrastructure, "Include", root).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var exclusions = CompileItems(infrastructure, "Remove", root).ToArray();
        foreach (var path in CompileItems(project, "Include", conductor))
        {
            if (removed.Contains(path))
                continue;

            var relative = Path.GetRelativePath(root, path);
            if (!included.Contains(path) &&
                (Path.IsPathRooted(relative) || relative.StartsWith("../", StringComparison.Ordinal) ||
                 relative.StartsWith(@"..\", StringComparison.Ordinal) ||
                 exclusions.Any(pattern => MatchesRemoval(path, pattern))))
                continue;

            var syntax = CSharpSyntaxTree.ParseText(read(path), path: path);
            if (syntax.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .SelectMany(method => method.AttributeLists)
                .SelectMany(list => list.Attributes)
                .Any(IsTestAttribute))
                yield return relative;
        }
    }

    private static bool IsTestAttribute(AttributeSyntax attribute)
    {
        var name = attribute.Name.ToString();
        if (name.StartsWith("global::", StringComparison.Ordinal))
            name = name["global::".Length..];
        if (name.StartsWith("Xunit.", StringComparison.Ordinal))
            name = name["Xunit.".Length..];
        return name is "Fact" or "Theory" or "FactAttribute" or "TheoryAttribute";
    }

    private static bool MatchesRemoval(string path, string pattern)
    {
        var suffix = "**" + Path.DirectorySeparatorChar + "*.cs";
        return pattern.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? path.StartsWith(pattern[..^suffix.Length], StringComparison.OrdinalIgnoreCase)
            : path.Equals(pattern, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> CompileItems(XDocument project, string attribute, string directory)
    {
        foreach (var item in project.Descendants("Compile").Where(item => !item.Ancestors("Target").Any()))
        {
            var value = (string?)item.Attribute(attribute);
            if (value is null)
                continue;

            foreach (var entry in value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var path = entry.Replace("$(MSBuildThisFileDirectory)", directory + Path.DirectorySeparatorChar)
                    .Replace("$(MSBuildProjectDirectory)", directory)
                    .Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                var glob = attribute == "Remove" && path.EndsWith("**" + Path.DirectorySeparatorChar + "*.cs", StringComparison.Ordinal);
                if (path.Contains("$(", StringComparison.Ordinal) || path.Contains('?') || (path.Contains('*') && !glob))
                    throw new InvalidDataException($"Unsupported Compile {attribute} in {directory}: {entry}");

                yield return Path.GetFullPath(path, directory);
            }
        }
    }
}
