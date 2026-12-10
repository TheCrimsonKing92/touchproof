using System.Reflection;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ProcessSpawningCollectionSplitTests
{
    private const string ParallelCollection = "IsolatedProcessSpawning";

    private static readonly Type[] MovedClasses =
    [
        typeof(AcceptanceFailureCensusScriptTests),
        typeof(AcceptanceLaneClosureHasherTests),
        typeof(AcceptancePartitionVerdictCacheContentReuseTests),
        typeof(AssemblyTempRedirectTests),
        typeof(AssemblyTempRedirectChildSmokeTests),
        typeof(CitedPriorEvidenceResolverTests),
        typeof(CliHelpTests),
        typeof(ConductorDriverTests),
        typeof(ExcessWorkerRoundAnalysisScriptTests),
        typeof(GitCliTests),
        typeof(LaneTimingMeasurementScriptTests),
        typeof(MtpManagedFilterDiscoveryTests),
        typeof(MtpNoBuildReceiptIdentityTests),
        typeof(OrchestratorSnapshotStatusTimeoutTests),
        typeof(SemanticAcceptanceTests),
        typeof(WorkerContextArtifactsCharacterizationTests),
        typeof(WorkerDispatchTestsModelSelection)
    ];

    private static readonly Type[] SerialClasses =
    [
        typeof(DispatchProcessHostTests),
        typeof(GoalWorktreeIsolatedDotnetTests),
        typeof(LauncherScriptTests),
        typeof(MtpTestRunnerScriptTests),
        typeof(OwnedProcessExitObservationTests),
        typeof(ProcessTreeGuiSuppressionTests)
    ];

    // Parallel safe: reads the manifest and resolves class membership without starting processes.
    [Xunit.Fact]
    public void MovedFactsHaveOnlyTheParallelLaneAndNewDeclaringClasses()
    {
        var repository = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(repository);
        var lanes = AcceptanceInfrastructureLaneResolver.ResolveIdentity(settings, repository).Lanes;
        foreach (var type in new[]
                 {
                     typeof(OrchestratorSnapshotStatusTimeoutTests),
                     typeof(MtpManagedFilterDiscoveryTests),
                     typeof(MtpNoBuildReceiptIdentityTests)
                 })
        {
            Xunit.Assert.Equal(type == typeof(OrchestratorSnapshotStatusTimeoutTests) ? ParallelCollection : "IsolatedProcessSpawningShardB",
                type.GetCustomAttribute<Xunit.CollectionAttribute>(inherit: true)?.Name);
            var selected = AcceptanceLaneMembership.LanesIncluding(lanes, type.FullName!);
            Xunit.Assert.StartsWith("Balanced ", Xunit.Assert.Single(selected).Name);
        }

        foreach (var (oldType, newType, methodName) in new[]
                 {
                     (typeof(LauncherScriptTests), typeof(OrchestratorSnapshotStatusTimeoutTests),
                         "GetOrchestratorSnapshotStatusTimeoutKillsOwnedStatusProcessAndReportsPartialData"),
                     (typeof(MtpTestRunnerScriptTests), typeof(MtpManagedFilterDiscoveryTests),
                         "ManifestFilters_TranslateAndKeepExclusionSemantics"),
                     (typeof(MtpTestRunnerScriptTests), typeof(MtpManagedFilterDiscoveryTests),
                         "BooleanFilters_SelectExactManagedTestSets")
                 })
        {
            Xunit.Assert.Null(oldType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));
            Xunit.Assert.NotNull(newType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));
        }

        var snapshotFact = typeof(OrchestratorSnapshotStatusTimeoutTests)
            .GetMethod("GetOrchestratorSnapshotStatusTimeoutKillsOwnedStatusProcessAndReportsPartialData")!
            .GetCustomAttribute<Xunit.FactAttribute>();
        Xunit.Assert.Equal("GetOrchestratorSnapshot_status_timeout_kills_owned_status_process_and_reports_partial_data",
            snapshotFact?.DisplayName);
    }

    [Xunit.Fact(DisplayName = "ProcessSpawning_collection_split_preserves_serial_hazards_and_removes_exclusive_overlap")]
    public void ProcessSpawningCollectionSplitPreservesSerialHazardsAndRemovesExclusiveOverlap()
    {
        var serialDefinition = Xunit.Assert.IsType<Xunit.CollectionDefinitionAttribute>(
            typeof(ProcessSpawningCollection).GetCustomAttribute<Xunit.CollectionDefinitionAttribute>());
        Xunit.Assert.Equal(TestCollections.ProcessSpawning, serialDefinition.Name);
        Xunit.Assert.True(serialDefinition.DisableParallelization);
        Xunit.Assert.True(
            typeof(Xunit.ICollectionFixture<IsolatedDotnetRootFixture>)
                .IsAssignableFrom(typeof(ProcessSpawningCollection)));

        var parallelDefinition = Xunit.Assert.IsType<Xunit.CollectionDefinitionAttribute>(
            typeof(IsolatedProcessSpawningCollection).GetCustomAttribute<Xunit.CollectionDefinitionAttribute>());
        Xunit.Assert.Equal(ParallelCollection, parallelDefinition.Name);
        Xunit.Assert.False(parallelDefinition.DisableParallelization);
        Xunit.Assert.True(
            typeof(Xunit.ICollectionFixture<IsolatedDotnetRootFixture>)
                .IsAssignableFrom(typeof(IsolatedProcessSpawningCollection)));

        Xunit.Assert.All(MovedClasses, type =>
            Xunit.Assert.Equal(
                type.Name switch
                {
                    nameof(MtpManagedFilterDiscoveryTests) or nameof(MtpNoBuildReceiptIdentityTests) => "IsolatedProcessSpawningShardB",
                    nameof(WorkerDispatchTestsModelSelection) or nameof(CliHelpTests) or nameof(ExcessWorkerRoundAnalysisScriptTests) => "IsolatedProcessSpawningShardC",
                    _ => ParallelCollection
                },
                type.GetCustomAttribute<Xunit.CollectionAttribute>(inherit: true)?.Name));
        Xunit.Assert.All(SerialClasses, type =>
            Xunit.Assert.Equal(
                TestCollections.ProcessSpawning,
                type.GetCustomAttribute<Xunit.CollectionAttribute>(inherit: true)?.Name));

        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var lanes = AcceptanceInfrastructureLaneResolver.ResolveIdentity(settings, root).Lanes;
        Xunit.Assert.All(SerialClasses, type =>
            Xunit.Assert.Contains("xunit:ProcessSpawning",
                Xunit.Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes, type.FullName!)).ExclusiveResourceKeys));
        Xunit.Assert.All(MovedClasses, type =>
            Xunit.Assert.Empty(Xunit.Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes, type.FullName!)).ExclusiveResourceKeys));
    }
}
