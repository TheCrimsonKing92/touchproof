using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Mcg.AgentOrchestrator.Core;

internal static class ReverseDependencyTestImpactReader
{
    // Home planner routing guards this path; foreign selected execution fails closed on absence via Read and AcceptanceSelectedExecutionPlan.Create.
    private const string InfrastructureTestProject = DeclaredTestProjectCatalog.InfrastructurePath;
    private const int MaximumDependencyHops = 2;
    // The Infrastructure test closure reached 8,007 source files on 2026-11-29 and 8,500 on
    // 2026-12-07 (about 70 a day). Keep bounded growth headroom. Exceeding this cap abandons
    // selection for the full suite, so raise it before TEST_IMPACT_HEADROOM_LOW nears the cap.
    internal const int MaximumIndexedSourceFiles = 12_000;
    private const string CacheSchema = "reverse-dependency-index-v1";

    internal static ReverseDependencyTestSelection Read(
        string repositoryRoot,
        IReadOnlyList<string> changedSourcePaths,
        bool bypassCache = false,
        int maximumIndexedSourceFiles = MaximumIndexedSourceFiles,
        bool propagateShippingSourceReach = false,
        Action<string, string>? shippingReachDiagnostics = null,
        SelectionSourceTexts? sourceTexts = null,
        IReadOnlyList<string>? additionalTargetTestProjects = null,
        IReadOnlyDictionary<string, IReadOnlyList<(int StartLine, int EndLine)>>? changedLineRanges = null,
        ReverseDependencyIndexCache? cache = null,
        DeclaredTestProjectCatalog? catalog = null,
        Action<string>? partialClosureDiagnostics = null)
    {
        var headroom = new RepositoryTestImpactHeadroom(
            null, maximumIndexedSourceFiles, null,
            null);
        if (changedSourcePaths.Count == 0)
        {
            return ReverseDependencyTestSelection.Abandoned(
                ReverseDependencyDegradationKind.ChangedSourceFileCount,
                "Reverse-dependency selection requires at least one changed source file.",
                headroom: headroom);
        }

        try
        {
            repositoryRoot = Path.GetFullPath(repositoryRoot);
            var testProjectPath = ResolveWithinRepository(repositoryRoot, InfrastructureTestProject);
            if (testProjectPath is null)
            {
                return ReverseDependencyTestSelection.Unreadable(
                    $"The dependent test project could not be read: {InfrastructureTestProject}", headroom: headroom);
            }

            if (!File.Exists(testProjectPath))
            {
                return IsDeliberatelyPartialRepositoryRoot(repositoryRoot)
                    ? ReverseDependencyTestSelection.Unavailable with { Headroom = headroom }
                    : ReverseDependencyTestSelection.Unreadable(
                        $"The dependent test project could not be read: {InfrastructureTestProject}", headroom: headroom);
            }

            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { testProjectPath };
            var declaredTargets = (catalog ?? DeclaredTestProjectCatalog.Default).InfrastructureFallbackProjects
                .Where(project => project.Path != InfrastructureTestProject &&
                    File.Exists(Path.Combine(repositoryRoot, project.Path)))
                .Select(project => project.Path);
            foreach (var project in declaredTargets.Concat(additionalTargetTestProjects ?? []))
            {
                var target = ResolveWithinRepository(repositoryRoot, project);
                if (target is null || !File.Exists(target))
                    return ReverseDependencyTestSelection.Unreadable(
                        $"The dependent test project could not be read: {project}", headroom: headroom);
                targets.Add(target);
            }
            var closure = ReadIndexedSourceClosure(repositoryRoot, testProjectPath, out var projectFailure, targets);
            if (closure is null)
            {
                return ReverseDependencyTestSelection.Unreadable(projectFailure!, headroom: headroom);
            }

            var (projects, sourceOwnership) = closure.Value;
            headroom = headroom with { IndexedSourceFileCount = sourceOwnership.Count };
            if (sourceOwnership.Count > maximumIndexedSourceFiles)
            {
                return ReverseDependencyTestSelection.Abandoned(
                    ReverseDependencyDegradationKind.IndexedSourceBound,
                    $"Reverse-dependency indexing exceeded the {maximumIndexedSourceFiles}-source-file bound.",
                    headroom: headroom);
            }

            var snapshot = ReadSnapshot(
                repositoryRoot,
                projects,
                sourceOwnership,
                out var snapshotFailure, sourceTexts, targets);
            if (snapshot is null)
            {
                return ReverseDependencyTestSelection.Unreadable(snapshotFailure!, headroom: headroom);
            }

            var selectedCache = cache ?? ReverseDependencyIndexCache.Default;
            var canReuseIndex = !bypassCache && snapshot.HasStableRepositoryIdentity;
            var disposition = bypassCache
                ? ReverseDependencyCacheDisposition.Bypass
                : ReverseDependencyCacheDisposition.Miss;
            var reparsedFileCount = 0;
            ReverseDependencyIndex index;
            if (canReuseIndex && selectedCache.TryGet(snapshot.Fingerprint, out var cachedIndex, out var hitCount))
            {
                index = cachedIndex;
                disposition = ReverseDependencyCacheDisposition.Hit;
                var hitReceipt = CreateReceipt(snapshot, disposition, reparsedFileCount, hitCount);
                return Select(index, sourceOwnership, changedSourcePaths, repositoryRoot, hitReceipt, headroom,
                    propagateShippingSourceReach, shippingReachDiagnostics, changedLineRanges, partialClosureDiagnostics);
            }

            using var build = bypassCache ? null : selectedCache.BeginBuild(repositoryRoot, snapshot.Sources.Select(
                source => (source.Path, source.IsTargetTestProject, source.ContentHash, source.Source)), snapshot.Sources.Count);
            index = ParseSnapshot(snapshot, repositoryRoot, build?.Files, out var parseFailure, out reparsedFileCount)!;
            if (index is null)
            {
                var failedReceipt = CreateReceipt(
                    snapshot,
                    disposition,
                    reparsedFileCount,
                    selectedCache.Count);
                return ReverseDependencyTestSelection.Unreadable(parseFailure!, failedReceipt, headroom);
            }

            // Parsed files are content-addressed and safe to share; only a stable identity may retain the snapshot index.
            var retainedSnapshotCount = build is not null && canReuseIndex
                ? selectedCache.Retain(snapshot.Fingerprint, index, build)
                : selectedCache.Count;
            var receipt = CreateReceipt(snapshot, disposition, reparsedFileCount, retainedSnapshotCount);
            return Select(index, sourceOwnership, changedSourcePaths, repositoryRoot, receipt, headroom,
                propagateShippingSourceReach, shippingReachDiagnostics, changedLineRanges, partialClosureDiagnostics);
        }
        catch (IOException exception)
        {
            return ReverseDependencyTestSelection.Unreadable(
                $"Reverse-dependency source I/O failed: {exception.Message}", headroom: headroom);
        }
        catch (UnauthorizedAccessException exception)
        {
            return ReverseDependencyTestSelection.Unreadable(
                $"Reverse-dependency source access failed: {exception.Message}", headroom: headroom);
        }
        catch (System.Xml.XmlException exception)
        {
            return ReverseDependencyTestSelection.Unreadable(
                $"Reverse-dependency project graph is malformed: {exception.Message}", headroom: headroom);
        }
        catch (ArgumentException exception)
        {
            return ReverseDependencyTestSelection.Unreadable(
                $"Reverse-dependency path evidence is malformed: {exception.Message}", headroom: headroom);
        }
        catch (NotSupportedException exception)
        {
            return ReverseDependencyTestSelection.Unreadable(
                $"Reverse-dependency path evidence is unsupported: {exception.Message}", headroom: headroom);
        }
        catch (Exception exception)
        {
            return ReverseDependencyTestSelection.Unreadable(
                $"Reverse-dependency evidence failed: {exception.Message}", headroom: headroom);
        }
    }

    private static ReverseDependencyTestSelection Select(
        ReverseDependencyIndex index,
        IReadOnlyDictionary<string, string?> sourceOwnership,
        IReadOnlyList<string> changedSourcePaths,
        string repositoryRoot,
        ReverseDependencyCacheReceipt receipt,
        RepositoryTestImpactHeadroom headroom,
        bool propagateShippingSourceReach,
        Action<string, string>? shippingReachDiagnostics,
        IReadOnlyDictionary<string, IReadOnlyList<(int StartLine, int EndLine)>>? changedLineRanges,
        Action<string>? partialClosureDiagnostics)
    {
        var indexedFiles = index.Files;
        var knownMembersByType = index.KnownMembersByType;
        try
        {
            var normalizedChangedPaths = changedSourcePaths
                .Select(NormalizeRepositoryPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.Ordinal)
                .ToArray();
            var changedPaths = new List<string>();
            foreach (var changedSourcePath in normalizedChangedPaths)
            {
                var fullPath = ResolveWithinRepository(repositoryRoot, changedSourcePath);
                if (fullPath is null)
                {
                    return ReverseDependencyTestSelection.Unreadable(
                        $"Changed source is outside the dependent project graph or unreadable: {changedSourcePath}",
                        receipt, headroom);
                }

                if (!indexedFiles.ContainsKey(fullPath))
                {
                    if (File.Exists(fullPath))
                    {
                        return ReverseDependencyTestSelection.Unreadable(
                            $"Changed source is outside the dependent project graph or unreadable: {changedSourcePath}",
                            receipt, headroom);
                    }

                    continue;
                }

                changedPaths.Add(fullPath);
            }

            if (changedPaths.Count == 0)
            {
                return ReverseDependencyTestSelection.Unavailable with { CacheReceipt = receipt, Headroom = headroom };
            }

            var normalizedRanges = new Dictionary<string, List<(int StartLine, int EndLine)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, ranges) in changedLineRanges ?? new Dictionary<string, IReadOnlyList<(int, int)>>())
            {
                var normalized = NormalizeRepositoryPath(path);
                if (!normalizedRanges.TryGetValue(normalized, out var merged))
                    normalizedRanges.Add(normalized, merged = []);
                merged.AddRange(ranges.Where(range => range.StartLine >= 1 && range.EndLine >= range.StartLine));
            }
            ILookup<string, CSharpTestClassScanner.SourceTypeDeclaration>? parts = null;
            var reported = new HashSet<string>(StringComparer.Ordinal);
            IReadOnlySet<string>? ClosePartial(string type, HashSet<string>? names)
            {
                if (names is null)
                    return Fallback("changed lines cannot be attributed to members");

                // Match the index's simple-name identity. Include every possible part, even
                // when another declaration with this name lacks the partial modifier.
                parts ??= indexedFiles.Values.SelectMany(file => file.Symbols!.DeclaredTypes)
                    .ToLookup(part => part.Name, StringComparer.Ordinal);
                var members = new List<SourceMemberDeclaration>();
                var unattributed = new HashSet<string>(StringComparer.Ordinal);
                foreach (var part in parts[type])
                {
                    if (part.UnattributedIdentifiers is null || part.Members.Any(member => member.ReferencedIdentifiers is null))
                        return Fallback("missing reference information");

                    members.AddRange(part.Members);
                    unattributed.UnionWith(part.UnattributedIdentifiers);
                }

                return CompleteMemberFilter(members, names, unattributed) ??
                    Fallback("a reference outside scanned members may call an affected member");

                IReadOnlySet<string>? Fallback(string reason)
                {
                    if (reported.Add(type))
                    {
                        var message = $"Selecting all references to {type} because {reason}.";
                        if (partialClosureDiagnostics is null)
                            System.Diagnostics.Trace.WriteLine(message);
                        else
                            partialClosureDiagnostics(message);
                    }
                    return null;
                }
            }

            var frontier = MergeFrontier(changedPaths
                .SelectMany(path =>
                {
                    var file = indexedFiles[path];
                    var declarations = file.Symbols!.DeclaredTypes;
                    var key = NormalizeRepositoryPath(Path.GetRelativePath(repositoryRoot, path));
                    if (normalizedRanges.TryGetValue(key, out var ranges))
                    {
                        var overlapping = declarations.Where(declaration =>
                            OverlapsAnyRange(declaration.StartLine, declaration.EndLine, ranges)).ToArray();
                        if (overlapping.Length > 0)
                        {
                            declarations = overlapping;
                        }
                    }

                    return declarations.Select(declaration => new FrontierSymbol(
                        declaration.Name,
                        TestSelectionMode.AllReferencingClasses,
                        SeedFilter(declaration, ranges, !file.IsTargetTestProject, ClosePartial)));
                }));
            headroom = headroom with { LargestFrontierSymbolCount = frontier.Length };
            if (frontier.Length == 0)
            {
                return ReverseDependencyTestSelection.Unreadable(
                    "Changed source declared no top-level type for reverse-dependency selection.",
                    receipt, headroom);
            }

            frontier = MergeFrontier(frontier
                .Concat(WideImpactTestSelectionInputs.GetSeedTypeNames(normalizedChangedPaths)
                    .Select(name => new FrontierSymbol(name, TestSelectionMode.AllReferencingClasses))));

            var seenPaths = changedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var selectedByProject = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
            IReadOnlyDictionary<string, IReadOnlyList<string>>? directByProject = null;
            HashSet<string>? shippingFrontier = null;
            for (var hop = 1; hop <= MaximumDependencyHops; hop++)
            {
                headroom = headroom with
                {
                    LargestFrontierSymbolCount = Math.Max(headroom.LargestFrontierSymbolCount!.Value, frontier.Length)
                };

                var frontierSet = frontier
                    .Select(symbol => symbol.Name)
                    .ToHashSet(StringComparer.Ordinal);
                var hasMemberFilters = frontier.Any(symbol => symbol.MemberFilter is not null);
                bool ReferencesFrontier(CSharpTestClassScanner.SourceTypeDeclaration declaration) =>
                    declaration.ReferencedIdentifiers.Overlaps(frontierSet) &&
                    (!hasMemberFilters || frontier.Any(symbol => References(declaration, symbol, knownMembersByType)));

                var consumers = indexedFiles.Values
                    .Where(file => !seenPaths.Contains(file.Path))
                    .Where(file => file.Symbols!.DeclaredTypes.Any(ReferencesFrontier))
                    .OrderBy(file => file.Path, StringComparer.Ordinal)
                    .ToArray();
                foreach (var consumer in consumers.Where(file => file.IsTargetTestProject))
                {
                    var referencedFrontier = frontier
                        .Where(symbol => consumer.Symbols!.DeclaredTypes.Any(declaration =>
                            References(declaration, symbol, knownMembersByType)))
                        .ToArray();
                    var allReferencingSymbols = referencedFrontier
                        .Where(symbol => symbol.TestSelectionMode == TestSelectionMode.AllReferencingClasses &&
                                         symbol.MemberFilter is null)
                        .Select(symbol => symbol.Name)
                        .ToHashSet(StringComparer.Ordinal);
                    var filteredReferencingSymbols = referencedFrontier
                        .Where(symbol => symbol.TestSelectionMode == TestSelectionMode.AllReferencingClasses &&
                                         symbol.MemberFilter is not null)
                        .ToArray();
                    var ownedClassNames = referencedFrontier
                        .Where(symbol => symbol.TestSelectionMode == TestSelectionMode.OwnedClassOnly)
                        .Select(symbol => $"{symbol.Name}Tests")
                        .ToHashSet(StringComparer.Ordinal);
                    var selected = consumer.Symbols!.DeclaredTypes
                            .Where(declaration => consumer.Symbols.TestClassNames.Contains(
                                declaration.Name,
                                StringComparer.Ordinal))
                            .Where(declaration =>
                                ownedClassNames.Contains(declaration.Name) ||
                                declaration.ReferencedIdentifiers.Overlaps(allReferencingSymbols) ||
                                filteredReferencingSymbols.Any(symbol => References(declaration, symbol, knownMembersByType)))
                            .Select(declaration => declaration.Name).ToArray();
                    if (selected.Length > 0)
                    {
                        var project = sourceOwnership[consumer.Path]!;
                        if (!selectedByProject.TryGetValue(project, out var classes))
                            selectedByProject.Add(project, classes = new SortedSet<string>(StringComparer.Ordinal));
                        classes.UnionWith(selected);
                    }
                    if (shippingReachDiagnostics is not null && hop == 2)
                    {
                        foreach (var declaration in consumer.Symbols!.DeclaredTypes.Where(declaration =>
                                     consumer.Symbols.TestClassNames.Contains(declaration.Name, StringComparer.Ordinal)))
                        foreach (var symbol in referencedFrontier.Where(symbol => shippingFrontier!.Contains(symbol.Name)))
                        {
                            if (symbol.TestSelectionMode == TestSelectionMode.AllReferencingClasses
                                    ? References(declaration, symbol, knownMembersByType)
                                    : declaration.Name == $"{symbol.Name}Tests")
                                shippingReachDiagnostics(symbol.Name, declaration.Name);
                        }
                    }
                }

                // Snapshot before the next frontier adds indirect consumers to the same project sets.
                if (hop == 1)
                {
                    directByProject = selectedByProject.ToDictionary(
                        pair => pair.Key, pair => (IReadOnlyList<string>)Array.AsReadOnly(pair.Value.ToArray()),
                        StringComparer.OrdinalIgnoreCase);
                }

                if (hop == MaximumDependencyHops)
                    break;

                foreach (var consumer in consumers)
                {
                    seenPaths.Add(consumer.Path);
                }

                HashSet<string>? shippingConsumersWithMultipleParts = null;
                if (propagateShippingSourceReach || shippingReachDiagnostics is not null)
                {
                    var shippingConsumers = consumers.Where(file => !file.IsTargetTestProject)
                        .SelectMany(file => file.Symbols!.DeclaredTypes)
                        .Where(ReferencesFrontier)
                        .ToArray();
                    shippingFrontier = shippingConsumers
                        .Select(declaration => declaration.Name)
                        .ToHashSet(StringComparer.Ordinal);
                    if (propagateShippingSourceReach)
                    {
                        shippingConsumersWithMultipleParts = shippingConsumers
                            .Where(declaration => declaration.IsPartial)
                            .GroupBy(declaration => declaration.Name, StringComparer.Ordinal)
                            .Where(parts => parts.Count() > 1)
                            .Select(parts => parts.Key)
                            .ToHashSet(StringComparer.Ordinal);
                    }
                }

                HashSet<string>? helperPeers = null;
                HashSet<string>? helpersWithMultipleParts = null;
                if (propagateShippingSourceReach)
                {
                    var helperConsumers = consumers.Where(file => file.IsTargetTestProject)
                        .SelectMany(file => file.Symbols!.DeclaredTypes.Where(declaration =>
                            ReferencesFrontier(declaration) &&
                            !file.Symbols.TestClassNames.Contains(declaration.Name, StringComparer.Ordinal)))
                        .ToArray();
                    helperPeers = helperConsumers.Select(declaration => declaration.Name)
                        .ToHashSet(StringComparer.Ordinal);
                    helperPeers.UnionWith(shippingFrontier!);
                    helpersWithMultipleParts = helperConsumers
                        .Where(declaration => declaration.IsPartial)
                        .GroupBy(declaration => declaration.Name, StringComparer.Ordinal)
                        .Where(parts => parts.Count() > 1)
                        .Select(parts => parts.Key)
                        .ToHashSet(StringComparer.Ordinal);
                }

                frontier = MergeFrontier(consumers
                    .SelectMany(file => file.Symbols!.DeclaredTypes
                        .Where(ReferencesFrontier)
                        .Where(declaration =>
                            !file.IsTargetTestProject ||
                            !file.Symbols.TestClassNames.Contains(declaration.Name, StringComparer.Ordinal))
                        .Select(declaration => new FrontierSymbol(
                            declaration.Name,
                            file.IsTargetTestProject || propagateShippingSourceReach
                                ? TestSelectionMode.AllReferencingClasses
                                : TestSelectionMode.OwnedClassOnly,
                            ConsumerFilter(declaration, frontier, knownMembersByType,
                                file.IsTargetTestProject ? helperPeers : propagateShippingSourceReach ? shippingFrontier : null,
                                (file.IsTargetTestProject ? helpersWithMultipleParts : shippingConsumersWithMultipleParts)
                                    ?.Contains(declaration.Name) == true,
                                isTestHelper: file.IsTargetTestProject)))));
                if (frontier.Length == 0)
                {
                    break;
                }
            }

            var selectedTestClasses = selectedByProject.Values.SelectMany(classes => classes)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return ReverseDependencyTestSelection.Resolved(selectedTestClasses, receipt,
                headroom with { SelectedTestClassCount = selectedTestClasses.Length }) with
            {
                DirectClassesByProject = directByProject,
                TestClassesByProject = new ReadOnlyDictionary<string, IReadOnlyList<string>>(
                    selectedByProject.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                        .ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)Array.AsReadOnly(pair.Value.ToArray()),
                            StringComparer.OrdinalIgnoreCase))
            };
        }
        catch (IOException exception)
        {
            return ReverseDependencyTestSelection.Unreadable(
                $"Reverse-dependency source I/O failed: {exception.Message}", headroom: headroom);
        }
        catch (UnauthorizedAccessException exception)
        {
            return ReverseDependencyTestSelection.Unreadable(
                $"Reverse-dependency source access failed: {exception.Message}", headroom: headroom);
        }
        catch (System.Xml.XmlException exception)
        {
            return ReverseDependencyTestSelection.Unreadable(
                $"Reverse-dependency project graph is malformed: {exception.Message}", headroom: headroom);
        }
        catch (ArgumentException exception)
        {
            return ReverseDependencyTestSelection.Unreadable(
                $"Reverse-dependency path evidence is malformed: {exception.Message}", headroom: headroom);
        }
        catch (NotSupportedException exception)
        {
            return ReverseDependencyTestSelection.Unreadable(
                $"Reverse-dependency path evidence is unsupported: {exception.Message}", headroom: headroom);
        }
        catch (Exception exception)
        {
            return ReverseDependencyTestSelection.Unreadable(
                $"Reverse-dependency evidence failed: {exception.Message}", headroom: headroom);
        }
    }

    internal static bool IsDeliberatelyPartialRepositoryRoot(string repositoryRoot) =>
        !Directory.Exists(Path.Combine(repositoryRoot, ".git")) &&
        !File.Exists(Path.Combine(repositoryRoot, ".git")) &&
        // Presence signal for declaration-reader selection only; Read fails closed when the dependent project is absent.
        !File.Exists(Path.Combine(repositoryRoot, "Mcg.AgentOrchestrator.sln")) &&
        !File.Exists(Path.Combine(
            repositoryRoot,
            InfrastructureTestProject.Replace('/', Path.DirectorySeparatorChar)));

    internal static RepositoryTestImpactHeadroom? MeasureIndexedSources(
        string repositoryRoot, int maximumIndexedSourceFiles)
    {
        try
        {
            repositoryRoot = Path.GetFullPath(repositoryRoot);
            var testProjectPath = ResolveWithinRepository(repositoryRoot, InfrastructureTestProject);
            if (testProjectPath is null || !File.Exists(testProjectPath)) return null;
            var closure = ReadIndexedSourceClosure(repositoryRoot, testProjectPath, out _);
            return closure is null ? null : new RepositoryTestImpactHeadroom(
                closure.Value.SourceOwnership.Count, maximumIndexedSourceFiles,
                null, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            System.Xml.XmlException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static (ProjectSnapshot[] Projects, Dictionary<string, string?> SourceOwnership)? ReadIndexedSourceClosure(
        string repositoryRoot, string testProjectPath, out string? failure,
        IReadOnlySet<string>? targetTestProjects = null)
    {
        targetTestProjects ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase) { testProjectPath };
        var projects = ReadProjectClosure(repositoryRoot, targetTestProjects, out failure);
        if (projects is null) return null;
        return (projects, ReadSourceOwnership(repositoryRoot, projects, targetTestProjects));
    }

    private static Dictionary<string, string?> ReadSourceOwnership(string repositoryRoot,
        IReadOnlyList<ProjectSnapshot> projects, IReadOnlySet<string> targetTestProjects)
    {
        var sourceOwnership = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in projects)
        {
            var projectDirectory = Path.GetDirectoryName(project.Path)!;
            var owner = targetTestProjects.Contains(project.Path) ? ToRepositoryPath(repositoryRoot, project.Path) : null;
            foreach (var sourcePath in FileSystemTestClassDeclarationReader
                .EnumerateProjectSourceFiles(projectDirectory))
            {
                sourceOwnership.TryAdd(sourcePath, owner);
            }
        }
        return sourceOwnership;
    }

    private static ProjectSnapshot[]? ReadProjectClosure(
        string repositoryRoot,
        IEnumerable<string> targetTestProjects,
        out string? failure)
    {
        failure = null;
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var projects = new List<ProjectSnapshot>();
        var pending = new Queue<string>();
        foreach (var target in targetTestProjects.Order(StringComparer.Ordinal)) pending.Enqueue(target);
        while (pending.Count > 0)
        {
            var projectPath = pending.Dequeue();
            if (!found.Add(projectPath))
            {
                continue;
            }

            var projectSource = SelectionFileReadProbe.ReadAllText(projectPath);
            var document = XDocument.Parse(projectSource, LoadOptions.None);
            projects.Add(new ProjectSnapshot(projectPath, HashText(projectSource)));
            var projectDirectory = Path.GetDirectoryName(projectPath)!;
            var projectReferences = document
                .Descendants()
                .Where(element => element.Name.LocalName.Equals("ProjectReference", StringComparison.Ordinal))
                .ToArray();
            if (projectReferences.Any(reference =>
                string.IsNullOrWhiteSpace(reference.Attribute("Include")?.Value)))
            {
                failure = $"ProjectReference in '{ToRepositoryPath(repositoryRoot, projectPath)}' has no Include path.";
                return null;
            }

            foreach (var reference in projectReferences
                .Select(element => element.Attribute("Include")!.Value)
                .Order(StringComparer.Ordinal))
            {
                var referencedPath = Path.GetFullPath(Path.Combine(projectDirectory, reference));
                if (!IsWithinRepository(repositoryRoot, referencedPath) || !File.Exists(referencedPath))
                {
                    failure = $"Project reference is outside the repository or unreadable: {reference}";
                    return null;
                }

                pending.Enqueue(referencedPath);
            }
        }

        return projects.OrderBy(project => project.Path, StringComparer.Ordinal).ToArray();
    }

    private static SourceSnapshot? ReadSnapshot(
        string repositoryRoot,
        IReadOnlyList<ProjectSnapshot> projects,
        IReadOnlyDictionary<string, string?> sourceOwnership,
        out string? failure, SelectionSourceTexts? sourceTexts, IReadOnlySet<string> targetTestProjects)
    {
        failure = null;
        var sources = new List<SourceFileSnapshot>(sourceOwnership.Count);
        long sourceBytes = 0;
        foreach (var pair in sourceOwnership.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var before = ReadFileVersion(pair.Key);
            var source = sourceTexts is null ? SelectionFileReadProbe.ReadAllText(pair.Key) : sourceTexts.Read(pair.Key);
            var after = ReadFileVersion(pair.Key);
            if (before != after)
            {
                failure =
                    $"Reverse-dependency source changed while it was indexed: {ToRepositoryPath(repositoryRoot, pair.Key)}";
                return null;
            }

            sourceBytes += after.Length;
            sources.Add(new SourceFileSnapshot(
                pair.Key,
                pair.Value is not null,
                source,
                HashText(source),
                after));
        }

        foreach (var project in projects)
        {
            if (!HashText(SelectionFileReadProbe.ReadAllText(project.Path)).Equals(project.ContentHash, StringComparison.Ordinal))
            {
                failure =
                    $"Reverse-dependency project graph changed while it was indexed: {ToRepositoryPath(repositoryRoot, project.Path)}";
                return null;
            }
        }

        var currentOwnership = ReadSourceOwnership(repositoryRoot, projects, targetTestProjects);

        if (currentOwnership.Count != sourceOwnership.Count ||
            currentOwnership.Any(pair =>
                !sourceOwnership.TryGetValue(pair.Key, out var ownership) || ownership != pair.Value))
        {
            failure = "Reverse-dependency source membership changed while it was indexed.";
            return null;
        }

        foreach (var source in sources)
        {
            if (ReadFileVersion(source.Path) != source.Version)
            {
                failure =
                    $"Reverse-dependency source changed while it was indexed: {ToRepositoryPath(repositoryRoot, source.Path)}";
                return null;
            }
        }

        var repositoryIdentity = ReadRepositoryIdentity(repositoryRoot, out var hasStableRepositoryIdentity);
        var fingerprint = BuildFingerprint(
            repositoryRoot,
            repositoryIdentity,
            hasStableRepositoryIdentity,
            projects,
            sources);
        return new SourceSnapshot(
            fingerprint,
            hasStableRepositoryIdentity,
            projects,
            sources,
            sourceBytes);
    }

    private static ReverseDependencyIndex? ParseSnapshot(
        SourceSnapshot snapshot,
        string repositoryRoot,
        ReverseDependencyIndexCache.BuildFile[]? sharedFiles,
        out string? failure,
        out int reparsedFileCount)
    {
        failure = null;
        reparsedFileCount = 0;
        var sources = snapshot.Sources;
        var parsed = new IndexedSourceFile?[sources.Count];
        var faults = new ExceptionDispatchInfo?[sources.Count];
        Parallel.For(0, sources.Count, new ParallelOptions { MaxDegreeOfParallelism = 8 }, index =>
        {
            try
            {
                var source = sources[index];
                if (sharedFiles is not null)
                    parsed[index] = sharedFiles[index].Entry.File;
                else if (CSharpTestClassScanner.TryReadSourceSymbols(source.Source, IdentifierStringPool.Process, out var symbols))
                    parsed[index] = new IndexedSourceFile(source.Path, source.IsTargetTestProject, symbols);
            }
            catch (Exception error)
            {
                faults[index] = ExceptionDispatchInfo.Capture(error);
            }
        });

        var files = new Dictionary<string, IndexedSourceFile>(sources.Count, StringComparer.OrdinalIgnoreCase);
        // Publish only in source order so the first parsing failure and its receipt stay stable.
        for (var index = 0; index < sources.Count; index++)
        {
            if (sharedFiles is null || sharedFiles[index].NeedsScan) reparsedFileCount++;
            var source = sources[index];
            faults[index]?.Throw();
            if (parsed[index] is not { } file)
            {
                failure =
                    $"Reverse-dependency source could not be parsed: {ToRepositoryPath(repositoryRoot, source.Path)}";
                return null;
            }

            files.Add(source.Path, file);
        }

        var knownMembersByType = files.Values
            .SelectMany(file => file.Symbols!.DeclaredTypes)
            .GroupBy(declaration => declaration.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => group.SelectMany(declaration => declaration.Members)
                    .Select(member => member.Name).ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal);
        return new ReverseDependencyIndex(new ReadOnlyDictionary<string, IndexedSourceFile>(files),
            new ReadOnlyDictionary<string, HashSet<string>>(knownMembersByType));
    }

    internal static void ClearCacheForTests() => ReverseDependencyIndexCache.Default.Clear();

    private static ReverseDependencyCacheReceipt CreateReceipt(
        SourceSnapshot snapshot,
        ReverseDependencyCacheDisposition disposition,
        int reparsedFileCount,
        int retainedSnapshotCount) =>
        new(
            disposition,
            snapshot.Fingerprint,
            snapshot.Sources.Count,
            snapshot.SourceBytes,
            reparsedFileCount,
            retainedSnapshotCount);

    private static string BuildFingerprint(
        string repositoryRoot,
        string repositoryIdentity,
        bool hasStableRepositoryIdentity,
        IReadOnlyList<ProjectSnapshot> projects,
        IReadOnlyList<SourceFileSnapshot> sources)
    {
        var builder = new StringBuilder();
        AppendIdentity(builder, CacheSchema);
        AppendIdentity(builder, Path.GetFullPath(repositoryRoot));
        AppendIdentity(builder, repositoryIdentity);
        if (!hasStableRepositoryIdentity)
        {
            // The symbolic HEAD text can stay the same across commits. Give each unresolved read its own fingerprint.
            AppendIdentity(builder, Guid.NewGuid().ToString("N"));
        }

        foreach (var project in projects)
        {
            AppendIdentity(builder, ToRepositoryPath(repositoryRoot, project.Path));
            AppendIdentity(builder, project.ContentHash);
        }

        foreach (var source in sources)
        {
            AppendIdentity(builder, ToRepositoryPath(repositoryRoot, source.Path));
            AppendIdentity(builder, source.IsTargetTestProject ? "test" : "production");
            AppendIdentity(builder, source.ContentHash);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))
            .ToLowerInvariant();
    }

    private static void AppendIdentity(StringBuilder builder, string value) =>
        builder.Append(value.Length).Append(':').Append(value).Append(';');

    private static string HashText(string source) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant();

    private static FileVersion ReadFileVersion(string path)
    {
        var info = new FileInfo(path);
        return new FileVersion(info.Length, info.LastWriteTimeUtc.Ticks);
    }

    internal static string ReadRepositoryIdentity(string repositoryRoot) =>
        ReadRepositoryIdentity(repositoryRoot, out _);

    private static string ReadRepositoryIdentity(string repositoryRoot, out bool hasStableRepositoryIdentity)
    {
        hasStableRepositoryIdentity = true;
        var markerPath = Path.Combine(repositoryRoot, ".git");
        if (!TryReadGitDirectory(out var gitDirectory, out var markerIdentity))
        {
            return markerIdentity;
        }

        var headPath = Path.Combine(gitDirectory, "HEAD");
        if (!File.Exists(headPath))
        {
            return markerIdentity;
        }

        var head = SelectionFileReadProbe.ReadAllText(headPath).Trim();
        var resolved = head;
        if (head.StartsWith("ref:", StringComparison.OrdinalIgnoreCase))
        {
            var commonDirectory = ReadCommonDirectory(gitDirectory);
            hasStableRepositoryIdentity = GitRefStoreReader.TryResolve(gitDirectory, commonDirectory, "HEAD", GitRefReadPolicy.LiteralRef,
                () => TryReadGitDirectory(out var finalGit, out var finalMarker) &&
                    finalGit == gitDirectory && finalMarker == markerIdentity &&
                    ReadCommonDirectory(finalGit) == commonDirectory &&
                    GitRefStoreReader.ReadBranchMetadataLine(headPath)?.Trim() == head, out var id);
            if (hasStableRepositoryIdentity)
            {
                resolved = id;
            }
        }

        return $"{markerIdentity};head={head};resolved={resolved}";

        bool TryReadGitDirectory(out string directory, out string identity)
        {
            directory = markerPath;
            if (File.Exists(markerPath))
            {
                var marker = SelectionFileReadProbe.ReadAllText(markerPath).Trim();
                identity = $"git:file:{HashText(marker)}";
                const string prefix = "gitdir:";
                if (!marker.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                directory = Path.GetFullPath(Path.Combine(repositoryRoot, marker[prefix.Length..].Trim()));
                return true;
            }

            var exists = Directory.Exists(markerPath);
            identity = exists ? "git:directory" : "git:none";
            return exists;
        }
    }

    private static string ReadCommonDirectory(string gitDirectory)
    {
        var commonDirectoryPath = Path.Combine(gitDirectory, "commondir");
        return File.Exists(commonDirectoryPath)
            ? Path.GetFullPath(Path.Combine(gitDirectory, SelectionFileReadProbe.ReadAllText(commonDirectoryPath).Trim()))
            : gitDirectory;
    }

    private static string NormalizeRepositoryPath(string path) =>
        path.Trim().Replace('\\', '/').TrimStart('/');

    private static string? ResolveWithinRepository(string repositoryRoot, string repositoryRelativePath)
    {
        var fullPath = Path.GetFullPath(Path.Combine(
            repositoryRoot,
            repositoryRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        return IsWithinRepository(repositoryRoot, fullPath) ? fullPath : null;
    }

    private static bool IsWithinRepository(string repositoryRoot, string path)
    {
        var root = Path.GetFullPath(repositoryRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
            Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static string ToRepositoryPath(string repositoryRoot, string path) =>
        Path.GetRelativePath(repositoryRoot, path).Replace('\\', '/');

    internal sealed record IndexedSourceFile(
        string Path,
        bool IsTargetTestProject,
        CSharpTestClassScanner.SourceSymbols? Symbols);

    internal sealed record ReverseDependencyIndex(
        IReadOnlyDictionary<string, IndexedSourceFile> Files,
        IReadOnlyDictionary<string, HashSet<string>> KnownMembersByType);

    private sealed record ProjectSnapshot(string Path, string ContentHash);

    private sealed record SourceSnapshot(
        string Fingerprint,
        bool HasStableRepositoryIdentity,
        IReadOnlyList<ProjectSnapshot> Projects,
        IReadOnlyList<SourceFileSnapshot> Sources,
        long SourceBytes);

    private sealed record SourceFileSnapshot(
        string Path,
        bool IsTargetTestProject,
        string Source,
        string ContentHash,
        FileVersion Version);

    private readonly record struct FileVersion(long Length, long LastWriteTimeUtcTicks);

    private static bool OverlapsAnyRange(
        int startLine,
        int endLine,
        IReadOnlyList<(int StartLine, int EndLine)> ranges) =>
        ranges.Any(range => startLine <= range.EndLine && range.StartLine <= endLine);

    private static IReadOnlySet<string>? SeedFilter(
        CSharpTestClassScanner.SourceTypeDeclaration declaration,
        IReadOnlyList<(int StartLine, int EndLine)>? ranges,
        bool isShippingFile,
        Func<string, HashSet<string>?, IReadOnlySet<string>?> closePartial)
    {
        if (ranges is not { Count: > 0 } || (!declaration.IsPartial && !isShippingFile))
            return null;

        var names = MemberNames(declaration.Members.Where(member => OverlapsAnyRange(member.StartLine, member.EndLine, ranges)));
        // Ignore shared braces only when the remaining identifiers are type declaration syntax.
        // A field on the same line can change independently of every scanned member.
        var compactPartial = declaration.IsPartial && declaration.StartLine == declaration.EndLine &&
            declaration.UnattributedIdentifiers is { } identifiers &&
            identifiers.All(identifier => identifier is
                "public" or "internal" or "protected" or "private" or "file" or
                "abstract" or "sealed" or "static" or "unsafe" or "new" or "readonly" or "ref" or
                "partial" or "class" or "struct" or "record" or "interface");
        if (names is null || declaration.UnattributedLines is not { } unattributedLines ||
            (!compactPartial && unattributedLines.Any(line => OverlapsAnyRange(line, line, ranges))) ||
            ranges.Any(range => range.StartLine <= declaration.EndLine && declaration.StartLine <= range.EndLine &&
                !IsCoveredByMembers(range.StartLine, range.EndLine, declaration.Members)))
        {
            return declaration.IsPartial ? closePartial(declaration.Name, null) : null;
        }

        if (declaration.IsPartial)
            return closePartial(declaration.Name, names);

        if (declaration.UnattributedIdentifiers is not { } unattributed ||
            declaration.Members.Any(member => member.ReferencedIdentifiers is null))
            return null;

        return CompleteMemberFilter(declaration.Members, names, unattributed);
    }

    private static bool IsCoveredByMembers(int startLine, int endLine, IReadOnlyList<SourceMemberDeclaration> members)
    {
        // The scanner emits member spans in source order.
        foreach (var member in members)
        {
            if (member.EndLine < startLine)
                continue;
            if (member.StartLine > startLine)
                return false;
            if (member.EndLine >= endLine)
                return true;

            startLine = member.EndLine + 1;
        }

        return false;
    }

    internal static IReadOnlySet<string>? ConsumerFilter(
        CSharpTestClassScanner.SourceTypeDeclaration declaration,
        IReadOnlyList<FrontierSymbol> frontier,
        IReadOnlyDictionary<string, HashSet<string>> knownMembersByType,
        IReadOnlySet<string>? shippingFrontier,
        bool hasMultipleReachedParts,
        bool isTestHelper)
    {
        var fallback = declaration.IsPartial ? MemberNames(declaration.Members) : null;
        // Caller expansion is local to a declaration. Keep every member of each reached part
        // when calls can cross between those parts.
        if (shippingFrontier is null || declaration.UnattributedIdentifiers is not { } unattributed ||
            hasMultipleReachedParts ||
            declaration.Members.Any(member => member.ReferencedIdentifiers is null))
            return fallback;

        bool HasShippingPeer(IReadOnlySet<string> identifiers) => identifiers.Any(identifier =>
            identifier != declaration.Name && shippingFrontier.Contains(identifier));

        if (HasShippingPeer(unattributed))
            return fallback;

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var symbol in frontier.Where(symbol => References(declaration, symbol, knownMembersByType)))
        {
            if (unattributed.Contains(symbol.Name) ||
                (symbol.MemberFilter is { } filter && unattributed.Overlaps(filter)))
                return fallback;

            var matchedMember = false;
            foreach (var member in declaration.Members)
            {
                var identifiers = member.ReferencedIdentifiers!;
                if (!identifiers.Contains(symbol.Name))
                    continue;

                if (symbol.MemberFilter is not null && !identifiers.Overlaps(symbol.MemberFilter))
                {
                    // A name-only use may reach the changed member indirectly (for example, through construction).
                    if (!knownMembersByType.TryGetValue(symbol.Name, out var knownMembers) || !identifiers.Overlaps(knownMembers))
                        return fallback;
                    continue;
                }

                matchedMember = true;
                names.Add(member.Name);
            }

            if (!matchedMember)
                return fallback;
        }

        // A forwarding member can reach the change through another consumer on this hop,
        // including through callbacks whose targets are outside this declaration.
        foreach (var member in declaration.Members)
            if (HasShippingPeer(member.ReferencedIdentifiers!))
                names.Add(member.Name);

        var memberFilter = CompleteMemberFilter(declaration.Members, names, unattributed);
        // Using statements and test fixture lifecycle hooks can invoke members without naming them.
        if (isTestHelper && memberFilter?.Any(name => name is "Dispose" or "DisposeAsync" or "InitializeAsync") == true)
            return fallback;

        return memberFilter ?? fallback;
    }

    private static IReadOnlySet<string>? CompleteMemberFilter(
        IReadOnlyList<SourceMemberDeclaration> members,
        HashSet<string> names,
        IReadOnlySet<string> unattributed)
    {
        if (names.Count == 0)
            return null;

        // Keep callers of matching members in this declaration, including chains of calls.
        int previousCount;
        do
        {
            previousCount = names.Count;
            foreach (var member in members)
                if (member.ReferencedIdentifiers!.Overlaps(names))
                    names.Add(member.Name);
        }
        while (names.Count != previousCount);

        return unattributed.Overlaps(names) ? null : names;
    }

    private static HashSet<string>? MemberNames(IEnumerable<SourceMemberDeclaration> members)
    {
        var names = members.Select(member => member.Name).ToHashSet(StringComparer.Ordinal);
        return names.Count > 0 ? names : null;
    }

    private static bool References(
        CSharpTestClassScanner.SourceTypeDeclaration declaration,
        FrontierSymbol symbol,
        IReadOnlyDictionary<string, HashSet<string>> knownMembersByType) =>
        declaration.ReferencedIdentifiers.Contains(symbol.Name) &&
        (symbol.MemberFilter is null || declaration.ReferencedIdentifiers.Overlaps(symbol.MemberFilter) ||
         !knownMembersByType.TryGetValue(symbol.Name, out var knownMembers) ||
         !declaration.ReferencedIdentifiers.Overlaps(knownMembers));

    private static FrontierSymbol[] MergeFrontier(IEnumerable<FrontierSymbol> symbols) =>
        symbols.GroupBy(symbol => symbol.Name, StringComparer.Ordinal)
            .Select(group => new FrontierSymbol(
                group.Key,
                group.Any(symbol => symbol.TestSelectionMode == TestSelectionMode.AllReferencingClasses)
                    ? TestSelectionMode.AllReferencingClasses
                    : TestSelectionMode.OwnedClassOnly,
                group.Any(symbol => symbol.MemberFilter is null)
                    ? null
                    : group.SelectMany(symbol => symbol.MemberFilter!).ToHashSet(StringComparer.Ordinal)))
            .OrderBy(symbol => symbol.Name, StringComparer.Ordinal)
            .ToArray();

    internal sealed record FrontierSymbol(
        string Name,
        TestSelectionMode TestSelectionMode,
        IReadOnlySet<string>? MemberFilter = null);

    internal enum TestSelectionMode
    {
        AllReferencingClasses,
        OwnedClassOnly
    }
}
