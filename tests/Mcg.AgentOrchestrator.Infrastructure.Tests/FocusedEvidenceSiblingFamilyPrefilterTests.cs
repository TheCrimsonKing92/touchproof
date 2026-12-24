using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// Parallel-safe: temporary roots are private; the real-repository test only reads its shared snapshot.
public sealed class FocusedEvidenceSiblingFamilyPrefilterTests
{
    [Xunit.Fact]
    public void TransitiveFamily_MatchesExhaustiveWithoutParsingUnrelatedFiles()
    {
        using var fixture = new Fixture();
        fixture.Write("Leaf.cs", "public class LeafTests : MidTestBase { [Xunit.Fact] public void Runs() { } }");
        fixture.Write("Mid.cs", "public abstract class MidTestBase : FamilyTestBase { }");
        fixture.Write("DupA.cs", "public class DuplicateFamilyTests : FamilyTestBase { [Xunit.Fact] public void Runs() { } }");
        fixture.Write("DupB.cs", "public class DuplicateFamilyTests : FamilyTestBase { [Xunit.Fact] public void AlsoRuns() { } }");
        var brokenPath = fixture.Write("Broken.cs", """
            public class BrokenFamilyTests : FamilyTestBase { [Xunit.Fact] public void Runs( { } }
            """);
        var unrelatedPaths = Enumerable.Range(0, 40)
            .Select(index => fixture.Write($"Unrelated{index:00}.cs", $"public class Unrelated{index:00} {{ }}"))
            .ToArray();
        var reads = new Dictionary<string, int>(StringComparer.Ordinal);
        var parses = new Dictionary<string, int>(StringComparer.Ordinal);
        var referenceParses = new Dictionary<string, int>(StringComparer.Ordinal);

        var actual = fixture.Resolve(reads, parses);
        var reference = fixture.Resolve(new(StringComparer.Ordinal), referenceParses, parseEveryFamilyFile: true);

        Assert.Equal(new[] { "DuplicateFamilyTests", "LeafTests" }, actual);
        Assert.Equal(reference, actual);
        Assert.All(reads.Values, count => Assert.Equal(1, count));
        Assert.All(parses.Values, count => Assert.Equal(1, count));
        Assert.Equal(1, parses[brokenPath]);
        Assert.All(unrelatedPaths, path =>
        {
            Assert.False(parses.ContainsKey(path), $"Unrelated file parsed: {path}");
            Assert.Equal(1, referenceParses[path]);
        });
    }

    [Xunit.Fact]
    public void FirstPassAndDeclaringRoots_PropagateNamesUntilStable()
    {
        using var fixture = new Fixture();
        fixture.Write("Base.cs", """
            namespace Fixture;
            public abstract class FamilyTestBase { }
            public abstract class LateBase : MidTestBase { }
            public class RequestedTests : FamilyTestBase { [Xunit.Fact] public void Runs() { } }
            """);
        fixture.Write("Leaf.cs", "public class LeafTests : LateBase { [Xunit.Fact] public void Runs() { } }");
        var midPath = fixture.Write("Mid.cs", """
            // RequestedTests makes this a first-pass root.
            public abstract class MidTestBase : FamilyTestBase { }
            """);
        var parses = new Dictionary<string, int>(StringComparer.Ordinal);

        var actual = fixture.Resolve(new(StringComparer.Ordinal), parses);
        var reference = fixture.Resolve(new(StringComparer.Ordinal), new(StringComparer.Ordinal), true);

        Assert.Equal(new[] { "LeafTests" }, actual);
        Assert.Equal(reference, actual);
        Assert.Equal(1, parses[midPath]);
    }

    [Xunit.Fact]
    public void DuplicateIntermediateName_PreservesExhaustiveAmbiguity()
    {
        using var fixture = new Fixture();
        fixture.Write("MidA.cs", "public abstract class MidTestBase : FamilyTestBase { }");
        fixture.Write("MidB.cs", "public abstract class MidTestBase { }");
        fixture.Write("Leaf.cs", "public class LeafTests : MidTestBase { [Xunit.Fact] public void Runs() { } }");
        fixture.Write("Direct.cs", "public class DirectTests : FamilyTestBase { [Xunit.Fact] public void Runs() { } }");

        var actual = fixture.Resolve(new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        var reference = fixture.Resolve(new(StringComparer.Ordinal), new(StringComparer.Ordinal), true);

        Assert.Equal(new[] { "DirectTests" }, actual);
        Assert.Equal(reference, actual);
    }

    private const string ProjectPath = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";

    // Selected tests per request must not grow. The trio gives up its cross-file family
    // so that moving the base cannot give the other subclasses a cross-file family.
    [Xunit.Fact]
    public void GoalWorktreeTestBaseFamily_ResolvesOwnFileSiblingsWithoutGrowingSelection()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var snapshot = RepositorySourceSnapshotCache.Get(root);
        var directory = Path.GetDirectoryName(Path.Combine(root, ProjectPath))!;
        var declarations = snapshot.EnumerateFiles(directory)
            .Where(path => !SourceGuardFileFilter.BuildOutput.Excludes(Path.GetRelativePath(directory, path)))
            .Where(path => !HasNestedProject(Path.GetDirectoryName(path)!, directory))
            .SelectMany(path => snapshot.GetSyntaxTree(path).GetRoot().DescendantNodes()
                .OfType<TypeDeclarationSyntax>()
                .Where(type => !type.Ancestors().OfType<TypeDeclarationSyntax>().Any())
                .Select(type => new
                {
                    Path = path,
                    Name = type.Identifier.ValueText,
                    Bases = type.BaseList?.Types.Select(b => b.Type.ToString().Split('<')[0].Split('.').Last()).ToArray() ?? [],
                    Tests = DeclaredTestCount(type),
                    PublicConcrete = type.Modifiers.Any(SyntaxKind.PublicKeyword) &&
                        !type.Modifiers.Any(SyntaxKind.AbstractKeyword) && !type.Modifiers.Any(SyntaxKind.StaticKeyword) &&
                        (type is ClassDeclarationSyntax || type is RecordDeclarationSyntax record &&
                            !record.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword))
                }))
            .ToArray();

        var family = new HashSet<string>(StringComparer.Ordinal) { nameof(GoalWorktreeTestBase) };
        var direct = declarations.Where(d => d.Bases.Contains(nameof(GoalWorktreeTestBase)))
            .Select(d => d.Name).Distinct().Count();
        int previousCount;
        do
        {
            previousCount = family.Count;
            family.UnionWith(declarations.Where(d => d.Bases.Any(family.Contains)).Select(d => d.Name));
        } while (family.Count != previousCount);
        family.Remove(nameof(GoalWorktreeTestBase));
        var reflected = typeof(GoalWorktreeTestBase).Assembly.GetTypes()
            .Where(type => !type.IsNested && type.IsSubclassOf(typeof(GoalWorktreeTestBase)))
            .Select(type => type.Name).ToHashSet(StringComparer.Ordinal);
        Assert.True(family.SetEquals(reflected),
            $"{direct} direct, {family.Count - direct} indirect. Source only: {string.Join(", ", family.Except(reflected))}. " +
            $"Assembly only: {string.Join(", ", reflected.Except(family))}.");
        Assert.Contains(nameof(AcceptanceCohortWorkflowTestsMergeTrain), family);
        Assert.Contains(nameof(GoalWorktreeIsolatedDotnetTests), family);
        Assert.Contains(nameof(GoalWorktreeReducedFixtureTests), family);
        Assert.Contains(nameof(GoalWorktreeTestsAcceptanceRetry), family);
        Assert.Contains(nameof(GoalWorktreeAcceptanceContentionTests), family);

        var files = declarations.ToLookup(d => d.Name, d => d.Path);
        var qualifying = declarations.Where(d => d.PublicConcrete && d.Tests > 0).ToLookup(d => d.Path, d => d.Name);
        var counts = declarations.GroupBy(d => d.Name).ToDictionary(group => group.Key, group => group.Sum(d => d.Tests));
        foreach (var requested in family)
        {
            var allowed = files[requested].SelectMany(path => qualifying[path]).ToHashSet(StringComparer.Ordinal);
            allowed.Remove(requested);
            var siblings = FocusedEvidenceSiblingClassResolver.ResolveSiblingTestClassNames(
                root, ProjectPath, requested, snapshot.GetText, (path, _) => snapshot.GetSyntaxTree(path));
            if (allowed.Count == 0)
                Assert.Empty(siblings);
            Assert.All(siblings, sibling => Assert.True(allowed.Contains(sibling), $"{requested} selected {sibling}"));

            var selected = siblings.Append(requested).Distinct().Sum(name => counts[name]);
            var ownFile = allowed.Append(requested).Sum(name => counts[name]);
            Assert.True(selected <= ownFile, $"{requested} selected {selected} methods from a file containing {ownFile}.");
            if (siblings.Count == 0)
                Assert.Equal(counts[requested], selected);
        }
    }

    private static bool HasNestedProject(string directory, string projectDirectory) =>
        !string.Equals(directory, projectDirectory, StringComparison.OrdinalIgnoreCase) &&
        (Directory.EnumerateFiles(directory, "*.csproj").Any() ||
            HasNestedProject(Path.GetDirectoryName(directory)!, projectDirectory));

    // Mirror the resolver's attribute suffixes. Count a theory once regardless of its data rows.
    private static int DeclaredTestCount(TypeDeclarationSyntax type) =>
        type.Members.OfType<MethodDeclarationSyntax>().Count(method =>
            method.AttributeLists.SelectMany(list => list.Attributes).Any(attribute =>
            {
                var name = attribute.Name.ToString();
                if (name.EndsWith("Attribute", StringComparison.Ordinal))
                    name = name[..^"Attribute".Length];
                return name.EndsWith("Fact", StringComparison.Ordinal) || name.EndsWith("Theory", StringComparison.Ordinal);
            }));

    [Xunit.Theory]
    [Xunit.InlineData("GoalWorktreeReducedFixtureTests")]
    [Xunit.InlineData("GoalWorktreeTestsAcceptanceRetry")]
    [Xunit.InlineData("GoalWorktreeAcceptanceContentionTests")]
    [Xunit.InlineData("GoalAcceptanceVerifierTests")]
    [Xunit.InlineData("ConductorDriverTests")]
    [Xunit.InlineData("GoalWorktreeIsolatedDotnetTests")]
    public void RealRepository_PrefilterPreservesOrderedSelections(string requestedClass)
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var snapshot = RepositorySourceSnapshotCache.Get(root);
        var reads = 0;
        var parses = 0;
        IReadOnlyList<string> Resolve(bool parseEveryFamilyFile) =>
            FocusedEvidenceSiblingClassResolver.ResolveSiblingTestClassNames(
                root, ProjectPath, requestedClass,
                path =>
                {
                    Interlocked.Increment(ref reads);
                    return snapshot.GetText(path);
                },
                (path, _) =>
                {
                    Interlocked.Increment(ref parses);
                    return snapshot.GetSyntaxTree(path);
                }, parseEveryFamilyFile);

        var actual = Resolve(false);
        var defaultReads = reads;
        var defaultParses = parses;
        reads = parses = 0;
        var reference = Resolve(true);

        Assert.True(defaultReads > 0);
        Assert.True(defaultParses > 0);
        Assert.True(parses > 0);
        if (requestedClass is "ConductorDriverTests" or "GoalWorktreeIsolatedDotnetTests")
        {
            Assert.Empty(reference);
        }
        else
        {
            Assert.NotEmpty(reference);
        }
        Assert.Equal(reference, actual);
        Assert.Equal(defaultReads, reads);
        string[] trio = ["GoalWorktreeAcceptanceContentionTests", "GoalWorktreeReducedFixtureTests", "GoalWorktreeTestsAcceptanceRetry"];
        if (trio.Contains(requestedClass))
        {
            Assert.Equal(trio.Where(name => name != requestedClass), actual);
            Assert.Equal(defaultParses, parses);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private const string Project = "tests/Fixture.Tests/Fixture.Tests.csproj";
        private string Root { get; } = InfrastructureTestSupport.CreateTempDirectory();

        internal Fixture()
        {
            Write("Fixture.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write("Base.cs", """
                namespace Fixture;
                public abstract class FamilyTestBase { }
                public class RequestedTests : FamilyTestBase { [Xunit.Fact] public void Runs() { } }
                """);
        }

        internal string Write(string relative, string text)
        {
            var path = Path.Combine(Root, "tests", "Fixture.Tests", relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        internal IReadOnlyList<string> Resolve(
            Dictionary<string, int> reads, Dictionary<string, int> parses, bool parseEveryFamilyFile = false) =>
            FocusedEvidenceSiblingClassResolver.ResolveSiblingTestClassNames(
                Root, Project, "RequestedTests",
                path =>
                {
                    reads[path] = reads.GetValueOrDefault(path) + 1;
                    return File.ReadAllText(path);
                },
                (path, text) =>
                {
                    parses[path] = parses.GetValueOrDefault(path) + 1;
                    return CSharpSyntaxTree.ParseText(text, path: path);
                }, parseEveryFamilyFile);

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
