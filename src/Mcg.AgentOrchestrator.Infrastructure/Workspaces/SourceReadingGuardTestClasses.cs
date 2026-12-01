using System.Runtime.ExceptionServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class SourceReadingGuardTestClasses
{
    internal static ImpactReplaySourceGuardReport? Read(ImpactReplayTestSourceIndex sources,
        IReadOnlyList<AcceptanceTestClassDescriptor> classes)
        => Project(Analyze(sources), classes);

    internal static ImpactReplaySourceGuardReport? Read(ImpactReplayTestSourceIndex sources,
        IReadOnlyList<AcceptanceTestClassDescriptor> classes,
        out IReadOnlyList<AssemblyScanningGuardTestClasses.ScanFile> scans)
    {
        var analysis = Analyze(sources);
        scans = analysis.AssemblyScans;
        return Project(analysis, classes);
    }

    internal static SourceReaderAnalysisCache.Analysis Analyze(ImpactReplayTestSourceIndex sources) =>
        SourceReaderAnalysisCache.Current.GetOrAnalyze(sources, Extract, Evaluate);

    internal static SourceReaderFileFacts[] Extract(ImpactReplayTestSourceIndex sources, HashSet<string>? paths) =>
        Extract(sources, paths, null);

    internal static SourceReaderFileFacts[] Extract(ImpactReplayTestSourceIndex sources, HashSet<string>? paths,
        Action<ExpressionSyntax>? observeBinding)
    {
        // Bind checkout declarations against core runtime types, without loading or building test assemblies.
        // Candidate symbols are included conservatively when external dependencies prevent overload resolution.
        var compilation = CSharpCompilation.Create("ImpactReplaySources", sources.Trees,
            references: [ImpactReplayChangedSupportReferenceScan.CoreLib.Reference],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var pathsByTree = sources.Trees.Distinct().ToDictionary(tree => tree, tree => SourceReaderFileFacts.RelativePath(sources, tree));
        var candidates = sources.Trees.Where(tree => paths is null || paths.Contains(pathsByTree[tree])).ToArray();
        var (memberNames, typeNames) = GuardBindingNames(sources);
        var files = new SourceReaderFileFacts[candidates.Length];
        var faults = new ExceptionDispatchInfo?[candidates.Length];
        Parallel.For(0, candidates.Length, new ParallelOptions { MaxDegreeOfParallelism = 8 },
            index =>
            {
                try { files[index] = ExtractFile(candidates[index]); }
                catch (Exception error) { faults[index] = ExceptionDispatchInfo.Capture(error); }
            });
        // The session reports the first failure in source order, as with serial extraction.
        faults.FirstOrDefault(fault => fault is not null)?.Throw();
        return files;

        SourceReaderFileFacts ExtractFile(SyntaxTree tree)
        {
            var guardTypes = new List<SyntaxNode>();
            var guardMembers = new List<SyntaxNode>();
            var description = SourceReaderFileFacts.Describe(sources, tree, guardTypes, guardMembers);
            var model = compilation.GetSemanticModel(tree);
            var text = tree.GetText();
            var types = new List<SourceReaderFileFacts.TypeFact>();
            var typeIds = new List<string>();
            var classNames = new Dictionary<ClassDeclarationSyntax, string>();
            foreach (var declaration in guardTypes)
            {
                if (model.GetDeclaredSymbol(declaration) is not INamedTypeSymbol type) continue;
                typeIds.Add(Id(type));
                if (declaration is not ClassDeclarationSyntax owner) continue;
                var name = ImpactReplayTestSourceIndex.ClassName(owner);
                classNames.Add(owner, name);
                types.Add(new(Id(type), name,
                    type.BaseType is { } parent && parent.DeclaringSyntaxReferences.Length != 0 ? Id(parent.OriginalDefinition) : null,
                    owner.BaseList?.WithoutTrivia().ToFullString() ?? ""));
            }
            var members = new List<SourceReaderFileFacts.MemberFact>();
            var trackedTargets = new Dictionary<ISymbol, string[]>(ReferenceEqualityComparer.Instance);
            var ordinal = 0;
            foreach (var declaration in guardMembers)
            {
                var position = ordinal++;
                var owner = declaration.Ancestors().OfType<ClassDeclarationSyntax>().FirstOrDefault();
                if (owner is null) continue;
                var symbol = model.GetDeclaredSymbol(declaration)?.OriginalDefinition;
                if (symbol is null) continue;
                if (!classNames.TryGetValue(owner, out var name))
                    classNames.Add(owner, name = ImpactReplayTestSourceIndex.ClassName(owner));
                var calls = new HashSet<string>(StringComparer.Ordinal);
                var snapshot = false;
                var rootSeed = false;
                var processSeed = false;
                var invocations = new List<string[]>();
                var invocationTexts = new List<string>();
                MemberAccessExpressionSyntax? resolvedTarget = null;
                foreach (var node in declaration.DescendantNodes())
                {
                    if (node is not ExpressionSyntax expression ||
                        expression is not (InvocationExpressionSyntax or MemberAccessExpressionSyntax or ObjectCreationExpressionSyntax))
                        continue;
                    if (ReferenceEquals(expression, resolvedTarget)) continue;

                    var invocation = expression as InvocationExpressionSyntax;
                    if (invocation is not null)
                    {
                        invocationTexts.Add(text.ToString(invocation.Span));
                        rootSeed = rootSeed || WholeTreeSourceReaderDetector.IsRootSeed(invocation);
                        processSeed = processSeed || WholeTreeSourceReaderDetector.IsProcessStart(invocation);
                    }
                    else if (expression is ObjectCreationExpressionSyntax creation)
                        processSeed = processSeed || WholeTreeSourceReaderDetector.IsProcessCreation(creation);
                    if (!MayBindGuardSymbol(expression, memberNames, typeNames))
                    {
                        if (invocation is not null) invocations.Add([]);
                        continue;
                    }
                    observeBinding?.Invoke(expression);
                    var info = model.GetSymbolInfo(expression);
                    // For a resolved method call, its direct member-access target binds to
                    // the same overload. Delegate receivers and failed lookups can add other facts.
                    if (invocation?.Expression is MemberAccessExpressionSyntax targetAccess &&
                        info.Symbol is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ReducedExtension })
                        resolvedTarget = targetAccess;
                    List<string>? invocationTargets = null;
                    var symbolCount = info.Symbol is null ? info.CandidateSymbols.Length : 1;
                    for (var i = 0; i < symbolCount; i++)
                    {
                        var target = info.Symbol ?? info.CandidateSymbols[i];
                        var canonical = (target is IMethodSymbol { ReducedFrom: { } unreduced }
                            ? unreduced : target).OriginalDefinition;
                        snapshot |= IsSnapshotRead(canonical);
                        if (canonical.DeclaringSyntaxReferences.IsEmpty) continue;
                        if (!trackedTargets.TryGetValue(canonical, out var ids))
                        {
                            ids = ReadTrackedIds(canonical);
                            trackedTargets.Add(canonical, ids);
                        }
                        foreach (var id in ids)
                        {
                            calls.Add(id);
                            if (invocation is not null) (invocationTargets ??= []).Add(id);
                        }
                    }
                    if (invocation is not null)
                        invocations.Add(invocationTargets?.Distinct(StringComparer.Ordinal).ToArray() ?? []);
                }
                members.Add(new(Qualify(Id(symbol), description.Path), symbol.Name, name, Id(symbol.ContainingType!), position,
                    symbol is IFieldSymbol { IsStatic: false } or IMethodSymbol { MethodKind: MethodKind.Constructor } ||
                    declaration is MethodDeclarationSyntax method && method.AttributeLists.SelectMany(list => list.Attributes)
                        .Any(attribute => attribute.Name.ToString().Split('.').Last() is "Fact" or "FactAttribute" or "Theory" or "TheoryAttribute"),
                    snapshot, rootSeed, processSeed,
                    symbol is IMethodSymbol callable ? callable.Parameters.Select(parameter => parameter.Name).ToArray() : [],
                    calls.Order(StringComparer.Ordinal).ToArray(), invocationTexts.ToArray(), invocations.ToArray()));
            }
            return description with { Types = types.ToArray(), Members = members.ToArray(),
                DeclaredSymbolIds = typeIds.Concat(members.Select(member => member.Id))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() };

            string[] ReadTrackedIds(ISymbol canonical)
            {
                List<string>? ids = null;
                string? id = null;
                // Local-function and accessor symbols cannot contribute edges to this graph.
                foreach (var reference in canonical.DeclaringSyntaxReferences)
                {
                    if (!pathsByTree.TryGetValue(reference.SyntaxTree, out var path) ||
                        reference.GetSyntax() is not { } node ||
                        !(node is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax ||
                          node is VariableDeclaratorSyntax { Parent: { Parent: BaseFieldDeclarationSyntax } }) ||
                        !node.Ancestors().OfType<ClassDeclarationSyntax>().Any()) continue;
                    (ids ??= []).Add(Qualify(id ??= Id(canonical), path));
                }
                return ids?.ToArray() ?? [];
            }
        }
    }

    // Extraction and ordinal lookup use the same declaration boundaries and syntax order.
    private static bool ContainsDeclarations(SyntaxNode node) =>
        node is not (BlockSyntax or ArrowExpressionClauseSyntax or EqualsValueClauseSyntax);

    internal static bool IsGuardDeclarationContext(SyntaxNode node) => node.Ancestors().All(ContainsDeclarations);

    internal static IEnumerable<SyntaxNode> GuardDeclarations(SyntaxNode root) => root.DescendantNodes(ContainsDeclarations)
        .Where(node => node is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax ||
            node is VariableDeclaratorSyntax { Parent: { Parent: BaseFieldDeclarationSyntax } });

    private static (HashSet<string> Members, HashSet<string> Types) GuardBindingNames(ImpactReplayTestSourceIndex sources)
    {
        // A named lookup can contribute a tracked member or a snapshot operation.
        var names = new HashSet<string>(StringComparer.Ordinal)
            { "Get", "EnumerateFiles", "GetText", "GetLines", "GetSyntaxTree" };
        var types = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tree in sources.Trees)
        foreach (var declaration in tree.GetRoot().DescendantNodes(ContainsDeclarations))
        {
            if (declaration is TypeDeclarationSyntax type)
                types.Add(type.Identifier.ValueText);
            if (declaration is UsingDirectiveSyntax { Alias.Name.Identifier: var alias })
                types.Add(alias.ValueText);
            var identifier = declaration switch
            {
                MethodDeclarationSyntax method => method.Identifier,
                PropertyDeclarationSyntax property => property.Identifier,
                EventDeclarationSyntax @event => @event.Identifier,
                VariableDeclaratorSyntax { Parent: { Parent: BaseFieldDeclarationSyntax } } variable => variable.Identifier,
                _ => default
            };
            if (identifier.RawKind != 0) names.Add(identifier.ValueText);
        }
        return (names, types);
    }

    private static bool MayBindGuardSymbol(ExpressionSyntax expression, HashSet<string> names, HashSet<string> types)
    {
        if (expression is ObjectCreationExpressionSyntax creation)
        {
            // Only checkout declarations can contribute constructor edges. An alias may
            // resolve to one of those declarations even if its written name differs.
            var constructed = creation.Type switch
            {
                SimpleNameSyntax simple => simple,
                QualifiedNameSyntax qualified => qualified.Right,
                AliasQualifiedNameSyntax qualified => qualified.Name,
                _ => null
            };
            return constructed is null || types.Contains(constructed.Identifier.ValueText);
        }
        var target = expression is InvocationExpressionSyntax call ? call.Expression : expression;
        var name = target switch
        {
            SimpleNameSyntax simple => simple,
            MemberAccessExpressionSyntax access => access.Name,
            MemberBindingExpressionSyntax binding => binding.Name,
            _ => null
        };
        // Complex targets need semantic lookup. Erroneous explicit calls
        // to operators can also surface a source operator as a candidate.
        if (name is null) return true;
        var identifier = name.Identifier.ValueText;
        return names.Contains(identifier) || identifier.StartsWith("op_", StringComparison.Ordinal);
    }

    // Documentation ids contain no spaces; preserve their prefix and use the declaration's path.
    private static string Qualify(string id, string path) => id + " " + path;

    private static string Id(ISymbol symbol)
    {
        // Keep the distinctions made by SymbolEqualityComparer on OriginalDefinition.
        var prefix = symbol is IMethodSymbol { PartialDefinitionPart: not null } ? "implementation:" : "";
        return symbol.GetDocumentationCommentId() is { } id ? prefix + id : "untracked:" + symbol.ToDisplayString();
    }

    internal static SourceReaderAnalysisCache.Analysis Evaluate(ImpactReplayTestSourceIndex sources, SourceReaderFileFacts[] files)
    {
        var hasSnapshotCache = files.Any(file => file.DeclaresSnapshotCache);
        var members = files.SelectMany(file => file.Members).ToArray();
        var edges = members.GroupBy(member => member.Id, StringComparer.Ordinal).ToDictionary(group => group.Key,
            group => group.SelectMany(member => member.Targets).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var owners = members.GroupBy(member => member.Owner, StringComparer.Ordinal).ToDictionary(group => group.Key,
            group => group.Select(member => member.Id).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var readers = members.Where(member => hasSnapshotCache && member.SnapshotSeed)
            .Select(member => member.Id).ToHashSet(StringComparer.Ordinal);
        WholeTreeSourceReaderDetector.Propagate(readers, edges);
        readers.UnionWith(WholeTreeSourceReaderDetector.Read(sources, files, edges));
        // A concrete test can inherit its runnable method and initialization without declaring a member itself.
        var types = files.SelectMany(file => file.Types).GroupBy(type => type.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var inheritable = members.Where(member => member.Inheritable).GroupBy(member => member.TypeId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(member => member.Id).ToArray(), StringComparer.Ordinal);
        foreach (var declaration in files.SelectMany(file => file.Types))
        {
            if (!owners.TryGetValue(declaration.Owner, out var owned)) owners[declaration.Owner] = owned = new(StringComparer.Ordinal);
            var parent = declaration.BaseId;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (parent is not null && visited.Add(parent) && types.TryGetValue(parent, out var type))
            {
                if (inheritable.TryGetValue(parent, out var inherited)) owned.UnionWith(inherited);
                parent = type.BaseId;
            }
        }
        return new(hasSnapshotCache, owners.Where(pair => pair.Value.Any(readers.Contains))
            .Select(pair => pair.Key).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray())
        {
            AssemblyScans = files.Select(file => file.AssemblyScans).OfType<AssemblyScanningGuardTestClasses.ScanFile>()
                .DistinctBy(file => file.ContentHash).OrderBy(file => file.ContentHash, StringComparer.Ordinal).ToArray()
        };
    }

    private static ImpactReplaySourceGuardReport? Project(SourceReaderAnalysisCache.Analysis analysis,
        IReadOnlyList<AcceptanceTestClassDescriptor> classes)
    {
        var owners = analysis.ReaderOwners.ToHashSet(StringComparer.Ordinal);
        var names = classes.Where(item => owners.Contains(item.FullName))
            .Select(item => item.FullName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return !analysis.DeclaresSnapshotCache && names.Length == 0 ? null : new(names);
    }

    private static bool IsSnapshotRead(ISymbol symbol) =>
        symbol.ContainingType?.Name == "RepositorySourceSnapshotCache" && symbol.Name == "Get" ||
        symbol.ContainingType?.Name == "RepositorySourceSnapshot" &&
        symbol.Name is "EnumerateFiles" or "GetText" or "GetLines" or "GetSyntaxTree";
}
