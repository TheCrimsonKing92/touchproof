using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// Parallel-safe: reads tracked source and analyzes in-memory fixtures.
public sealed class ProcessLivenessCopyGuardTests
{
    private const string ProbePath = "src/Mcg.AgentOrchestrator.Execution/Processes/ProcessLivenessProbe.cs";
    private const string ProbeType = "Mcg.AgentOrchestrator.Infrastructure.ProcessLivenessProbe";
    private const string BaselinePath =
        "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ProcessLivenessCopyBaseline.txt";
    private const string FixturePath = "src/Fixture.cs";

    [Theory]
    [InlineData("using System.Diagnostics;", "private bool IsProcessAlive(int pid) => !Process.GetProcessById(pid).HasExited;")]
    [InlineData("using P = System.Diagnostics.Process;", "private bool IsAlive(int pid) => !P.GetProcessById(pid).HasExited;")]
    [InlineData("", "private bool IsAlive(int pid) => !global::System.Diagnostics.Process.GetProcessById(pid).HasExited;")]
    [InlineData("using static System.Diagnostics.Process;", "private bool IsAlive(int pid) => !GetProcessById(pid).HasExited;")]
    [InlineData("using System.Diagnostics;", "private bool Run(int pid) { bool IsAlive() => !Process.GetProcessById(pid).HasExited; return IsAlive(); }")]
    [InlineData("using System.Diagnostics;", "private System.Func<int, Process> IsAlive() => Process.GetProcessById;")]
    public void DetectsPrivateCopies(string imports, string member)
    {
        var tree = CSharpSyntaxTree.ParseText($"{imports}\nclass Fixture {{ {member} }}", path: FixturePath);
        Assert.Equal($"{FixturePath}:2", Assert.Single(FindCopies([tree])));
    }

    [Fact]
    public void IgnoresTextAndUnrelatedMethods()
    {
        var source = """
            using System.Diagnostics;
            class Fixture
            {
                // private bool IsProcessAlive(int pid) => !Process.GetProcessById(pid).HasExited;
                private string IsAlive() => "Process.GetProcessById(pid)";
                private bool HasExited(int pid) => Process.GetProcessById(pid).HasExited;
            }
            namespace Custom
            {
                class Process
                {
                    public static bool GetProcessById(int pid) => true;
                }
                class Fixture
                {
                    private bool IsAlive(int pid) => Process.GetProcessById(pid);
                }
            }
            """;

        Assert.Empty(FindCopies([CSharpSyntaxTree.ParseText(source, path: FixturePath)]));
    }

    [Fact]
    public void ExemptsOnlyTheSharedProbeTypeAtItsSourcePath()
    {
        var source = """
            using System.Diagnostics;
            namespace Mcg.AgentOrchestrator.Infrastructure;
            static class ProcessLivenessProbe
            {
                private static bool IsAlive(int pid) => !Process.GetProcessById(pid).HasExited;
            }
            """;
        Assert.Empty(FindCopies([CSharpSyntaxTree.ParseText(source, path: ProbePath)]));
        Assert.Single(FindCopies([CSharpSyntaxTree.ParseText(source, path: FixturePath)]));
        Assert.Single(FindCopies([CSharpSyntaxTree.ParseText(
            source.Replace("class ProcessLivenessProbe", "class Other", StringComparison.Ordinal), path: ProbePath)]));
    }

    [Fact]
    public void RepositorySourceContainsNoCopiesAndTheBaselineStaysEmpty()
    {
        var root = VerifiedRepositoryRoot.Find();
        string[] arguments = ["ls-files", "-z", "--cached", "--deduplicate", "--", "src"];
        var listing = InfrastructureTestSupport.RunFixtureGit(root, arguments,
            () => GitCli.RunWithRawUtf8Output(root, arguments));
        Assert.True(listing.Succeeded && !listing.DrainTimedOut, listing.Error);
        Assert.EndsWith("\0", listing.Output);
        var paths = listing.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Contains(ProbePath, paths);

        var snapshot = RepositorySourceSnapshotCache.Get(root);
        var copies = FindCopies(paths.Select(path => snapshot.GetSyntaxTree(path).WithFilePath(path)));
        Assert.True(copies.Count == 0, $"Private process liveness copies:{Environment.NewLine}{string.Join(Environment.NewLine, copies)}");

        // The ratchet starts at zero. No baseline entry can exempt a copy.
        Assert.Empty(File.ReadAllBytes(Path.Combine(root, BaselinePath)));
    }

    private static List<string> FindCopies(IEnumerable<SyntaxTree> trees)
    {
        var compilation = CSharpCompilation.Create("ProcessLivenessCopyGuard", trees,
            SharedTestSourcesCompilation.Base.References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var processType = compilation.GetTypeByMetadataName("System.Diagnostics.Process")
            ?? throw new InvalidOperationException("Process liveness guard could not bind System.Diagnostics.Process.");
        var copies = new List<string>();
        foreach (var tree in compilation.SyntaxTrees)
        {
            SemanticModel? model = null;
            foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
            {
                if (name.Identifier.ValueText != "GetProcessById" || !name.Ancestors().Any(IsLivenessMethod))
                    continue;
                model ??= compilation.GetSemanticModel(tree);
                var binding = model.GetSymbolInfo(name);
                if (!IsProcessLookup(binding.Symbol, processType) &&
                    !binding.CandidateSymbols.Any(symbol => IsProcessLookup(symbol, processType)))
                    continue;
                if (tree.FilePath == ProbePath &&
                    model.GetEnclosingSymbol(name.SpanStart)?.ContainingType?.ToDisplayString() == ProbeType)
                    continue;
                copies.Add($"{tree.FilePath}:{name.GetLocation().GetLineSpan().StartLinePosition.Line + 1}");
            }
        }

        return copies;
    }

    private static bool IsLivenessMethod(SyntaxNode node) => node switch
    {
        MethodDeclarationSyntax method => method.Identifier.ValueText is "IsProcessAlive" or "IsAlive",
        LocalFunctionStatementSyntax function => function.Identifier.ValueText is "IsProcessAlive" or "IsAlive",
        _ => false
    };

    private static bool IsProcessLookup(ISymbol? symbol, INamedTypeSymbol processType) =>
        symbol is IMethodSymbol method && method.Name == "GetProcessById" &&
        SymbolEqualityComparer.Default.Equals(method.ContainingType, processType);
}
