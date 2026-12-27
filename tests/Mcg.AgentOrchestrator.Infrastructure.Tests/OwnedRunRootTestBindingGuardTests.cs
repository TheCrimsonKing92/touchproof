using System.Xml.Linq;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

public sealed class OwnedRunRootTestBindingGuardTests
{
    private const string ProjectPath = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests";
    private static readonly HashSet<string> ManagerNames =
        [nameof(DotnetBuildEnvironmentManager), nameof(RootedDotnetBuildEnvironmentManager)];
    private static readonly HashSet<string> CreationMethods =
    [
        nameof(DotnetBuildEnvironmentManager.CreateAttempt),
        nameof(DotnetBuildEnvironmentManager.ResolveGoalEnvironment),
        nameof(DotnetBuildEnvironmentManager.CreateStableSlotAttempt),
        nameof(DotnetBuildEnvironmentManager.IsStableSlotExecutionLeaseAvailable),
        nameof(DotnetBuildEnvironmentManager.AcquireFirstAvailableStableSlotExecutionLock),
        nameof(DotnetBuildEnvironmentManager.TryAcquireFirstAvailableStableSlotExecutionLock)
    ];

    private static readonly IReadOnlyDictionary<(string Path, string Type), string> AllowList =
        new Dictionary<(string, string), string>
        {
            [($"{ProjectPath}/Acceptance/AcceptanceInvocationPipelineTests.cs",
                "Mcg.AgentOrchestrator.Infrastructure.Acceptance.Tests.AcceptanceInvocationPipelineTests")] =
                "The slot probe uses the dotnet subdirectory of a fresh GUID-named temp root, " +
                "which differs from the configured root. The default registrar rejects that foreign storage root.",
            [($"{ProjectPath}/OwnedRunRootStorageBindingTests.cs", nameof(OwnedRunRootStorageBindingTests))] =
                "The serial class gives repository-root resolution a fresh temporary repository for every fact, " +
                "including the controls that deliberately exercise the default registrar."
        };

    [Fact]
    public void Build_environment_creation_sources_have_private_registry_isolation()
    {
        var repository = VerifiedRepositoryRoot.Find();
        var project = Path.Combine(repository, ProjectPath);
        var snapshot = RepositorySourceSnapshotCache.Get(repository);
        var initializer = Path.GetFullPath(Path.Combine(project, nameof(AssemblyDotnetBuildStorageRootIsolation) + ".cs"));
        string[] LinkedPaths(string file)
        {
            var directory = Path.GetDirectoryName(file)!;
            return XDocument.Load(file).Descendants("Compile")
                .Select(element => (string?)element.Attribute("Include")).OfType<string>()
                .Select(include => Path.GetFullPath(include.Replace('\\', '/'), directory))
                .ToArray();
        }

        var nestedProjects = Directory.EnumerateFiles(project, "*.csproj", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(project, path).Replace('\\', '/'))
            .Where(path => path.Contains('/') && !SourceGuardFileFilter.WorkspaceAndReports.Excludes(path))
            .Select(path => (Prefix: path[..(path.LastIndexOf('/') + 1)], Links: LinkedPaths(Path.Combine(project, path))))
            .Select(item => (item.Prefix, item.Links, UsesBaseline: item.Links.Contains(initializer, StringComparer.OrdinalIgnoreCase)))
            .OrderByDescending(item => item.Prefix.Length).ToArray();
        var sources = snapshot.EnumerateFiles(project)
            .Select(path => (File: path, Relative: Path.GetRelativePath(project, path).Replace('\\', '/')))
            .Where(item => !SourceGuardFileFilter.WorkspaceAndReports.Excludes(item.Relative))
            .Select(item => (Tree: snapshot.GetSyntaxTree(item.File), Owner: nestedProjects.FirstOrDefault(
                nested => item.Relative.StartsWith(nested.Prefix, StringComparison.Ordinal))))
            .ToArray();
        var projectFile = Path.Combine(project, "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj");
        var mainTrees = sources.Where(source => source.Owner.Prefix is null).Select(source => source.Tree)
            .Concat(LinkedPaths(projectFile).Select(snapshot.GetSyntaxTree)).Distinct();
        // The initializer publishes BaselineRoot only after it has installed the private registrar.
        var hasBaselineBinding = AssemblyDotnetBuildStorageRootIsolation.BaselineRoot is not null;

        var compilation = LiveCompilation(repository);
        Assert.Equal(ReachableSourceTreeSelector.Select(mainTrees.ToArray()).Select(tree => Path.GetFullPath(tree.FilePath)),
            ProjectSourceCompilationCache.GetProjectTreePaths(compilation));
        var bindings = sources.Select(source => (source.Tree, source.Owner.Prefix is null || source.Owner.UsesBaseline));
        var mutators = FindRootMutators(compilation, hasBaselineBinding);
        foreach (var owner in nestedProjects.Where(item => item.UsesBaseline))
        {
            var owned = sources.Where(source => source.Owner.Prefix == owner.Prefix).Select(source => source.Tree);
            var trees = owned.Concat(owner.Links.Select(snapshot.GetSyntaxTree)).Distinct();
            mutators.UnionWith(FindRootMutators(trees, hasBaselineBinding));
        }
        var violations = FindViolations(bindings, mutators, hasBaselineBinding, AllowList);

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void Live_path_uses_the_setter_guard_project_compilation()
    {
        var repository = VerifiedRepositoryRoot.Find();
        Assert.Same(ProjectSourceCompilationCache.Get(repository), LiveCompilation(repository));
    }

    private static CSharpCompilation LiveCompilation(string repository) =>
        ProjectSourceCompilationCache.Get(repository);

    [Theory]
    [InlineData("CreateAttempt(null, \"unbound\")")]
    [InlineData("CreateStableSlotAttempt(0)")]
    [InlineData("ResolveGoalEnvironment(goalId)")]
    [InlineData("IsStableSlotExecutionLeaseAvailable(0)")]
    [InlineData("AcquireFirstAvailableStableSlotExecutionLock()")]
    [InlineData("TryAcquireFirstAvailableStableSlotExecutionLock()")]
    public void Synthetic_unbound_source_is_reported_as_violation(string call)
    {
        const string path = "Unbound.cs";
        var tree = CSharpSyntaxTree.ParseText(
            $$"""class Unbound { void Create() { DotnetBuildEnvironmentManager.{{call}}; } }""", path: path);
        var violation = Assert.Single(FindViolations([(tree, true)], new HashSet<string>(), false,
            new Dictionary<(string, string), string>()));
        Assert.StartsWith(path + ":", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void Captured_binding_does_not_protect_a_changed_configured_root()
    {
        const string path = "ChangedRoot.cs";
        var tree = CSharpSyntaxTree.ParseText("""
            using Mcg.AgentOrchestrator.Infrastructure;
            class ChangedRoot
            {
                [Fact]
                void Create()
                {
                    using var binding = PrivateOwnedRunRootBinding.Bind(
                        DotnetBuildEnvironmentManager.CaptureStorageRoot(), privateDirectory);
                    Environment.SetEnvironmentVariable("MCG_DOTNET_ISOLATED_ROOT", temporaryRoot);
                    DotnetBuildEnvironmentManager.CreateStableSlotAttempt(0);
                }
            }
            """, path: path);

        var violation = Assert.Single(FindViolations([(tree, true)], FindRootMutators([tree], hasBaselineBinding: true),
            hasBaselineBinding: true, allowList: new Dictionary<(string, string), string>()));
        Assert.StartsWith(path + ":", violation, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("otherRoot", false)]
    [InlineData("value", true)]
    public void Wrapped_root_change_requires_a_binding_for_the_root_it_sets(string boundRoot, bool isolated)
    {
        const string path = "WrappedRoot.cs";
        var binding = boundRoot.Length == 0 ? "" : $$"""
            if (name == DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable)
                _binding = PrivateOwnedRunRootBinding.Bind(new DotnetBuildStorageRoot({{boundRoot}}), privateDirectory);
            """;
        var tree = CSharpSyntaxTree.ParseText($$"""
            using Mcg.AgentOrchestrator.Infrastructure;
            class WrappedRoot
            {
                [Fact]
                public void Create()
                {
                    using var scope = Scopes.IsolatedDotnetRootScope();
                    DotnetBuildEnvironmentManager.CreateStableSlotAttempt(0);
                }
            }
            static class Scopes
            {
                private const string RootVariable = DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable;
                internal static EnvVarScope IsolatedDotnetRootScope() => new(RootVariable, "temporaryRoot");
            }
            sealed class EnvVarScope : IDisposable
            {
                private readonly IDisposable? _binding;
                public EnvVarScope(string name, string value)
                {
                    const string otherRoot = "otherRoot";
                    const string privateDirectory = "privateDirectory";
                    {{binding}}
                    Environment.SetEnvironmentVariable(name, value);
                }
                public void Dispose() => _binding?.Dispose();
            }
            """, path: path);

        var mutators = FindRootMutators([tree], hasBaselineBinding: true);
        var violations = FindViolations([(tree, true)], mutators, hasBaselineBinding: true,
            allowList: new Dictionary<(string, string), string>());
        if (isolated)
            Assert.Empty(violations);
        else
            Assert.Contains("WrappedRoot.Create", Assert.Single(violations), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("basePath: null, diagnostic: null", true)]
    public void Only_the_owned_fixture_constructor_replaces_the_bound_baseline(string arguments, bool changesRoot)
    {
        var tree = CSharpSyntaxTree.ParseText($$"""
            using Mcg.AgentOrchestrator.Infrastructure;
            class FixtureRoot
            {
                [Fact]
                public void Create()
                {
                    using var fixture = new IsolatedDotnetRootFixture({{arguments}});
                    DotnetBuildEnvironmentManager.CreateStableSlotAttempt(0);
                }
            }
            sealed class IsolatedDotnetRootFixture : IDisposable
            {
                public IsolatedDotnetRootFixture() { }
                public IsolatedDotnetRootFixture(string? basePath, Action<string>? diagnostic) { }
                public void Dispose() { }
            }
            """, path: "FixtureRoot.cs");

        var mutators = FindRootMutators([tree], hasBaselineBinding: true);
        var violations = FindViolations([(tree, true)], mutators, hasBaselineBinding: true,
            allowList: new Dictionary<(string, string), string>());
        if (changesRoot)
            Assert.Contains("FixtureRoot.Create", Assert.Single(violations), StringComparison.Ordinal);
        else
            Assert.Empty(violations);
    }

    [Theory]
    [InlineData("SetRoot(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable)", true)]
    [InlineData("Environment.GetEnvironmentVariable(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable)", false)]
    [InlineData("childStart.Environment.ContainsKey(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable)", false)]
    [InlineData("", false)]
    public void Passing_the_root_key_to_a_method_requires_isolation_unless_it_only_reads(string call, bool changesRoot)
    {
        var tree = CSharpSyntaxTree.ParseText($$"""
            using System.Diagnostics;
            using Mcg.AgentOrchestrator.Infrastructure;
            class MethodRoot
            {
                [Fact]
                public void Create()
                {
                    var childStart = new ProcessStartInfo();
                    {{call}};
                    DotnetBuildEnvironmentManager.CreateStableSlotAttempt(0);
                }
                private static void SetRoot(string name) => Environment.SetEnvironmentVariable(name, "temporaryRoot");
                private static void Unused() => SetRoot(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable);
            }
            """, path: "MethodRoot.cs");

        var mutators = FindRootMutators([tree], hasBaselineBinding: true);
        var violations = FindViolations([(tree, true)], mutators, hasBaselineBinding: true,
            allowList: new Dictionary<(string, string), string>());
        if (changesRoot)
            Assert.Contains("MethodRoot.Create", Assert.Single(violations), StringComparison.Ordinal);
        else
            Assert.Empty(violations);
    }

    [Fact]
    public void Reports_unbound_class_alongside_bound_and_allow_listed_classes()
    {
        const string path = "Mixed.cs";
        var tree = CSharpSyntaxTree.ParseText("""
            class Bound
            {
                void Create()
                {
                    using var binding = DotnetBuildEnvironmentManager.UseOwnedRunRootRegistrarFactory(_ => registry);
                    DotnetBuildEnvironmentManager.CreateStableSlotAttempt(0);
                }
            }
            class Isolated { void Create() { DotnetBuildEnvironmentManager.CreateStableSlotAttempt(0); } }
            class Unbound { void Create() { DotnetBuildEnvironmentManager.CreateStableSlotAttempt(0); } }
            """, path: path);
        var allowList = new Dictionary<(string, string), string>
        {
            [(path, "Isolated")] = "The synthetic fixture uses a private repository root.",
            [(path, "Unbound")] = " "
        };

        var violations = FindViolations([(tree, false)], new HashSet<string>(), false, allowList);

        Assert.Contains(violations, violation => violation.Contains("Unbound.Create", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("empty reason", StringComparison.Ordinal));
        Assert.Equal(2, violations.Count);
    }

    private static List<string> FindViolations(
        IEnumerable<(SyntaxTree Tree, bool UsesBaseline)> sources,
        IReadOnlySet<string> rootMutators,
        bool hasBaselineBinding,
        IReadOnlyDictionary<(string Path, string Type), string> allowList)
    {
        var violations = new List<string>();
        var usedAllowList = new HashSet<(string, string)>();
        foreach (var (tree, usesBaseline) in sources)
        {
            var path = tree.FilePath.Replace('\\', '/');
            var projectOffset = path.LastIndexOf(ProjectPath + "/", StringComparison.Ordinal);
            if (projectOffset >= 0)
                path = path[projectOffset..];
            var syntax = tree.GetRoot();
            var managerImports = syntax.DescendantNodes().OfType<UsingDirectiveSyntax>()
                .Where(import => import.Name is { } name && ManagerNames.Contains(name.ToString().Split('.').Last())).ToArray();
            foreach (var call in syntax.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (!IsCreation(call, managerImports))
                    continue;

                var type = ContainingType(call);
                var key = (path, type);
                if (allowList.TryGetValue(key, out var reason))
                {
                    usedAllowList.Add(key);
                    if (!string.IsNullOrWhiteSpace(reason))
                        continue;
                }
                var changesConfiguredRoot = rootMutators.Contains(type) ||
                    rootMutators.Any(mutator => type.StartsWith(mutator + "+", StringComparison.Ordinal));
                if (HasScopedBinding(call) || (usesBaseline && hasBaselineBinding && !changesConfiguredRoot))
                    continue;

                var method = call.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText;
                var line = tree.GetLineSpan(call.Span).StartLinePosition.Line + 1;
                violations.Add($"{path}:{line}: {type}.{method} creates a build environment without private registry isolation.");
            }
        }
        foreach (var (key, reason) in allowList)
        {
            if (string.IsNullOrWhiteSpace(reason))
                violations.Add($"{key.Path}: allow-list entry for {key.Type} has an empty reason.");
            else if (!usedAllowList.Contains(key))
                violations.Add($"{key.Path}: allow-list entry for {key.Type} is stale.");
        }
        return violations;
    }

    private static bool IsCreation(InvocationExpressionSyntax call, IReadOnlyList<UsingDirectiveSyntax> imports) =>
        call.Expression switch
        {
            MemberAccessExpressionSyntax member when CreationMethods.Contains(member.Name.Identifier.ValueText) =>
                ManagerNames.Contains(member.Expression.ToString().Split('.').Last()) ||
                imports.Any(import => import.Alias?.Name.Identifier.ValueText == member.Expression.ToString()),
            SimpleNameSyntax name when CreationMethods.Contains(name.Identifier.ValueText) =>
                imports.Any(import => import.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)),
            _ => false
        };

    private static HashSet<string> FindRootMutators(IEnumerable<SyntaxTree> trees, bool hasBaselineBinding) =>
        FindRootMutators(IsolatedRootSetterCollectionScanner.CreateCompilation(trees), hasBaselineBinding);

    internal static HashSet<string> FindRootMutators(CSharpCompilation compilation, bool hasBaselineBinding)
    {
        var rootKeyNames = compilation.SyntaxTrees.SelectMany(tree => tree.GetRoot().DescendantNodes()
                .OfType<VariableDeclaratorSyntax>().Where(variable => variable.Parent?.Parent is
                    FieldDeclarationSyntax { Modifiers: var modifiers } && modifiers.Any(SyntaxKind.ConstKeyword) ||
                    variable.Parent?.Parent is LocalDeclarationStatementSyntax { IsConst: true })
                .Where(variable => variable.Initializer is { } initializer &&
                    compilation.GetSemanticModel(tree).GetConstantValue(initializer.Value) is
                        { HasValue: true, Value: LaneIsolatedRootScanner.RootVariable })
                .Select(variable => variable.Identifier.ValueText))
            .ToHashSet(StringComparer.Ordinal);
        rootKeyNames.Add(nameof(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable));

        var fixtureTypeNames = compilation.SyntaxTrees.SelectMany(tree => tree.GetRoot()
                .DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>())
            .Where(import => import is { Alias: not null, Name: { } name } &&
                name.GetLastToken().ValueText == nameof(IsolatedDotnetRootFixture))
            .Select(import => import.Alias!.Name.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
        fixtureTypeNames.Add(nameof(IsolatedDotnetRootFixture));

        var setters = IsolatedRootSetterCollectionScanner.Scan(compilation, isAdditionalMutator: (model, node) => node switch
        {
            BaseObjectCreationExpressionSyntax creation when creation.ArgumentList?.Arguments.Count == 2 &&
                (creation is ImplicitObjectCreationExpressionSyntax || creation is ObjectCreationExpressionSyntax explicitCreation &&
                    fixtureTypeNames.Contains(explicitCreation.Type.GetLastToken().ValueText)) =>
                IsOwnedFixtureCreation(creation, model, hasBaselineBinding),
            ArgumentSyntax { Parent: ArgumentListSyntax { Parent: var call } } argument =>
                PassesRootKeyToWrapper(argument, call, model, rootKeyNames),
            _ => false
        });
        return setters.Collections.Keys.ToHashSet(StringComparer.Ordinal);
    }

    private static bool IsOwnedFixtureCreation(BaseObjectCreationExpressionSyntax creation, SemanticModel model,
        bool hasBaselineBinding)
    {
        if (model.GetSymbolInfo(creation).Symbol is not IMethodSymbol constructor ||
            constructor.ContainingType.ToDisplayString() != nameof(IsolatedDotnetRootFixture))
            return false;

        // The collection borrows the bound baseline. Its direct-owner fallback is unreachable in that mode.
        return !(hasBaselineBinding && creation.Parent is ConditionalExpressionSyntax conditional &&
            conditional.WhenFalse == creation && conditional.Condition is IsPatternExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: nameof(AssemblyDotnetBuildStorageRootIsolation.BaselineRoot) },
                Pattern: RecursivePatternSyntax { PropertyPatternClause.Subpatterns.Count: 0 }
            } && model.GetEnclosingSymbol(creation.SpanStart) is IMethodSymbol
            {
                Name: nameof(IsolatedDotnetRootFixture.CreateProcessSharedOwner),
                ContainingType.Name: nameof(IsolatedDotnetRootFixture)
            });
    }

    private static bool PassesRootKeyToWrapper(ArgumentSyntax argument, SyntaxNode? call, SemanticModel model,
        IReadOnlySet<string> rootKeyNames)
    {
        var key = argument.Expression switch
        {
            LiteralExpressionSyntax literal => literal.Token.ValueText == LaneIsolatedRootScanner.RootVariable,
            SimpleNameSyntax name => rootKeyNames.Contains(name.Identifier.ValueText),
            MemberAccessExpressionSyntax member => rootKeyNames.Contains(member.Name.Identifier.ValueText),
            _ => false
        };
        if (!key || call is not (InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax) ||
            model.GetConstantValue(argument.Expression) is not { HasValue: true, Value: LaneIsolatedRootScanner.RootVariable })
            return false;

        if (call is InvocationExpressionSyntax invocation)
        {
            if (invocation.Expression.ToString() == "nameof" ||
                model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method &&
                method.ContainingType.ToDisplayString() == "System.Environment" &&
                method.Name is "GetEnvironmentVariable" or "SetEnvironmentVariable")
                return false;

            if (invocation.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ContainsKey", Expression: var receiver } &&
                model.GetSymbolInfo(receiver).Symbol is IPropertySymbol { Name: "Environment" } property &&
                property.ContainingType.ToDisplayString() == "System.Diagnostics.ProcessStartInfo")
                return false;
        }

        return call is not BaseObjectCreationExpressionSyntax creation || !WrapperBindsConfiguredRoot(creation, argument, model);
    }

    private static bool WrapperBindsConfiguredRoot(BaseObjectCreationExpressionSyntax creation, ArgumentSyntax argument,
        SemanticModel model)
    {
        if (model.GetOperation(creation) is not IObjectCreationOperation { Constructor: { } constructor } wrapper ||
            wrapper.Arguments.FirstOrDefault(item => item.Syntax.Span == argument.Span)?.Parameter is not { } key ||
            constructor.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not ConstructorDeclarationSyntax { Body: { } body })
            return false;

        var wrapperModel = model.Compilation.GetSemanticModel(body.SyntaxTree);
        var setters = body.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(call => call.Expression.ToString().EndsWith("SetEnvironmentVariable", StringComparison.Ordinal))
            .Select(call => wrapperModel.GetOperation(call)).OfType<IInvocationOperation>()
            .Where(call => call.TargetMethod.Name == "SetEnvironmentVariable" &&
                call.TargetMethod.ContainingType.ToDisplayString() == "System.Environment").ToArray();
        if (setters is not [var setter] || setter.Syntax.Parent is not ExpressionStatementSyntax statement ||
            statement.Parent != body ||
            setter.Arguments.FirstOrDefault(item => item.Parameter?.Ordinal == 0)?.Value is not IParameterReferenceOperation setKey ||
            setKey.Parameter.Name != key.Name ||
            setter.Arguments.FirstOrDefault(item => item.Parameter?.Ordinal == 1)?.Value is not IParameterReferenceOperation setRoot)
            return false;

        // The constructor must retain a binding for the exact value before publishing it as the configured root.
        return body.Statements.TakeWhile(prior => prior.SpanStart < statement.SpanStart).Any(prior =>
        {
            if (prior is IfStatementSyntax { Condition: BinaryExpressionSyntax condition } conditional &&
                condition.IsKind(SyntaxKind.EqualsExpression) && condition.Left.ToString() == key.Name &&
                wrapperModel.GetConstantValue(condition.Right) is { HasValue: true, Value: LaneIsolatedRootScanner.RootVariable })
                prior = conditional.Statement is BlockSyntax { Statements: [var only] } ? only : conditional.Statement;

            return prior is ExpressionStatementSyntax
            {
                Expression: AssignmentExpressionSyntax { Right: InvocationExpressionSyntax bind } assignment
            } && assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
                wrapperModel.GetSymbolInfo(assignment.Left).Symbol is IFieldSymbol { IsStatic: false } &&
                bind.Expression.ToString() == "PrivateOwnedRunRootBinding.Bind" &&
                bind.ArgumentList.Arguments is [
                    { Expression: ObjectCreationExpressionSyntax { Type: var storageType, ArgumentList.Arguments: [var root] } }, _] &&
                storageType.ToString() == nameof(DotnetBuildStorageRoot) && root.Expression.IsEquivalentTo(setRoot.Syntax);
        });
    }

    private static string ContainingType(SyntaxNode node)
    {
        var declarations = node.Ancestors().Reverse().ToArray();
        var namespaces = declarations.OfType<BaseNamespaceDeclarationSyntax>().Select(space => space.Name.ToString());
        var types = declarations.OfType<TypeDeclarationSyntax>().Select(type => type.Identifier.ValueText);
        return string.Join('.', namespaces.Append(string.Join('+', types)));
    }

    private static bool HasScopedBinding(InvocationExpressionSyntax call)
    {
        var storageRoot = call.ArgumentList.Arguments.FirstOrDefault(argument =>
            argument.NameColon?.Name.Identifier.ValueText == "storageRoot")?.Expression.ToString();
        foreach (var block in call.Ancestors().OfType<BlockSyntax>())
        {
            var preceding = block.Statements.Where(statement => statement.Span.End <= call.SpanStart);
            foreach (var declaration in preceding.OfType<LocalDeclarationStatementSyntax>())
            {
                foreach (var initializer in declaration.Declaration.Variables.Select(variable => variable.Initializer?.Value)
                    .OfType<InvocationExpressionSyntax>())
                {
                    var arguments = initializer.ArgumentList.Arguments;
                    if (initializer.Expression.ToString() == "DotnetBuildEnvironmentManager.SetOwnedRunRootRegistrarForTests" &&
                        arguments is [var root, { Expression: ObjectCreationExpressionSyntax registrar }] &&
                        registrar.Type.ToString() == nameof(OwnedRunRootRegistry) && root.Expression.ToString() == storageRoot &&
                        block.Statements.FirstOrDefault(statement => statement.Span.Contains(call.Span)) is TryStatementSyntax attempt &&
                        attempt.Block.Span.Contains(call.Span) && declaration.Span.End <= attempt.SpanStart)
                        return true;

                    if (!declaration.UsingKeyword.IsKind(SyntaxKind.UsingKeyword))
                        continue;
                    if (initializer.Expression.ToString() == "DotnetBuildEnvironmentManager.UseOwnedRunRootRegistrarFactory")
                        return true;
                    // An implicit root is resolved again at creation and may have changed since binding.
                    if (initializer.Expression.ToString() == "PrivateOwnedRunRootBinding.Bind" &&
                        arguments is [var boundRoot, _] && boundRoot.Expression.ToString() == storageRoot)
                        return true;
                }
            }
        }
        return false;
    }
}
