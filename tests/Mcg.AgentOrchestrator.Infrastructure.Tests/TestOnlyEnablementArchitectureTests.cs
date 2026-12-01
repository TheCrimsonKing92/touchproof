// Parallel-safe: immutable source snapshot, read-only baseline and in-memory fixtures.
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

public sealed class TestOnlyEnablementArchitectureTests
{
    private const string BaselinePath =
        "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/TestOnlyEnablementBaseline.txt";
    private const string FixtureKey = "src/Switches.cs|Feature|Run(bool)|enabled";
    private const string FixtureSource =
        "public static class Feature { public static void Run(bool enabled = false) {} }";

    [Fact]
    public void Repository_test_only_enablement_matches_the_shrinking_baseline()
    {
        var root = VerifiedRepositoryRoot.Find();
        var baseline = File.ReadAllLines(Path.Combine(root, BaselinePath));
        var offenders = Scanner.ScanRepository(root);
        var failures = Validate(offenders, baseline);

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures) +
            $"{Environment.NewLine}Current offender keys:{Environment.NewLine}" +
            string.Join(Environment.NewLine, offenders.Keys.Order(StringComparer.Ordinal)));
    }

    [Fact]
    public void Unlisted_switch_reports_test_call_even_with_production_default_call()
    {
        var offenders = Fixture("Feature.Run(false); Feature.Run();");
        var failure = Assert.Single(Validate(offenders, []));

        Assert.Equal($"Unlisted: {FixtureKey} test-only call sites: tests/Caller.cs:1", failure);
    }

    [Fact]
    public void A_non_test_nonconstant_caller_clears_the_offense()
    {
        Assert.Empty(Validate(Fixture("bool live = true; Feature.Run(live);"), []));
    }

    [Fact]
    public void A_baseline_entry_with_live_enablement_must_be_removed()
    {
        var failure = Assert.Single(Validate(Fixture("Feature.Run(true);"), [FixtureKey]));

        Assert.Equal($"Stale: {FixtureKey} is no longer an offender. Delete it from {BaselinePath}.", failure);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("Feature.Outer(true);", false)]
    public void Forwards_follow_the_original_caller_through_a_cycle(string live, bool testOnly)
    {
        const string source = """
            public static class Feature
            {
                public static void Outer(bool enabled = false) => Inner(enabled);
                private static void Inner(bool relay = false) => Outer(relay);
            }
            """;
        var offenders = Scanner.ScanFixture(
            ("src/Switches.cs", source),
            ("src/Caller.cs", $"class Live {{ void Call() {{ {live} }} }}"),
            ("tests/Caller.cs", "class Test { void Call(bool enabled) => Feature.Outer(enabled); }"));

        Assert.Equal(testOnly ? 2 : 0, offenders.Count);
        Assert.All(offenders.Values, sites => Assert.Equal("tests/Caller.cs:1", Assert.Single(sites)));
    }

    [Fact]
    public void Enum_values_bind_to_their_overload_and_only_nondefault_values_count()
    {
        const string source = """
            [System.Flags]
            public enum Mode { None = 0, A = 1, AliasA = A, B = 2 }
            public static class Feature
            {
                public static void Run(Mode mode = Mode.A) {}
                public static void Run(int value, Mode mode = Mode.A) {}
            }
            """;
        var offenders = Scanner.ScanFixture(
            ("src/Switches.cs", source),
            ("src/Caller.cs", "class Live { void Call() { Feature.Run(Mode.AliasA); Feature.Run(0, Mode.B); } }"),
            ("tests/Caller.cs", "class Test { void Call() => Feature.Run(mode: Mode.A | Mode.B); }"));

        var failure = Assert.Single(Validate(offenders, []));
        Assert.Equal("Unlisted: src/Switches.cs|Feature|Run(Mode)|mode test-only call sites: tests/Caller.cs:1", failure);
    }

    [Fact]
    public void Constructor_delegate_indexer_and_local_function_calls_are_bound()
    {
        const string source = """
            public delegate void Toggle(bool enabled = false);
            public class Feature
            {
                public Feature(bool enabled = false) {}
                public int this[int index, bool enabled = false] => 0;
                public void Method(bool enabled = false)
                {
                    static void Local(bool relay = false) {}
                    Local(enabled);
                }
            }
            """;
        var offenders = Scanner.ScanFixture(("src/Feature.cs", source), ("tests/Caller.cs", """
            class Test
            {
                void Call(Toggle toggle)
                {
                    Feature feature = new(true);
                    _ = feature[0, enabled: true];
                    toggle(enabled: true);
                    feature.Method(true);
                }
            }
            """));

        Assert.Equal(5, offenders.Count);
        Assert.Equal("tests/Caller.cs:5", Assert.Single(offenders["src/Feature.cs|Feature|.ctor(bool)|enabled"]));
        Assert.Equal("tests/Caller.cs:6", Assert.Single(offenders["src/Feature.cs|Feature|this[int,bool]|enabled"]));
        Assert.Equal("tests/Caller.cs:7", Assert.Single(offenders["src/Feature.cs|Toggle|Invoke(bool)|enabled"]));
        Assert.Equal("tests/Caller.cs:8", Assert.Single(offenders["src/Feature.cs|Feature|Method(bool)|enabled"]));
        Assert.Equal("tests/Caller.cs:8", Assert.Single(offenders["src/Feature.cs|Feature|Method(bool)>Local@0(bool)|relay"]));
    }

    private static Dictionary<string, string[]> Fixture(string liveCalls) => Scanner.ScanFixture(
        ("src/Switches.cs", FixtureSource),
        ("src/Caller.cs", $"class Live {{ void Call() {{ {liveCalls} }} }}"),
        ("tests/Caller.cs", "class Test { void Call() => Feature.Run(enabled: true); }"));

    private static List<string> Validate(Dictionary<string, string[]> offenders, string[] baseline)
    {
        var failures = new List<string>();
        var listed = baseline.ToHashSet(StringComparer.Ordinal);
        if (listed.Count != baseline.Length || baseline.Any(string.IsNullOrWhiteSpace) ||
            !baseline.SequenceEqual(baseline.Order(StringComparer.Ordinal)))
            failures.Add($"{BaselinePath} must contain unique keys in ordinal order, one per line.");
        foreach (var key in listed.Except(offenders.Keys).Order(StringComparer.Ordinal))
            failures.Add($"Stale: {key} is no longer an offender. Delete it from {BaselinePath}.");
        foreach (var key in offenders.Keys.Except(listed).Order(StringComparer.Ordinal))
            failures.Add($"Unlisted: {key} test-only call sites: {string.Join(", ", offenders[key])}");
        return failures;
    }

    private sealed class Scanner
    {
        private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
            .WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted);
        private static readonly SyntaxTree GlobalUsings = CSharpSyntaxTree.ParseText("""
            global using System;
            global using System.Collections.Generic;
            global using System.IO;
            global using System.Linq;
            global using System.Net.Http;
            global using System.Threading;
            global using System.Threading.Tasks;
            """);
        private static readonly SyntaxTree TestUsings = CSharpSyntaxTree.ParseText("global using Xunit;");
        private readonly Dictionary<(SyntaxTree Tree, TextSpan Span), Candidate> candidates = new();
        private readonly Dictionary<string, List<ArgumentSlot>> methodSlots = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<ArgumentSlot>> constructorSlotsByType = new(StringComparer.Ordinal);
        private readonly List<ArgumentSlot> constructorSlots = [];
        private readonly List<ArgumentSlot> delegateSlots = [];
        private readonly List<ArgumentSlot> indexerSlots = [];

        private readonly record struct ArgumentSlot(string Name, int Position, bool Extension, object? Default);

        internal static Dictionary<string, string[]> ScanRepository(string root)
        {
            var snapshot = RepositorySourceSnapshotCache.Get(root);
            var projectsByDirectory = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var sources = snapshot.Files.Where(IsIncluded)
                .Select(path => snapshot.GetSyntaxTree(path).WithFilePath(path))
                .Concat(OtherSources(root))
                .Where(tree => !tree.GetRoot().GetLeadingTrivia().ToFullString()
                    .Contains("<auto-generated", StringComparison.OrdinalIgnoreCase))
                .ToLookup(tree => ProjectFor(Path.GetDirectoryName(Path.Combine(root, tree.FilePath))!));
            var production = sources.Where(project => project.Any(IsProduction)).ToArray();
            var byProjectPath = production.ToDictionary(project => project.Key, StringComparer.OrdinalIgnoreCase);
            var compilations = new Dictionary<string, CSharpCompilation>(StringComparer.OrdinalIgnoreCase);
            var productionNames = production.Select(project => AssemblyName(project.Key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var references = SharedTestSourcesCompilation.Base.References
                .Where(reference => Path.GetFileNameWithoutExtension(reference.Display) is not { } name ||
                    !productionNames.Contains(name))
                .ToArray();
            var scanner = new Scanner();

            foreach (var project in production)
                scanner.ReadDeclarations(BuildProduction(project.Key), project.Where(IsProduction));
            foreach (var project in sources)
            {
                var compilation = byProjectPath.ContainsKey(project.Key) ? BuildProduction(project.Key) :
                    Compilation(AssemblyName(project.Key), project, ReferencesFor(project.Key)
                        .Concat(production.Select(source => BuildProduction(source.Key).ToMetadataReference())),
                        project.Any(tree => IsTest(tree.FilePath)));
                scanner.ReadCallers(compilation, project);
            }
            return scanner.Offenders();

            CSharpCompilation BuildProduction(string projectPath)
            {
                if (compilations.TryGetValue(projectPath, out var existing)) return existing;
                var dependencies = ProductionDependencies(projectPath, new HashSet<string>(StringComparer.OrdinalIgnoreCase))
                    .Select(path => BuildProduction(path).ToMetadataReference());
                return compilations[projectPath] = Compilation(AssemblyName(projectPath), byProjectPath[projectPath],
                    ReferencesFor(projectPath).Concat(dependencies), false);
            }

            IEnumerable<MetadataReference> ReferencesFor(string projectPath) => references.Where(reference =>
                !string.Equals(AssemblyName(projectPath), Path.GetFileNameWithoutExtension(reference.Display),
                    StringComparison.OrdinalIgnoreCase));

            IEnumerable<string> ProductionDependencies(string projectPath, HashSet<string> visited)
            {
                foreach (var path in ProjectReferences(projectPath))
                {
                    if (!byProjectPath.ContainsKey(path) || !visited.Add(path)) continue;
                    yield return path;
                    foreach (var dependency in ProductionDependencies(path, visited)) yield return dependency;
                }
            }

            string ProjectFor(string directory)
            {
                if (projectsByDirectory.TryGetValue(directory, out var project)) return project;
                return projectsByDirectory[directory] = Directory.EnumerateFiles(directory, "*.csproj").SingleOrDefault() ??
                    (directory == root ? "" : ProjectFor(Path.GetDirectoryName(directory)!));
            }
        }

        internal static Dictionary<string, string[]> ScanFixture(params (string Path, string Text)[] files)
        {
            var trees = files.Select(file => CSharpSyntaxTree.ParseText(file.Text, path: file.Path)).ToArray();
            var compilation = Compilation("Fixture", trees, SharedTestSourcesCompilation.Base.References, false);
            var scanner = new Scanner();
            scanner.ReadDeclarations(compilation, trees.Where(IsProduction));
            scanner.ReadCallers(compilation, trees);
            return scanner.Offenders();
        }

        private static CSharpCompilation Compilation(string name, IEnumerable<SyntaxTree> trees,
            IEnumerable<MetadataReference> references, bool tests) =>
            CSharpCompilation.Create(name, trees.Append(GlobalUsings).Concat(tests ? [TestUsings] : []), references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true,
                    metadataImportOptions: MetadataImportOptions.All));

        private static IEnumerable<string> ProjectReferences(string projectPath) =>
            projectPath.Length == 0 ? [] : XDocument.Load(projectPath).Descendants("ProjectReference")
                .Select(element => (string?)element.Attribute("Include"))
                .OfType<string>()
                .Select(path => Path.GetFullPath(path.Replace('\\', '/'), Path.GetDirectoryName(projectPath)!));

        private static string AssemblyName(string path) =>
            path.Length == 0 ? "RepositorySources" : Path.GetFileNameWithoutExtension(path);

        private static bool IsProduction(SyntaxTree tree) => tree.FilePath.StartsWith("src/", StringComparison.Ordinal);
        private static bool IsTest(string path) => path.StartsWith("tests/", StringComparison.OrdinalIgnoreCase);

        private static bool IsIncluded(string path) =>
            !SourceGuardFileFilter.WorkspaceAndReports.Excludes(path) &&
            !path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase);

        private static IEnumerable<SyntaxTree> OtherSources(string root)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.TryPop(out var directory))
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*.cs"))
                {
                    var path = Path.GetRelativePath(root, file).Replace('\\', '/');
                    if (IsIncluded(path)) yield return CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: path);
                }
                foreach (var child in Directory.EnumerateDirectories(directory))
                {
                    var name = Path.GetFileName(child);
                    if (child == Path.Combine(root, "src") || child == Path.Combine(root, "tests") ||
                        name.StartsWith('.') || name == "artifacts" || !IsIncluded(name) ||
                        (File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                    pending.Push(child);
                }
            }
        }

        private void ReadDeclarations(CSharpCompilation compilation, IEnumerable<SyntaxTree> trees)
        {
            foreach (var tree in trees)
            {
                var error = tree.GetDiagnostics().FirstOrDefault(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
                if (error is not null) throw new InvalidDataException($"Cannot scan {tree.FilePath}: {error}");
                var model = compilation.GetSemanticModel(tree);
                foreach (var syntax in tree.GetRoot().DescendantNodes().OfType<ParameterSyntax>())
                {
                    if (syntax.Default is null || model.GetDeclaredSymbol(syntax) is not IParameterSymbol parameter ||
                        !parameter.HasExplicitDefaultValue || !IsEligible(parameter)) continue;
                    var candidate = new Candidate(DeclarationKey(tree.FilePath, parameter), parameter.ExplicitDefaultValue);
                    candidates.Add((tree, syntax.Span), candidate);
                    var slots = parameter.ContainingSymbol switch
                    {
                        IMethodSymbol { MethodKind: MethodKind.Constructor } method =>
                            SlotsFor(constructorSlotsByType, method.ContainingType.Name),
                        IMethodSymbol { MethodKind: MethodKind.DelegateInvoke } => delegateSlots,
                        IMethodSymbol method => SlotsFor(methodSlots, method.Name),
                        _ => indexerSlots
                    };
                    var slot = new ArgumentSlot(parameter.Name, parameter.Ordinal,
                        parameter.ContainingSymbol is IMethodSymbol { IsExtensionMethod: true }, candidate.Default);
                    slots.Add(slot);
                    if (parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor })
                        constructorSlots.Add(slot);
                }
            }
        }

        private static List<ArgumentSlot> SlotsFor(Dictionary<string, List<ArgumentSlot>> byName, string name)
        {
            if (!byName.TryGetValue(name, out var slots)) byName.Add(name, slots = []);
            return slots;
        }

        private static bool IsEligible(IParameterSymbol parameter) =>
            parameter.Type.SpecialType == SpecialType.System_Boolean ||
            parameter.Type.TypeKind == TypeKind.Enum && parameter.Type.GetMembers().OfType<IFieldSymbol>()
                .Any(field => field.HasConstantValue && !Equals(field.ConstantValue, parameter.ExplicitDefaultValue));

        private void ReadCallers(CSharpCompilation compilation, IEnumerable<SyntaxTree> trees)
        {
            var globalAliases = compilation.SyntaxTrees
                .SelectMany(tree => ((CompilationUnitSyntax)tree.GetRoot()).Usings)
                .Where(directive => !directive.GlobalKeyword.IsKind(SyntaxKind.None) && directive.Alias is not null)
                .Select(directive => directive.Alias!.Name.Identifier.ValueText).ToArray();
            foreach (var tree in trees)
            {
                var root = tree.GetRoot();
                var aliases = root.DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                    .OfType<UsingDirectiveSyntax>()
                    .Where(directive => directive.Alias is not null)
                    .Select(directive => directive.Alias!.Name.Identifier.ValueText)
                    .Concat(globalAliases).ToHashSet(StringComparer.Ordinal);
                SemanticModel? model = null;
                foreach (var node in root.DescendantNodes())
                {
                    if (!HasArguments(node, aliases)) continue;
                    model ??= compilation.GetSemanticModel(tree);
                    if (node is InvocationExpressionSyntax invocation &&
                        model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method &&
                        !(method.ReducedFrom ?? method).Parameters.Any(parameter =>
                            parameter.HasExplicitDefaultValue && Find(parameter) is not null))
                        continue;
                    var operation = model.GetOperation(node);
                    if (operation is IAttributeOperation attribute) operation = attribute.Operation;
                    var arguments = operation switch
                    {
                        IInvocationOperation call => call.Arguments,
                        IObjectCreationOperation creation => creation.Arguments,
                        IPropertyReferenceOperation property => property.Arguments,
                        _ => []
                    };
                    foreach (var argument in arguments)
                        RecordArgument(argument, node.GetLocation());
                }
            }
        }

        private bool HasArguments(SyntaxNode node, HashSet<string> aliases)
        {
            return node switch
            {
                InvocationExpressionSyntax call => IncludesSlot(call.ArgumentList.Arguments, delegateSlots) ||
                    methodSlots.TryGetValue(CalleeName(call.Expression), out var slots) &&
                    IncludesSlot(call.ArgumentList.Arguments, slots),
                ObjectCreationExpressionSyntax creation => creation.ArgumentList is { } arguments &&
                    IncludesSlot(arguments.Arguments, ConstructorSlots(TypeName(creation.Type), aliases)),
                ImplicitObjectCreationExpressionSyntax creation =>
                    IncludesSlot(creation.ArgumentList.Arguments, constructorSlots),
                ConstructorInitializerSyntax initializer => IncludesSlot(initializer.ArgumentList.Arguments, constructorSlots),
                PrimaryConstructorBaseTypeSyntax initializer => IncludesSlot(initializer.ArgumentList.Arguments, constructorSlots),
                ElementAccessExpressionSyntax indexer => IncludesSlot(indexer.ArgumentList.Arguments, indexerSlots),
                ElementBindingExpressionSyntax indexer => IncludesSlot(indexer.ArgumentList.Arguments, indexerSlots),
                ImplicitElementAccessSyntax indexer => IncludesSlot(indexer.ArgumentList.Arguments, indexerSlots),
                AttributeSyntax attribute => attribute.ArgumentList?.Arguments.Count > 0 &&
                    (ConstructorSlots(TypeName(attribute.Name), aliases).Count > 0 ||
                    constructorSlotsByType.ContainsKey(TypeName(attribute.Name) + "Attribute")),
                _ => false
            };
        }

        private List<ArgumentSlot> ConstructorSlots(string? type, HashSet<string> aliases)
        {
            if (type is null || aliases.Contains(type)) return constructorSlots;
            return constructorSlotsByType.TryGetValue(type, out var slots) ? slots : [];
        }

        private static string? TypeName(TypeSyntax type) => type switch
        {
            SimpleNameSyntax name => name.Identifier.ValueText,
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax qualified => qualified.Name.Identifier.ValueText,
            _ => null
        };

        private static bool IncludesSlot(SeparatedSyntaxList<ArgumentSyntax> arguments, List<ArgumentSlot> slots)
        {
            if (arguments.Count == 0 || slots.Count == 0) return false;
            foreach (var slot in slots)
            {
                for (var position = 0; position < arguments.Count; position++)
                {
                    var argument = arguments[position];
                    // Named arguments bind by name. An extension receiver can be outside the list.
                    var matches = argument.NameColon is { } named
                        ? named.Name.Identifier.ValueText == slot.Name
                        : slot.Position == position || slot.Extension && slot.Position == position + 1;
                    if (!matches) continue;
                    if (slot.Default is bool defaultValue && argument.Expression.IsKind(
                        defaultValue ? SyntaxKind.TrueLiteralExpression : SyntaxKind.FalseLiteralExpression)) continue;
                    return true;
                }
            }
            return false;
        }

        private static string CalleeName(ExpressionSyntax expression) => expression switch
        {
            SimpleNameSyntax name => name.Identifier.ValueText,
            MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
            MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
            _ => ""
        };

        private void RecordArgument(IArgumentOperation argument, Location location)
        {
            if (argument.IsImplicit || Find(argument.Parameter) is not { } target) return;
            var value = argument.Value;
            if (value.ConstantValue.HasValue && Equals(value.ConstantValue.Value, target.Default)) return;
            if (value.Syntax is IdentifierNameSyntax && value is IParameterReferenceOperation parameter &&
                Find(parameter.Parameter) is { } forwarded)
            {
                target.Forwards.Add(forwarded);
                return;
            }

            var span = location.GetLineSpan();
            target.Callers.Add($"{span.Path}:{span.StartLinePosition.Line + 1}");
        }

        private Candidate? Find(IParameterSymbol? parameter)
        {
            if (parameter is null) return null;
            var original = parameter.OriginalDefinition;
            if (original.ContainingSymbol is IMethodSymbol { ReducedFrom: { } extension })
                original = extension.OriginalDefinition.Parameters[original.Ordinal + 1];
            foreach (var reference in original.DeclaringSyntaxReferences)
                if (candidates.TryGetValue((reference.SyntaxTree, reference.Span), out var candidate))
                    return candidate;
            return null;
        }

        private Dictionary<string, string[]> Offenders()
        {
            if (candidates.Count == 0) throw new InvalidDataException("No optional bool or enum parameters were scanned.");
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var offenders = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var candidate in candidates.Values)
            {
                if (!keys.Add(candidate.Key)) throw new InvalidDataException($"Duplicate declaration key: {candidate.Key}");
                var callers = Callers(candidate, []).Distinct(StringComparer.Ordinal).ToArray();
                if (callers.Length != 0 && callers.All(IsTest))
                    offenders.Add(candidate.Key, callers.Order(StringComparer.Ordinal).ToArray());
            }
            return offenders;
        }

        private static IEnumerable<string> Callers(Candidate candidate, HashSet<Candidate> visited)
        {
            if (!visited.Add(candidate)) yield break;
            foreach (var caller in candidate.Callers) yield return caller;
            foreach (var forward in candidate.Forwards)
                foreach (var caller in Callers(forward, visited))
                    yield return caller;
        }

        private static string DeclarationKey(string path, IParameterSymbol parameter) =>
            $"{path}|{parameter.ContainingType.ToDisplayString(TypeFormat)}|{Signature(parameter.ContainingSymbol)}|{parameter.Name}";

        private static string Signature(ISymbol symbol) => symbol switch
        {
            IPropertySymbol property => $"this[{ParameterTypes(property.Parameters)}]",
            IMethodSymbol method => MethodName(method) + $"({ParameterTypes(method.Parameters)})",
            _ => throw new InvalidDataException($"Unsupported optional parameter owner: {symbol}")
        };

        private static string MethodName(IMethodSymbol method)
        {
            var name = method.Arity == 0 ? method.Name : $"{method.Name}\u0060{method.Arity}";
            if (method.MethodKind != MethodKind.LocalFunction) return name;
            var syntax = (LocalFunctionStatementSyntax)method.DeclaringSyntaxReferences.Single().GetSyntax();
            // Local functions with identical signatures may occur in sibling blocks of one method.
            var member = method.ContainingSymbol.DeclaringSyntaxReferences.First().GetSyntax();
            var slot = member.DescendantNodes().OfType<LocalFunctionStatementSyntax>()
                .Where(local => local.Identifier.ValueText == method.Name && local.SpanStart < syntax.SpanStart).Count();
            return $"{Signature(method.ContainingSymbol)}>{name}@{slot}";
        }

        private static string ParameterTypes(IEnumerable<IParameterSymbol> parameters) => string.Join(",",
            parameters.Select(parameter => (parameter.RefKind switch
            {
                RefKind.None => "",
                RefKind.RefReadOnlyParameter => "ref readonly ",
                _ => parameter.RefKind.ToString().ToLowerInvariant() + " "
            }) + parameter.Type.ToDisplayString(TypeFormat)));

        private sealed class Candidate(string key, object? defaultValue)
        {
            internal string Key { get; } = key;
            internal object? Default { get; } = defaultValue;
            internal HashSet<string> Callers { get; } = new(StringComparer.Ordinal);
            internal HashSet<Candidate> Forwards { get; } = [];
        }
    }
}
