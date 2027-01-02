using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.Sqlite;
using static Mcg.AgentOrchestrator.App.Orchestration.MainFullVerificationAttemptCoordinator;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class MainVerificationProjectMap
{
    private readonly Dictionary<string, string> projects = new(StringComparer.Ordinal);
    private readonly HashSet<string> shared = new(StringComparer.Ordinal);

    internal IReadOnlyDictionary<string, string> Projects => projects;
    internal IReadOnlySet<string> Shared => shared;
    internal (string Selector, string First, string Second)? FirstShared { get; private set; }

    internal void Add(string name, string project)
    {
        if (shared.Contains(name) || projects.TryAdd(name, project))
            return;

        var first = projects[name];
        if (StringComparer.OrdinalIgnoreCase.Equals(first, project))
            return;

        FirstShared ??= (name, first, project);
        projects.Remove(name);
        shared.Add(name);
    }
}

internal sealed class MainVerificationShardPlanFeed(
    Func<string, (IReadOnlyList<string> Classes, int LaneCount, MainVerificationProjectMap? Projects)> readInventory,
    Func<IReadOnlyDictionary<string, double>> readMedians,
    Func<IReadOnlyCollection<string>> readConfirmedFailures,
    Func<SelectedExecutionBackstopState?> readBackstop,
    Action<string> progress,
    int? executorSlots)
{
    internal MainVerificationShardPlanFeed(
        Func<string, (IReadOnlyList<string> Classes, int LaneCount)> readInventory,
        Func<IReadOnlyDictionary<string, double>> readMedians,
        Func<IReadOnlyCollection<string>> readConfirmedFailures,
        Func<SelectedExecutionBackstopState?> readBackstop,
        Action<string> progress,
        Func<string, IReadOnlyDictionary<string, string>?>? readProjects = null,
        int? executorSlots = null)
        : this(commit =>
        {
            var (classes, lanes) = readInventory(commit);
            MainVerificationProjectMap? map = null;
            if (executorSlots.HasValue && readProjects?.Invoke(commit) is { } projects)
            {
                map = new();
                foreach (var (name, project) in projects)
                    map.Add(name, project);
            }
            return (classes, lanes, map);
        }, readMedians, readConfirmedFailures, readBackstop, progress, executorSlots)
    {
    }

    internal const double TargetSeconds = 2400;
    private const string ResultEventType = "conductor.main-full-verification";
    private static readonly TimeSpan DeadlineReserve = TimeSpan.FromMinutes(10);

    internal static MainFullVerificationCoordinator? CreateCoordinator(
        OrchestratorWorkspace? workspace, ConductorDriver driver, Func<DateTimeOffset> clock, Action<string> progress) =>
        CreateCoordinator(workspace, progress,
            planForCommit => MainFullVerificationCoordinator.Create(workspace, driver, clock, progress, planForCommit));

    internal static MainFullVerificationCoordinator? CreateCoordinator(
        OrchestratorWorkspace? workspace, Action<string> progress,
        Func<Func<string, IReadOnlyList<MainVerificationShard>?>, MainFullVerificationCoordinator?> create)
    {
        if (workspace is null) return null;
        var feed = ForWorkspace(workspace, progress);
        return create(feed.Plan);
    }

    internal static MainVerificationShardPlanFeed ForWorkspace(OrchestratorWorkspace workspace, Action<string> progress)
    {
        var events = new SqliteRunEventStore(workspace.RunEventStorePath, ensureSchema: false);
        var backstop = new SelectedExecutionBackstopStore(events);
        var configuration = RemoteLaneExecutorConfiguration.Load(
            RemoteLaneExecutorConfiguration.ResolveStorePath(workspace.ExecutionDirectory));
        var slots = configuration.Enabled
            ? configuration.Executors.Where(entry => entry.AdmissionEnabled && entry.Transport == "ssh")
                .Max(entry => (int?)entry.Slots)
            : null;
        return new(
            commit => ReadInventoryAtCommit(workspace, commit, progress),
            () => ReadHistory(workspace),
            () => ReadRecordedFailures(events),
            () => backstop.ReadAsync().GetAwaiter().GetResult(),
            progress, slots);
    }

    internal IReadOnlyList<MainVerificationShard>? Plan(string commit)
    {
        var source = "history";
        try
        {
            var medians = readMedians();
            source = "failures";
            var failures = readConfirmedFailures();
            source = "backstop";
            var state = readBackstop();
            source = "inventory";
            var (inventory, laneCount, projects) = readInventory(commit);
            if (inventory.Count == 0)
                return Fallback(commit, source, "empty unattended class inventory");

            var names = inventory.ToHashSet(StringComparer.Ordinal);
            source = "backstop";
            var landings = ReadLandings(state, names);
            source = "plan-coverage";
            if (names.Any(name => !AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter("FullyQualifiedName=" + name)
                    .SequenceEqual(["--filter-class", name], StringComparer.Ordinal)))
                return Fallback(commit, source, "inventory contains an unsupported class selector");

            source = "history-coverage";
            var costs = inventory.Select(name => (Name: name, Seconds:
                medians.TryGetValue(name, out var seconds) && double.IsFinite(seconds) && seconds > 0
                    ? seconds : (double?)null)).ToArray();
            var recorded = 0;
            var meanSeconds = 0d;
            foreach (var cost in costs)
            {
                if (cost.Seconds is not { } seconds)
                    continue;

                recorded++;
                meanSeconds += (seconds - meanSeconds) / recorded;
            }

            var missing = inventory.Count - recorded;
            if (missing > inventory.Count / 2)
                return Fallback(commit, source, $"missingClasses={missing} totalClasses={inventory.Count}");

            var classes = costs.Select(cost => new MainVerificationShardClass(cost.Name, cost.Seconds ?? meanSeconds)).ToArray();
            source = "plan-coverage";
            var failingClasses = failures.Select(test => ClassForFailure(test, names)).OfType<string>().ToArray();
            var plan = new MainVerificationShardPlanner().Plan(classes, failingClasses, landings, laneCount,
                TargetSeconds, projects?.Projects, executorSlots, projects?.Shared);
            var planned = plan.SelectMany(shard => shard.Classes).ToArray();
            if (planned.Length != inventory.Count || !names.SetEquals(planned))
                return Fallback(commit, source, "inventory and plan differ");

            source = "deadline";
            // At the 2400-second predicted wall target, the 282-second fixed cost is about 10.5% of the combined budget.
            var bound = MainVerificationShardDeadlineBound.Apply(plan, AttemptTimeout, DeadlineReserve,
                MainVerificationShardDeadlineBound.PerGateFixedSeconds);
            if (bound.Plan is not { } result)
                return Fallback(commit, source, FormattableString.Invariant(
                    $"shards={bound.ShardCount} largestShardSeconds={bound.LargestShardSeconds} budgetSeconds={bound.BudgetSeconds}"));

            var split = projects is not null && executorSlots.HasValue;
            var line = $"MAIN_VERIFICATION_SHARD_PLAN result=planned commit={commit} shardCount={result.Count} " +
                (split ? "projectSplit=true" : executorSlots.HasValue
                    ? "projectSplit=false reason=shared-selector"
                    : "projectSplit=false reason=no-executor-slots");
            if (projects?.FirstShared is { } shared)
                line += $" sharedSelector={shared.Selector} sharedProject1={shared.First} sharedProject2={shared.Second}";
            progress(ConductorDiagnosticText.BoundSingleLine(line));
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or SqliteException or ArgumentException or InvalidOperationException or
            System.Xml.XmlException)
        {
            return Fallback(commit, source, ex.Message);
        }
    }

    private IReadOnlyList<MainVerificationShard>? Fallback(string commit, string source, string detail)
    {
        progress(ConductorDiagnosticText.BoundSingleLine(
            $"MAIN_VERIFICATION_SHARD_PLAN result=fallback commit={commit} reason={source}:{detail}"));
        return null;
    }

    private static IReadOnlyDictionary<string, double> ReadHistory(OrchestratorWorkspace workspace)
    {
        var settings = AcceptanceGateEngineSettings.Load(workspace.ExecutionDirectory, workspace.ProjectHomeDirectoryOrNull);
        var window = (settings.BalancedLanePool ?? new AcceptanceBalancedLanePoolSettings()).HistoryWindow;
        var medians = AcceptanceClassDurationHistoryStore.ReadMedians(workspace.ExecutionDirectory, window, out var failure);
        return failure is null ? medians : throw new InvalidDataException(failure);
    }

    private static IReadOnlyCollection<string> ReadRecordedFailures(SqliteRunEventStore events)
    {
        const int pageSize = 500;
        var tests = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in new[] { "completed", "hold-published" })
        {
            long afterSequence = 0;
            IReadOnlyList<RunEventRecord> page;
            do
            {
                page = events.ReadByTypeSinceAsync(ResultEventType, operation, afterSequence, pageSize).GetAwaiter().GetResult();
                foreach (var row in page)
                {
                    var record = row.PayloadJson is { } payload
                        ? JsonSerializer.Deserialize<MainFullVerificationRecord>(payload) : null;
                    var result = record?.Result ?? throw new InvalidDataException("Main verification result is unreadable.");
                    AddFailures(result);
                    foreach (var shard in result.Shards ?? [])
                        AddFailures(shard);
                    afterSequence = row.Sequence;
                }
            } while (page.Count == pageSize);
        }

        return tests;

        void AddFailures(MainFullVerificationResult result)
        {
            if (result is null)
                throw new InvalidDataException("Main verification shard result is unreadable.");
            foreach (var failure in ConfirmedFailures(result) ?? [])
            {
                var test = failure?.Test;
                if (string.IsNullOrWhiteSpace(test))
                    throw new InvalidDataException("Main verification failure has no test identity.");
                tests.Add(test);
            }
        }
    }

    private static string? ClassForFailure(string test, IReadOnlySet<string> inventory)
    {
        for (var length = test.Length; length > 0; length = test.LastIndexOf('.', length - 1))
        {
            var candidate = test[..length];
            if (inventory.Contains(candidate))
                return candidate;
        }

        return null;
    }

    private static MainVerificationShardLanding[] ReadLandings(SelectedExecutionBackstopState? state,
        IReadOnlySet<string> inventory)
    {
        if (state is null) return [];
        var instants = new Dictionary<long, DateTimeOffset>();
        foreach (var instant in state.RecordedLandingInstants)
        {
            if (instant is null || !instants.TryAdd(instant.Ordinal, instant.RecordedAt))
                throw new InvalidDataException(SelectedExecutionBackstopStore.UnreadableStateMessage);
        }
        return state.RangeLandings.Select(landing =>
        {
            if (landing is null || landing.RecordUnreadable)
                throw new InvalidDataException(SelectedExecutionBackstopStore.UnreadableStateMessage);
            var recordedAt = instants.TryGetValue(landing.Ordinal, out var instant)
                ? instant : DateTimeOffset.MinValue.AddTicks(landing.Ordinal);
            return new MainVerificationShardLanding(landing with
            {
                SkippedClasses = (landing.SkippedClasses ?? []).Where(inventory.Contains).ToArray()
            }, recordedAt);
        }).ToArray();
    }

    private static (IReadOnlyList<string> Classes, int LaneCount, MainVerificationProjectMap? Projects) ReadInventoryAtCommit(
        OrchestratorWorkspace workspace, string commit, Action<string> progress)
    {
        if (!ConductorGitRevisionReader.IsValid(commit))
            throw new InvalidDataException("Invalid main commit.");

        var root = workspace.ExecutionDirectory;
        var checkout = Path.Combine(
            OrchestratorTempRoot.GetPurposeDirectory(MainVerificationCheckoutHostMarker.PurposeDirectoryName),
            Guid.NewGuid().ToString("N"));
        try
        {
            var added = GitCli.Run(root, "worktree", "add", "--detach", "--quiet", checkout, commit);
            if (!added.Succeeded || added.DrainTimedOut)
                throw new InvalidDataException($"Main inventory checkout unavailable (exit {added.ExitCode}).");
            if (!string.Equals(GoalWorktrees.ResolveRequiredRef(checkout, "HEAD"), commit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Main inventory checkout revision mismatch.");

            var dropped = new Dictionary<string, MainVerificationUnrunnableClassProof.Reason>(StringComparer.Ordinal);
            var inventory = ReadUnattendedInventory(checkout, workspace.ProjectHomeDirectoryOrNull, dropped);
            var planned = inventory.Classes;
            var counts = dropped.Where(item => !planned.Contains(item.Key)).ToLookup(item => item.Value);
            progress(ConductorDiagnosticText.BoundSingleLine(
                $"MAIN_VERIFICATION_SHARD_PLAN result=inventory commit={commit} plannedClasses={planned.Count} " +
                $"skipped-by-declaration={counts[MainVerificationUnrunnableClassProof.Reason.SkippedByDeclaration].Count()} " +
                $"undiscoverable={counts[MainVerificationUnrunnableClassProof.Reason.Undiscoverable].Count()}"));
            return (planned.ToArray(), inventory.LaneCount, inventory.Projects);
        }
        finally
        {
            if (Directory.Exists(checkout))
            {
                var removed = GitCli.Run(root, "worktree", "remove", "--force", checkout);
                if (!removed.Succeeded || removed.DrainTimedOut)
                    Console.Error.WriteLine($"MAIN_FULL_VERIFICATION_CLEANUP_FAILED commit={commit} exit={removed.ExitCode} path={checkout}");
            }
        }
    }

    private static (HashSet<string> Classes, int LaneCount, MainVerificationProjectMap? Projects)
        ReadUnattendedInventory(string checkout, string? projectHome,
        Dictionary<string, MainVerificationUnrunnableClassProof.Reason> dropped)
    {
        var settings = AcceptanceGateEngineSettings.Load(checkout, projectHome);
        var checks = settings.DeclaredDotnetTestChecks.GroupBy(check => check.Project!, StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var projects = new MainVerificationProjectMap();
        foreach (var project in checks)
        {
            var check = DotnetStructuralCoverageDiscovery.BuildTrustedCheck(checkout, project.Key, project.ToArray());
            if (!AcceptanceCheckCommandBuilder.UsesMicrosoftTestingPlatform(check))
                throw new InvalidDataException($"Shard selection is unavailable for '{project.Key}'.");

            // Use the structural discovery command's trait exclusions with the declared inventory.
            var discoveryArguments = DotnetStructuralCoverageDiscovery.BuildDiscoveryArguments(check, settings,
                new DotnetBuildEnvironment("", checkout, checkout, "", [], ""));
            var exclusions = discoveryArguments.Zip(discoveryArguments.Skip(1))
                .Where(pair => pair.First == "--filter-not-trait")
                .Select(pair => pair.Second.Split('=', 2))
                .Select(parts => parts.Length == 2 ? (Key: parts[0], Value: parts[1]) :
                    throw new InvalidDataException($"Invalid discovery trait filter for '{project.Key}'.")).ToArray();
            foreach (var name in ReadUnattendedProjectInventory(checkout, project.Key, exclusions, dropped))
            {
                names.Add(name);
                projects.Add(name, project.Key);
            }
        }

        return (names, ResolveShardLaneCount(settings), projects);
    }

    private static int ResolveShardLaneCount(AcceptanceGateEngineSettings settings)
    {
        if (settings.BalancedLanePool is not { } pool)
            return Math.Max(1, settings.InfrastructureTestLanes.Count);

        var handLanes = settings.InfrastructureTestLanes.Count(lane => AcceptanceBalancedLaneExpander.IsConstrained(lane) &&
            !pool.PoolEligibleLaneNames.Contains(lane.Name, StringComparer.OrdinalIgnoreCase));
        var isolatedLanes = (pool.IsolationConstraints ?? []).Sum(constraint => constraint.LaneCount);
        // The residual lane covers scanner misses outside the planned inventory.
        return handLanes + pool.LaneCount + isolatedLanes;
    }

    private static IEnumerable<string> ReadUnattendedProjectInventory(string checkout, string project,
        IReadOnlyList<(string Key, string Value)> exclusions,
        Dictionary<string, MainVerificationUnrunnableClassProof.Reason> dropped)
    {
        var inventory = AcceptanceTestClassSourceScanner.ScanProject(checkout, project);
        var paths = FocusedEvidenceRequestResolver.EnumerateFocusedEvidenceSourceFiles(checkout, project).ToArray();
        var files = paths.Select(path => FocusedEvidenceDeclarationFactStore.Current.Read(path, checkout)).ToArray();
        if (files.Any(file => file.ContainsDiagnostics || file.Usings.Any(usingDirective =>
                usingDirective is { HasAlias: true, Name: { } target } && IsTraitName(target))))
            throw new InvalidDataException($"Cannot establish unattended eligibility for '{project}'.");

        var types = files.SelectMany(file => file.Types).ToLookup(type => type.QualifiedName, StringComparer.Ordinal);
        var possibleExclusions = types.Where(type => type.Any(part => CouldBeExcluded(part.Shape.Attributes) ||
                part.Shape.Methods.Any(method => CouldBeExcluded(method.Attributes))))
            .Select(type => type.Key).ToHashSet(StringComparer.Ordinal);
        var inheritedExclusions = new HashSet<string>(StringComparer.Ordinal);
        // A derived test class may inherit a filtered test or trait from a source declaration.
        if (possibleExclusions.Count > 0)
        {
            var derivedTypes = types.SelectMany(type => type.SelectMany(part => part.Shape.BaseTypeNames)
                .Select(name => (Base: SimpleBaseName(SyntaxFactory.ParseTypeName(name)), Derived: type.Key)))
                .ToLookup(pair => pair.Base, pair => pair.Derived, StringComparer.Ordinal);
            var pending = new Queue<string>(possibleExclusions);
            while (pending.TryDequeue(out var name))
            {
                foreach (var derived in derivedTypes[name.Split('.', '+')[^1]])
                {
                    inheritedExclusions.Add(derived);
                    if (possibleExclusions.Add(derived))
                        pending.Enqueue(derived);
                }
            }
        }

        var proof = possibleExclusions.Count == 0 ? null : FocusedEvidenceTraitExclusionDiscovery.Read(checkout, project)
            ?? throw new InvalidDataException($"Cannot read trait declarations for '{project}'.");
        var unrunnable = new MainVerificationUnrunnableClassProof(paths.Zip(files));
        var hasGlobalAlias = files.Any(file => file.Usings.Any(item => item is { HasAlias: true, IsGlobal: true }));
        var unattendedTests = new Lazy<HashSet<string>>(() => AcceptanceTestClassSourceScannerFactAncestry.Resolve(
            AcceptanceTestClassSourceCache.Current.Extract(checkout, paths).Zip(files,
                (extract, file) => UnattendedMethodAncestry(extract.Ancestry, file))));
        foreach (var item in inventory)
        {
            if (possibleExclusions.Contains(item.FullName))
            {
                if (proof?.ProveExcluded(item.FullName, [], exclusions) is { Count: > 0 })
                    continue;

                var parts = types[item.FullName];
                // A null exclusion proof also covers unresolved test shapes. Admit mixed classes only
                // when a declared test is positively identifiable and has no applicable exclusion.
                if (inheritedExclusions.Contains(item.FullName) ||
                    parts.Any(part => CouldBeExcluded(part.Shape.Attributes)) ||
                    !unattendedTests.Value.Contains(item.FullName))
                    throw new InvalidDataException($"Cannot establish unattended eligibility for '{item.FullName}' in '{project}'.");
            }

            var reason = unrunnable.Classify(item.FullName);
            if (reason == MainVerificationUnrunnableClassProof.Reason.Runnable)
                yield return item.FullName;
            else if (!dropped.TryAdd(item.FullName, reason) && reason == MainVerificationUnrunnableClassProof.Reason.Undiscoverable)
                dropped[item.FullName] = reason;
        }

        bool CouldBeExcluded(IEnumerable<FocusedEvidenceAttributeUsageFact> attributes) => attributes.Any(attribute =>
            IsTraitName(attribute.Name) && (!attribute.HasTwoStringLiteralArguments ||
                exclusions.Any(exclusion => exclusion.Key == attribute.FirstArgument &&
                    exclusion.Value == attribute.SecondArgument)));

        AcceptanceTestClassSourceScannerFactAncestry.AncestryFile? UnattendedMethodAncestry(
            AcceptanceTestClassSourceScannerFactAncestry.AncestryFile? ancestry, FocusedEvidenceDeclarationFacts file)
        {
            if (ancestry is null) return null;

            // Attribute shorthand can bind through an alias with the Attribute suffix.
            var canProveTestIdentity = !file.ContainsDirectives && !hasGlobalAlias && !file.Usings.Any(item => item.HasAlias);
            var candidates = file.Types.Where(type => canProveTestIdentity &&
                possibleExclusions.Contains(type.QualifiedName)).ToLookup(type => type.QualifiedName, StringComparer.Ordinal);
            // Keep declarations for name lookup, but a base parsed without project symbols
            // cannot prove xUnit ancestry when its file contains directives.
            return ancestry with
            {
                Classes = ancestry.Classes.Select(type => type with
                {
                    BaseName = file.ContainsDirectives ? null : type.BaseName,
                    Attributes = candidates[type.FullName].ToArray() is [var declaration]
                        ? declaration.Shape.Methods.Where(method => !CouldBeExcluded(method.Attributes))
                            .SelectMany(method => method.Attributes).Select(attribute => attribute.Name).ToArray()
                        : []
                }).ToArray()
            };
        }
    }

    private static bool IsTraitName(string name) =>
        PlannerGateExcludedClassRefusal.IsTraitAttributeName(name.Split('.', ':')[^1]);

    private static string SimpleBaseName(TypeSyntax name) => name switch
    {
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
        _ => string.Empty
    };
}
