using Mcg.AgentOrchestrator.Core;
using AcceptanceManifestCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static partial class AcceptancePolicyShardPlanner
{
    internal const string CoreProject = "src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj";
    internal const string ProvidersProject = "src/Mcg.AgentOrchestrator.Infrastructure.Providers/Mcg.AgentOrchestrator.Infrastructure.Providers.csproj";
    internal const string ExecutionProject = "src/Mcg.AgentOrchestrator.Execution/Mcg.AgentOrchestrator.Execution.csproj";
    internal const string InfrastructureProject = "src/Mcg.AgentOrchestrator.Infrastructure/Mcg.AgentOrchestrator.Infrastructure.csproj";
    internal const string AppProject = "src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj";
    internal const string CoreTestsProject = "tests/Mcg.AgentOrchestrator.Core.Tests/Mcg.AgentOrchestrator.Core.Tests.csproj";
    internal const string InfrastructureTestsProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
    internal const string AcceptanceTestsProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Acceptance/Mcg.AgentOrchestrator.Infrastructure.Acceptance.Tests.csproj";
    internal const string TestSupportProject = "tests/Mcg.AgentOrchestrator.TestSupport/Mcg.AgentOrchestrator.TestSupport.csproj";
    internal const string ProviderEnvironmentTestsProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ProviderEnvironment/Mcg.AgentOrchestrator.Infrastructure.ProviderEnvironment.Tests.csproj";
    internal const string CliTestsProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Cli/Mcg.AgentOrchestrator.Infrastructure.Cli.Tests.csproj";
    internal const string ExecutionTestsProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Execution/Mcg.AgentOrchestrator.Infrastructure.Execution.Tests.csproj";

    internal const string OwnerConsoleTestsProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/OwnerConsole/Mcg.AgentOrchestrator.Infrastructure.OwnerConsole.Tests.csproj";
    internal const string StorageRetentionTestsProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/StorageRetention/Mcg.AgentOrchestrator.Infrastructure.StorageRetention.Tests.csproj";

    internal enum BaseCacheEligibility { Ineligible, Always, WhenTargeted }

    internal sealed record ProjectTopologyEntry(BaseCacheEligibility CacheEligibility, string[] ReferencingProjects);

    // This graph owns impact propagation and cache eligibility. Edges point to consumers.
    internal static readonly IReadOnlyDictionary<string, ProjectTopologyEntry> ProjectTopology = new Dictionary<string, ProjectTopologyEntry>(StringComparer.OrdinalIgnoreCase)
    {
        [CoreProject] = new(BaseCacheEligibility.Always, [ExecutionProject, ProvidersProject, InfrastructureProject, AppProject, CoreTestsProject, InfrastructureTestsProject, AcceptanceTestsProject, TestSupportProject, ProviderEnvironmentTestsProject, CliTestsProject, ExecutionTestsProject, OwnerConsoleTestsProject, StorageRetentionTestsProject]),
        [ProvidersProject] = new(BaseCacheEligibility.Always, [ExecutionProject, InfrastructureProject, AppProject, InfrastructureTestsProject, ProviderEnvironmentTestsProject]),
        [ExecutionProject] = new(BaseCacheEligibility.Always, [InfrastructureProject, AppProject, InfrastructureTestsProject, AcceptanceTestsProject, TestSupportProject, ProviderEnvironmentTestsProject, CliTestsProject, ExecutionTestsProject]),
        [InfrastructureProject] = new(BaseCacheEligibility.Always, [AppProject, InfrastructureTestsProject, AcceptanceTestsProject, TestSupportProject, ProviderEnvironmentTestsProject, CliTestsProject, OwnerConsoleTestsProject, StorageRetentionTestsProject]),
        [AppProject] = new(BaseCacheEligibility.Always, [InfrastructureTestsProject, AcceptanceTestsProject, TestSupportProject, ProviderEnvironmentTestsProject, CliTestsProject, OwnerConsoleTestsProject, StorageRetentionTestsProject]),
        [CoreTestsProject] = new(BaseCacheEligibility.Always, [InfrastructureTestsProject]),
        [InfrastructureTestsProject] = new(BaseCacheEligibility.Always, []),
        [AcceptanceTestsProject] = new(BaseCacheEligibility.WhenTargeted, []),
        [TestSupportProject] = new(BaseCacheEligibility.Always, [InfrastructureTestsProject, OwnerConsoleTestsProject, StorageRetentionTestsProject]),
        [ProviderEnvironmentTestsProject] = new(BaseCacheEligibility.Always, []),
        [CliTestsProject] = new(BaseCacheEligibility.Always, []),
        [ExecutionTestsProject] = new(BaseCacheEligibility.WhenTargeted, []),
        [OwnerConsoleTestsProject] = new(BaseCacheEligibility.WhenTargeted, []),
        [StorageRetentionTestsProject] = new(BaseCacheEligibility.WhenTargeted, [])
    };

    internal static IReadOnlyList<string> CacheEligibleProjects(
        IEnumerable<string> targetedProjects, PolicyShardPlan policyShardPlan)
    {
        var targeted = targetedProjects.Where(project => !string.IsNullOrWhiteSpace(project)).ToArray();
        var topology = policyShardPlan.Topology.Graph;
        var ordered = OrderProjectTopology(topology);
        return ordered.Where(project => !policyShardPlan.IsAbsentProject(project) &&
            (topology[project].CacheEligibility == BaseCacheEligibility.Always ||
             topology[project].CacheEligibility == BaseCacheEligibility.WhenTargeted &&
             targeted.Any(target => ProjectMatches(target, project))))
            .ToArray();
    }

    internal static IReadOnlyList<string> OrderProjectTopology(IReadOnlyDictionary<string, ProjectTopologyEntry> topology)
    {
        var incoming = topology.Keys.ToDictionary(project => project, _ => 0, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in topology.Values)
        foreach (var consumer in entry.ReferencingProjects)
        {
            if (!incoming.ContainsKey(consumer))
                throw new InvalidOperationException($"Project topology has an unknown consumer: {consumer}");
            incoming[consumer]++;
        }
        var ready = new Queue<string>(topology.Keys.Where(project => incoming[project] == 0));
        var ordered = new List<string>();
        while (ready.TryDequeue(out var project))
        {
            ordered.Add(project);
            foreach (var consumer in topology[project].ReferencingProjects)
                if (--incoming[consumer] == 0)
                    ready.Enqueue(consumer);
        }
        if (ordered.Count != topology.Count)
            throw new InvalidOperationException("Project topology contains a dependency cycle.");
        return ordered;
    }

    internal static string? NormalizePath(string? path) =>
        string.IsNullOrWhiteSpace(path) ? path : path.Replace('\\', '/').Trim();

    internal static bool ChangeScopedAcceptanceEnabled(AcceptanceShardPolicySwitches? switches = null) =>
        AcceptanceShardPolicySwitches.ResolveChangeScoped(switches);

    internal static bool StructuralCoverageApplies(
        AcceptanceGateEngineSettings engineSettings,
        IReadOnlyList<string>? changedFiles) =>
        engineSettings.EnforceStructuralCoverage &&
        ClassifyDotnetShardDisposition(changedFiles) == DotnetShardDisposition.RunDotnetShards &&
        (changedFiles is null ||
            changedFiles.Count == 0 ||
            !RepositoryChangeClassifier.Classify(changedFiles).IsDocsOnly);

    internal static DotnetShardDisposition ClassifyDotnetShardDisposition(
        IReadOnlyList<string>? changedFiles)
    {
        if (changedFiles is null)
            return DotnetShardDisposition.RunDotnetShards;

        if (changedFiles.Count == 0)
            return DotnetShardDisposition.KnownEmptyCandidate;

        return changedFiles.All(IsStrictDocsTreePath)
            ? DotnetShardDisposition.DocsTreeOnlyCandidate
            : DotnetShardDisposition.RunDotnetShards;
    }

    private static bool IsStrictDocsTreePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) ||
            !path.Equals(path.Trim(), StringComparison.Ordinal) ||
            Path.IsPathRooted(path) ||
            path.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        var normalized = path.Replace('\\', '/');
        var segments = normalized.Split('/');
        return segments.Length > 1 &&
            segments[0].Equals("docs", StringComparison.OrdinalIgnoreCase) &&
            segments.All(segment =>
                !string.IsNullOrWhiteSpace(segment) &&
                !segment.Equals(".", StringComparison.Ordinal) &&
                !segment.Equals("..", StringComparison.Ordinal));
    }

    internal static string DotnetShardDispositionReason(DotnetShardDisposition disposition) =>
        disposition switch
        {
            DotnetShardDisposition.KnownEmptyCandidate => "known-empty-candidate",
            DotnetShardDisposition.DocsTreeOnlyCandidate => "docs-tree-only-candidate",
            _ => "run-dotnet-shards"
        };

    internal static (IReadOnlyList<(AcceptanceManifestCheck Check, AcceptanceObligationRetainedCheck Receipt)> Retained,
        IReadOnlyList<AcceptanceObligationUnresolvedSelector> Unresolved) ResolveObligationRetainedChecks(
        string worktreePath, DotnetShardDisposition disposition, IReadOnlyList<string>? changedFiles,
        IReadOnlyList<string>? obligationSelectors, IReadOnlyList<AcceptanceManifestCheck> manifestChecks,
        Func<string, IReadOnlyList<AcceptanceTestClassDescriptor>>? projectClasses)
    {
        if (disposition == DotnetShardDisposition.RunDotnetShards || obligationSelectors is not { Count: > 0 })
            return ([], []);

        // Use the project path as the resolver's coverage key. The manifest check keeps its name.
        var projects = manifestChecks.Where(check => check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase) &&
                check.Project?.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) == true && !IsFocusedProjectDotnetCheck(check))
            .Select(check => (Path: Path.GetFullPath(check.Project!, worktreePath), Check: check))
            .DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(item => item.Path, item => item.Check, StringComparer.OrdinalIgnoreCase);
        if (projects.Count == 0)
            return ([], obligationSelectors.Distinct(StringComparer.Ordinal)
                .Select(selector => new AcceptanceObligationUnresolvedSelector(selector, "no-whole-project-dotnet-check")).ToArray());

        var inventoryFailures = new SortedDictionary<string, string>(StringComparer.Ordinal);
        T? ReadProjectInventory<T>(string path, Func<T?> read) where T : class
        {
            try
            {
                return read();
            }
            catch (Exception error) when (error is InvalidDataException or System.Xml.XmlException ||
                AcceptanceTestSourceResolver.IsResolutionFailure(error))
            {
                var relativePath = Path.GetRelativePath(worktreePath, path).Replace('\\', '/');
                inventoryFailures.Add(relativePath, $"{error.GetType().Name}: {error.Message}");
                return null;
            }
        }

        Func<string, IReadOnlyList<AcceptanceTestClassDescriptor>?>? readClasses = projectClasses;
        readClasses ??= CreateObligationProjectInventoryReader(worktreePath, projects.Keys,
            path => ReadProjectInventory(path, () => ImpactReplayChangedSourceRouting.ReadTestProject(path)));
        var inventories = new Dictionary<string, AcceptanceWholeProjectCheckInventory>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, check) in projects)
        {
            var classesForProject = ReadProjectInventory(path, () => readClasses(check.Project!));
            if (classesForProject is not null)
                inventories.Add(path, new(path, check.Project!, classesForProject));
        }

        var failureDetail = inventoryFailures.Count == 0 ? null :
            string.Join("; ", inventoryFailures.Select(item => $"{item.Key}: {item.Value}"));
        AcceptanceObligationUnresolvedSelector ExplainMissing(string selector, string reason,
            IReadOnlyList<string>? closestCandidates = null)
        {
            // Any failed project could hold a well-formed selector that had no match.
            var detail = failureDetail is not null && AcceptanceUnresolvedObligationSelector.IsWellFormed(selector)
                ? failureDetail : null;
            return new(selector, detail is null ? reason : "project-inventory-unavailable")
            {
                Detail = detail,
                ClosestCandidateClassNames = closestCandidates
            };
        }

        var classes = inventories.Values.SelectMany(item => item.Classes).ToArray();
        if (classes.Length == 0)
            return ([], obligationSelectors.Distinct(StringComparer.Ordinal)
                .Select(selector => ExplainMissing(selector, "project-inventory-empty")).ToArray());

        // The resolver only checks this input for a nonempty change set. The disposition already proves the empty set is known.
        var resolverChanges = changedFiles is { Count: > 0 } ? changedFiles : [DotnetShardDispositionReason(disposition)];
        var selection = AcceptanceSelectedExecutionPlan.Create(resolverChanges, ReverseDependencyTestSelection.Resolved([]),
            [], classes, [], [], obligationSelectors,
            wholeProjectChecks: () => inventories.Values.ToArray(), selectableProjectChecks: () => []);
        var retained = selection.WholeProjectCoverage.GroupBy(item => item.CheckName, StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            var check = projects[group.Key];
            var names = group.Select(item => item.ClassFullName).ToHashSet(StringComparer.Ordinal);
            var narrowed = AcceptanceSelectedExecutionProjectCheckEntry.Create(inventories[group.Key], names, []);
            var selectors = group.Select(item => item.Selector).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return (narrowed.Apply(check), new AcceptanceObligationRetainedCheck(check.Name, check.Project!, selectors, narrowed.Lane.SelectedClasses));
        }).ToArray();
        var unresolved = selection.UnresolvedObligationSelectors.Select(item =>
            ExplainMissing(item.Selector, "no-inventoried-class-matches", item.ClosestCandidateClassNames)).ToArray();
        return (retained, unresolved);
    }

    private static Func<string, IReadOnlyList<AcceptanceTestClassDescriptor>?> CreateObligationProjectInventoryReader(
        string worktreePath, IEnumerable<string> projectPaths,
        Func<string, ImpactReplayChangedSourceRouting.Project?> readProject)
    {
        var projectDirectories = projectPaths.Select(path => Path.GetDirectoryName(path)!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var projects = projectPaths.Where(path => AcceptanceTestSourceResolver.IsWithinDirectory(path, worktreePath))
            .Select(readProject).OfType<ImpactReplayChangedSourceRouting.Project>()
            .ToDictionary(project => project.Path, StringComparer.OrdinalIgnoreCase);
        // Linked lane files can supply constants, but their read failures belong to the projects that compile them.
        var projectSources = projects.Values.SelectMany(project => project.Sources).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return project => projects.GetValueOrDefault(Path.GetFullPath(project, worktreePath)) is { Sources.Count: > 0 } match
            ? AcceptanceTestClassSourceScanner.ScanWithLaneConstants(worktreePath, match.Sources.ToArray(),
                sourceTexts: null, excludedProjectDirectories: projectDirectories, testProjectSources: projectSources)
            : null;
    }

    internal static IReadOnlyList<AcceptanceManifestCheck> ApplyDotnetShardDisposition(
        IReadOnlyList<AcceptanceManifestCheck> checks,
        DotnetShardDisposition disposition,
        IReadOnlyList<(AcceptanceManifestCheck Check, AcceptanceObligationRetainedCheck Receipt)> retained)
    {
        if (disposition == DotnetShardDisposition.RunDotnetShards)
            return checks;

        var reason = DotnetShardDispositionReason(disposition);
        return
        [
            .. checks.Where(check =>
                !check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase) &&
                !check.Name.Equals(reason, StringComparison.Ordinal)),
            .. retained.Select(item => item.Check),
            new AcceptanceManifestCheck
            {
                Name = reason,
                Type = "no-op",
                Arguments = ["dotnet-shards=omitted"]
            }
        ];
    }

    internal static IReadOnlyList<AcceptanceTestLane> SelectInfrastructureTestLanes(
        IReadOnlyList<AcceptanceTestLane> lanes,
        IReadOnlyList<string>? changedFiles,
        PolicyShardPlan policyShardPlan)
    {
        if (!policyShardPlan.Applies || policyShardPlan.ForceFull || changedFiles is null)
        {
            return lanes;
        }

        var normalizedFiles = changedFiles
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(NormalizePath)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalizedFiles.Length == 0)
        {
            return lanes;
        }

        var summary = RepositoryChangeClassifier.Classify(normalizedFiles);
        if (summary.HasBuildSystemChanges || summary.HasSecuritySensitiveChanges)
        {
            return lanes;
        }

        return lanes.Where(lane => !lane.RequiresBuildSystemChange).ToArray();
    }

    internal static PolicyShardPlan BuildPolicyShardPlan(
        IReadOnlyList<string>? changedFiles,
        AcceptanceShardPolicySwitches? switches = null) =>
        BuildPolicyShardPlan(changedFiles, switches, CandidateTreeProbe.AssumeAllPresent);

    private static PolicyShardPlan BuildPresentPolicyShardPlan(
        IReadOnlyList<string>? changedFiles,
        AcceptanceShardPolicySwitches? switches,
        AcceptanceProjectTopologySource topology)
    {
        if (changedFiles is null || changedFiles.Count == 0)
            return PolicyShardPlan.NotApplicable("no changed files");

        var normalizedFiles = changedFiles
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(NormalizePath)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalizedFiles.Length == 0)
            return PolicyShardPlan.NotApplicable("no changed files");

        var summary = RepositoryChangeClassifier.Classify(normalizedFiles);
        var changedProjects = normalizedFiles
            .Select(topology.MapPath)
            .OfType<string>()
            .Concat(normalizedFiles.SelectMany(topology.LinkedConsumers))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var closure = BuildProjectDependencyClosure(changedProjects, topology.Graph);
        var evidence = BuildPolicyShardEvidence(changedProjects, closure, topology);
        var fullShardReason = FullShardReason(normalizedFiles, summary, changedProjects, switches, topology: topology);
        return fullShardReason is not null
            ? PolicyShardPlan.Full($"{fullShardReason}; {evidence}", closure)
            : PolicyShardPlan.Scoped(evidence, closure);
    }

    private static string? FullShardReason(
        IReadOnlyList<string> changedFiles,
        RepositoryChangeSummary summary,
        IReadOnlyList<string> changedProjects,
        AcceptanceShardPolicySwitches? switches,
        bool pathClausesOnly = false,
        AcceptanceProjectTopologySource? topology = null)
    {
        if (!pathClausesOnly && FullShardOverrideEnabled(switches))
            return "MCG_ACCEPTANCE_FULL_SHARDS=1";

        if (!pathClausesOnly && !ChangeScopedAcceptanceEnabled(switches))
            return "MCG_ACCEPTANCE_CHANGE_SCOPED disabled";

        foreach (var path in changedFiles)
        {
            var fileName = Path.GetFileName(path);
            var extension = Path.GetExtension(path);
            if (extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".props", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".targets", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("global.json", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("AssemblyInfo.cs", StringComparison.OrdinalIgnoreCase))
            {
                return $"build-system file changed: {path}";
            }

            if (path.StartsWith("scripts/", StringComparison.OrdinalIgnoreCase))
                return $"script changed: {path}";

        }

        if (!pathClausesOnly && topology is { IsHome: false } && changedFiles.Any(path =>
                RepositoryChangeClassifier.Classify([path]).HasBehaviorChanges && topology.MapPath(path) is null))
            return "changed behavior file did not map to a manifest-declared project; selecting full manifest checks";

        if (!pathClausesOnly && !summary.IsDocsOnly && summary.HasBehaviorChanges && changedProjects.Count == 0)
            return "changed files did not map to a known project";

        return null;
    }

    private static bool FullShardOverrideEnabled(AcceptanceShardPolicySwitches? switches) =>
        AcceptanceShardPolicySwitches.ResolveFullShards(switches);

    private static HashSet<string> BuildProjectDependencyClosure(IReadOnlyList<string> changedProjects,
        IReadOnlyDictionary<string, ProjectTopologyEntry> topology)
    {
        var closure = new HashSet<string>(changedProjects, StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>(changedProjects);
        while (pending.Count > 0)
        {
            var project = pending.Dequeue();
            if (!topology.TryGetValue(project, out var entry))
                continue;

            foreach (var referencingProject in entry.ReferencingProjects)
            {
                if (closure.Add(referencingProject))
                    pending.Enqueue(referencingProject);
            }
        }

        return closure;
    }

    internal static string BuildPolicyShardEvidence(
        IReadOnlyList<string> changedProjects,
        IReadOnlySet<string> closure,
        AcceptanceProjectTopologySource? topology = null)
    {
        string Label(string project) => topology is { IsHome: false } ? project : ProjectLabel(project);
        var changed = changedProjects.Count == 0
            ? "(none)"
            : string.Join(", ", changedProjects.Select(Label));
        var affected = closure.Count == 0
            ? "(none)"
            : string.Join(", ", closure.OrderBy(Label, StringComparer.OrdinalIgnoreCase).Select(Label));
        return $"changed projects: {changed}; dependency closure: {affected}";
    }

    internal static string? TryMapPathToProject(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var normalized = NormalizePath(path)!;
        if (normalized.StartsWith("src/Mcg.AgentOrchestrator.Core/", StringComparison.OrdinalIgnoreCase))
            return CoreProject;
        if (normalized.StartsWith("src/Mcg.AgentOrchestrator.Infrastructure.Providers/", StringComparison.OrdinalIgnoreCase))
            return ProvidersProject;
        if (normalized.StartsWith("src/Mcg.AgentOrchestrator.Execution/", StringComparison.OrdinalIgnoreCase))
            return ExecutionProject;
        if (normalized.StartsWith("src/Mcg.AgentOrchestrator.Infrastructure/", StringComparison.OrdinalIgnoreCase))
            return InfrastructureProject;
        if (normalized.StartsWith("src/Mcg.AgentOrchestrator.App/", StringComparison.OrdinalIgnoreCase))
            return AppProject;
        if (normalized.StartsWith("tests/Mcg.AgentOrchestrator.Core.Tests/", StringComparison.OrdinalIgnoreCase))
            return CoreTestsProject;
        if (normalized.StartsWith("tests/Mcg.AgentOrchestrator.TestSupport/", StringComparison.OrdinalIgnoreCase))
            return TestSupportProject;
        if (normalized.StartsWith("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ProviderEnvironment/", StringComparison.OrdinalIgnoreCase))
            return ProviderEnvironmentTestsProject;
        if (normalized.StartsWith("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Cli/", StringComparison.OrdinalIgnoreCase))
            return CliTestsProject;
        if (normalized.StartsWith("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Acceptance/", StringComparison.OrdinalIgnoreCase)) return AcceptanceTestsProject;
        if (normalized.StartsWith("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Execution/", StringComparison.OrdinalIgnoreCase)) return ExecutionTestsProject;
        if (normalized.StartsWith("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/OwnerConsole/", StringComparison.OrdinalIgnoreCase)) return OwnerConsoleTestsProject;
        if (normalized.StartsWith("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/StorageRetention/", StringComparison.OrdinalIgnoreCase)) return StorageRetentionTestsProject;
        if (normalized.StartsWith("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/", StringComparison.OrdinalIgnoreCase))
            return InfrastructureTestsProject;
        return null;
    }

    internal static string ProjectLabel(string project) =>
        project.Equals(CoreProject, StringComparison.OrdinalIgnoreCase) ? "Core" :
        project.Equals(ProvidersProject, StringComparison.OrdinalIgnoreCase) ? "Infrastructure.Providers" :
        project.Equals(ExecutionProject, StringComparison.OrdinalIgnoreCase) ? "Execution" :
        project.Equals(InfrastructureProject, StringComparison.OrdinalIgnoreCase) ? "Infrastructure" :
        project.Equals(AppProject, StringComparison.OrdinalIgnoreCase) ? "App" :
        project.Equals(CoreTestsProject, StringComparison.OrdinalIgnoreCase) ? "Core.Tests" :
        project.Equals(InfrastructureTestsProject, StringComparison.OrdinalIgnoreCase) ? "Infrastructure.Tests" :
        project.Equals(TestSupportProject, StringComparison.OrdinalIgnoreCase) ? "TestSupport" :
        IsExtractedInfrastructureProject(project) ? ExtractedInfrastructureProjectLabel(project) :
        project;

    private static string ExtractedInfrastructureProjectLabel(string project)
    {
        var label = Path.GetFileNameWithoutExtension(NormalizePath(project));
        const string prefix = "Mcg.AgentOrchestrator.";
        return label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? label[prefix.Length..]
            : label;
    }

    internal static bool IsBroadInfrastructureTestCheck(AcceptanceManifestCheck check) =>
        check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(check.Project) &&
        ProjectMatches(check.Project, InfrastructureTestsProject) &&
        !check.Arguments.Any(argument => argument.Equals("--filter", StringComparison.OrdinalIgnoreCase));

    internal static bool IsFocusedProjectDotnetCheck(AcceptanceManifestCheck check) =>
        check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(check.Project) &&
        check.Project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) &&
        check.Arguments.Any(argument => argument.Equals("--filter", StringComparison.OrdinalIgnoreCase));

    internal static bool IsFocusedReverseDependentInfrastructureCheck(AcceptanceManifestCheck check) =>
        check.Name.Equals(RepositoryTestImpactPlanner.FocusedReverseDependentInfrastructureCheckName, StringComparison.OrdinalIgnoreCase) &&
        IsFocusedProjectDotnetCheck(check) && ProjectMatches(check.Project!, InfrastructureTestsProject);

    internal static bool IsFullPolicyShardCheck(AcceptanceManifestCheck check) =>
        IsPolicyShardProjectCheck(check) &&
        !check.Arguments.Any(argument => argument.Equals("--filter", StringComparison.OrdinalIgnoreCase));

    internal static bool IsPolicyShardProjectCheck(AcceptanceManifestCheck check) =>
        check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(check.Project) &&
        (ProjectMatches(check.Project, CoreTestsProject) ||
         ProjectMatches(check.Project, InfrastructureTestsProject) ||
         IsExtractedInfrastructureProject(check.Project));

    internal static bool IsSkippedPolicyShardCheck(AcceptanceManifestCheck check, PolicyShardPlan policyShardPlan) =>
        (check.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase) &&
         policyShardPlan.IsAbsentProject(check.Project)) ||
        (policyShardPlan.Topology.IsHome && policyShardPlan.Applies &&
        !policyShardPlan.ForceFull &&
        IsFullPolicyShardCheck(check) &&
        !policyShardPlan.IncludesProject(check.Project));

    internal static bool IsRunnablePolicyShardCheck(AcceptanceManifestCheck check, PolicyShardPlan policyShardPlan) =>
        policyShardPlan.Topology.IsHome && policyShardPlan.Applies &&
        !policyShardPlan.ForceFull &&
        IsPolicyShardProjectCheck(check) &&
        policyShardPlan.IncludesProject(check.Project);

    internal static bool IsExtractedInfrastructureProject(string project) =>
        RepositoryProjectOwnership.IsExtractedInfrastructureProject(NormalizePath(project));

    internal static bool ProjectMatches(string project, string expectedProject) =>
        NormalizePath(project)?.EndsWith(
            NormalizePath(expectedProject),
            StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsReplacedByFocusedProjectCheck(
        AcceptanceManifestCheck manifestCheck,
        IReadOnlyList<AcceptanceManifestCheck> focusedProjectChecks) =>
        manifestCheck.Type.Equals("dotnet-test", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(manifestCheck.Project) &&
        manifestCheck.Project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) &&
        !manifestCheck.Arguments.Any(argument => argument.Equals("--filter", StringComparison.OrdinalIgnoreCase)) &&
        focusedProjectChecks.Any(focused =>
            string.Equals(NormalizePath(focused.Project), NormalizePath(manifestCheck.Project), StringComparison.OrdinalIgnoreCase));

    internal static void AddPolicyShardReceiptResults(
        List<AcceptanceCheckResult> checks,
        IReadOnlyList<AcceptanceManifestCheck> manifestChecks,
        IReadOnlyList<AcceptanceManifestCheck> effectiveChecks,
        PolicyShardPlan policyShardPlan)
    {
        if (!policyShardPlan.Topology.IsHome || !policyShardPlan.Applies || policyShardPlan.ForceFull)
            return;

        foreach (var shard in manifestChecks.Where(IsFullPolicyShardCheck))
        {
            var existingIndex = checks.FindIndex(result =>
                result.Name.Equals(shard.Name, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                var existing = checks[existingIndex];
                var executionEvidence = $"changed file in dependency closure; {policyShardPlan.Evidence}";
                checks[existingIndex] = existing with
                {
                    ResultSummary = string.IsNullOrWhiteSpace(existing.ResultSummary)
                        ? executionEvidence
                        : $"{existing.ResultSummary}; {executionEvidence}"
                };
                continue;
            }

            if (!policyShardPlan.IncludesProject(shard.Project))
            {
                checks.Add(new AcceptanceCheckResult(
                    shard.Name,
                    true,
                    null,
                    null,
                    ResultSummary:
                    $"skipped: no changed file in dependency closure; shard project: {ProjectLabel(NormalizePath(shard.Project)!)}; {policyShardPlan.Evidence}"));
                continue;
            }

            var coveringCheck = effectiveChecks.FirstOrDefault(check =>
                IsPolicyShardProjectCheck(check) &&
                string.Equals(NormalizePath(check.Project), NormalizePath(shard.Project), StringComparison.OrdinalIgnoreCase));
            if (coveringCheck is null)
                continue;

            var coveringResult = checks.FirstOrDefault(result =>
                result.Name.Equals(coveringCheck.Name, StringComparison.OrdinalIgnoreCase));
            if (coveringResult is null)
                continue;

            checks.Add(new AcceptanceCheckResult(
                shard.Name,
                coveringResult.Passed,
                coveringResult.ExitCode,
                coveringResult.Passed ? null : coveringResult.OutputTail,
                coveringResult.ArtifactsPath,
                coveringResult.BrokerName,
                coveringResult.LeaseId,
                coveringResult.DurationMilliseconds,
                coveringResult.LockRemediationApplied,
                $"covered by: {coveringCheck.Name}; changed file in dependency closure; {policyShardPlan.Evidence}",
                CoveredBy: [coveringCheck.Name]));
        }
    }
}

internal sealed record PolicyShardPlan(
    bool Applies,
    bool ForceFull,
    string Evidence,
    IReadOnlySet<string> DependencyClosure)
{
    internal AcceptanceProjectTopologySource Topology { get; init; } = AcceptanceProjectTopologySource.Home;
    public IReadOnlySet<string> AbsentProjects { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    internal IReadOnlySet<string> SupportFallbackProjects { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    internal bool RequiresFullSupportRun(string? project) => project is not null &&
        SupportFallbackProjects.Contains(AcceptancePolicyShardPlanner.NormalizePath(project)!);

    public bool IsAbsentProject(string? project) =>
        !string.IsNullOrWhiteSpace(project) && AbsentProjects.Any(absent =>
            AcceptancePolicyShardPlanner.ProjectMatches(project, absent));

    public static PolicyShardPlan NotApplicable(string evidence) =>
        new(false, false, evidence, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    public static PolicyShardPlan Full(string evidence, IReadOnlySet<string> dependencyClosure) =>
        new(true, true, evidence, dependencyClosure);

    public static PolicyShardPlan Scoped(string evidence, IReadOnlySet<string> dependencyClosure) =>
        new(true, false, evidence, dependencyClosure);

    public bool IncludesProject(string? project) =>
        !IsAbsentProject(project) && (ForceFull ||
        !Applies ||
        RequiresFullSupportRun(project) ||
        (!string.IsNullOrWhiteSpace(project) &&
            DependencyClosure.Contains(AcceptancePolicyShardPlanner.NormalizePath(project)!)));
}
