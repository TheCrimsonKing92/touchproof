using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// Parallel-safe: the fixture directories are unique and repository samples are read-only.
[LiveTreeStructural]
public sealed class DemandTestClassAncestryResolverTests
{
    private const string Example = "ExampleTests";
    private const string ExampleFile = Example + ".cs";

    [Theory]
    [InlineData("using Xunit; class ExampleTests { [Fact] void Runs() {} }", true)]
    [InlineData("class ExampleTests { [global::Xunit.Theory] void Runs() {} }", true)]
    [InlineData("using X = Xunit; class ExampleTests { [X.Fact] void Runs() {} }", true)]
    [InlineData("using Check = Xunit.FactAttribute; class ExampleTests { [Check] void Runs() {} }", true)]
    [InlineData("global using Xunit; class ExampleTests { [Fact(Skip=\"later\")] void Runs() {} }", true)]
    [InlineData("using Xunit; class ExampleTests { class Nested { [Fact] void Runs() {} } }", false)]
    [InlineData("using Xunit; class Neighbor { [Fact] void Runs() {} } class ExampleTests {}", false)]
    [InlineData("using Xunit; class Parent { [Fact] void Runs() {} } class ExampleTests : Parent {}", false)]
    [InlineData("using Xunit; class FactAttribute : System.Attribute {} class ExampleTests { [Fact] void Runs() {} }", false)]
    [InlineData("class AlmostFactAttribute : System.Attribute {} class ExampleTests { [AlmostFact] void Runs() {} }", false)]
    [InlineData("using Xunit; class ExampleTests { string Text = \"[Fact] void Runs() {}\"; }", false)]
    public void ProbeCasesMatchWholeProject(string source, bool expected) => AssertFixtureParity(source, expected);

    [Theory]
    [InlineData("partial class ExampleTests {}", true,
        "partial class ExampleTests { [Xunit.Fact] void Runs() {} }")]
    [InlineData("class ExampleTests { [Check] void Runs() {} }", true,
        "class CheckAttribute : Xunit.FactAttribute {}")]
    [InlineData("class ExampleTests { [Check] void Runs() {} }", true,
        "class\n#if true\nCheckAttribute\n#endif\n: Xunit.FactAttribute {}")]
    [InlineData("class ExampleTests { [Check] void Runs() {} }", true,
        "class\n#if false\nInactiveName\n#else\nCheckAttribute\n#endif\n: Xunit.FactAttribute {}")]
    [InlineData("class ExampleTests : MidFixture { [Custom.Second] void Runs() {} }", true,
        "class MidFixture : BaseFixture {}", "class BaseFixture { [Custom.Second] void Runs() {} }",
        "namespace Custom { class SecondAttribute : FirstAttribute {} }",
        "namespace Custom { class FirstAttribute : Xunit.FactAttribute {} }")]
    [InlineData("partial class ExampleTests : MidFixture {}", false,
        "class MidFixture : BaseFixture {}", "class BaseFixture { [Xunit.Fact] void Runs() {} }")]
    [InlineData("using Check = Custom.CheckAttribute; class ExampleTests { [Check] void Runs() {} }", true,
        "namespace Custom { class CheckAttribute : Xunit.FactAttribute {} }")]
    [InlineData("class ExampleTests { [Check] void Runs() {} }", true,
        "global\nusing Custom;", "namespace Custom { class CheckAttribute : Xunit.FactAttribute {} }")]
    [InlineData("class ExampleTests { [Check] void Runs() {} }", true,
        "global\n#if true\nusing Check = Xunit.FactAttribute;\n#endif")]
    [InlineData("using Xunit; class ExampleTests { [Fact] void Runs() {} }", false,
        "class FactAttribute : System.Attribute {}")]
    [InlineData("class ExampleTests { [Check] void Runs() {} }", true,
        "// class\nclass /* comment */ @Ch\\u0065ckAttribute : Xunit.FactAttribute {}")]
    [InlineData("partial class ExampleTests {}", true,
        "using Check = Custom.SecondAttribute; partial class ExampleTests { [Check] void Runs() {} }",
        "namespace Custom { class FirstAttribute : Xunit.FactAttribute {} class SecondAttribute : FirstAttribute {} }")]
    [InlineData("partial class ExampleTests {}", true,
        "using Check = Custom.SecondAttribute; partial class ExampleTests { [Check] void Runs() {} }",
        "namespace Custom { class FirstAttribute : global::Xunit.TheoryAttribute {} class SecondAttribute : FirstAttribute {} }")]
    [InlineData("partial class ExampleTests { [First] void Runs() {} }", false,
        "class FirstAttribute : SecondAttribute {} class SecondAttribute : FirstAttribute {}",
        "partial class ExampleTests { [Xunit.Fact] void Runs(")]
    public void CrossFileCasesMatchWholeProject(string source, bool expected, params string[] otherSources) =>
        AssertFixtureParity(source, expected, otherSources);

    [Fact]
    public void RealTreeSampleMatchesWholeProject()
    {
        var root = VerifiedRepositoryRoot.Find();
        var projects = DeveloperDeferredTestSelections.EnumerateTestProjects(Path.Combine(root, "tests")).ToArray();
        Assert.NotEmpty(projects);
        foreach (var project in projects)
        {
            var files = DeveloperDeferredTestSelections.EnumerateSourceFiles(project)
                .OrderBy(path => Path.GetRelativePath(root, path).Replace('\\', '/'), StringComparer.Ordinal).ToArray();
            Assert.NotEmpty(files);
            var texts = files.ToDictionary(path => path, File.ReadAllText, StringComparer.Ordinal);
            CompilationUnitSyntax ReadRoot(string path) => Parse(texts[path]);
            var whole = ResolveWholeProject(files, ReadRoot);
            var resolver = new DemandTestClassAncestryResolver(files, path => texts[path], ReadRoot);
            var byFileName = files.ToLookup(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase);
            foreach (var path in files.Take(20))
            {
                var source = ReadRoot(path);
                AssertChangedParity(path, source, whole, resolver.Resolve(path, source));

                var stem = Path.GetFileNameWithoutExtension(path);
                AssertNamedParity(path, stem, whole, resolver.Resolve(byFileName[stem], stem));
            }
        }
    }

    [Fact]
    public void OneInfrastructureTestFileParsesAtMostSixtyFiles()
    {
        var project = Path.Combine(VerifiedRepositoryRoot.Find(), "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests");
        const string testClass = nameof(DeferredTestClassTestMethodProbeTests);
        var source = Path.Combine(project, testClass + ".cs");
        var files = DeveloperDeferredTestSelections.EnumerateSourceFiles(project).ToArray();
        Assert.True(files.Length > 60);
        Assert.Contains(source, files);
        var resolver = new DemandTestClassAncestryResolver(files, File.ReadAllText, path => Parse(File.ReadAllText(path)));

        Assert.Contains(testClass, resolver.Resolve(source, Parse(File.ReadAllText(source))));
        Assert.InRange(resolver.ParsedFileCount, 1, 60);
    }

    private static void AssertFixtureParity(string text, bool expected, string[]? otherSources = null)
    {
        var directory = Directory.CreateTempSubdirectory("demand-test-ancestry-");
        try
        {
            var source = Path.Combine(directory.FullName, ExampleFile);
            var mentions = Path.Combine(directory.FullName, "Mentions.cs");
            File.WriteAllText(source, text);
            File.WriteAllText(mentions, "class Mentions { CheckAttribute field; }");
            if (otherSources is not null)
                for (var index = 0; index < otherSources.Length; index++)
                    File.WriteAllText(Path.Combine(directory.FullName, $"Support{index}.cs"), otherSources[index]);
            var files = Directory.GetFiles(directory.FullName, "*.cs");
            CompilationUnitSyntax ReadRoot(string path) => Parse(File.ReadAllText(path));
            var whole = ResolveWholeProject(files, ReadRoot);
            Assert.Equal(expected, whole.Any(name => SimpleName(name) == Example));

            var parsedPaths = new HashSet<string>(StringComparer.Ordinal);
            var resolver = new DemandTestClassAncestryResolver(files, File.ReadAllText, path =>
            {
                parsedPaths.Add(path);
                return ReadRoot(path);
            });
            var root = ReadRoot(source);
            AssertChangedParity(source, root, whole, resolver.Resolve(source, root));
            AssertNamedParity(source, Example, whole, resolver.Resolve([source], Example));
            Assert.DoesNotContain(mentions, parsedPaths);

            var probe = new DeferredTestClassTestMethodProbe();
            var expectedNames = DeclaredClasses(root).Where(whole.Contains).Select(SimpleName)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            Assert.Equal(expectedNames, probe.TestClassesDeclaredIn(directory.FullName, source, files, File.ReadAllText)
                .Order(StringComparer.Ordinal));
            Assert.Equal(expected, probe.DeclaresTestMethod(directory.FullName, Example));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static HashSet<string> ResolveWholeProject(IEnumerable<string> files, Func<string, CompilationUnitSyntax> readRoot) =>
        AcceptanceTestClassSourceScannerFactAncestry.Resolve(files.Select(readRoot)
            .Where(root => !root.ContainsDiagnostics).Select(AcceptanceTestClassSourceScannerFactAncestry.Extract));

    private static void AssertChangedParity(string path, CompilationUnitSyntax source,
        HashSet<string> whole, HashSet<string> demand)
    {
        var declarations = DeclaredClasses(source).ToArray();
        var expected = declarations.Where(whole.Contains).Order(StringComparer.Ordinal).ToArray();
        var actual = declarations.Where(demand.Contains).Order(StringComparer.Ordinal).ToArray();
        Assert.True(expected.SequenceEqual(actual, StringComparer.Ordinal),
            $"{path}: expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}]");
    }

    private static void AssertNamedParity(string path, string name, HashSet<string> whole, HashSet<string> demand) =>
        Assert.True(whole.Any(item => SimpleName(item) == name) == demand.Any(item => SimpleName(item) == name),
            $"{path}: demand and whole-project test presence differ for {name}");

    private static IEnumerable<string> DeclaredClasses(CompilationUnitSyntax root) => root.ContainsDiagnostics ? [] :
        root.DescendantNodes().OfType<ClassDeclarationSyntax>().Select(AcceptanceTestClassSourceScanner.NameOf);

    private static string SimpleName(string name) => name[(name.LastIndexOfAny(['.', '+']) + 1)..];

    private static CompilationUnitSyntax Parse(string text) => CSharpSyntaxTree.ParseText(text).GetCompilationUnitRoot();
}
