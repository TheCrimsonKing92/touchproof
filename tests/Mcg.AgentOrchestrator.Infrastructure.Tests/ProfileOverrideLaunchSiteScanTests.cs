using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// Parallel-safe: only reads a repository source snapshot and parses in-memory snippets.
[LiveTreeStructural]
public sealed class ProfileOverrideLaunchSiteScanTests
{
    private static readonly string[] ProfileNames = ["USERPROFILE", "HOME", "DOTNET_CLI_HOME"];
    private static readonly (string Path, int? Line)[] Exemptions =
    [
        ("src/Mcg.AgentOrchestrator.Execution/Processes/DotnetChildProfileEnvironment.cs", null),
        ("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/MtpStartupHookCompatibilityTests.cs", 21)
    ];

    [Fact]
    public void Repository_ProfileWritesHaveSharedGuardInTheirMethod()
    {
        var snapshot = RepositorySourceSnapshotCache.Get(VerifiedRepositoryRoot.Find());
        foreach (var (path, line) in Exemptions)
        {
            Assert.Contains(path, snapshot.Files);
            if (line is { } guardLine)
            {
                Assert.Contains(snapshot.GetSyntaxTree(path).GetRoot().DescendantNodes().OfType<ExpressionStatementSyntax>(),
                    statement => IsExemptGuardAssignment(statement.Expression) && LineNumber(statement) == guardLine);
            }
        }

        var findings = snapshot.Files.Where(path => !SourceGuardFileFilter.WorkspaceAndReports.Excludes(path))
            .Where(path => ProfileNames.Any(name => snapshot.GetText(path).Contains(name, StringComparison.Ordinal)))
            .SelectMany(path => FindUnguardedWrites(path, snapshot.GetSyntaxTree(path).GetRoot()))
            .ToArray();

        Assert.True(findings.Length == 0, string.Join(Environment.NewLine, findings));
    }

    [Theory]
    [InlineData("environment[\"USERPROFILE\"] = profile;")]
    [InlineData("environment.Add(\"USERPROFILE\", profile);")]
    [InlineData("environment.TryAdd(\"USERPROFILE\", profile);")]
    [InlineData("environment = new Dictionary<string, string?> { [\"USERPROFILE\"] = profile };")]
    [InlineData("environment = new Dictionary<string, string?> { { \"USERPROFILE\", profile } };")]
    [InlineData("foreach (var name in new[] { \"USERPROFILE\" }) environment[name] = profile;")]
    [InlineData("string[] names = [\"USERPROFILE\"]; foreach (var name in names) environment[name] = profile;")]
    public void Scan_ProfileWriteForms_RequireSharedCallInSameMethod(string write)
    {
        IEnumerable<string> Scan(string guard) => FindUnguardedWrites("probe.cs", CSharpSyntaxTree.ParseText($$"""
            class Probe
            {
                void Configure(IDictionary<string, string?> environment, string profile)
                {
                    {{write}}
                    {{guard}}
                }

                void Other(IDictionary<string, string?> environment) => DotnetChildProfileEnvironment.Apply(environment);
            }
            """).GetRoot());

        Assert.Equal("probe.cs:5: USERPROFILE", Assert.Single(Scan("")));
        Assert.Empty(Scan("DotnetChildProfileEnvironment.Apply(environment);"));
    }

    [Theory]
    [InlineData("environment[name] = profile;")]
    [InlineData("if (!environment.TryGetValue(name, out var previous) || previous != profile) environment[name] = profile;")]
    public void Scan_ProfileWriteThroughStartInfoEnvironmentAliasRequiresGuard(string write)
    {
        IEnumerable<string> Scan(string guard) => FindUnguardedWrites("probe.cs", CSharpSyntaxTree.ParseText($$"""
            class Probe
            {
                void Launch(string profile)
                {
                    var startInfo = new ProcessStartInfo();
                    var environment = startInfo.Environment;
                    foreach (var name in new[] { "USERPROFILE" })
                        {{write}}
                    {{guard}}
                    Process.Start(startInfo);
                }
            }
            """).GetRoot());

        Assert.Equal("probe.cs:8: USERPROFILE", Assert.Single(Scan("")));
        Assert.Empty(Scan("DotnetChildProfileEnvironment.Apply(environment);"));
    }

    [Theory]
    [InlineData("return values.TryGetValue(\"USERPROFILE\", out var profile) ? profile : null;", false)]
    [InlineData("return values;", false)]
    [InlineData("Launch(values); return null;", true)]
    public void Scan_AmbientProfileLookupOnlyRequiresGuardWhenPassedToLaunch(string use, bool childEnvironment)
    {
        var root = CSharpSyntaxTree.ParseText($$"""
            class Probe
            {
                object? Read()
                {
                    var values = new Dictionary<string, string>();
                    foreach (var name in new[] { "USERPROFILE" })
                        if (Environment.GetEnvironmentVariable(name) is { } value) values[name] = value;
                    {{use}}
                }
            }
            """).GetRoot();

        var findings = FindUnguardedWrites("probe.cs", root);
        if (childEnvironment)
            Assert.Equal("probe.cs:7: USERPROFILE", Assert.Single(findings));
        else
            Assert.Empty(findings);
    }

    [Fact]
    public void Scan_ReturnedProfileOverrideRequiresGuard()
    {
        var root = CSharpSyntaxTree.ParseText("""
            class Probe
            {
                object Build(string profile)
                {
                    var values = new Dictionary<string, string>();
                    foreach (var name in new[] { "USERPROFILE" }) values[name] = profile;
                    return values;
                }
            }
            """).GetRoot();

        Assert.Equal("probe.cs:6: USERPROFILE", Assert.Single(FindUnguardedWrites("probe.cs", root)));
    }

    private static IEnumerable<string> FindUnguardedWrites(string path, SyntaxNode root)
    {
        if (Exemptions.Contains((path, null)))
            yield break;

        var nodes = root.DescendantNodes().ToArray();
        var guardedMethods = nodes.OfType<InvocationExpressionSyntax>()
            .Where(call => call.Expression is MemberAccessExpressionSyntax access &&
                access.Name.Identifier.ValueText == nameof(DotnetChildProfileEnvironment.Apply) &&
                access.Expression.GetLastToken().ValueText == nameof(DotnetChildProfileEnvironment))
            .Select(EnclosingMethod).OfType<SyntaxNode>().ToHashSet();
        var variables = nodes.OfType<VariableDeclaratorSyntax>().ToLookup(variable => variable.Identifier.ValueText);

        foreach (var node in nodes)
        {
            var key = WrittenKey(node);
            if (key is null || (EnclosingMethod(node) is { } method && guardedMethods.Contains(method)))
                continue;

            var line = LineNumber(node);
            if (Exemptions.Contains((path, line)) && IsExemptGuardAssignment(node))
                continue;

            if (StringValue(key) is { } name && ProfileNames.Contains(name))
            {
                yield return $"{path}:{line}: {name}";
                continue;
            }

            // A projected name list can write a tuple's Name rather than the loop variable itself.
            var loopVariable = (key is MemberAccessExpressionSyntax access ? access.Expression : key) as IdentifierNameSyntax;
            if (loopVariable is null)
                continue;

            var loop = node.Ancestors().OfType<ForEachStatementSyntax>()
                .FirstOrDefault(candidate => candidate.Identifier.ValueText == loopVariable.Identifier.ValueText &&
                    EnclosingMethod(candidate) == EnclosingMethod(node));
            if (loop is null || IsExpansionLookupOrAmbientSnapshot(node, loopVariable, variables))
                continue;

            foreach (var profile in ProfileNames.Where(NameListValues(loop.Expression, variables).Contains))
                yield return $"{path}:{line}: {profile}";
        }
    }

    private static bool IsExpansionLookupOrAmbientSnapshot(
        SyntaxNode node, IdentifierNameSyntax key, ILookup<string, VariableDeclaratorSyntax> variables)
    {
        // A dictionary alias can mutate a child environment even if its only read is a keyed lookup.
        if (node is not AssignmentExpressionSyntax
            {
                Left: ElementAccessExpressionSyntax { Expression: IdentifierNameSyntax dictionary },
                Right: IdentifierNameSyntax value
            } ||
            EnclosingMethod(node) is not { } method ||
            !variables[dictionary.Identifier.ValueText].Any(variable =>
                variable.Initializer?.Value is BaseObjectCreationExpressionSyntax &&
                variable.SpanStart < dictionary.SpanStart && EnclosingMethod(variable) == method))
            return false;

        // A local used only for keyed lookups supplies expansion values, even when those values
        // are used to construct a separate child environment.
        var uses = method.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(identifier => identifier.Identifier.ValueText == dictionary.Identifier.ValueText)
            .Where(identifier => identifier.Parent is not ElementAccessExpressionSyntax access ||
                access.Parent is not AssignmentExpressionSyntax assignment || assignment.Left != access)
            .ToArray();
        if (uses.Length > 0 && uses.All(identifier => identifier.Parent is MemberAccessExpressionSyntax access &&
            access.Expression == identifier && access.Name.Identifier.ValueText == "TryGetValue" &&
            access.Parent is InvocationExpressionSyntax))
            return true;

        // Returning a snapshot of the ambient value under its original key introduces no override.
        return uses is [{ Parent: ReturnStatementSyntax }] &&
            node.Parent?.Parent is IfStatementSyntax
            {
                Condition: IsPatternExpressionSyntax
                {
                    Expression: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax getter } call,
                    Pattern: RecursivePatternSyntax { Designation: SingleVariableDesignationSyntax captured }
                }
            } &&
            getter.Expression is IdentifierNameSyntax { Identifier.ValueText: nameof(Environment) } &&
            getter.Name.Identifier.ValueText == nameof(Environment.GetEnvironmentVariable) &&
            call.ArgumentList.Arguments is [{ Expression: IdentifierNameSyntax argument }] &&
            argument.Identifier.ValueText == key.Identifier.ValueText &&
            captured.Identifier.ValueText == value.Identifier.ValueText;
    }

    private static IEnumerable<string> NameListValues(ExpressionSyntax expression, ILookup<string, VariableDeclaratorSyntax> variables)
    {
        // Resolve a local or an enclosing field, including lists copied through a LINQ projection.
        var visited = new HashSet<VariableDeclaratorSyntax>();
        while (true)
        {
            switch (expression)
            {
                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access }:
                    expression = access.Expression;
                    continue;
                case IdentifierNameSyntax identifier:
                    var owner = EnclosingMethod(identifier);
                    var variable = variables[identifier.Identifier.ValueText].LastOrDefault(candidate =>
                        candidate.Initializer is not null &&
                        (EnclosingMethod(candidate) is { } method
                            ? method == owner && candidate.SpanStart < identifier.SpanStart
                            : candidate.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault() is { } type &&
                                identifier.Ancestors().Contains(type)));
                    if (variable is not null && visited.Add(variable))
                    {
                        expression = variable.Initializer!.Value;
                        continue;
                    }
                    return [];
                case ImplicitArrayCreationExpressionSyntax array:
                    return array.Initializer.Expressions.Select(StringValue).OfType<string>();
                case ArrayCreationExpressionSyntax { Initializer: { } initializer }:
                    return initializer.Expressions.Select(StringValue).OfType<string>();
                case CollectionExpressionSyntax collection:
                    return collection.Elements.OfType<ExpressionElementSyntax>()
                        .Select(element => StringValue(element.Expression)).OfType<string>();
                default:
                    return [];
            }
        }
    }

    private static ExpressionSyntax? WrittenKey(SyntaxNode node) => node switch
    {
        AssignmentExpressionSyntax { Left: ElementAccessExpressionSyntax access }
            when access.ArgumentList.Arguments.Count == 1 => access.ArgumentList.Arguments[0].Expression,
        AssignmentExpressionSyntax { Left: ImplicitElementAccessSyntax access }
            when access.ArgumentList.Arguments.Count == 1 => access.ArgumentList.Arguments[0].Expression,
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call
            when access.Name.Identifier.ValueText is "Add" or "TryAdd" && call.ArgumentList.Arguments.Count == 2 =>
            call.ArgumentList.Arguments[0].Expression,
        InitializerExpressionSyntax initializer when initializer.IsKind(SyntaxKind.ComplexElementInitializerExpression) &&
            initializer.Expressions.Count == 2 => initializer.Expressions[0],
        _ => null
    };

    private static bool IsExemptGuardAssignment(SyntaxNode node) =>
        node is AssignmentExpressionSyntax assignment &&
        StringValue(WrittenKey(assignment)) == "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH" &&
        StringValue(assignment.Right) == "1";

    private static SyntaxNode? EnclosingMethod(SyntaxNode node) => node.Ancestors().FirstOrDefault(ancestor =>
        ancestor is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax);

    private static string? StringValue(ExpressionSyntax? expression) =>
        expression is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression)
            ? literal.Token.ValueText : null;

    private static int LineNumber(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
}
