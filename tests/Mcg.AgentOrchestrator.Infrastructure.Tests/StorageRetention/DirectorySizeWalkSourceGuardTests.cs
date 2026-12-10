using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

// Parallel-safe: reads source and a fixture from the verified repository root.
public sealed class DirectorySizeWalkSourceGuardTests
{
    [Fact]
    public void Source_RecursiveSizeWalksUseEnumerationMetadata()
    {
        var source = Path.Combine(VerifiedRepositoryRoot.Find(), "src");
        var files = SourceFiles(source).ToArray();
        Assert.NotEmpty(files);
        Assert.Empty(FindViolations(files));
    }

    [Fact]
    public void Fixture_RecursiveSizeWalkWithPerEntryLengthProbe_IsReported()
    {
        var fixture = Path.Combine(VerifiedRepositoryRoot.Find(), "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests",
            "StorageRetention", "Fixtures", "PerEntrySizeWalkViolation.cs.txt");
        var violation = Assert.Single(FindViolations([fixture]));
        Assert.Equal("PerEntrySizeWalkViolation.Measure", violation.Method);
        Assert.Equal(fixture, violation.Path);
    }

    [Fact]
    public void Fixture_SeparateFileAndChildDirectoryLoops_AreReported()
    {
        const string source = """
            class Example
            {
                static long Measure(string root)
                {
                    long bytes = 0;
                    foreach (var path in Directory.EnumerateFiles(root))
                        bytes += new FileInfo(path).Length;
                    foreach (var child in Directory.EnumerateDirectories(root))
                        bytes += Measure(child);
                    return bytes;
                }
            }
            """;
        var violation = Assert.Single(FindViolations([CSharpSyntaxTree.ParseText(source)]));
        Assert.Equal("Example.Measure", violation.Method);
    }

    [Theory]
    [InlineData("if ((File.GetAttributes(file.FullName) & FileAttributes.ReparsePoint) == 0) total += file.Length;", true)]
    [InlineData("if ((File.GetAttributes(file.FullName) & FileAttributes.ReparsePoint) != 0) continue; total += file.Length;", true)]
    [InlineData("if ((file.Attributes & FileAttributes.ReparsePoint) == 0) total += file.Length;", false)]
    [InlineData("Log(File.GetAttributes(file.FullName)); total += file.Length;", false)]
    [InlineData("total += MeasureEntry(file);", true)]
    public void EntryAttributes_OnlyProbesThatAffectTheSizeAreReported(string loopBody, bool violation)
    {
        var source = $$"""
            class Example
            {
                static long Measure(string root)
                {
                    _ = File.GetAttributes(root);
                    long total = 0;
                    foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories))
                    {
                        {{loopBody}}
                    }
                    return total;
                }

                static void Log(FileAttributes attributes) { }
                static long MeasureEntry(FileInfo file)
                {
                    if ((File.GetAttributes(file.FullName) & FileAttributes.ReparsePoint) != 0)
                        return 0;
                    return file.Length;
                }
            }
            """;
        var found = FindViolations([CSharpSyntaxTree.ParseText(source)]);
        Assert.Equal(violation, found.Count != 0);
    }

    [Fact]
    public void Fixture_UnrelatedTraversalAndLengthTotal_AreAllowed()
    {
        const string source = """
            class Example
            {
                static long MeasureLabels(string root, string[] labels)
                {
                    long total = 0;
                    foreach (var label in labels)
                    {
                        InspectFiles(root);
                        total += label.Length;
                    }
                    return total;
                }

                static void InspectFiles(string root)
                {
                    foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                        _ = File.GetAttributes(file);
                }
            }
            """;
        Assert.Empty(FindViolations([CSharpSyntaxTree.ParseText(source)]));
    }

    [Fact]
    public void Fixture_RecursivePathTextLengthWithAttributeFilter_IsAllowed()
    {
        const string source = """
            class Example
            {
                static long MeasurePathText(string root)
                {
                    long total = 0;
                    foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                    {
                        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                            total += path.Length;
                    }
                    return total;
                }
            }
            """;
        Assert.Empty(FindViolations([CSharpSyntaxTree.ParseText(source)]));
    }

    private static IEnumerable<string> SourceFiles(string directory)
    {
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs", options))
            yield return file;
        foreach (var child in Directory.EnumerateDirectories(directory, "*", options))
        {
            if (Path.GetFileName(child) is "bin" or "obj") continue;
            foreach (var file in SourceFiles(child))
                yield return file;
        }
    }

    private static IReadOnlyList<Violation> FindViolations(IEnumerable<string> paths) =>
        FindViolations(paths.Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path)));

    private static IReadOnlyList<Violation> FindViolations(IEnumerable<SyntaxTree> trees)
    {
        // Group partial types across files and follow local, sibling and explicitly type-qualified helpers.
        var methods = trees.SelectMany(tree => tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
            .SelectMany(type => type.Members.OfType<MethodDeclarationSyntax>()
                .SelectMany(method => method.DescendantNodes().OfType<LocalFunctionStatementSyntax>()
                    .Select(local => new Method(type, local, local.Identifier.ValueText))
                    .Prepend(new Method(type, method, method.Identifier.ValueText))))
            .ToArray();
        var byType = methods.ToLookup(method => (method.TypeName, method.Name));
        var bySimpleType = methods.ToLookup(method => (method.Type.Identifier.ValueText, method.Name));
        var calls = methods.ToDictionary(method => method, method => InvokedHelpers(method, method.Nodes).ToArray());
        var violations = new List<Violation>();
        foreach (var method in methods)
        {
            if (method.TypeName == "Mcg.AgentOrchestrator.Infrastructure.DirectorySizeWalker") continue;
            var totals = method.Nodes.Where(IsTotal).ToArray();
            if (totals.Any(total => IsViolation(method, total, totals)))
            {
                var line = method.Declaration.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                violations.Add(new(method.Declaration.SyntaxTree.FilePath, line, $"{method.TypeName}.{method.Name}"));
            }
        }
        return violations;

        bool IsViolation(Method method, SyntaxNode total, SyntaxNode[] totals)
        {
            var inputs = LocalInputs(method, [total]).ToArray();
            var sizeHelpers = Reachable(InvokedHelpers(method, inputs), helper => InvokedHelpers(helper, ResultInputs(helper)))
                .ToArray();
            var sizeNodes = inputs.Concat(sizeHelpers.SelectMany(ResultInputs)).ToArray();
            var probesLength = UsesFileInfoLength(method, inputs) ||
                sizeHelpers.Any(helper => UsesFileInfoLength(helper, ResultInputs(helper)));
            if (!probesLength && !UsesEntryLength(method, inputs) &&
                !sizeHelpers.Any(helper => UsesEntryLength(helper, ResultInputs(helper))))
                return false;

            // The file loop and the recursive child loop can write to the same local in separate statements.
            var accumulator = Accumulator(total);
            var otherContributions = accumulator is null ? [] : totals.Where(candidate =>
                candidate != total && Accumulator(candidate) == accumulator).ToArray();
            var otherInputs = LocalInputs(method, otherContributions.Concat(otherContributions.SelectMany(Iterations))).ToArray();
            var ancestors = total.Ancestors().TakeWhile(node => node != method.Declaration).ToArray();
            var iterationInputs = LocalInputs(method, Iterations(total)).ToArray();
            var iterationHelpers = Reachable(InvokedHelpers(method, iterationInputs),
                helper => InvokedHelpers(helper, EnumerationResultInputs(helper))).ToArray();
            var walkHelpers = sizeHelpers.Concat(iterationHelpers).Distinct().ToArray();
            var walkNodes = sizeNodes.Concat(iterationInputs).Concat(otherInputs)
                .Concat(iterationHelpers.SelectMany(EnumerationResultInputs)).ToArray();
            if (!walkNodes.Any(IsDirectoryEnumeration)) return false;

            var recursive = walkNodes.Any(IsRecursiveOption) ||
                walkNodes.OfType<InvocationExpressionSyntax>().Any(call => Name(call.Expression) is
                    "TryPop" or "Pop" or "TryDequeue" or "Dequeue") ||
                InvokedHelpers(method, otherInputs).Contains(method) || walkHelpers.Contains(method) || walkHelpers.Any(helper =>
                    Reachable(calls[helper], callee => calls[callee]).Contains(helper));
            if (!recursive) return false;

            if (probesLength) return true;

            // A separate metadata read in the loop is harmless to the total unless it controls
            // which entries are counted. Follow conditions and the helpers that supply them.
            var conditions = ancestors.Any(IsLoopOrLambda) ? LocalInputs(method, EntryConditions(ancestors)).ToArray() : [];
            var conditionHelpers = Reachable(InvokedHelpers(method, conditions), candidate => calls[candidate]);
            var sizeConditions = sizeHelpers.Where(helper => helper != method).SelectMany(ResultConditions);
            return sizeNodes.Concat(conditions).Concat(sizeConditions).Concat(conditionHelpers.SelectMany(ResultInputs))
                .Concat(iterationInputs)
                .Concat(iterationHelpers.SelectMany(helper => EnumerationResultInputs(helper).Concat(ResultConditions(helper))))
                .Any(IsAttributeProbe);

            IEnumerable<SyntaxNode> Iterations(SyntaxNode contribution) => contribution.AncestorsAndSelf()
                .TakeWhile(node => node != method.Declaration).SelectMany(IterationInputs);
        }

        IEnumerable<Method> InvokedHelpers(Method caller, IEnumerable<SyntaxNode> nodes)
        {
            // An invocation or a method group supplied as a delegate (for example, Sum(ReadLength)).
            foreach (var node in nodes)
            {
                var expression = node switch
                {
                    InvocationExpressionSyntax call => call.Expression,
                    ArgumentSyntax { Expression: SimpleNameSyntax or MemberAccessExpressionSyntax } argument =>
                        argument.Expression,
                    _ => null
                };
                if (expression is null) continue;
                var name = Name(expression);
                var candidates = expression switch
                {
                    SimpleNameSyntax => byType[(caller.TypeName, name)],
                    MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } => byType[(caller.TypeName, name)],
                    MemberAccessExpressionSyntax member => bySimpleType[(Name(member.Expression), name)],
                    _ => []
                };
                foreach (var candidate in candidates)
                {
                    if (candidate.Declaration is MethodDeclarationSyntax || candidate.Owner == caller.Owner)
                        yield return candidate;
                }
            }
        }
    }

    private static IEnumerable<SyntaxNode> Results(Method method) =>
        method.Nodes.Where(node => node is ReturnStatementSyntax or ArrowExpressionClauseSyntax ||
            node.IsKind(SyntaxKind.YieldReturnStatement));

    private static IEnumerable<SyntaxNode> ResultInputs(Method method) => LocalInputs(method, Results(method));

    private static IEnumerable<SyntaxNode> EnumerationResultInputs(Method method) => LocalInputs(method,
        Results(method).SelectMany(result => result.AncestorsAndSelf().TakeWhile(node => node != method.Declaration)
            .SelectMany(IterationInputs).Prepend(result)));

    private static IEnumerable<SyntaxNode> ResultConditions(Method method) => LocalInputs(method,
        Results(method).SelectMany(result => EntryConditions(result.Ancestors().TakeWhile(node => node != method.Declaration))));

    private static VariableDeclaratorSyntax? Accumulator(SyntaxNode contribution)
    {
        var assignment = contribution as AssignmentExpressionSyntax ?? contribution.Parent as AssignmentExpressionSyntax;
        if (assignment?.Left is not IdentifierNameSyntax target) return null;

        return assignment.Ancestors().OfType<BlockSyntax>()
            .SelectMany(block => block.Statements.OfType<LocalDeclarationStatementSyntax>())
            .SelectMany(statement => statement.Declaration.Variables)
            .FirstOrDefault(variable => variable.Identifier.ValueText == target.Identifier.ValueText);
    }

    private static IEnumerable<SyntaxNode> LocalInputs(Method method, IEnumerable<SyntaxNode> roots)
    {
        var localValues = method.Nodes.OfType<VariableDeclaratorSyntax>()
            .Where(variable => variable.Initializer is not null).ToLookup(variable => variable.Identifier.ValueText);
        var pending = new Stack<SyntaxNode>(roots);
        var seen = new HashSet<SyntaxNode>();
        while (pending.TryPop(out var expression))
        {
            if (!seen.Add(expression)) continue;
            yield return expression;
            foreach (var child in expression.ChildNodes())
                pending.Push(child);
            if (expression is IdentifierNameSyntax identifier)
                foreach (var variable in localValues[identifier.Identifier.ValueText])
                    pending.Push(variable.Initializer!.Value);
        }
    }

    private static IEnumerable<SyntaxNode> IterationInputs(SyntaxNode node) => node switch
    {
        CommonForEachStatementSyntax loop => [loop.Expression],
        WhileStatementSyntax loop => [loop.Condition],
        DoStatementSyntax loop => [loop.Condition],
        ForStatementSyntax { Condition: { } condition } => [condition],
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call
            when Name(access) is "Sum" or "Aggregate" =>
            Name(access.Expression) == "Enumerable" && call.ArgumentList.Arguments.Count != 0
                ? [call.ArgumentList.Arguments[0].Expression] : [access.Expression],
        _ => []
    };

    private static IEnumerable<SyntaxNode> EntryConditions(IEnumerable<SyntaxNode> ancestors)
    {
        foreach (var node in ancestors)
        {
            if (IsLoopOrLambda(node)) yield break;
            if (node is IfStatementSyntax branch) yield return branch.Condition;
            if (node is ConditionalExpressionSyntax conditional) yield return conditional.Condition;
            if (node is StatementSyntax statement && statement.Parent is BlockSyntax block)
            {
                foreach (var guard in block.Statements.TakeWhile(previous => previous != statement).OfType<IfStatementSyntax>())
                {
                    var guardedStatement = guard.Statement is BlockSyntax { Statements.Count: 1 } body
                        ? body.Statements[0] : guard.Statement;
                    if (guardedStatement is ContinueStatementSyntax or BreakStatementSyntax or ReturnStatementSyntax or ThrowStatementSyntax)
                        yield return guard.Condition;
                }
            }
        }
    }

    private static IEnumerable<Method> Reachable(IEnumerable<Method> starts, Func<Method, IEnumerable<Method>> next)
    {
        var pending = new Stack<Method>(starts);
        var seen = new HashSet<Method>();
        while (pending.TryPop(out var method))
        {
            if (!seen.Add(method)) continue;
            yield return method;
            foreach (var callee in next(method))
                pending.Push(callee);
        }
    }

    private static bool IsTotal(SyntaxNode node) =>
        node.IsKind(SyntaxKind.AddAssignmentExpression) ||
        node is BinaryExpressionSyntax addition && addition.IsKind(SyntaxKind.AddExpression) &&
            addition.Ancestors().Any(parent => parent is AssignmentExpressionSyntax or ReturnStatementSyntax or ArrowExpressionClauseSyntax) ||
        node is InvocationExpressionSyntax call && Name(call.Expression) is "Sum" or "Aggregate";

    private static bool IsDirectoryEnumeration(SyntaxNode node) =>
        node is ObjectCreationExpressionSyntax creation && Name(creation.Type) == "FileSystemEnumerable" ||
        node is InvocationExpressionSyntax call && Name(call.Expression) is
            "EnumerateFiles" or "EnumerateDirectories" or "EnumerateFileSystemEntries" or "EnumerateFileSystemInfos" or
            "GetFiles" or "GetDirectories" or "GetFileSystemEntries" or "GetFileSystemInfos";

    private static bool IsRecursiveOption(SyntaxNode node) =>
        node is MemberAccessExpressionSyntax option && Name(option.Expression) == "SearchOption" &&
            Name(option) == "AllDirectories" ||
        node is AssignmentExpressionSyntax assignment && Name(assignment.Left) == "RecurseSubdirectories" &&
            assignment.Right.IsKind(SyntaxKind.TrueLiteralExpression);

    private static bool IsLoopOrLambda(SyntaxNode node) => node is CommonForEachStatementSyntax or ForStatementSyntax or
        WhileStatementSyntax or DoStatementSyntax or AnonymousFunctionExpressionSyntax;

    private static bool UsesFileInfoLength(Method method, IEnumerable<SyntaxNode> nodes) =>
        nodes.OfType<MemberAccessExpressionSyntax>().Where(member => Name(member) == "Length")
            .Any(member => LocalInputs(method, [member.Expression]).Any(node =>
                node is ObjectCreationExpressionSyntax creation && Name(creation.Type) == "FileInfo"));

    private static bool UsesEntryLength(Method method, IEnumerable<SyntaxNode> nodes)
    {
        var entryParameters = method.Declaration.ChildNodes().OfType<ParameterListSyntax>()
            .SelectMany(list => list.Parameters)
            .Where(parameter => parameter.Type is { } type && IsEntryType(type))
            .Select(parameter => parameter.Identifier.ValueText);
        foreach (var member in nodes.OfType<MemberAccessExpressionSyntax>())
        {
            if (Name(member) != "Length" || member.Expression is not IdentifierNameSyntax entry) continue;

            var name = entry.Identifier.ValueText;
            if (entryParameters.Contains(name) || member.Ancestors().OfType<ForEachStatementSyntax>().Any(loop =>
                    loop.Identifier.ValueText == name && (IsEntryType(loop.Type) || EnumeratesFileInfos(method, loop.Expression))))
                return true;
        }
        return false;
    }

    private static bool EnumeratesFileInfos(Method method, ExpressionSyntax expression) =>
        LocalInputs(method, [expression]).OfType<InvocationExpressionSyntax>().Any(call =>
            call.Expression is MemberAccessExpressionSyntax access && Name(access) is ("EnumerateFiles" or "GetFiles") &&
            LocalInputs(method, [access.Expression]).OfType<ObjectCreationExpressionSyntax>()
                .Any(creation => Name(creation.Type) == "DirectoryInfo"));

    private static bool IsEntryType(TypeSyntax type) => Name(type) is "FileInfo" or "FileSystemEntry";

    private static bool IsAttributeProbe(SyntaxNode node) =>
        node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } &&
        Name(access.Expression) == "File" && Name(access) == "GetAttributes";

    private static string Name(SyntaxNode node) => node switch
    {
        SimpleNameSyntax name => name.Identifier.ValueText,
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
        _ => string.Empty
    };

    private sealed record Violation(string Path, int Line, string Method);

    private sealed class Method(TypeDeclarationSyntax type, SyntaxNode declaration, string name)
    {
        internal TypeDeclarationSyntax Type { get; } = type;
        internal SyntaxNode Declaration { get; } = declaration;
        internal string Name { get; } = name;
        internal MethodDeclarationSyntax Owner { get; } = declaration.FirstAncestorOrSelf<MethodDeclarationSyntax>()!;
        internal SyntaxNode[] Nodes { get; } = declaration.DescendantNodes(node => node is not LocalFunctionStatementSyntax)
            .Where(node => node is not LocalFunctionStatementSyntax).ToArray();
        internal string TypeName { get; } = string.Join(".", type.AncestorsAndSelf().Reverse()
            .Select(node => node switch
            {
                TypeDeclarationSyntax enclosing => enclosing.Identifier.ValueText,
                BaseNamespaceDeclarationSyntax ns => ns.Name.ToString(),
                _ => null
            }).OfType<string>());
    }
}
