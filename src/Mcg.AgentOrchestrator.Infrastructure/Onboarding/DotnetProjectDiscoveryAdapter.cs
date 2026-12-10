using Mcg.AgentOrchestrator.Core;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using static Mcg.AgentOrchestrator.Infrastructure.ProjectFactHelpers;

namespace Mcg.AgentOrchestrator.Infrastructure;

/// <summary>Reads declarations; executes learned commands only with an explicitly supplied measurer.</summary>
public sealed class DotnetProjectDiscoveryAdapter : IProjectDiscoveryAdapter
{
    private const string Undetermined = "undetermined";
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly IReadOnlyList<string> RunnerProperties = DotnetTestMarkers.RunnerProperties;
    private readonly IDirectoryTraversal traversal;

    public DotnetProjectDiscoveryAdapter() : this(new DirectoryTraversal()) { }

    internal DotnetProjectDiscoveryAdapter(IDirectoryTraversal traversal) =>
        this.traversal = traversal ?? throw new ArgumentNullException(nameof(traversal));

    public ProjectModel Discover(string repositoryRoot, IReadOnlyCollection<string>? excludedDirectoryNames = null,
        IUnitCommandMeasurer? measurer = null, UnitCommandKinds measuredKinds = UnitCommandKinds.All)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Repository root does not exist: {root}");

        var questions = new List<ProjectOwnerQuestion>();
        var tracked = DiscoveryTrackedPaths.Read(root);
        tracked.AskIfDegraded(questions);
        var exclusions = DirectoryExclusions(excludedDirectoryNames);
        var discovery = EnumerateFiles(root, exclusions, tracked);
        var files = discovery.Files.Order(StringComparer.Ordinal).ToArray();
        foreach (var path in discovery.MissingDirectories.Select(path => Relative(root, path))
                     .Order(StringComparer.Ordinal).Distinct(PathComparer))
            Ask($"discovery/directories/{path}/membership",
                $"Discovery could not inspect directory '{path}'; project membership may be incomplete.",
                new FactSource(path, 1), questions);
        var solutions = RootSolutions(root, files).ToArray();
        var listed = new Dictionary<string, (string Name, FactSource Source)>(PathComparer);
        foreach (var solution in solutions)
        {
            foreach (var entry in ReadSolution(root, solution, questions))
                listed.TryAdd(entry.Path, (entry.Name, entry.Source));
        }

        var projects = files.Where(IsProjectFile).Concat(listed.Keys.Select(path => Path.GetFullPath(Path.Combine(root, path))))
            .Distinct(PathComparer).OrderBy(path => Relative(root, path), StringComparer.Ordinal).ToArray();
        var projectPaths = projects.ToHashSet(PathComparer);
        var units = new List<ProjectUnit>();
        var dependencies = new List<UnitDependency>();
        var setups = new List<UnitTestSetup>();
        var commands = new List<UnitCommands>();
        var globalRunner = ReadGlobalRunner(root, questions);
        foreach (var project in projects)
        {
            var id = Relative(root, project);
            var declaration = listed.GetValueOrDefault(id);
            var source = declaration.Source ?? new FactSource(id, 1);
            var confidence = declaration.Source is null ? FactConfidence.Low
                : solutions.Length > 1 ? FactConfidence.Medium : FactConfidence.High;
            var document = ReadXml(root, project, out var error);
            if (document?.Root?.Name.LocalName != "Project")
            {
                document = null;
                error ??= "The file has no Project root element.";
            }
            if (document is null)
            {
                confidence = FactConfidence.Low;
                if (File.Exists(project))
                    source = new FactSource(id, 1);
            }

            var reason = error ?? (declaration.Source is null
                ? "No solution establishes this unit's membership."
                : "Several solutions exist; confirm the canonical solution.");
            var location = Fact(id, confidence, source, $"units/{id}/location", reason, questions);
            var name = Fact(declaration.Name ?? Path.GetFileNameWithoutExtension(project), confidence,
                source, $"units/{id}/name", reason, questions);
            var properties = document?.Descendants().Where(element =>
                element.Parent?.Name.LocalName == "PropertyGroup")
                .Select(element => Evidence(root, project, element, element.Name.LocalName, element.Value.Trim()))
                .ToArray() ?? [];
            var packages = document?.Descendants().Where(element => element.Name.LocalName == "PackageReference" &&
                element.Attribute("Include") is not null)
                .Select(element => Evidence(root, project, element, "package", element.Attribute("Include")!.Value))
                .ToList() ?? [];
            if (document?.Root?.Attribute("Sdk") is { } sdk && sdk.Value.StartsWith("MSTest.Sdk", StringComparison.OrdinalIgnoreCase))
                packages.Add(Evidence(root, project, document.Root, "package", "MSTest.TestFramework"));

            var testStatus = document is not null && DotnetTestMarkers.IsMarkerFree(document)
                ? new ProjectFact<bool?>(false, new FactSource(id, 1), FactConfidence.High)
                : DiscoverTestStatus(id, properties, packages, source, questions);
            units.Add(new ProjectUnit(id, name, location, testStatus));
            if (testStatus.Value != false)
            {
                setups.Add(new UnitTestSetup(id,
                    DiscoverFramework(id, packages, source, questions),
                    DiscoverRunner(id, properties, packages, globalRunner, source, questions)));
            }

            commands.Add(DotnetUnitCommandDeriver.Derive(id, document, testStatus,
                setups.LastOrDefault(setup => setup.UnitId == id)?.Runner, questions));

            foreach (var reference in document?.Descendants().Where(element =>
                element.Name.LocalName == "ProjectReference") ?? [])
            {
                var include = reference.Attribute("Include")?.Value ?? Undetermined;
                var referenceSource = Source(root, project, reference);
                var resolved = ResolveProjectPath(root, Path.GetDirectoryName(project)!, include);
                var target = resolved is null ? include.Replace('\\', '/') : Relative(root, resolved);
                var reliable = resolved is not null && projectPaths.Contains(resolved) && File.Exists(resolved) && IsProjectFile(resolved) &&
                    IsReliable(reference, include);
                var edgeConfidence = reliable ? FactConfidence.High : FactConfidence.Low;
                dependencies.Add(new UnitDependency(id, target, referenceSource, edgeConfidence));
                if (!reliable)
                    Ask($"dependencies/{id}/{target}", "Confirm this conditional, missing, or unresolved project reference.", referenceSource, questions);
            }
        }

        var environment = DotnetEnvironmentNeedReader.Read(root, commands, questions);
        var measurements = UnitMeasurementCollector.Collect(root, commands, measurer, measuredKinds, questions);
        var hazards = DotnetSharedStateHazardReader.Read(root, units, dependencies, questions, tracked);
        var riskAreas = DotnetRiskAreaReader.Read(root, units, questions, tracked);
        var verifications = DotnetVerificationKindReader.Read(root, units, setups, questions);
        var conventions = GuidanceConventionReader.Read(root, questions, tracked);
        var learned = IntegrationBranchReader.Read(root);
        if (learned.Branch is null)
            Ask(LearnedIntegrationBranch.OwnerQuestionKey, $"What is the integration branch? {learned.Reason}",
                new FactSource(".git", 1), questions);
        else if (learned.Branch.Confidence != FactConfidence.High)
            Ask(LearnedIntegrationBranch.OwnerQuestionKey,
                $"Confirm that '{learned.Branch.Value}' is the integration branch learned from the checked-out branch hint.",
                learned.Branch.Source, questions);
        // Paths in the snapshot are relative to its logical root, independent of the discovery host.
        return new ProjectModel(ProjectModel.CurrentSchemaVersion, ".", units,
            dependencies.GroupBy(edge => (edge.FromUnit, edge.ToUnit))
                // Preserve the weakest declaration and its owner question rather than hiding uncertainty.
                .Select(group => group.OrderByDescending(edge => edge.Confidence).First())
                .OrderBy(edge => edge.FromUnit, StringComparer.Ordinal).ThenBy(edge => edge.ToUnit, StringComparer.Ordinal).ToArray(),
            setups, questions.DistinctBy(question => question.FactKey)
                .OrderBy(question => question.FactKey, StringComparer.Ordinal).ToArray(), commands, environment, measurements, hazards, learned.Branch, ProjectStack.Dotnet,
            RiskAreas: riskAreas, Conventions: conventions, Verifications: verifications);
    }

    private static ProjectFact<bool?> DiscoverTestStatus(string id, Declaration[] properties,
        List<Declaration> packages, FactSource fallback, List<ProjectOwnerQuestion> questions)
    {
        var status = properties.Where(property => property.Name == "IsTestProject").ToArray();
        var testPackages = packages.Where(package => FrameworkName(package.Value) is not null ||
            DotnetTestMarkers.IsTestSdkPackage(package.Value)).ToArray();
        if (status.Length == 1 && status[0].Reliable && bool.TryParse(status[0].Value, out var isTest) &&
            (isTest || testPackages.Length == 0))
            return new ProjectFact<bool?>(isTest, status[0].Source, FactConfidence.High);
        if (status.Length == 0 && testPackages.Any(package => package.Reliable))
            return new ProjectFact<bool?>(true, testPackages.First(package => package.Reliable).Source, FactConfidence.High);

        return Fact<bool?>(null, FactConfidence.Low, status.FirstOrDefault()?.Source ?? testPackages.FirstOrDefault()?.Source ?? fallback,
            $"units/{id}/isTest", "Is this unit a test unit? Its declarations do not establish an unconditional test status.", questions);
    }

    private static ProjectFact<string> DiscoverFramework(string id, List<Declaration> packages,
        FactSource fallback, List<ProjectOwnerQuestion> questions)
    {
        var candidates = packages.Where(package => FrameworkName(package.Value) is not null).ToArray();
        var names = candidates.Select(package => FrameworkName(package.Value)).Distinct().ToArray();
        if (names.Length == 1 && candidates.All(package => package.Reliable))
            return new ProjectFact<string>(names[0]!, candidates[0].Source, FactConfidence.High);

        return Fact(Undetermined, FactConfidence.Low, candidates.FirstOrDefault()?.Source ?? fallback,
            $"tests/{id}/framework", "Which test framework does this unit use? No single unconditional framework declaration was found.", questions);
    }

    private static ProjectFact<string> DiscoverRunner(string id, Declaration[] properties,
        List<Declaration> packages, Declaration? globalRunner, FactSource fallback, List<ProjectOwnerQuestion> questions)
    {
        var runnerFlags = properties.Where(property => RunnerProperties.Contains(property.Name, StringComparer.Ordinal)).ToArray();
        var mtpPackages = packages.Where(package => package.Value.StartsWith("xunit.v3.mtp-", StringComparison.OrdinalIgnoreCase) ||
            package.Value.StartsWith("xunit.v3.core.mtp-", StringComparison.OrdinalIgnoreCase)).ToArray();
        var sdk = packages.FirstOrDefault(package => DotnetTestMarkers.IsTestSdkPackage(package.Value));
        var vstestAdapter = packages.FirstOrDefault(package => DotnetTestMarkers.IsVstestAdapter(package.Value));
        string? runner = null;
        var source = runnerFlags.FirstOrDefault()?.Source ?? mtpPackages.FirstOrDefault()?.Source ?? sdk?.Source ?? fallback;
        var flagsReliable = runnerFlags.All(flag => flag.Reliable && bool.TryParse(flag.Value, out _));
        var enabled = runnerFlags.Where(flag => flag.Value.Equals("true", StringComparison.OrdinalIgnoreCase)).ToArray();
        var disabled = runnerFlags.Where(flag => flag.Value.Equals("false", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (flagsReliable && enabled.Length > 0 && disabled.Length == 0)
        {
            runner = "MTP";
            source = enabled[0].Source;
        }
        else if (flagsReliable && enabled.Length == 0 && mtpPackages.Length > 0 &&
            mtpPackages.All(package => package.Reliable) && sdk is null && vstestAdapter is null && disabled.Length == 0)
        {
            runner = "MTP";
            source = mtpPackages[0].Source;
        }
        else if (flagsReliable && enabled.Length == 0 && sdk is { Reliable: true } && vstestAdapter is { Reliable: true })
        {
            runner = "VSTest";
            source = sdk.Source;
        }

        if (runner is not null && globalRunner is not null &&
            !globalRunner.Value.Equals(runner == "MTP" ? "Microsoft.Testing.Platform" : "VSTest", StringComparison.OrdinalIgnoreCase))
        {
            runner = null;
            source = globalRunner.Source;
        }
        return runner is not null ? new ProjectFact<string>(runner, source, FactConfidence.High)
            : Fact(Undetermined, FactConfidence.Low, source, $"tests/{id}/runner",
                "Which test runner does this unit use? Declarations are missing, conditional, or conflicting; confirm the runner.", questions);
    }

    private static string? FrameworkName(string package) => DotnetTestMarkers.FrameworkName(package);

    private static IEnumerable<(string Path, string Name, FactSource Source)> ReadSolution(
        string root, string solution, List<ProjectOwnerQuestion> questions)
    {
        var entries = new List<(string Path, string Name, FactSource Source)>();
        if (Path.GetExtension(solution).Equals(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            var document = ReadXml(root, solution, out var error);
            if (document?.Root?.Name.LocalName != "Solution")
            {
                Ask($"solutions/{Relative(root, solution)}", $"Confirm solution membership: {error ?? "Invalid Solution root element."}",
                    new FactSource(Relative(root, solution), 1), questions);
                return entries;
            }
            foreach (var project in document.Descendants().Where(element => element.Name.LocalName == "Project"))
                Add(project.Attribute("Path")?.Value ?? "", project.Attribute("Name")?.Value, Source(root, solution, project));
        }
        else
        {
            string[] lines;
            try
            {
                lines = File.ReadAllLines(solution);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Ask($"solutions/{Relative(root, solution)}", $"Confirm solution membership: {exception.Message}",
                    new FactSource(Relative(root, solution), 1), questions);
                return entries;
            }
            for (var index = 0; index < lines.Length; index++)
            {
                var match = Regex.Match(lines[index], "^\\s*Project\\(\"[^\"]+\"\\)\\s*=\\s*\"([^\"]+)\",\\s*\"([^\"]+)\"");
                if (match.Success)
                    Add(match.Groups[2].Value, match.Groups[1].Value, new FactSource(Relative(root, solution), index + 1));
            }
        }
        return entries;

        void Add(string path, string? name, FactSource source)
        {
            if (!IsProjectFile(path))
            {
                if (Path.GetExtension(path).EndsWith("proj", StringComparison.OrdinalIgnoreCase))
                    Ask($"solutions/{Relative(root, solution)}/{path}",
                        "This project type is unsupported by this discovery adapter; confirm its unit and dependencies.", source, questions);
                return;
            }
            var resolved = ResolveProjectPath(root, Path.GetDirectoryName(solution)!, path);
            if (resolved is null)
                Ask($"solutions/{Relative(root, solution)}/{path}", "Confirm this unresolved solution project path; it was not read.", source, questions);
            else
                entries.Add((Relative(root, resolved), name ?? Path.GetFileNameWithoutExtension(resolved), source));
        }
    }

    private static Declaration? ReadGlobalRunner(string root, List<ProjectOwnerQuestion> questions)
    {
        var path = Path.Combine(root, "global.json");
        if (!File.Exists(path) || !IsSafePath(root, path))
            return null;
        try
        {
            var json = File.ReadAllText(path);
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (document.RootElement.TryGetProperty("test", out var test) && test.ValueKind == JsonValueKind.Object &&
                test.TryGetProperty("runner", out var runner) && runner.ValueKind == JsonValueKind.String)
            {
                var line = Array.FindIndex(json.Split('\n'), text => text.Contains("\"runner\"", StringComparison.Ordinal)) + 1;
                return new Declaration("runner", runner.GetString()!, new FactSource("global.json", Math.Max(1, line)), true);
            }
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            Ask("configuration/globalRunner", $"Confirm the test runner; global.json could not be read: {exception.Message}", new FactSource("global.json", 1), questions);
            return new Declaration("runner", Undetermined, new FactSource("global.json", 1), false);
        }
        return null;
    }

    private static XDocument? ReadXml(string root, string path, out string? error)
    {
        error = null;
        if (!IsSafePath(root, path))
        {
            error = "The path is a link or is outside the repository.";
            return null;
        }
        try
        {
            return XDocument.Load(path, LoadOptions.SetLineInfo);
        }
        catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
        {
            error = exception.Message;
            return null;
        }
    }

    private static HashSet<string> DirectoryExclusions(IReadOnlyCollection<string>? additional = null)
    {
        var exclusions = new HashSet<string>(additional ?? [], StringComparer.OrdinalIgnoreCase);
        exclusions.UnionWith(["bin", "obj", ".git"]);
        return exclusions;
    }

    private static IEnumerable<string> RootSolutions(string root, IEnumerable<string> files) =>
        files.Where(file => Path.GetDirectoryName(file) == root &&
            Path.GetExtension(file).ToLowerInvariant() is ".sln" or ".slnx");

    internal DotnetBuildTargetSelection SelectBuildTargets(string repositoryRoot)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
            var tracked = DiscoveryTrackedPaths.Read(root);
            var questions = new List<ProjectOwnerQuestion>();
            tracked.AskIfDegraded(questions);
            if (questions.Count > 0)
                return new([], [], Error: questions[0].Question);
            if (!tracked.HasTrackedPaths)
                return new([], [], Error: $"Could not establish tracked membership for '{root}'.");

            var exclusions = DirectoryExclusions();
            var discovery = EnumerateFiles(root, exclusions, tracked);
            if (discovery.MissingDirectories.Count != 0)
                return new([], [], Error: "Could not inspect " + string.Join(", ", discovery.MissingDirectories));

            var solutions = RootSolutions(root, discovery.Files)
                .GroupBy(file => Path.GetFileNameWithoutExtension(file), PathComparer)
                .Select(group => group.OrderByDescending(file => Path.GetExtension(file)
                    .Equals(".slnx", StringComparison.OrdinalIgnoreCase)).ThenBy(file => file, StringComparer.Ordinal).First())
                .Order(StringComparer.Ordinal).ToArray();
            if (solutions.Length > 0)
            {
                var projects = solutions.SelectMany(solution => ReadSolution(root, solution, questions))
                    .Select(entry => entry.Path).Distinct(PathComparer).Order(StringComparer.Ordinal).ToArray();
                // An out-of-root reference can still be reached by the build itself.
                // Only a failure to read the solution invalidates the examination.
                var unreadable = questions.FirstOrDefault(question =>
                    solutions.Any(solution => question.FactKey == $"solutions/{Relative(root, solution)}"));
                return unreadable is null
                    ? new(solutions.Select(solution => Relative(root, solution)).ToArray(), projects)
                    : new([], [], Error: unreadable.Question);
            }

            var projectFiles = discovery.Files.Where(IsProjectFile).Select(file => Relative(root, file))
                .Order(StringComparer.Ordinal).ToArray();
            if (projectFiles.Length > 0)
                return new(projectFiles, projectFiles);
            if (!WorktreeTreeDigest.TryCompute(root, out var digest, out var reason, out var failure, isReceiptCandidate: false))
                return new([], [], Error: WorktreeTreeDigestFailure.WithDetail(reason, failure));
            return new([], [], AbsenceProof: $"root={root}; tree_digest={digest}; tracked_root_solutions=0; tracked_projects=0; " +
                $"excluded_directories={string.Join(",", exclusions.Order(StringComparer.Ordinal))}; reparse_points=excluded");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new([], [], Error: error.Message);
        }
    }

    private TraversalResult EnumerateFiles(string root, HashSet<string> exclusions, DiscoveryTrackedPaths tracked)
    {
        var files = new List<string>();
        var missingDirectories = new List<string>();
        // Root enumeration must never acquire the missing-descendant policy.
        Visit(ReadEntries(root));
        EnsureRootPresent();
        return new TraversalResult(files, missingDirectories);

        (string[] Files, string[] Directories) ReadEntries(string directory) =>
            (traversal.EnumerateFiles(directory).ToArray(), traversal.EnumerateDirectories(directory).ToArray());

        void EnsureRootPresent()
        {
            // A throwing check preserves access/IO errors and detects root loss even after names were materialized.
            if ((traversal.GetAttributes(root) & FileAttributes.Directory) == 0)
                throw new DirectoryNotFoundException($"Repository root does not exist: {root}");
        }

        void Visit((string[] Files, string[] Directories) entries)
        {
            // File attributes and all project reads remain outside the directory handlers.
            foreach (var file in entries.Files)
                if (tracked.IncludesFile(file) &&
                    (IsProjectFile(file) || Path.GetExtension(file).ToLowerInvariant() is ".sln" or ".slnx") &&
                    (traversal.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                    files.Add(file);

            foreach (var directory in entries.Directories)
            {
                if (exclusions.Contains(Path.GetFileName(directory)))
                    continue;
                if (!tracked.IncludesDirectory(directory))
                    continue;
                FileAttributes attributes;
                try
                {
                    attributes = traversal.GetAttributes(directory);
                }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                {
                    EnsureRootPresent();
                    missingDirectories.Add(directory);
                    continue;
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                (string[] Files, string[] Directories) children;
                try
                {
                    children = ReadEntries(directory);
                }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                {
                    EnsureRootPresent();
                    missingDirectories.Add(directory);
                    continue;
                }
                // Recursion is outside the catch: a deeper failure belongs to its own directory.
                Visit(children);
            }
        }
    }

    // This instance-local seam owns only traversal operations, not general filesystem access.
    internal interface IDirectoryTraversal
    {
        FileAttributes GetAttributes(string path);
        IEnumerable<string> EnumerateFiles(string directory);
        IEnumerable<string> EnumerateDirectories(string directory);
    }

    private sealed class DirectoryTraversal : IDirectoryTraversal
    {
        public FileAttributes GetAttributes(string path) => File.GetAttributes(path);
        public IEnumerable<string> EnumerateFiles(string directory) => Directory.EnumerateFiles(directory);
        public IEnumerable<string> EnumerateDirectories(string directory) => Directory.EnumerateDirectories(directory);
    }

    private sealed record TraversalResult(List<string> Files, List<string> MissingDirectories);

    private static string? ResolveProjectPath(string root, string directory, string include)
    {
        if (string.IsNullOrWhiteSpace(include) || include.Contains("$(", StringComparison.Ordinal) ||
            include.Contains('@') || include.IndexOfAny(['*', '?', ';']) >= 0)
            return null;
        try
        {
            var path = Path.GetFullPath(Path.Combine(directory, include.Replace('\\', Path.DirectorySeparatorChar)));
            return IsSafePath(root, path) ? path : null;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsProjectFile(string path) => Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj";
    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
    private static FactSource Source(string root, string path, XElement element) =>
        new(Relative(root, path), Math.Max(1, ((IXmlLineInfo)element).LineNumber));
    private static Declaration Evidence(string root, string path, XElement element, string name, string value) =>
        new(name, value, Source(root, path, element), IsReliable(element, value));
    private static bool IsReliable(XElement element, string value) =>
        !value.Contains("$(", StringComparison.Ordinal) && !value.Contains("@(", StringComparison.Ordinal) &&
        !element.AncestorsAndSelf().Any(ancestor => ancestor.Attribute("Condition") is not null ||
            ancestor.Name.LocalName is "Choose" or "When" or "Otherwise" or "Target");

    private sealed record Declaration(string Name, string Value, FactSource Source, bool Reliable);
}
