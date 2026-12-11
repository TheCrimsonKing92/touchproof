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
    [InlineData("new DirectoryInfo(root).CreateSubdirectory(\"artifacts\");", false)]
    [InlineData("var directory = new DirectoryInfo(RootForBuild()); directory.Create();", false)]
    [InlineData("Directory.CreateDirectory(Paths.NestedRoot());", false)]
    [InlineData("Make(artifacts);", false)]
    [InlineData("var goals = Path.Combine(storage, \"goals\"); Directory.CreateDirectory(Path.Combine(goals, prefix));", false)]
    [InlineData("Directory.CreateDirectory(Path.Join(storage, \"goals\", prefix));", false)]
    [InlineData("var goals = System.IO.Path.Join(storage, \"goals\"); Make(Path.Join(goals, prefix));", false)]
    [InlineData("Directory.CreateDirectory(Combine(storage, \"goals\", prefix));", false)]
    [InlineData("Make(Join(storage, \"goals\", prefix));", false)]
    [InlineData("if (enabled) GoalBuildRootIndex.EnsureRecorded(index, root, id, repo, () => {}); Make(artifacts);", false)]
    [InlineData("GoalBuildRootIndex.EnsureRecorded(index, otherRoot, otherId, repo, () => Make(artifacts));", false)]
    [InlineData("GoalBuildRootIndex.EnsureRecorded(index, root, id, repo, () => Directory.CreateDirectory(artifacts));", true)]
    [InlineData("GoalBuildRootIndex.EnsureRecorded(index, RootForBuild(), id, repo, () => new DirectoryInfo(RootForBuild()).CreateSubdirectory(\"artifacts\"));", true)]
    [InlineData("GoalBuildRootIndex.EnsureRecorded(index, Paths.NestedRoot(), id, repo, () => Directory.CreateDirectory(Paths.NestedRoot()));", true)]
    [InlineData("GoalBuildRootIndex.RecordOwner(index, root, id, repo, start, () => Make(artifacts));", true)]
    [InlineData("GoalBuildRootIndex.EnsureRecorded(index, Path.Combine(storage, \"goals\", prefix), id, repo, () => Directory.CreateDirectory(Path.Join(storage, \"goals\", prefix)));", true)]
    [InlineData("GoalBuildRootIndex.EnsureRecorded(index, Combine(storage, \"goals\", prefix), id, repo, () => Make(Join(storage, \"goals\", prefix)));", true)]
    [InlineData("Directory.CreateDirectory(string.Join(\"goals\", parts));", true)]
    [InlineData("var store = StatePath(root); Make(store);", true)]
    public void Guard_requires_registration_on_the_creation_path(string body, bool passes)
    {
        var tree = CSharpSyntaxTree.ParseText($$"""
            using static System.IO.Path;

            class Fixture {
                void Build() {
                    var root = GoalRoot(id);
                    var otherRoot = GoalRoot(otherId);
                    var artifacts = Path.Combine(root, "artifacts");
                    {{body}}
                }
                string RootForBuild() => GoalRoot(id);
                string StatePath(string ignored) => Path.Combine(repository, "state.db");
                void Make(string path) => Directory.CreateDirectory(path);
            }
            class Paths {
                public static string NestedRoot() {
                    var root = Path.Combine(storage, "goals", prefix);
                    return root;
                }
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
        var violations = Violations(sources);
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    private static IReadOnlyList<string> Violations(IEnumerable<SyntaxTree> sources)
    {
        var methods = sources.SelectMany(tree => tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            .Where(method => method.Parent is TypeDeclarationSyntax)
            .ToLookup(method => (((TypeDeclarationSyntax)method.Parent!).Identifier.ValueText, method.Identifier.ValueText));
        var localsByMethod = new Dictionary<SyntaxNode, ILookup<string, LocalFunctionStatementSyntax>>();
        var failures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var method in methods.SelectMany(group => group))
            Inspect(method, new(StringComparer.Ordinal), new HashSet<string>(), new());
        return failures.Order(StringComparer.Ordinal).ToArray();

        void Inspect(SyntaxNode method, Dictionary<string, string> inputs,
            IReadOnlySet<string> protectedRoots, HashSet<SyntaxNode> stack)
        {
            if (!stack.Add(method)) return;
            var body = Body(method);
            var values = ReadValues(method, body, inputs, stack);
            foreach (var call in body.OfType<InvocationExpressionSyntax>())
            {
                var arguments = call.ArgumentList.Arguments;
                var origins = arguments.Select(arg => Origin(arg.Expression, method, values, stack)).ToArray();
                var protection = protectedRoots.ToHashSet(StringComparer.Ordinal);
                foreach (var callback in call.Ancestors().OfType<AnonymousFunctionExpressionSyntax>())
                    if (callback.Parent?.Parent?.Parent is InvocationExpressionSyntax register &&
                        RegisteredRoot(register, method, values, stack) is { } registered)
                        protection.Add(registered);

                var creationRoot = call.Expression.ToString() switch
                {
                    "Directory.CreateDirectory" or "System.IO.Directory.CreateDirectory" => origins.FirstOrDefault(),
                    "Directory.Move" or "System.IO.Directory.Move" => origins.ElementAtOrDefault(1),
                    _ when CallName(call) is "Create" or "CreateSubdirectory" && call.Expression is MemberAccessExpressionSyntax access
                        => Origin(access.Expression, method, values, stack),
                    _ => null
                };
                var locals = LocalHelpers(call, method).ToArray();
                if (creationRoot is null && locals.Length == 0 && !origins.Any(origin => origin is not null))
                    continue;

                // Calls after a straight-line registered preparation can use the directory
                // that preparation created. A conditional preparation cannot protect a sibling.
                foreach (var block in call.Ancestors().OfType<BlockSyntax>().TakeWhile(block => method.Span.Contains(block.Span)))
                foreach (var statement in block.Statements.TakeWhile(statement => statement.Span.End < call.SpanStart)
                    .OfType<ExpressionStatementSyntax>())
                    if (statement.Expression is InvocationExpressionSyntax prepare)
                    {
                        if (RegisteredRoot(prepare, method, values, stack) is { } direct)
                            protection.Add(direct);
                        foreach (var local in LocalHelpers(prepare, method))
                            if (local.ExpressionBody?.Expression is InvocationExpressionSyntax register &&
                                RegisteredRoot(register, method, values, stack) is { } prepared)
                                protection.Add(prepared);
                    }

                if (creationRoot is not null && !protection.Contains(creationRoot))
                {
                    var line = call.GetLocation().GetLineSpan();
                    failures.Add($"{line.Path}:{line.StartLinePosition.Line + 1}: {call}");
                }
                foreach (var local in locals)
                    Inspect(local, Bind(local.ParameterList.Parameters, origins, values), protection, stack);
                if (!origins.Any(origin => origin is not null))
                    continue;
                foreach (var helper in Helpers(call, method))
                    Inspect(helper, Bind(helper.ParameterList.Parameters, origins, new()), protection, stack);
            }
            stack.Remove(method);
        }

        IEnumerable<MethodDeclarationSyntax> Helpers(InvocationExpressionSyntax call, SyntaxNode method)
        {
            var containingType = method.Ancestors().OfType<TypeDeclarationSyntax>().First().Identifier.ValueText;
            var receiver = call.Expression is MemberAccessExpressionSyntax access && access.Expression is not ThisExpressionSyntax
                ? access.Expression.ToString().Split('.').Last() : containingType;
            return methods[(receiver, CallName(call))].Where(helper =>
                call.ArgumentList.Arguments.Count <= helper.ParameterList.Parameters.Count);
        }

        IEnumerable<LocalFunctionStatementSyntax> LocalHelpers(InvocationExpressionSyntax call, SyntaxNode method)
        {
            if (call.Expression is not SimpleNameSyntax)
                return [];
            if (!localsByMethod.TryGetValue(method, out var locals))
            {
                locals = Body(method).OfType<LocalFunctionStatementSyntax>().ToLookup(local => local.Identifier.ValueText);
                localsByMethod.Add(method, locals);
            }
            return locals[CallName(call)];
        }

        Dictionary<string, string> ReadValues(SyntaxNode method, IEnumerable<SyntaxNode> body,
            Dictionary<string, string> inputs, HashSet<SyntaxNode> stack)
        {
            var values = new Dictionary<string, string>(inputs, StringComparer.Ordinal);
            foreach (var node in body)
                if (node is VariableDeclaratorSyntax { Initializer.Value: { } expression } declaration &&
                    Origin(expression, method, values, stack) is { } root)
                    values[declaration.Identifier.ValueText] = root;
                else if (node is AssignmentExpressionSyntax { Left: IdentifierNameSyntax id } assignment &&
                    Origin(assignment.Right, method, values, stack) is { } assignedRoot)
                    values[id.Identifier.ValueText] = assignedRoot;
            return values;
        }

        string? RegisteredRoot(InvocationExpressionSyntax call, SyntaxNode method,
            Dictionary<string, string> values, HashSet<SyntaxNode> stack) =>
            call.Expression.ToString() is "GoalBuildRootIndex.RecordOwner" or "GoalBuildRootIndex.EnsureRecorded" &&
            call.ArgumentList.Arguments.Count >= 2 ? Origin(call.ArgumentList.Arguments[1].Expression, method, values, stack) : null;

        string? Origin(ExpressionSyntax expression, SyntaxNode method, Dictionary<string, string> values, HashSet<SyntaxNode> stack)
        {
            string? From(ExpressionSyntax value) => Origin(value, method, values, stack);
            switch (expression)
            {
                case IdentifierNameSyntax id:
                    return values.GetValueOrDefault(id.Identifier.ValueText);
                case ParenthesizedExpressionSyntax parentheses:
                    return From(parentheses.Expression);
                case PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                    return From(postfix.Operand);
                case ObjectCreationExpressionSyntax created when created.Type.ToString() is "DirectoryInfo" or "System.IO.DirectoryInfo":
                    return created.ArgumentList?.Arguments.FirstOrDefault() is { } argument ? From(argument.Expression) : null;
                case MemberAccessExpressionSyntax member when member.Name.Identifier.ValueText == "FullName":
                    return From(member.Expression);
                case InvocationExpressionSyntax call:
                    var args = call.ArgumentList.Arguments;
                    if (CallName(call) is "GoalRoot" or "GoalArtifactsPath" or "LeaseDirectory")
                        return args.FirstOrDefault()?.Expression.WithoutTrivia().ToString() ?? "<goals-folder>";
                    if (IsPathJoin(call))
                    {
                        var goalComponents = args.SkipWhile(arg => arg.Expression is not LiteralExpressionSyntax { Token.ValueText: "goals" }).ToArray();
                        if (goalComponents.Length != 0)
                            return goalComponents.ElementAtOrDefault(1)?.Expression.WithoutTrivia().ToString() ?? "<goals-folder>";
                    }
                    if (IsPathJoin(call) || call.Expression.ToString() is "Path.GetFullPath" or "Path.GetDirectoryName"
                        or "System.IO.Path.GetFullPath" or "System.IO.Path.GetDirectoryName")
                        return args.Select(arg => From(arg.Expression)).FirstOrDefault(origin => origin is not null);

                    // Follow a helper's returned path. A method receiving a goal-root argument
                    // may return a database path, boolean, receipt, or other independent value.
                    foreach (var helper in LocalHelpers(call, method).Where(local => ReturnsPath(local.ReturnType)))
                        if (ReturnedOrigin(helper, helper.ExpressionBody,
                                Bind(helper.ParameterList.Parameters, args.Select(arg => From(arg.Expression)).ToArray(), values), stack) is { } localRoot)
                            return localRoot;
                    foreach (var helper in Helpers(call, method).Where(candidate => ReturnsPath(candidate.ReturnType)))
                        if (ReturnedOrigin(helper, helper.ExpressionBody,
                                Bind(helper.ParameterList.Parameters, args.Select(arg => From(arg.Expression)).ToArray(), new()), stack) is { } helperRoot)
                            return helperRoot;
                    return null;
                default:
                    return null;
            }
        }

        string? ReturnedOrigin(SyntaxNode method, ArrowExpressionClauseSyntax? arrow,
            Dictionary<string, string> inputs, HashSet<SyntaxNode> stack)
        {
            if (!stack.Add(method)) return null;
            var body = Body(method, includeCallbacks: false);
            var values = ReadValues(method, body, inputs, stack);
            var returned = arrow is not null ? Origin(arrow.Expression, method, values, stack)
                : body.OfType<ReturnStatementSyntax>().Where(statement => statement.Expression is not null)
                    .Select(statement => Origin(statement.Expression!, method, values, stack)).FirstOrDefault(origin => origin is not null);
            stack.Remove(method);
            return returned;
        }
    }

    private static SyntaxNode[] Body(SyntaxNode method, bool includeCallbacks = true) =>
        method.DescendantNodes(node => node == method || node is not LocalFunctionStatementSyntax &&
            (includeCallbacks || node is not AnonymousFunctionExpressionSyntax)).ToArray();

    private static bool ReturnsPath(TypeSyntax type) => (type is NullableTypeSyntax nullable ? nullable.ElementType : type)
        .ToString() is "string" or "String" or "System.String" or "DirectoryInfo" or "System.IO.DirectoryInfo";

    private static Dictionary<string, string> Bind(SeparatedSyntaxList<ParameterSyntax> parameters, string?[] origins,
        Dictionary<string, string> captures)
    {
        var bindings = new Dictionary<string, string>(captures, StringComparer.Ordinal);
        for (var i = 0; i < Math.Min(parameters.Count, origins.Length); i++)
            if (origins[i] is { } origin) bindings[parameters[i].Identifier.ValueText] = origin;
        return bindings;
    }

    private static bool IsPathJoin(InvocationExpressionSyntax call)
    {
        if (call.Expression.ToString() is "Path.Combine" or "Path.Join" or "System.IO.Path.Combine" or "System.IO.Path.Join"
            or "global::System.IO.Path.Combine" or "global::System.IO.Path.Join")
            return true;

        if (call.Expression is not IdentifierNameSyntax { Identifier.ValueText: "Combine" or "Join" })
            return false;

        return call.Ancestors().SelectMany(node => node switch
        {
            CompilationUnitSyntax unit => unit.Usings,
            BaseNamespaceDeclarationSyntax ns => ns.Usings,
            _ => default
        }).Any(import => import.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)
            && import.Name?.ToString() is "System.IO.Path" or "global::System.IO.Path");
    }

    private static string CallName(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => ""
    };
}
