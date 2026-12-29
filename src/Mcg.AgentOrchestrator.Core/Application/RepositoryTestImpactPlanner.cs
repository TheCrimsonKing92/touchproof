namespace Mcg.AgentOrchestrator.Core;

public sealed record RepositoryTestImpactCheck(
    string Name,
    IReadOnlyList<string> Command,
    string Reason,
    RepositoryTestProject? TestProject = null,
    IReadOnlyList<string>? TestClassSelections = null)
{
    // The project-wide command still owns acceptance selection. Pre-review can use these classes for focused evidence.
    [System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlyList<string> ChangedTestClasses { get; init; } = [];

    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal IReadOnlyList<string>? DirectReferenceTestClasses { get; init; }

    public string CommandLine => Command.Count == 0
        ? "(no command)"
        : string.Join(" ", Command);
}

public enum RepositoryTestProject
{
    Core,
    Infrastructure,
    Acceptance,
    ProviderEnvironment,
    Cli,
    StorageRetention,
    OwnerConsole
}

public enum ReverseDependencyDegradationKind
{
    IndexedSourceBound,
    ChangedSourceFileCount,
    Unreadable,
    FrontierSymbolBound,
    AmbiguousDeclaration,
    SelectedTestClassBound,
    ChangedFileUnmapped
}

public sealed record RepositoryTestImpactDegradation(ReverseDependencyDegradationKind Kind, string Reason);

public sealed record RepositoryTestImpactHeadroom(
    int? IndexedSourceFileCount,
    int IndexedSourceFileCap,
    int? SelectedTestClassCount,
    int? LargestFrontierSymbolCount)
{
    internal string Render() =>
        $"headroom indexed-files={Count(IndexedSourceFileCount)}/{IndexedSourceFileCap} " +
        $"selected-classes={Count(SelectedTestClassCount)} " +
        $"frontier-symbols={Count(LargestFrontierSymbolCount)}";

    private static string Count(int? value) =>
        value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a";
}

public sealed record RepositoryTestImpactPlan(
    bool RequiresBuild,
    bool RequiresBroadVerification,
    string Summary,
    IReadOnlyList<RepositoryTestImpactCheck> Checks,
    RepositoryTestImpactDegradation? ReverseDependencyDegradation = null,
    RepositoryTestImpactHeadroom? ReverseDependencyHeadroom = null);

public static partial class RepositoryTestImpactPlanner
{
    private const string FocusedReverseDependentCheckPrefix = "focused reverse-dependent ";
    internal const string FocusedReverseDependentInfrastructureCheckName = FocusedReverseDependentCheckPrefix +
        DeclaredTestProjectCatalog.InfrastructureCheck;

    internal static bool IsFocusedReverseDependentCheck(RepositoryTestImpactCheck check) =>
        check.Name.StartsWith(FocusedReverseDependentCheckPrefix, StringComparison.Ordinal);

    internal static RepositoryTestImpactCheck? RetainDirectReferences(RepositoryTestImpactCheck check)
    {
        var selected = check.TestClassSelections;
        if (selected is null || check.DirectReferenceTestClasses is not { Count: > 0 } direct)
            return null;

        var kept = selected.Intersect(direct, StringComparer.Ordinal).ToArray();
        if (kept.Length == 0) return null;
        if (kept.Length == selected.Count) return check;

        var command = check.Command.TakeWhile(argument => argument != "--filter");
        return check with
        {
            Command = [.. command, "--filter", ReverseClassFilter(kept)],
            TestClassSelections = kept,
            DirectReferenceTestClasses = kept
        };
    }

    private static string ReverseClassFilter(IEnumerable<string> classes) =>
        JoinFilterUnion(classes.Select(name => $"FullyQualifiedName~{name}"));

    internal sealed record TestClassFilterBuildResult(
        string? Filter,
        string? AbandonReason,
        IReadOnlyList<string> TestClasses);

    private static readonly DeclaredTestProjectCatalog.Project CoreTests =
        DeclaredTestProjectCatalog.Default.ForImpact(RepositoryTestProject.Core);
    private static readonly DeclaredTestProjectCatalog.Project InfrastructureTests =
        DeclaredTestProjectCatalog.Default.ForImpact(RepositoryTestProject.Infrastructure);
    private static readonly DeclaredTestProjectCatalog.Project AcceptanceTests =
        DeclaredTestProjectCatalog.Default.ForImpact(RepositoryTestProject.Acceptance);
    private static readonly DeclaredTestProjectCatalog.Project CliTests =
        DeclaredTestProjectCatalog.Default.ForImpact(RepositoryTestProject.Cli);

    private static readonly string[] CliInfrastructureClasses =
        ["CliCommandTests", "CliHelpTests"];

    private static readonly string CliInfrastructureFilter = BuildClassFilter(CliInfrastructureClasses);

    // The full suite is expressed as per-project runs rather than one solution-level
    // "dotnet test": the test projects are Microsoft.Testing.Platform, and a project-less
    // dotnet-test check cannot be routed to the MTP runner, so it always dies on .NET 10 with
    // "Testing with VSTest target is no longer supported".


    public static RepositoryTestImpactPlan Plan(IEnumerable<string> paths) =>
        Plan(RepositoryChangeClassifier.Classify(paths));

    public static RepositoryTestImpactPlan Plan(IEnumerable<string> paths, string repositoryRoot) =>
        Plan(RepositoryChangeClassifier.Classify(paths), repositoryRoot);

    public static RepositoryTestImpactPlan Plan(RepositoryChangeSummary summary) =>
        Plan(summary, FileSystemTestClassDeclarationReader.CreateForCurrentRepository());

    public static RepositoryTestImpactPlan Plan(
        RepositoryChangeSummary summary,
        string repositoryRoot)
        => Plan(summary, repositoryRoot, null);

    internal static RepositoryTestImpactPlan Plan(
        RepositoryChangeSummary summary, string repositoryRoot, SelectionSourceTexts? sourceTexts,
        DeclaredTestProjectCatalog? catalog = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        if (!Path.IsPathFullyQualified(repositoryRoot))
        {
            throw new ArgumentException(
                "The repository root must be an absolute path.",
                nameof(repositoryRoot));
        }

        ITestClassDeclarationReader declarationReader = ReverseDependencyTestImpactReader
            .IsDeliberatelyPartialRepositoryRoot(repositoryRoot)
                ? UnavailableTestClassDeclarationReader.Instance
                : new FileSystemTestClassDeclarationReader(repositoryRoot, sourceTexts: sourceTexts, catalog: catalog);
        return Plan(summary, declarationReader, CandidateTreeProbe.ForRepositoryRoot(repositoryRoot), catalog);
    }

    internal static RepositoryTestImpactPlan Plan(
        RepositoryChangeSummary summary,
        ITestClassDeclarationReader declarationReader) =>
        Plan(summary, declarationReader, CandidateTreeProbe.AssumeAllPresent);

    private static RepositoryTestImpactPlan PlanPresentPaths(
        RepositoryChangeSummary summary,
        ITestClassDeclarationReader declarationReader,
        DeclaredTestProjectCatalog catalog)
    {
        if (summary.Files.Count == 0)
        {
            return NoBuild("No changed files detected; inspect the branch diff before running tests.");
        }

        if (summary.HasGeneratedArtifacts)
        {
            return NoBuild("Generated artifacts are present; remove them before selecting verification commands.");
        }

        if (summary.IsDocsOnly)
        {
            return NoBuild("Documentation-only change; no build or test command is required.");
        }

        if (summary.HasBuildSystemChanges)
        {
            return FullSuite("Build configuration changed; run the full relevant dotnet suite.");
        }

        if (summary.HasSecuritySensitiveChanges)
        {
            return FullSuite("Security, sandbox, credential, or policy-sensitive paths changed; run broad tests and manual review.");
        }

        var checks = new List<RepositoryTestImpactCheck>();
        RepositoryTestImpactDegradation? reverseDependencyDegradation = null;
        var touchesCore = summary.Files.Any(file => StartsWith(file.Path, "src/Mcg.AgentOrchestrator.Core/") ||
            StartsWith(file.Path, CoreTests.Prefix));
        var acceptanceTestsPrefix = AcceptanceTests.Prefix;
        var cliTestsPrefix = CliTests.Prefix;
        var (nonCliSummary, cliTestSources, nestedTestSources) = PartitionTestSources(summary);
        var touchesAcceptanceTests = summary.Files.Any(file => StartsWith(file.Path, acceptanceTestsPrefix));
        var touchesInfrastructure = nonCliSummary.Files.Any(file =>
            StartsWith(file.Path, "src/Mcg.AgentOrchestrator.Infrastructure/") ||
            StartsWith(file.Path, "src/Mcg.AgentOrchestrator.Execution/") ||
            StartsWith(file.Path, "src/Mcg.AgentOrchestrator.Infrastructure.Providers/") ||
            StartsWith(file.Path, "src/Mcg.AgentOrchestrator.Infrastructure.OperatorComms/") ||
            StartsWith(file.Path, InfrastructureTests.Prefix) &&
            !StartsWith(file.Path, acceptanceTestsPrefix));
        var coreTestFilter = BuildChangedTestClassFilter(
            summary,
            CoreTests.Prefix,
            declarationReader);
        var infrastructureTestFilter = BuildChangedTestClassFilter(
            nonCliSummary,
            InfrastructureTests.Prefix,
            declarationReader,
            acceptanceTestsPrefix);
        var acceptanceTestFilter = BuildChangedTestClassFilter(
            summary,
            acceptanceTestsPrefix,
            declarationReader);
        var appSubsystems = summary.Files
            .Select(file => AppSubsystem(file.Path))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var touchesApp = appSubsystems.Length > 0;
        var touchesScriptsOrConfig = summary.Files.Any(file =>
            file.Categories.Contains(RepositoryChangeCategory.Script) ||
            file.Categories.Contains(RepositoryChangeCategory.Configuration));
        var focusedInfrastructureFilter = TryBuildFocusedInfrastructureFilter(
            summary,
            appSubsystems,
            declarationReader);

        var reverseDependencySelection = TrySelectReverseDependentInfrastructureTests(
            nonCliSummary,
            touchesInfrastructure,
            touchesApp,
            touchesScriptsOrConfig,
            focusedInfrastructureFilter is null,
            declarationReader);

        if (touchesCore)
        {
            if (coreTestFilter.Filter is not null &&
                !summary.Files.Any(file => StartsWith(file.Path, "src/Mcg.AgentOrchestrator.Core/")))
            {
                checks.Add(new RepositoryTestImpactCheck(
                    CoreTests.FocusedImpactCheck!,
                    [.. CoreTests.TestCommand, "--filter", coreTestFilter.Filter],
                    "Only Core test files changed; run the touched test classes.",
                    RepositoryTestProject.Core,
                    coreTestFilter.TestClasses));
            }
            else
            {
                checks.Add(new RepositoryTestImpactCheck(
                    CoreTests.ImpactCheck!,
                    CoreTests.TestCommand,
                    coreTestFilter.AbandonReason ?? "Core contracts changed or core tests changed.",
                    RepositoryTestProject.Core)
                {
                    ChangedTestClasses = coreTestFilter.TestClasses
                });
            }
        }

        if (reverseDependencySelection is { Outcome: ReverseDependencySelectionOutcome.Resolved } resolved &&
            resolved.TestClassNames.Count > 0)
        {
            foreach (var project in catalog.InfrastructureFallbackProjects)
            {
                var isUmbrella = project.Path == DeclaredTestProjectCatalog.InfrastructurePath;
                var classes = resolved.TestClassesByProject is { } byProject
                    ? byProject.GetValueOrDefault(project.Path)
                    : isUmbrella ? resolved.TestClassNames : null;
                if (classes is not { Count: > 0 })
                    continue;

                checks.Add(new RepositoryTestImpactCheck(
                    FocusedReverseDependentCheckPrefix + project.ImpactCheck,
                    [.. project.TestCommand, "--filter", ReverseClassFilter(classes)],
                    AppendReverseDependencyCacheReceipt(
                        touchesApp
                            ? "App orchestration changed without a filename match; run tests covering its two-hop consumers."
                            : "Core production behavior changed; run integration tests that reference its bounded two-hop consumers.",
                        resolved.CacheReceipt, resolved.Headroom),
                    project.ImpactIdentity, classes)
                {
                    DirectReferenceTestClasses = resolved.DirectClassesByProject?.GetValueOrDefault(project.Path)
                });
            }
        }
        else if (reverseDependencySelection is
            { Outcome: ReverseDependencySelectionOutcome.Unreadable or ReverseDependencySelectionOutcome.Abandoned } degraded)
        {
            reverseDependencyDegradation = new RepositoryTestImpactDegradation(
                degraded.DegradationKind ?? throw new InvalidOperationException("Degraded selection has no reason kind."),
                degraded.Reason ?? throw new InvalidOperationException("Degraded selection has no reason text."));
            checks.Add(new RepositoryTestImpactCheck(
                InfrastructureTests.ImpactCheck!,
                InfrastructureTests.TestCommand,
                AppendReverseDependencyCacheReceipt(
                    degraded.Reason ?? "Reverse-dependency evidence was unavailable; run the full Infrastructure test suite.",
                    degraded.CacheReceipt, degraded.Headroom),
                RepositoryTestProject.Infrastructure));
        }

        if (touchesAcceptanceTests)
        {
            checks.Add(new RepositoryTestImpactCheck(
                acceptanceTestFilter.Filter is null ? AcceptanceTests.ImpactCheck! : AcceptanceTests.FocusedImpactCheck!,
                acceptanceTestFilter.Filter is null
                    ? AcceptanceTests.TestCommand
                    : [.. AcceptanceTests.TestCommand, "--filter", acceptanceTestFilter.Filter],
                acceptanceTestFilter.AbandonReason ?? "Acceptance execution-owner tests changed; run their independently owned project.",
                RepositoryTestProject.Acceptance,
                acceptanceTestFilter.Filter is null ? null : acceptanceTestFilter.TestClasses));
        }

        if (focusedInfrastructureFilter is not null && infrastructureTestFilter.AbandonReason is null)
        {
            var filter = JoinFilters(focusedInfrastructureFilter.Value.Filter, infrastructureTestFilter.Filter);
            var selectedClasses = focusedInfrastructureFilter.Value.TestClasses
                .Concat(infrastructureTestFilter.TestClasses)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            checks.Add(new RepositoryTestImpactCheck(
                focusedInfrastructureFilter.Value.Name,
                [.. InfrastructureTests.TestCommand, "--filter", filter],
                focusedInfrastructureFilter.Value.Reason,
                RepositoryTestProject.Infrastructure,
                selectedClasses));
        }
        else if (infrastructureTestFilter.Filter is not null &&
            !summary.Files.Any(file => StartsWith(file.Path, "src/Mcg.AgentOrchestrator.Infrastructure/")) &&
            !summary.Files.Any(file => StartsWith(file.Path, "src/Mcg.AgentOrchestrator.Execution/")) &&
            !summary.Files.Any(file => StartsWith(file.Path, "src/Mcg.AgentOrchestrator.Infrastructure.Providers/")) &&
            !touchesApp &&
            !touchesScriptsOrConfig)
        {
            checks.Add(new RepositoryTestImpactCheck(
                InfrastructureTests.FocusedImpactCheck!,
                [.. InfrastructureTests.TestCommand, "--filter", infrastructureTestFilter.Filter],
                "Only Infrastructure test files changed; run the touched test classes.",
                RepositoryTestProject.Infrastructure,
                infrastructureTestFilter.TestClasses));
        }
        else if (touchesInfrastructure || touchesApp || touchesScriptsOrConfig)
        {
            checks.Add(new RepositoryTestImpactCheck(
                InfrastructureTests.ImpactCheck!,
                InfrastructureTests.TestCommand,
                infrastructureTestFilter.AbandonReason ??
                (touchesApp && appSubsystems.Length > 1
                    ? "Multiple App subsystems changed; run the full Infrastructure test suite."
                    : touchesApp
                    ? "App behavior lacks a focused test-impact mapping; run the full Infrastructure test suite."
                    : "Infrastructure, script, or configuration behavior changed."),
                RepositoryTestProject.Infrastructure)
            {
                ChangedTestClasses = infrastructureTestFilter.TestClasses
            });
        }

        if (cliTestSources.Length > 0)
        {
            var cliTestFilter = BuildChangedTestClassFilter(summary, cliTestsPrefix, declarationReader);
            checks.Add(new RepositoryTestImpactCheck(
                CliTests.FocusedImpactCheck!,
                cliTestFilter.Filter is null ? CliTests.TestCommand : [.. CliTests.TestCommand, "--filter", cliTestFilter.Filter],
                cliTestFilter.AbandonReason ?? "Cli test files changed; run the touched test classes.",
                RepositoryTestProject.Cli,
                cliTestFilter.Filter is null ? null : cliTestFilter.TestClasses));
        }

        foreach (var route in RepositoryTestImpactPlannerNestedProjects.Routes)
        {
            var sources = nestedTestSources.Where(file => StartsWith(file.Path, route.Prefix) &&
                file.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (sources.Length == 0)
                continue;

            var selections = sources.Select(file => BuildChangedTestClassFilter(
                summary with { Files = [file] }, route.Prefix, declarationReader)).ToArray();
            var classes = selections.Where(selection => selection.Filter is not null)
                .SelectMany(selection => selection.TestClasses)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
            var filter = classes.Length == 0 ? null : JoinFilterUnion(classes.Select(name => $"FullyQualifiedName~{name}"));
            checks.Add(new RepositoryTestImpactCheck(
                filter is null ? route.CheckName : route.FocusedName,
                filter is null ? route.Command : [.. route.Command, "--filter", filter],
                filter is null
                    ? selections.Select(selection => selection.AbandonReason).FirstOrDefault(reason => reason is not null)
                        ?? "Nested test files changed; run their project."
                    : "Nested test files changed; run the touched test classes.",
                route.TestProject,
                filter is null ? null : classes));
        }

        var distinctChecks = checks
            .GroupBy(check => check.CommandLine, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();

        if (distinctChecks.Length == 0)
        {
            return FullSuite("Changed files do not map to a narrower test target; run the full relevant dotnet suite.");
        }

        return new RepositoryTestImpactPlan(
            RequiresBuild: true,
            // Reaching here means narrow per-project checks were selected, so the TEST scope is not
            // broad even when the change is escalation-broad (core/infra). Escalation/review breadth
            // stays on summary.RequiresBroadVerification so core/infra changes still escalate.
            RequiresBroadVerification: false,
            Summary: distinctChecks.Length == 1
                ? $"Selected {distinctChecks[0].Name} from changed file scope."
                : $"Selected {distinctChecks.Length} test commands from changed file scope.",
            Checks: distinctChecks,
            ReverseDependencyDegradation: reverseDependencyDegradation,
            ReverseDependencyHeadroom: reverseDependencySelection?.Headroom);
    }

    private static string AppendReverseDependencyCacheReceipt(
        string reason,
        ReverseDependencyCacheReceipt? receipt,
        RepositoryTestImpactHeadroom? headroom) =>
        receipt is null ? reason : $"{reason} {receipt.Render()}" +
            (headroom is null ? "" : $" {headroom.Render()}");

    private static RepositoryTestImpactPlan NoBuild(string summary) =>
        new(
            RequiresBuild: false,
            RequiresBroadVerification: false,
            Summary: summary,
            Checks:
            [
                new RepositoryTestImpactCheck(
                    "test impact: no build required",
                    [],
                    summary)
            ]);

    private static RepositoryTestImpactPlan FullSuite(string summary) =>
        new(
            RequiresBuild: true,
            RequiresBroadVerification: true,
            Summary: summary,
            Checks: DeclaredTestProjectCatalog.Default.Projects
                .Where(project => project.ImpactIdentity is not null)
                .Select(project => new RepositoryTestImpactCheck(project.ImpactCheck!, project.TestCommand,
                    summary, project.ImpactIdentity)).ToArray());

    private static bool StartsWith(string path, string prefix) =>
        path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    internal static TestClassFilterBuildResult ReadChangedInfrastructureTestClasses(
        IEnumerable<string> changedPaths, string repositoryRoot)
    {
        var (summary, _, _) = PartitionTestSources(RepositoryChangeClassifier.Classify(changedPaths));
        return BuildChangedTestClassFilter(summary, InfrastructureTests.Prefix,
            new FileSystemTestClassDeclarationReader(repositoryRoot),
            AcceptanceTests.Prefix);
    }

    private static (RepositoryChangeSummary Infrastructure, RepositoryChangedFile[] Cli,
        RepositoryChangedFile[] Nested) PartitionTestSources(RepositoryChangeSummary summary)
    {
        var cli = summary.Files.Where(file =>
            StartsWith(file.Path, CliTests.Prefix) &&
            file.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToArray();
        var nested = summary.Files.Where(file =>
            RepositoryTestImpactPlannerNestedProjects.Routes.Any(route => StartsWith(file.Path, route.Prefix))).ToArray();
        return (summary with { Files = summary.Files.Except(cli).Except(nested).ToArray() }, cli, nested);
    }

    private static TestClassFilterBuildResult BuildChangedTestClassFilter(
        RepositoryChangeSummary summary,
        string testProjectPrefix,
        ITestClassDeclarationReader declarationReader,
        string? excludedPrefix = null)
    {
        var changedTestSources = summary.Files
            .Where(file => StartsWith(file.Path, testProjectPrefix))
            .Where(file => excludedPrefix is null || !StartsWith(file.Path, excludedPrefix))
            .Where(file => Path.GetExtension(file.Path).Equals(".cs", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (changedTestSources.Length == 0)
        {
            return new TestClassFilterBuildResult(null, null, []);
        }

        var classFilters = new List<string>();
        TestClassDeclarations? projectDeclarations = null;
        var routesExtractedProjects = testProjectPrefix.Equals(
            RepositoryProjectOwnership.InfrastructureTestsRoot, StringComparison.OrdinalIgnoreCase);
        foreach (var file in changedTestSources)
        {
            var nestedProject = declarationReader.ReadNestedProjectFile(testProjectPrefix, file.Path);
            if (nestedProject is not null &&
                !(routesExtractedProjects && RepositoryProjectOwnership.IsExtractedInfrastructureProject(nestedProject)))
            {
                continue;
            }

            var fileName = Path.GetFileName(file.Path);
            var baseName = TestIdentityFilenameAssumption.GetClassNameCandidate(file.Path);
            var declarations = declarationReader.ReadFile(file.Path);
            if (declarations.Outcome == TestClassDeclarationOutcome.Resolved)
            {
                classFilters.AddRange(declarations.ClassNames.Select(name => $"FullyQualifiedName~{name}"));

                if (baseName is not null &&
                    !baseName.Contains('.', StringComparison.Ordinal) &&
                    !declarations.ClassNames.Contains(baseName, StringComparer.OrdinalIgnoreCase))
                {
                    projectDeclarations ??= declarationReader.ReadProject(testProjectPrefix);
                    var stemResolves = projectDeclarations.Outcome == TestClassDeclarationOutcome.Resolved
                        ? projectDeclarations.ClassNames.Any(name =>
                            name.StartsWith(baseName, StringComparison.OrdinalIgnoreCase))
                        : declarations.ClassNames.Any(name =>
                            name.StartsWith(baseName, StringComparison.OrdinalIgnoreCase));
                    if (stemResolves)
                    {
                        classFilters.Add($"FullyQualifiedName~{baseName}");
                    }
                    else if (projectDeclarations.Outcome != TestClassDeclarationOutcome.Resolved)
                    {
                        return new TestClassFilterBuildResult(
                            null,
                            $"Focused test selection was abandoned because the legacy selector for {fileName} could not be resolved against project declarations; run the project unfiltered.",
                            []);
                    }
                }

                continue;
            }

            if (declarations.Outcome == TestClassDeclarationOutcome.NoQualifyingClass)
            {
                return new TestClassFilterBuildResult(
                    null,
                    $"Focused test selection was abandoned because {fileName} declares no qualifying test class; run the project unfiltered.",
                    []);
            }

            if (declarations.Outcome == TestClassDeclarationOutcome.Unreadable)
            {
                return new TestClassFilterBuildResult(
                    null,
                    $"Focused test selection was abandoned because declarations could not be read from {fileName}; run the project unfiltered.",
                    []);
            }

            if (baseName?.Contains('.', StringComparison.Ordinal) == true)
            {
                return new TestClassFilterBuildResult(
                    null,
                    $"Focused test selection was abandoned because declarations could not be read from dotted test file {fileName}; run the project unfiltered.",
                    []);
            }

            if (!string.IsNullOrWhiteSpace(baseName))
            {
                // Preserve the legacy behavior when declaration inspection is unavailable.
                classFilters.Add($"FullyQualifiedName~{baseName}");
            }
        }

        var distinctFilters = classFilters
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new TestClassFilterBuildResult(
            distinctFilters.Length == 0 ? null : string.Join("|", distinctFilters),
            null,
            distinctFilters.Select(filter => filter["FullyQualifiedName~".Length..]).ToArray());
    }

    private static string JoinFilters(string left, string? right) =>
        string.IsNullOrWhiteSpace(right) ? left : JoinFilterUnion([left, right]);

    private static string JoinFilterUnion(IEnumerable<string> filters) =>
        string.Join(
            "|",
            filters
                .Where(filter => !string.IsNullOrWhiteSpace(filter))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(ParenthesizeCompositeFilter));

    private static string ParenthesizeCompositeFilter(string filter)
    {
        var trimmed = filter.Trim();
        if (trimmed.StartsWith("(", StringComparison.Ordinal) &&
            trimmed.EndsWith(")", StringComparison.Ordinal))
        {
            return trimmed;
        }

        return trimmed.Contains('|') ||
            trimmed.Contains('&')
            ? $"({trimmed})"
            : trimmed;
    }

    private static (string Name, string Filter, string Reason, IReadOnlyList<string> TestClasses)? TryBuildFocusedInfrastructureFilter(
        RepositoryChangeSummary summary,
        string[] appSubsystems,
        ITestClassDeclarationReader declarationReader)
    {
        if (!CanUseFocusedAppFilters(summary))
            return null;

        var filters = new List<string>();
        var names = new List<string>();
        var testClasses = new List<string>();
        foreach (var subsystem in appSubsystems.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (subsystem.Equals("cli", StringComparison.OrdinalIgnoreCase))
            {
                filters.Add(CliInfrastructureFilter);
                names.Add("CLI");
                testClasses.AddRange(CliInfrastructureClasses);
                continue;
            }

            if (subsystem.Equals("orchestration", StringComparison.OrdinalIgnoreCase))
            {
                var orchestrationBaseNames = summary.Files
                    .Where(file => StartsWith(file.Path, "src/Mcg.AgentOrchestrator.App/Orchestration/"))
                    .Select(file => TestIdentityFilenameAssumption.GetClassNameCandidate(file.Path))
                    .ToArray();
                if (orchestrationBaseNames.Any(name => name is null || name.Contains('.', StringComparison.Ordinal)))
                    return null;

                var derivedClassNames = orchestrationBaseNames
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(name => $"{name}Tests")
                    .ToArray();
                if (derivedClassNames.Length == 0)
                    return null;

                var projectDeclarations = declarationReader.ReadProject(
                    InfrastructureTests.Prefix);
                if (projectDeclarations.Outcome is not (
                    TestClassDeclarationOutcome.Resolved or
                    TestClassDeclarationOutcome.Unavailable))
                {
                    return null;
                }

                var resolvedClassNames = projectDeclarations.Outcome == TestClassDeclarationOutcome.Unavailable
                    ? derivedClassNames
                    : derivedClassNames
                        .Where(name => projectDeclarations.ClassNames.Contains(name, StringComparer.Ordinal))
                        .ToArray();
                if (resolvedClassNames.Length != derivedClassNames.Length)
                    return null;

                var orchestrationFilters = resolvedClassNames
                    .Select(name => $"FullyQualifiedName~{name}")
                    .ToArray();

                filters.Add(JoinFilterUnion(orchestrationFilters));
                names.Add("orchestration");
                testClasses.AddRange(resolvedClassNames);
                continue;
            }

            return null;
        }

        if (filters.Count == 0)
            return null;

        return (
            filters.Count == 1
                ? $"focused {names[0]} infrastructure tests"
                : $"focused {string.Join("+", names)} infrastructure tests",
            JoinFilterUnion(filters),
            filters.Count == 1
                ? $"{names[0]}-only App change; run the mapped Infrastructure test partition."
                : $"{string.Join(" and ", names)} App changes; run the union of mapped Infrastructure test partitions.",
            testClasses.Distinct(StringComparer.Ordinal).ToArray());
    }

    private static string BuildClassFilter(IEnumerable<string> testClasses) =>
        string.Join("|", testClasses.Select(testClass => $"FullyQualifiedName~{testClass}"));

    private static ReverseDependencyTestSelection? TrySelectReverseDependentInfrastructureTests(
        RepositoryChangeSummary summary,
        bool touchesInfrastructure,
        bool touchesApp,
        bool touchesScriptsOrConfig,
        bool lacksFocusedFilter,
        ITestClassDeclarationReader declarationReader)
    {
        if (touchesApp && lacksFocusedFilter && !touchesScriptsOrConfig)
        {
            var sources = summary.Files.Where(file => file.Categories.Contains(RepositoryChangeCategory.Source))
                .Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
            if (sources.Length > 0 && sources.All(path => StartsWith(path, "src/Mcg.AgentOrchestrator.App/Orchestration/")))
            {
                var selection = declarationReader.ReadReverseDependentTestClasses(sources);
                return selection is { Outcome: ReverseDependencySelectionOutcome.Resolved, TestClassNames.Count: > 0 }
                    ? selection : null;
            }
        }

        var changedCoreSources = summary.Files
            .Where(file => StartsWith(file.Path, "src/Mcg.AgentOrchestrator.Core/"))
            .Where(file => file.Categories.Contains(RepositoryChangeCategory.Source))
            .Select(file => file.Path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (changedCoreSources.Length == 0 ||
            touchesInfrastructure ||
            touchesApp ||
            touchesScriptsOrConfig ||
            summary.Files.Any(file =>
                file.Categories.Contains(RepositoryChangeCategory.Source) &&
                !StartsWith(file.Path, "src/Mcg.AgentOrchestrator.Core/") &&
                !StartsWith(file.Path, CoreTests.Prefix)))
        {
            return null;
        }

        return declarationReader.ReadReverseDependentTestClasses(changedCoreSources);
    }

    private static bool CanUseFocusedAppFilters(RepositoryChangeSummary summary) =>
        !summary.Files.Any(file =>
            StartsWith(file.Path, "src/Mcg.AgentOrchestrator.Infrastructure/") ||
            StartsWith(file.Path, "src/Mcg.AgentOrchestrator.Execution/") ||
            StartsWith(file.Path, "src/Mcg.AgentOrchestrator.Infrastructure.Providers/") ||
            file.Categories.Contains(RepositoryChangeCategory.Script) ||
            file.Categories.Contains(RepositoryChangeCategory.Configuration)) &&
        summary.Files.Count(file => file.Categories.Contains(RepositoryChangeCategory.Source)) <= 5;

    private static string? AppSubsystem(string path)
    {
        if (StartsWith(path, "src/Mcg.AgentOrchestrator.App/Cli/"))
            return "cli";

        if (StartsWith(path, "src/Mcg.AgentOrchestrator.App/Orchestration/"))
            return "orchestration";

        return null;
    }
}
