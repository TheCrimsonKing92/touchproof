using System.Reflection;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: reads collection metadata and the checked-in manifest.
[LiveTreeStructural]
public sealed class ProcessSpawningExclusivityRecordTests
{
    private const string SerialCollection = TestCollections.ProcessSpawning;
    private const string ParallelCollection = "IsolatedProcessSpawning";
    private const string SerialLaneName = "Process spawning";
    private const string ParallelLaneName = "Process spawning parallel";

    // ProcessSpawning collection membership at c60bb482f7ac930ee141613dd54b79d54e02f0e9.
    private static readonly HashSet<string> OriginalClassNames = new(StringComparer.Ordinal)
    {
        "ConsoleIoPreservationTests",
        "DispatchProcessHostTests",
        "DispatchProcessHostTestsConductorSupervisorRealHandoff",
        "DispatchProcessHostTestsConductorSupervisorWindowsLaunchAuthority",
        "DispatchProcessHostTestsDispatchJobQosOptOutTests",
        "DispatchProcessHostTestsGoToolCache",
        "DispatchProcessHostTestsHeartbeatPublishRetry",
        "DispatchProcessHostTestsHeartbeatRace",
        "DispatchProcessHostTestsHeartbeatWriteGuardFailure",
        "DispatchProcessHostTestsLaunchedHeartbeat",
        "GitCliThreadPoolSaturationTests",
        "GoalWorktreeIsolatedDotnetTests",
        "GoalWorktreeIsolatedDotnetTestsAcceptanceDiffSpec",
        "GoalWorktreeIsolatedDotnetTestsBranchObjectReaderParity",
        "GoalWorktreeIsolatedDotnetTestsBranchObjectReaderShallowParity",
        "GoalWorktreeIsolatedDotnetTestsBranchTreeContent",
        "GoalWorktreeIsolatedDotnetTestsGitFactIndex",
        "HermesAcpTrialTests",
        "HermesAcpTrialTestsOwnedExit",
        "HermesExecutableIdentityTests",
        "IcaclsIntegrityLabelerTests",
        "IcaclsIntegrityLabelerTestsAcceptanceGateIntegrityLevelTests",
        "IcaclsIntegrityLabelerTestsAcceptanceGateMergeTrainIntegrityTests",
        "IcaclsIntegrityLabelerTestsAcceptanceGateReparsePointTests",
        "IcaclsIntegrityLabelerTestsAcceptanceGateWorkerRelabelTests",
        "IcaclsIntegrityLabelerTestsCommand",
        "IcaclsIntegrityLabelerTestsInProcessEquivalence",
        "IcaclsIntegrityLabelerTestsRecursivePath",
        "LauncherScriptTests",
        "LauncherScriptTestsTempRootIsolationTests",
        "MtpTestRunnerScriptTests",
        "MtpTestRunnerScriptTestsAcceptanceAttributionReplay",
        "MtpTestRunnerScriptTestsAttributionReplayExecutionPolicy",
        "MtpTestRunnerScriptTestsCompilerBoundary",
        "MtpTestRunnerScriptTestsEnvironmentState",
        "MtpTestRunnerScriptTestsExactClassSelectors",
        "MtpTestRunnerScriptTestsLowIntegrityLabel",
        "MtpTestRunnerScriptTestsManagedProjectRebuild",
        "MtpTestRunnerScriptTestsNestedClassFilters",
        "MtpTestRunnerScriptTestsRepairHintWrapper",
        "MtpTestRunnerScriptTestsSandboxCleanup",
        "MtpTestRunnerScriptTestsSilenceGuard",
        "MtpTestRunnerScriptTestsTestInputPassthrough",
        "MtpTestRunnerScriptTestsWorkerBuildNoBuildBridge",
        "MtpTestRunnerScriptTestsWorkerBuildNoBuildRejection",
        "OwnedProcessExitObservationTests",
        "OwnedProcessExitObservationTestsLongCapturePath",
        "OwnedProcessExitObservationTestsShortCapturePath",
        "PackageHelperHiddenLaunchTestsLauncherScriptTests",
        "ProcessErrorModeEventObserverTests",
        "ProcessTreeGuiSuppressionTests",
        "ProcessTreeGuiSuppressionTestsBelowNormalInheritance",
        "ProcessTreeGuiSuppressionTestsChildConsoleLaunchPolicy",
        "ProcessTreeGuiSuppressionTestsGitCliCaptureExclusion",
        "ProcessTreeGuiSuppressionTestsGitCliDedicatedDrain",
        "ProcessTreeGuiSuppressionTestsGitCliStreamContract",
        "ProcessTreeGuiSuppressionTestsGitDirectLaunchProcessTreeTests",
        "ProcessTreeGuiSuppressionTestsGitDirectLaunchShellChildrenTests",
        "ProcessTreeGuiSuppressionTestsGitRevisionReaderConsolePolicy",
        "ProcessTreeGuiSuppressionTestsHandleListExitCleanup",
        "ProcessTreeGuiSuppressionTestsHandleListIsolation",
        "ProcessTreeGuiSuppressionTestsHandleListParallelWindow",
        "ProcessTreeGuiSuppressionTestsLaunchLockTiming",
        "ProcessTreeGuiSuppressionTestsLaunchSiteCensus",
        "ProcessTreeGuiSuppressionTestsLaunchTelemetryCoverage",
        "ProcessTreeGuiSuppressionTestsOwnConsoleCodePage",
        "ProcessTreeGuiSuppressionTestsProcessErrorMode",
        "ProcessTreeGuiSuppressionTestsSdkOwnConsole",
        "ProcessTreeGuiSuppressionTestsWindowlessConsoleGuard",
        "ProcessTreeGuiSuppressionTestsWorkerJobConsolePolicy",
        "RunGoalServiceProcessContractTests",
    };

    [Fact]
    public void RecordCoversSerialCollectionAndEveryEntryMatchesItsDecision()
    {
        var errors = Validate(ProcessSpawningExclusivityRecord.Entries, RunnableClasses());

        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
    }

    [Fact]
    public void NonexclusiveClassesBelongOnlyToTheParallelLane()
    {
        var entries = ProcessSpawningExclusivityRecord.Entries;
        var census = Assert.Single(entries, entry =>
            entry.ClassName == nameof(ProcessTreeGuiSuppressionTestsLaunchSiteCensus));
        Assert.False(census.NeedsExclusivity);

        var classes = RunnableClasses();
        var settings = LoadSettings();
        var lanes = AcceptanceLaneMembership.ResolveOwnedCollections(settings.InfrastructureTestLanes, classes);
        var poolSettings = Assert.IsType<AcceptanceBalancedLanePoolSettings>(settings.BalancedLanePool);
        var (_, pool, _) = AcceptanceBalancedLaneExpander.Partition(settings.InfrastructureTestLanes, classes, poolSettings);
        var poolNames = pool.Select(item => item.FullName).ToHashSet(StringComparer.Ordinal);
        var classesByName = classes.ToLookup(ClassName, StringComparer.Ordinal);

        foreach (var entry in entries.Where(entry => !entry.NeedsExclusivity))
        {
            var descriptor = Assert.Single(classesByName[entry.ClassName]);
            Assert.Equal(ParallelCollection, descriptor.Collection);
            var matchingLanes = AcceptanceLaneMembership.LanesIncluding(lanes, descriptor.FullName);
            Assert.DoesNotContain(matchingLanes, lane => lane.Name == SerialLaneName);
            Assert.Equal(ParallelLaneName, Assert.Single(matchingLanes).Name);
            Assert.Contains(descriptor.FullName, poolNames);
        }
    }

    [Fact]
    public void ExclusiveClassesHaveOneLaneWithTheSerialResource()
    {
        var classes = RunnableClasses();
        var lanes = AcceptanceLaneMembership.ResolveOwnedCollections(LoadSettings().InfrastructureTestLanes, classes);
        var classesByName = classes.ToLookup(ClassName, StringComparer.Ordinal);

        foreach (var entry in ProcessSpawningExclusivityRecord.Entries.Where(entry => entry.NeedsExclusivity))
        {
            var descriptor = Assert.Single(classesByName[entry.ClassName]);
            var lane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes, descriptor.FullName));
            Assert.Contains("xunit:ProcessSpawning", lane.ExclusiveResourceKeys);
        }
    }

    [Fact]
    public void SerialEstimateMatchesRecordedExclusiveSeconds()
    {
        var lane = Assert.Single(LoadSettings().InfrastructureTestLanes, lane => lane.Name == SerialLaneName);
        var exclusiveSeconds = ProcessSpawningExclusivityRecord.Entries
            .Where(entry => entry.NeedsExclusivity).Sum(entry => entry.SecondsPerGate);

        Assert.InRange(lane.EstimatedSerialSeconds, exclusiveSeconds - 1, exclusiveSeconds + 1);
    }

    [Theory]
    [InlineData("missing-entry", "Missing record: ")]
    [InlineData("missing-moved-entry", "Missing record: ")]
    [InlineData("unrelated-isolated-class", "Outside original collection: ")]
    [InlineData("blank-reason", "Blank reason: ")]
    [InlineData("moved-back-without-flip", "Unexpected collection: ")]
    [InlineData("exclusive-outside-collection", "Unexpected collection: ")]
    [InlineData("nonexclusive-in-neither", "Unexpected collection: ")]
    [InlineData("duplicate-entry", "Duplicate record: ")]
    public void InvalidRecordOrCollectionChangeIsRejected(string mutation, string expectedError)
    {
        var classes = RunnableClasses();
        var entries = ProcessSpawningExclusivityRecord.Entries.ToList();
        var serial = entries.FindIndex(entry => entry.ClassName == nameof(MtpTestRunnerScriptTests));
        var moved = entries.FindIndex(entry => entry.ClassName == nameof(ProcessTreeGuiSuppressionTestsLaunchSiteCensus));
        Assert.True(serial >= 0 && moved >= 0);

        var affected = entries[moved].ClassName;
        switch (mutation)
        {
            case "missing-entry":
                affected = entries[serial].ClassName;
                entries.RemoveAt(serial);
                break;
            case "missing-moved-entry":
                entries.RemoveAt(moved);
                break;
            case "unrelated-isolated-class":
                affected = nameof(AcceptanceFailureCensusScriptTests);
                Assert.Equal(ParallelCollection, Assert.Single(classes, item => ClassName(item) == affected).Collection);
                entries.Add(new(affected, false, "none: synthetic entry for a previously isolated class", 0));
                break;
            case "blank-reason":
                entries[moved] = entries[moved] with { Reason = " " };
                break;
            case "moved-back-without-flip":
            case "nonexclusive-in-neither":
                var index = Array.FindIndex(classes, item => ClassName(item) == affected);
                Assert.True(index >= 0);
                classes[index] = classes[index] with
                {
                    Collection = mutation == "moved-back-without-flip" ? SerialCollection : null
                };
                break;
            case "exclusive-outside-collection":
                entries[moved] = entries[moved] with { NeedsExclusivity = true, Reason = entries[serial].Reason };
                break;
            case "duplicate-entry":
                entries.Add(entries[moved]);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation), mutation, null);
        }

        Assert.Contains(expectedError + affected, Validate(entries, classes));
    }

    private static List<string> Validate(
        IReadOnlyList<ProcessSpawningExclusivityRecord> entries,
        IReadOnlyList<AcceptanceTestClassDescriptor> classes)
    {
        var errors = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var classesByName = classes.ToLookup(ClassName, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!names.Add(entry.ClassName))
                errors.Add($"Duplicate record: {entry.ClassName}");

            if (!OriginalClassNames.Contains(entry.ClassName))
                errors.Add($"Outside original collection: {entry.ClassName}");

            if (string.IsNullOrWhiteSpace(entry.Reason))
                errors.Add($"Blank reason: {entry.ClassName}");
            else if (entry.NeedsExclusivity == entry.Reason.StartsWith("none:", StringComparison.Ordinal))
                errors.Add($"Reason disagrees with decision: {entry.ClassName}");

            var candidates = classesByName[entry.ClassName].ToArray();
            if (candidates.Length != 1)
                errors.Add($"Missing or ambiguous class: {entry.ClassName}");
            else if (candidates[0].Collection != (entry.NeedsExclusivity ? SerialCollection : ParallelCollection))
                errors.Add($"Unexpected collection: {entry.ClassName}");
        }

        var expectedNames = OriginalClassNames
            .Union(classes.Where(item => item.Collection == SerialCollection).Select(ClassName), StringComparer.Ordinal);
        foreach (var name in expectedNames)
        {
            if (!names.Contains(name))
                errors.Add($"Missing record: {name}");
        }

        return errors;
    }

    private static string ClassName(AcceptanceTestClassDescriptor item) =>
        item.FullName[(item.FullName.LastIndexOfAny(['.', '+']) + 1)..];

    private static AcceptanceGateEngineSettings LoadSettings() =>
        AcceptanceGateEngineSettings.Load(InfrastructureTestSupport.FindRepositoryRoot());

    private static AcceptanceTestClassDescriptor[] RunnableClasses() =>
        typeof(ProcessSpawningExclusivityRecordTests).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false } &&
                type.GetMethods(BindingFlags.Instance | BindingFlags.Public)
                    .Any(method => method.GetCustomAttributes(inherit: true)
                        .Any(attribute => attribute is FactAttribute)))
            .Select(type => new AcceptanceTestClassDescriptor(type.FullName!,
                type.GetCustomAttribute<CollectionAttribute>(inherit: true)?.Name))
            .ToArray();
}
