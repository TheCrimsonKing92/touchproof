using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

public sealed class GoalBuildRootIndexSourceGuardTests
{
    private static readonly IReadOnlyDictionary<string, string> NonCSharpAllowList = new Dictionary<string, string>
    {
        ["scripts/Invoke-IsolatedDotnet.ps1"] =
            "PowerShell tooling has no process-start-time lease. Startup records unresolved ownership, which protects the root."
    };

    [Theory]
    [InlineData("Directory.CreateDirectory(artifacts);", false)]
    [InlineData("Make(artifacts);", false)]
    [InlineData("var goals = Path.Combine(storage, \"goals\"); Directory.CreateDirectory(Path.Combine(goals, prefix));", false)]
    [InlineData("if (enabled) GoalBuildRootIndex.EnsureRecorded(index, root, id, repo, () => {}); Make(artifacts);", false)]
    [InlineData("GoalBuildRootIndex.EnsureRecorded(index, otherRoot, otherId, repo, () => Make(artifacts));", false)]
    [InlineData("GoalBuildRootIndex.EnsureRecorded(index, root, id, repo, () => Directory.CreateDirectory(artifacts));", true)]
    [InlineData("GoalBuildRootIndex.RecordOwner(index, root, id, repo, start, () => Make(artifacts));", true)]
    public void Guard_requires_registration_on_the_creation_path(string body, bool passes)
    {
        var tree = CSharpSyntaxTree.ParseText($$"""
            class Fixture {
                void Build() {
                    var root = GoalRoot(id);
                    var otherRoot = GoalRoot(otherId);
                    var artifacts = Path.Combine(root, "artifacts");
                    {{body}}
                }
                void Make(string path) => Directory.CreateDirectory(path);
            }
            """, path: "fixture.cs");
        Assert.Equal(passes, Violations([tree]).Count == 0);
    }

    [Fact]
    public void Repository_goal_root_creators_record_their_roots()
    {
        var repo = VerifiedRepositoryRoot.Find();
        foreach (var entry in NonCSharpAllowList)
        {
            Assert.True(File.Exists(Path.Combine(repo, entry.Key)), entry.Key);
            Assert.False(string.IsNullOrWhiteSpace(entry.Value));
        }
        var sources = Directory.EnumerateFiles(Path.Combine(repo, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(repo, path))
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(repo, path)), path: path));
        Assert.Empty(Violations(sources));
    }

    private static IReadOnlyList<string> Violations(IEnumerable<SyntaxTree> sources)
    {
        var methods = sources.SelectMany(tree => tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            .Where(method => method.Parent is TypeDeclarationSyntax)
            .ToLookup(method => (((TypeDeclarationSyntax)method.Parent!).Identifier.ValueText, method.Identifier.ValueText));
        var failures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var method in methods.SelectMany(group => group))
        {
            if (method.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(IsRootPath))
                Inspect(method, new(StringComparer.Ordinal), new HashSet<string>(), new());
        }
        return failures.Order(StringComparer.Ordinal).ToArray();

        void Inspect(SyntaxNode method, Dictionary<string, string> inputs,
            IReadOnlySet<string> protectedRoots, HashSet<SyntaxNode> stack)
        {
            if (!stack.Add(method)) return;
            // Local functions are visited through their call sites, including captures.
            var body = method.DescendantNodes(node => node == method || node is not LocalFunctionStatementSyntax).ToArray();
            var values = new Dictionary<string, string>(inputs, StringComparer.Ordinal);
            foreach (var node in body)
                switch (node)
                {
                    case VariableDeclaratorSyntax { Initializer.Value: { } expression } declaration
                        when Origin(expression, values) is { } root:
                        values[declaration.Identifier.ValueText] = root;
                        break;
                    case AssignmentExpressionSyntax { Left: IdentifierNameSyntax id } assignment
                        when Origin(assignment.Right, values) is { } assignedRoot:
                        values[id.Identifier.ValueText] = assignedRoot;
                        break;
                }

            var localFunctions = body.OfType<LocalFunctionStatementSyntax>().ToLookup(local => local.Identifier.ValueText);
            foreach (var call in body.OfType<InvocationExpressionSyntax>())
            {
                var arguments = call.ArgumentList.Arguments;
                var origins = arguments.Select(arg => Origin(arg.Expression, values)).ToArray();
                var protection = protectedRoots.ToHashSet(StringComparer.Ordinal);
                foreach (var callback in call.Ancestors().OfType<AnonymousFunctionExpressionSyntax>())
                    if (callback.Parent?.Parent?.Parent is InvocationExpressionSyntax register &&
                        RegisteredRoot(register, values) is { } registered)
                        protection.Add(registered);

                if (call.Expression.ToString() is "Directory.CreateDirectory" or "System.IO.Directory.CreateDirectory")
                {
                    if (origins.FirstOrDefault() is { } origin && !protection.Contains(origin))
                    {
                        var line = call.GetLocation().GetLineSpan();
                        failures.Add($"{line.Path}:{line.StartLinePosition.Line + 1}: {call}");
                    }
                    continue;
                }

                var name = CallName(call);
                foreach (var local in localFunctions[name])
                    Inspect(local, Bind(local.ParameterList.Parameters, origins, values), protection, stack);
                if (!origins.Any(origin => origin is not null))
                    continue;

                // Calls after a straight-line registered preparation can use the directory
                // that preparation created. A conditional preparation cannot protect a sibling.
                foreach (var block in call.Ancestors().OfType<BlockSyntax>().TakeWhile(block => method.Span.Contains(block.Span)))
                foreach (var statement in block.Statements.TakeWhile(statement => statement.Span.End < call.SpanStart)
                    .OfType<ExpressionStatementSyntax>())
                    if (statement.Expression is InvocationExpressionSyntax prepare)
                    {
                        if (RegisteredRoot(prepare, values) is { } direct)
                            protection.Add(direct);
                        foreach (var local in localFunctions[CallName(prepare)])
                            if (local.ExpressionBody?.Expression is InvocationExpressionSyntax register &&
                                RegisteredRoot(register, values) is { } prepared)
                                protection.Add(prepared);
                    }

                var containingType = method.Ancestors().OfType<TypeDeclarationSyntax>().First().Identifier.ValueText;
                var receiver = call.Expression is MemberAccessExpressionSyntax access
                    ? access.Expression.ToString().Split('.').Last() : containingType;
                foreach (var helper in methods[(receiver, name)])
                    Inspect(helper, Bind(helper.ParameterList.Parameters, origins, new()), protection, stack);
            }
            stack.Remove(method);
        }
    }

    private static Dictionary<string, string> Bind(SeparatedSyntaxList<ParameterSyntax> parameters, string?[] origins,
        Dictionary<string, string> captures)
    {
        var bindings = new Dictionary<string, string>(captures, StringComparer.Ordinal);
        for (var i = 0; i < Math.Min(parameters.Count, origins.Length); i++)
            if (origins[i] is { } origin) bindings[parameters[i].Identifier.ValueText] = origin;
        return bindings;
    }

    private static string? RegisteredRoot(InvocationExpressionSyntax call, Dictionary<string, string> values) =>
        call.Expression.ToString() is "GoalBuildRootIndex.RecordOwner" or "GoalBuildRootIndex.EnsureRecorded" &&
        call.ArgumentList.Arguments.Count >= 2 ? Origin(call.ArgumentList.Arguments[1].Expression, values) : null;

    private static string? Origin(ExpressionSyntax expression, Dictionary<string, string> values)
    {
        foreach (var node in expression.DescendantNodesAndSelf())
        {
            if (node is InvocationExpressionSyntax call && IsRootPath(call))
            {
                var args = call.ArgumentList.Arguments;
                var goal = CallName(call) == "Combine"
                    ? args.SkipWhile(arg => arg.Expression.ToString() != "\"goals\"").Skip(1).FirstOrDefault()
                    : args.FirstOrDefault();
                return goal?.Expression.WithoutTrivia().ToString() ?? "<goals-folder>";
            }
            if (node is IdentifierNameSyntax id && values.TryGetValue(id.Identifier.ValueText, out var origin))
                return origin;
        }
        return null;
    }

    private static bool IsRootPath(InvocationExpressionSyntax call) =>
        CallName(call) is "GoalRoot" or "GoalArtifactsPath" or "LeaseDirectory" ||
        CallName(call) == "Combine" && call.ArgumentList.Arguments.Any(arg => arg.Expression.ToString() == "\"goals\"");

    private static string CallName(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => ""
    };
}
