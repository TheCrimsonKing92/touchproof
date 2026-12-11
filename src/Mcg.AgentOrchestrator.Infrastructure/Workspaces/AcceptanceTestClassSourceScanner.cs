using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record AcceptanceTestClassDescriptor(string FullName, string? Collection, string? Constraint = null,
    bool CollectionUnknown = false)
{
    internal string? TestProjectPath { get; init; }
}
internal sealed record AcceptanceTestClassSource(string FullName, IReadOnlyList<string> SourcePaths, string SourceText);

internal static class AcceptanceTestClassSourceScanner
{
    private static readonly AsyncLocal<ParseCountScope?> ParseCounter = new();

    internal static ParseCountScope CountParsesForTests() => new();

    // Flow-scoped: parallel extracts inherit the scope; unrelated scans cannot change its count.
    internal sealed class ParseCountScope : IDisposable
    {
        private readonly ParseCountScope? previous = ParseCounter.Value;
        private int count;
        internal int Count => Volatile.Read(ref count);

        internal ParseCountScope() => ParseCounter.Value = this;
        internal void Record() => Interlocked.Increment(ref count);
        public void Dispose() => ParseCounter.Value = previous;
    }

    internal static SyntaxTree ParseText(string text, string path = "")
    {
        ParseCounter.Value?.Record();
        return CSharpSyntaxTree.ParseText(text, path: path);
    }

    // Strict inventory callers cannot interpret missing or malformed candidate input as no tests.
    internal static IReadOnlyList<AcceptanceTestClassDescriptor> ScanProject(string worktreePath, string project)
    {
        var root = Path.GetFullPath(worktreePath);
        var projectPath = Path.GetFullPath(project.Replace('\\', '/'), root);
        var document = XDocument.Load(projectPath);
        if (document.Root?.Name.LocalName != "Project")
            throw new InvalidDataException($"Invalid test project '{project}'.");
        var files = FocusedEvidenceRequestResolver.EnumerateFocusedEvidenceSourceFiles(root, projectPath).ToArray();
        if (files.Length == 0) throw new InvalidDataException($"No test sources in '{project}'.");
        ValidateSources(files);
        var referencedProjects = ReadReferencedProjects(root, projectPath, document);
        var cache = AcceptanceTestClassSourceCache.Current;
        var referencedConstants = new Lazy<IReadOnlyDictionary<string, string[]>>(() =>
        {
            var paths = referencedProjects.SelectMany(path =>
                    FocusedEvidenceRequestResolver.EnumerateFocusedEvidenceSourceFiles(root, path))
                .Except(files, SourcePathComparer).ToArray();
            if (paths.Length == 0) return IndexConstants([]);
            ValidateSources(paths);
            return IndexConstants(cache.Extract(root, [.. files, .. paths]).Skip(files.Length));
        });
        var classes = ScanExtracts(cache.Extract(root, files), referencedConstants: referencedConstants);
        return classes.Count > 0 ? classes : throw new InvalidDataException($"No runnable test classes in '{project}'.");
    }

    private static void ValidateSources(IEnumerable<string> files)
    {
        var counter = ParseCounter.Value;
        foreach (var file in files)
        {
            var syntax = CSharpSourceFileRootReader.Read(file, counter is null ? null : counter.Record);
            if (syntax.GetDiagnostics().Any(item => item.Severity == DiagnosticSeverity.Error))
                throw new InvalidDataException($"Cannot parse test source '{file}'.");
        }
    }

    private static StringComparer SourcePathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static IReadOnlyList<string> ReadReferencedProjects(string root, string projectPath, XDocument document)
    {
        var visited = new HashSet<string>(SourcePathComparer) { projectPath };
        var pending = new Queue<(string Path, XDocument Document)>();
        var projects = new List<string>();
        pending.Enqueue((projectPath, document));
        while (pending.TryDequeue(out var current))
        {
            foreach (var reference in current.Document.Descendants().Where(item => item.Name.LocalName == "ProjectReference"))
            {
                var referenceOutput = reference.Attribute("ReferenceOutputAssembly")?.Value ??
                    reference.Elements().FirstOrDefault(item => item.Name.LocalName == "ReferenceOutputAssembly")?.Value;
                if (string.Equals(referenceOutput?.Trim(), "false", StringComparison.OrdinalIgnoreCase)) continue;
                var includes = (reference.Attribute("Include")?.Value ?? "")
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (var include in includes)
                {
                    var path = Path.GetFullPath(include.Replace('\\', '/'), Path.GetDirectoryName(current.Path)!);
                    if (!visited.Add(path)) continue;
                    var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                    if (Path.IsPathRooted(relative) || relative.StartsWith("../", StringComparison.Ordinal))
                        throw new InvalidDataException($"Referenced project '{include}' is outside the candidate worktree.");
                    var referenced = XDocument.Load(path);
                    if (referenced.Root?.Name.LocalName != "Project")
                        throw new InvalidDataException($"Invalid referenced project '{relative}'.");
                    projects.Add(path);
                    pending.Enqueue((path, referenced));
                }
            }
        }
        return projects;
    }

    internal static IReadOnlyList<AcceptanceTestClassDescriptor> ScanProject(string worktreePath, string project,
        SelectionSourceTexts sourceTexts) =>
        ScanValidatedProject(worktreePath, project, sourceTexts, retainValidatedExtracts: false);

    internal static IReadOnlyList<AcceptanceTestClassDescriptor> ScanProjectForClassNameResolution(
        string worktreePath, string project, SelectionSourceTexts sourceTexts) =>
        ScanValidatedProject(worktreePath, project, sourceTexts, retainValidatedExtracts: true);

    private static IReadOnlyList<AcceptanceTestClassDescriptor> ScanValidatedProject(string worktreePath, string project,
        SelectionSourceTexts sourceTexts, bool retainValidatedExtracts)
    {
        var projectPath = Path.Combine(worktreePath, project.Replace('/', Path.DirectorySeparatorChar));
        var document = XDocument.Parse(SelectionFileReadProbe.ReadAllText(projectPath));
        if (document.Root?.Name.LocalName != "Project")
            throw new InvalidDataException($"Invalid test project '{project}'.");
        var files = FocusedEvidenceRequestResolver.EnumerateFocusedEvidenceSourceFiles(worktreePath, project).ToArray();
        if (files.Length == 0) throw new InvalidDataException($"No test sources in '{project}'.");
        var extracts = AcceptanceTestClassSourceCache.Current.ExtractValidated(worktreePath, files, sourceTexts,
            retainValidatedExtracts);
        var classes = ScanExtracts(extracts);
        return classes.Count > 0 ? classes : throw new InvalidDataException($"No runnable test classes in '{project}'.");
    }

    internal static IReadOnlyList<AcceptanceTestClassDescriptor> Scan(string worktreePath, SelectionSourceTexts sourceTexts) =>
        Scan(worktreePath, LaneTestSourceRootResolver.SourceFiles(worktreePath, LaneTestSourceRootResolver.Resolve(worktreePath)),
            sourceTexts);

    internal static IReadOnlyList<AcceptanceTestClassDescriptor> Scan(string worktreePath, string[] files,
        SelectionSourceTexts? sourceTexts, ImpactReplayTestSourceIndex.ParsedSources? parsedSources = null,
        Func<string, FileExtract>? extractText = null)
    {
        if (files.Length == 0)
        {
            AcceptanceTestClassSourceCache.Current.Forget(worktreePath);
            return [];
        }
        // Lane identity uses the same non-validating extracts and warm/store hits as Scan.
        return ScanExtracts(AcceptanceTestClassSourceCache.Current.Extract(worktreePath, files, sourceTexts: sourceTexts,
            parsedSources: parsedSources, extractText: extractText));
    }

    // Preserve Scan's membership contract; diagnostic callers can request only declaring files.
    internal static IReadOnlyList<AcceptanceTestClassSource> ScanSources(string worktreePath,
        bool includeAncestorSources = true)
    {
        var sourceFiles = LaneTestSourceRootResolver.SourceFiles(worktreePath, LaneTestSourceRootResolver.Resolve(worktreePath));
        var classes = Scan(worktreePath, sourceFiles);
        var declarations = new Dictionary<string, List<(string Path, string Text, string? BaseName)>>(StringComparer.Ordinal);
        foreach (var path in sourceFiles)
        {
            var text = File.ReadAllText(path);
            var syntax = CSharpSourceFileRootReader.Read(path);
            if (syntax.ContainsDiagnostics && syntax.GetDiagnostics().Any(item => item.Severity == DiagnosticSeverity.Error))
                throw new InvalidDataException($"Cannot parse test source '{path}'.");
            foreach (var node in syntax.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                var name = NameOf(node);
                if (!declarations.TryGetValue(name, out var parts)) declarations[name] = parts = [];
                var baseType = node.BaseList?.Types.FirstOrDefault()?.Type;
                var baseName = BaseNameOf(baseType);
                parts.Add((Path.GetRelativePath(worktreePath, path).Replace('\\', '/'), text, baseName));
            }
        }
        var byShortName = declarations.Keys.GroupBy(name => name.Split('.', '+').Last(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        return classes.Select(item =>
        {
            var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            void Include(string name)
            {
                if (!visited.Add(name) || !declarations.TryGetValue(name, out var parts)) return;
                foreach (var part in parts)
                {
                    files[part.Path] = part.Text;
                    if (includeAncestorSources && part.BaseName is not null && byShortName.TryGetValue(part.BaseName, out var bases))
                        foreach (var parent in bases) Include(parent);
                }
            }
            Include(item.FullName);
            return new AcceptanceTestClassSource(item.FullName, files.Keys.ToArray(), string.Join("\n", files.Values));
        }).ToArray();
    }

    private static string? BaseNameOf(TypeSyntax? type) => type switch
    {
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        QualifiedNameSyntax qualified => BaseNameOf(qualified.Right),
        AliasQualifiedNameSyntax alias => BaseNameOf(alias.Name),
        _ => null
    };

    internal static IReadOnlyList<AcceptanceTestClassDescriptor> Scan(string worktreePath) =>
        Scan(worktreePath, LaneTestSourceRootResolver.SourceFiles(worktreePath, LaneTestSourceRootResolver.Resolve(worktreePath)));

    internal static IReadOnlyList<AcceptanceTestClassDescriptor> Scan(string worktreePath, string[] files)
        => Scan(worktreePath, files, sourceTexts: null);

    internal static IReadOnlyList<AcceptanceTestClassDescriptor> ScanSourceTexts(IEnumerable<string> sources) =>
        ScanExtracts(sources.Select(ExtractText).ToArray());

    internal static IReadOnlyList<AcceptanceTestClassDescriptor> ScanWithLaneConstants(
        string worktreePath, string[] files, SelectionSourceTexts? sourceTexts,
        IReadOnlySet<string>? excludedProjectDirectories = null, IReadOnlySet<string>? testProjectSources = null,
        string? testProjectPath = null)
    {
        if (files.Length == 0)
            return sourceTexts is null ? Scan(worktreePath, files) : [];

        var laneFiles = LaneTestSourceRootResolver.SourceFiles(worktreePath, LaneTestSourceRootResolver.Resolve(worktreePath),
            excludedProjectDirectories);
        if (sourceTexts is not null)
        {
            var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var laneOnlyExtracts = laneFiles.Except(files.Select(Path.GetFullPath), pathComparer)
                .Select(file => ExtractText(sourceTexts.Read(file)));
            return ScanExtracts(files.Select(file => ExtractText(sourceTexts.Read(file))).ToArray(), laneOnlyExtracts,
                testProjectPath: testProjectPath);
        }

        // Read the lane set first so a warm lane cache also serves the matched files.
        var cache = AcceptanceTestClassSourceCache.Current;
        var supportFiles = testProjectSources is null ? laneFiles :
            laneFiles.Where(file => !testProjectSources.Contains(file)).ToArray();
        IEnumerable<FileExtract> laneExtracts = supportFiles.Length == 0 ? [] : cache.Extract(worktreePath, supportFiles);
        var projectExtracts = cache.Extract(worktreePath, files);
        if (testProjectSources is not null)
        {
            var projectFiles = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
            // A linked file is read strictly by each project that compiles it. Other projects use any readable constants.
            var linkedExtracts = laneFiles.Where(file => testProjectSources.Contains(file) && !projectFiles.Contains(file))
                .Select(TryExtractLinkedLaneSource).OfType<FileExtract>();
            laneExtracts = laneExtracts.Concat(linkedExtracts);
        }
        return ScanExtracts(projectExtracts, laneExtracts, testProjectPath: testProjectPath);
    }

    private static FileExtract? TryExtractLinkedLaneSource(string file)
    {
        try
        {
            return ExtractText(SelectionFileReadProbe.ReadAllText(file));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<AcceptanceTestClassDescriptor> ScanSyntaxTreesForTests(IEnumerable<SyntaxTree> trees) =>
        ScanExtracts(trees.Select(tree => ExtractRoot(tree.GetRoot())).ToArray());

    private static IReadOnlyList<AcceptanceTestClassDescriptor> ScanExtracts(
        IReadOnlyList<FileExtract> extracts, IEnumerable<FileExtract>? constantSources = null,
        Lazy<IReadOnlyDictionary<string, string[]>>? referencedConstants = null, string? testProjectPath = null)
    {
        var derivedFacts = AcceptanceTestClassSourceScannerFactAncestry.Resolve(
            extracts.Select(extract => extract.Ancestry));
        var constants = IndexConstants(constantSources is null ? extracts : extracts.Concat(constantSources));

        var classes = extracts.SelectMany(extract => extract.Classes)
            .Select(item => new SourceClass(item.FullName, item.ShortName, item.Abstract, item.BaseName,
                item.HasFacts || derivedFacts.Contains(item.FullName),
                ResolveCollection(item.FullName, item.Collection, constants, referencedConstants),
                ResolveDeclaredIsolation(item, constants)))
            .GroupBy(item => item.FullName, StringComparer.Ordinal)
            .Select(group => group.Aggregate((left, right) => left with
            {
                Abstract = left.Abstract || right.Abstract,
                HasFacts = left.HasFacts || right.HasFacts,
                Collection = left.Collection ?? right.Collection,
                Constraint = MergeConstraints(left.FullName, left.Constraint, right.Constraint),
                BaseName = left.BaseName ?? right.BaseName
            }))
            .ToArray();
        var byName = classes.GroupBy(item => item.ShortName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        return classes.Where(item => !item.Abstract && HasRunnableFacts(item, byName, []))
            .Select(item =>
            {
                var collection = InheritedValue(item, byName, source => source.Collection, []);
                return new AcceptanceTestClassDescriptor(item.FullName, collection?.Name,
                    ResolveInheritedIsolation(item, byName, [], item.FullName),
                    CollectionUnknown: collection is { Name: null }) { TestProjectPath = testProjectPath };
            })
            .OrderBy(item => item.FullName, StringComparer.Ordinal)
            .ToArray();
    }

    private static IReadOnlyDictionary<string, string[]> IndexConstants(IEnumerable<FileExtract> extracts) =>
        extracts.SelectMany(extract => extract.Constants)
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => group.Select(item => item.Value).Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);

    internal static FileExtract ExtractText(string text) => ExtractRoot(ParseText(text).GetRoot());

    internal static FileExtract ExtractRoot(SyntaxNode root)
    {
        // Only namespaces and types can contain these declarations. Include record and struct
        // members because they can contain classes, and keep declaration order for partial types.
        var declarations = root.DescendantNodes(node =>
            node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax).ToArray();
        var classNodes = declarations.OfType<ClassDeclarationSyntax>().ToArray();
        var constants = declarations.OfType<FieldDeclarationSyntax>()
            .Where(field => field.Parent is ClassDeclarationSyntax)
            .Where(field => field.Modifiers.Any(SyntaxKind.ConstKeyword) &&
                            field.Declaration.Type.ToString() == "string")
            .SelectMany(field => field.Declaration.Variables.Select(variable => new
            {
                Owner = ((ClassDeclarationSyntax)field.Parent!).Identifier.ValueText,
                Variable = variable
            }))
            .Where(item => item.Variable.Initializer?.Value is LiteralExpressionSyntax)
            .Select(item => new ConstantExtract(AcceptanceSourceExtractIdentifiers.Pool(
                $"{item.Owner}.{item.Variable.Identifier.ValueText}"),
                ((LiteralExpressionSyntax)item.Variable.Initializer!.Value).Token.ValueText))
            .ToArray();

        var classes = classNodes
            .Select(node => new ClassExtract(
                NameOf(node),
                AcceptanceSourceExtractIdentifiers.Pool(node.Identifier.ValueText),
                node.Modifiers.Any(SyntaxKind.AbstractKeyword),
                AcceptanceSourceExtractIdentifiers.PoolOptional(node.BaseList?.Types.FirstOrDefault()?.Type.ToString().Split('.').Last()),
                HasFacts(node),
                AcceptanceSourceExtractIdentifiers.Canonicalize(ExtractCollection(node)),
                ExtractTraits(node.AttributeLists, null).Concat(node.Members.OfType<MethodDeclarationSyntax>()
                    .SelectMany(method => ExtractTraits(method.AttributeLists, method.Identifier.ValueText)))
                    .Select(AcceptanceSourceExtractIdentifiers.Canonicalize).ToArray()))
            .ToArray();
        return new FileExtract(constants, classes, AcceptanceTestClassSourceScannerFactAncestry.Extract(declarations, classNodes));
    }

    internal static string NameOf(ClassDeclarationSyntax node)
    {
        var namespaces = node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
            .Reverse().Select(item => item.Name.ToString());
        var containing = node.Ancestors().OfType<ClassDeclarationSyntax>()
            .Reverse().Select(item => item.Identifier.ValueText);
        var typeName = string.Join("+", containing.Append(node.Identifier.ValueText));
        return AcceptanceSourceExtractIdentifiers.Pool(string.Join(".", namespaces.Append(typeName)));
    }

    private static bool HasFacts(ClassDeclarationSyntax node) =>
        node.Members.OfType<MethodDeclarationSyntax>().Any(method =>
            method.AttributeLists.SelectMany(list => list.Attributes).Any(attribute =>
                attribute.Name.ToString().Split('.').Last() is "Fact" or "FactAttribute" or
                    "Theory" or "TheoryAttribute"));

    private static CollectionExpression ExtractCollection(ClassDeclarationSyntax node)
    {
        var attribute = node.AttributeLists.SelectMany(list => list.Attributes)
            .FirstOrDefault(item => item.Name.ToString().Split('.').Last() is "Collection" or "CollectionAttribute");
        if (attribute is null)
        {
            return new(CollectionExpressionKind.None, null);
        }
        return ExtractExpression(attribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression);
    }

    private static IEnumerable<TraitExtract> ExtractTraits(SyntaxList<AttributeListSyntax> lists, string? method) =>
        lists.SelectMany(list => list.Attributes)
            .Where(item => item.Name.ToString().Split('.').Last() is "Trait" or "TraitAttribute")
            .Select(item => new TraitExtract(
                ExtractExpression(item.ArgumentList?.Arguments.FirstOrDefault()?.Expression),
                ExtractExpression(item.ArgumentList?.Arguments.ElementAtOrDefault(1)?.Expression), method));

    private static CollectionExpression ExtractExpression(ExpressionSyntax? expression) =>
        expression switch
        {
            LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) =>
                new(CollectionExpressionKind.Literal, literal.Token.ValueText),
            InvocationExpressionSyntax invocation when invocation.Expression.ToString() == "nameof" =>
                new(CollectionExpressionKind.NameOf,
                    invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression.ToString().Split('.').Last()),
            MemberAccessExpressionSyntax member => new(CollectionExpressionKind.Member, member.ToString()),
            IdentifierNameSyntax identifier => new(CollectionExpressionKind.Identifier, identifier.Identifier.ValueText),
            _ => new(CollectionExpressionKind.Unresolvable, null)
        };

    private static string? ResolveDeclaredIsolation(ClassExtract item, IReadOnlyDictionary<string, string[]> constants)
    {
        string? constraint = null;
        foreach (var trait in item.Traits.Where(trait => ResolveExpression(trait.Key, constants) == "Isolation"))
        {
            if (trait.Method is { } method)
                throw new InvalidDataException(
                    $"Test class '{item.FullName}' declares an Isolation trait on method '{method}'. Move Isolation to the test class.");
            constraint = MergeConstraints(item.FullName, constraint, ResolveIsolationTrait(item.FullName, trait.Value, constants));
        }
        return constraint;
    }

    private static string ResolveIsolationTrait(string fullName, CollectionExpression expression,
        IReadOnlyDictionary<string, string[]> constants)
    {
        var value = ResolveExpression(expression, constants);
        return value is not null ? value :
            throw new InvalidDataException($"Cannot resolve Isolation trait on '{fullName}'.");
    }

    private static string? MergeConstraints(string fullName, string? left, string? right)
    {
        if (left is not null && right is not null && left != right)
            throw new InvalidDataException($"Test class '{fullName}' declares conflicting Isolation traits '{left}' and '{right}'.");
        return left ?? right;
    }

    private static string? ResolveExpression(CollectionExpression expression,
        IReadOnlyDictionary<string, string[]> constants) =>
        expression.Kind switch
        {
            CollectionExpressionKind.Literal or CollectionExpressionKind.NameOf => expression.Value,
            CollectionExpressionKind.Member when constants.TryGetValue(expression.Value!, out var resolved) &&
                                                 resolved.Length == 1 => resolved[0],
            CollectionExpressionKind.Identifier => ResolveUnqualifiedConstant(expression.Value!, constants),
            _ => null
        };

    private static ResolvedCollection? ResolveCollection(string fullName, CollectionExpression expression,
        IReadOnlyDictionary<string, string[]> constants, Lazy<IReadOnlyDictionary<string, string[]>>? referencedConstants)
    {
        if (expression.Kind == CollectionExpressionKind.None) return null;
        var value = ResolveExpression(expression, constants);
        if (value is not null) return new(value);
        if (referencedConstants is not null)
        {
            // Local ambiguity stays unknown. Only missing local names can use the reference closure.
            var useReferences = expression.Kind switch
            {
                CollectionExpressionKind.Member => !constants.ContainsKey(expression.Value!),
                CollectionExpressionKind.Identifier => !constants.Keys.Any(key =>
                    key.EndsWith($".{expression.Value}", StringComparison.Ordinal)),
                _ => false
            };
            return new(useReferences ? ResolveExpression(expression, referencedConstants.Value) : null);
        }
        if (expression.Kind switch
            {
                CollectionExpressionKind.Member => constants.TryGetValue(expression.Value!, out var values) &&
                                                   values.Length > 1,
                CollectionExpressionKind.Identifier => constants.Any(item =>
                    item.Key.EndsWith($".{expression.Value}", StringComparison.Ordinal) &&
                    item.Value.Length > 1),
                _ => false
            }) return null;
        throw new InvalidDataException($"Cannot resolve test collection on '{fullName}'.");
    }

    private static string? ResolveUnqualifiedConstant(string name, IReadOnlyDictionary<string, string[]> constants)
    {
        var matches = constants.Where(item => item.Key.EndsWith($".{name}", StringComparison.Ordinal)).ToArray();
        if (matches.Any(item => item.Value.Length != 1)) return null;
        var values = matches.Select(item => item.Value[0]).Distinct(StringComparer.Ordinal).ToArray();
        return values.Length == 1 ? values[0] : null;
    }

    private static bool HasRunnableFacts(SourceClass item, IReadOnlyDictionary<string, SourceClass[]> byName,
        HashSet<string> visited)
    {
        if (!visited.Add(item.FullName)) return false;
        return item.HasFacts || item.BaseName is not null && byName.TryGetValue(item.BaseName, out var bases) &&
            bases.Any(parent => HasRunnableFacts(parent, byName, visited));
    }

    private static T? InheritedValue<T>(SourceClass item, IReadOnlyDictionary<string, SourceClass[]> byName,
        Func<SourceClass, T?> select, HashSet<string> visited) where T : class
    {
        var declared = select(item);
        if (declared is not null || !visited.Add(item.FullName)) return declared;
        return item.BaseName is not null && byName.TryGetValue(item.BaseName, out var bases)
            ? bases.Select(parent => InheritedValue(parent, byName, select, visited)).FirstOrDefault(value => value is not null)
            : null;
    }

    private static string? ResolveInheritedIsolation(SourceClass item, IReadOnlyDictionary<string, SourceClass[]> byName,
        HashSet<string> visited, string fullName)
    {
        if (!visited.Add(item.FullName)) return null;
        var inherited = item.BaseName is not null && byName.TryGetValue(item.BaseName, out var bases)
            ? bases.Select(parent => ResolveInheritedIsolation(parent, byName, visited, fullName))
                .FirstOrDefault(value => value is not null)
            : null;
        return MergeConstraints(fullName, item.Constraint, inherited);
    }

    private sealed record SourceClass(string FullName, string ShortName, bool Abstract, string? BaseName,
        bool HasFacts, ResolvedCollection? Collection, string? Constraint);
    private sealed record ResolvedCollection(string? Name);

    // Only file-local syntax facts are cached; resolution against other files happens on every scan.
    internal sealed record FileExtract(IReadOnlyList<ConstantExtract> Constants, IReadOnlyList<ClassExtract> Classes,
        AcceptanceTestClassSourceScannerFactAncestry.AncestryFile? Ancestry = null);
    internal sealed record ConstantExtract(string Key, string Value);
    internal sealed record ClassExtract(string FullName, string ShortName, bool Abstract, string? BaseName,
        bool HasFacts, CollectionExpression Collection, IReadOnlyList<TraitExtract> Traits);
    internal sealed record TraitExtract(CollectionExpression Key, CollectionExpression Value, string? Method);
    internal sealed record CollectionExpression(CollectionExpressionKind Kind, string? Value);
    internal enum CollectionExpressionKind { None, Literal, NameOf, Member, Identifier, Unresolvable }
}
