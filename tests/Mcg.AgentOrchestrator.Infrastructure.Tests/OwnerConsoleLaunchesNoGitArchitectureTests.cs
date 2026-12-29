using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// Parallel-safe: immutable assembly index and read-only source inspection.
[LiveTreeStructural]
public sealed class OwnerConsoleLaunchesNoGitArchitectureTests
{
    private const string ConsoleNamespace = "Mcg.AgentOrchestrator.App.OwnerConsole";
    private const string ConsolePath = "src/Mcg.AgentOrchestrator.App/Console";
    private static readonly string[] Exemptions = [ConsolePath + "/ProviderSignInLauncher.cs"];

    private static DependencyIndex Index => DependencyIndexCache.Get(typeof(OwnerGoalChangeSummaryQuery).Assembly,
        typeof(GitCli).Assembly, typeof(GoalChangesReader).Assembly);

    private static DependencyViolation[] Violations(DependencyIndex index, IEnumerable<DependencyDeclaration> subjects) =>
        DependencyIndexRules.ForbiddenTypes(index, subjects, type =>
            type.OutermostName == typeof(GitCli).FullName || type.OutermostName == typeof(GoalChangesReader).FullName);

    [Fact]
    public void ConsoleCannotReferenceGitLaunchers()
    {
        var index = Index;
        var subjects = index.Types.Where(type => type.Namespace == ConsoleNamespace ||
            type.Namespace.StartsWith(ConsoleNamespace + ".", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(subjects);
        Assert.Contains(subjects, type => type.FullName == typeof(OwnerGoalChangeSummaryQuery).FullName);
        Assert.Contains(subjects, type => type.FullName == typeof(OwnerConsoleCandidateRevision).FullName);
        var failures = Violations(index, subjects);
        Assert.True(failures.Length == 0, failures.ToErrorMessage());
    }

    [Fact]
    public void RuleReportsSyntheticCallerAndRealCrossAssemblyDependency()
    {
        var index = Index;
        var git = index.DefinedTypes.Single(type => type.FullName == typeof(GitCli).FullName);
        var reader = index.Types.Single(type => type.FullName == typeof(GoalChangesReader).FullName);
        var synthetic = new DependencyDeclaration(new(git.AssemblyName, ConsoleNamespace, "SyntheticLauncher",
            ConsoleNamespace + ".SyntheticLauncher"), [git], []);
        Assert.Equal(synthetic, Assert.Single(Violations(index, [synthetic])).Subject);
        Assert.Equal(reader, Assert.Single(Violations(index, [reader])).Subject);
    }

    [Fact]
    public void OnlyOperatorSignInUsesProcessApis()
    {
        var root = VerifiedRepositoryRoot.Find();
        var matches = Directory.EnumerateFiles(Path.Combine(root, ConsolePath), "*.cs", SearchOption.AllDirectories)
            .Where(path => UsesProcess(File.ReadAllText(path)))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).ToArray();
        Assert.Equal(new[] { "src/Mcg.AgentOrchestrator.App/Console/ProviderSignInLauncher.cs" }, Exemptions);
        Assert.Equal(Exemptions, matches);
    }

    [Theory]
    [InlineData("Process.Start(\"git\");", true)]
    [InlineData("new System.Diagnostics.ProcessStartInfo(\"git\");", true)]
    [InlineData("using P = System.Diagnostics.Process; P.Start(\"git\");", true)]
    [InlineData("using static System.Diagnostics.Process; Start(\"git\");", true)]
    [InlineData("// Process.Start();\nvar s = \"new ProcessStartInfo()\";", false)]
    public void ScannerDistinguishesCodeFromText(string source, bool expected) =>
        Assert.Equal(expected, UsesProcess(source));

    private static bool UsesProcess(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
        var names = new HashSet<string>(StringComparer.Ordinal) { "Process" };
        var importsStart = false;
        foreach (var directive in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            if (directive.Name?.GetLastToken().ValueText != "Process") continue;
            if (directive.Alias is { } alias) names.Add(alias.Name.Identifier.ValueText);
            importsStart |= directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword);
        }
        return root.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id =>
            id.Identifier.ValueText == "ProcessStartInfo" ||
            id.Identifier.ValueText == "Start" && (importsStart ||
                id.Parent is MemberAccessExpressionSyntax access && access.Name == id &&
                names.Contains(access.Expression.GetLastToken().ValueText)));
    }
}
