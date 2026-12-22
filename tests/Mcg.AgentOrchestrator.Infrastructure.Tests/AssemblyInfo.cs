using System.Reflection;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.TestSupport;
using Xunit.v3;

[assembly: Xunit.AssemblyFixture(typeof(DotnetBuildLeaseCensusFixture))]
[assembly: DotnetBuildLeaseCensusTestActivity]

// Process-wide environment/current-directory mutation tests share this collection.
[Xunit.CollectionDefinition(TestCollections.EnvMutation, DisableParallelization = true)]
public sealed class EnvMutationCollection;

// TRX cache counters are process-local; each test owns its database and evidence directory.
[Xunit.CollectionDefinition("TrxCoherenceCache", DisableParallelization = true)]
[ProcessLocalTestCollection("TRX cache reset and load counters are process-local; database and TRX paths use unique temporary roots.")]
public sealed class TrxCoherenceCacheCollection;

// Chaos gate tests run many real git operations and refresh fake dispatch records.
// Keep that fixture family serial so one adversarial gate scenario cannot perturb another.
[Xunit.CollectionDefinition(TestCollections.ChaosGateGit, DisableParallelization = true)]
public sealed class ChaosGateGitCollection;

// Dotnet build-slot tests share a run-scoped isolated root so they never touch the host slot lanes.
[Xunit.CollectionDefinition(TestCollections.DotnetBuildSlots, DisableParallelization = true)]
public sealed class DotnetBuildSlotsCollection : Xunit.ICollectionFixture<IsolatedDotnetRootFixture>;

internal sealed class DotnetBuildLeaseCensusFixture : IDisposable
{
    private readonly string? resultsDirectory;
    private readonly string? captureHead;
    private readonly DotnetBuildServerRecovery.ExecutionLeaseObservation? observation;
    internal static DotnetBuildLeaseCensusRecorder? ActiveRecorder { get; private set; }

    public DotnetBuildLeaseCensusFixture()
    {
        resultsDirectory = DotnetBuildLeaseCensusRecorder.CaptureDirectory(Environment.GetCommandLineArgs());
        if (resultsDirectory is null)
            return;

        captureHead = InfrastructureTestSupport.TryGetGitHead(InfrastructureTestSupport.FindRepositoryRoot());
        var recorder = new DotnetBuildLeaseCensusRecorder(
            DotnetBuildLeaseCensusRecorder.DiscoverClasses(typeof(DotnetBuildSlotsCollection).Assembly, TestCollections.DotnetBuildSlots));
        observation = ObserveLeases(recorder.RecordLease);
        ActiveRecorder = recorder;
    }

    internal static DotnetBuildServerRecovery.ExecutionLeaseObservation ObserveLeases(
        Action<string?, bool, int> observer) =>
        // xUnit's class context flows through Task.Run and Thread.Start and covers class fixtures.
        DotnetBuildServerRecovery.ObserveExecutionLeases(
            static () => Xunit.TestContext.Current.TestClass?.TestClassName, observer);

    public void Dispose()
    {
        if (observation is null)
            return;

        observation.Dispose();
        var recorder = ActiveRecorder!;
        ActiveRecorder = null;
        if (!recorder.WriteCapture(resultsDirectory!, captureHead, observation.Failures))
        {
            var censusPath = Path.Combine(resultsDirectory!, DotnetBuildLeaseCensusRecorder.FileName);
            throw new InvalidOperationException($"Dotnet build lease census capture is incomplete. See {censusPath}.");
        }
    }
}

internal sealed class DotnetBuildLeaseCensusTestActivity : BeforeAfterTestAttribute
{
    public override void Before(MethodInfo methodUnderTest, IXunitTest test) =>
        DotnetBuildLeaseCensusFixture.ActiveRecorder?.MarkExecuted(Xunit.TestContext.Current.TestClass?.TestClassName);
}

[Xunit.CollectionDefinition("DotnetBuildSlotsHostOnly", DisableParallelization = true)]
public sealed class DotnetBuildSlotsHostOnlyCollection : Xunit.ICollectionFixture<IsolatedDotnetRootFixture>;

// Environment-manager facts own per-test storage roots. Static-hook facts also assert the
// process-wide held-lease count, so they cannot overlap any collection that acquires a build lease.
[Xunit.CollectionDefinition(TestCollections.DotnetBuildEnvironmentManagerStaticHooks, DisableParallelization = true)]
public sealed class DotnetBuildEnvironmentManagerStaticHooksCollection;
[Xunit.CollectionDefinition(TestCollections.DotnetBuildEnvironmentManagerFocusedRunner)]
public sealed class DotnetBuildEnvironmentManagerFocusedRunnerCollection;
[Xunit.CollectionDefinition(TestCollections.DotnetBuildEnvironmentManagerProcessSpawnGuard)]
public sealed class DotnetBuildEnvironmentManagerProcessSpawnGuardCollection;

// Verifier tests can spawn nested acceptance/build activity; keep that work off the host gate slots.
[Xunit.CollectionDefinition(TestCollections.GoalAcceptanceVerifier, DisableParallelization = true)]
public sealed class GoalAcceptanceVerifierCollection : Xunit.ICollectionFixture<IsolatedDotnetRootFixture>;

// The repository-template test changes process-wide GIT_AUTHOR_DATE, inherited by git children.
// EnvMutation requires a different acceptance-lane resource key; guard only this local state here.
// Other landing classes use flow-local GitRunner overrides and independent build-root class fixtures.
[Xunit.CollectionDefinition(LandingGitAuthorDateEnvironmentCollection.CollectionName, DisableParallelization = true)]
[ProcessLocalTestCollection("GIT_AUTHOR_DATE is process-local; repository and build storage roots are atomically claimed unique directories.")]
public sealed class LandingGitAuthorDateEnvironmentCollection : Xunit.ICollectionFixture<IsolatedDotnetRootFixture>
{
    public const string CollectionName = "LandingGitAuthorDateEnvironment";
}

// Persistent-runner and dispatch CLI fixtures overwrite process-wide environment variables
// (worker sandbox enablement, dispatch-start suppression) that no per-operation context owns
// yet. These classes previously took that exclusion from the GoalWorktreeCleanupHooks
// definition; removing it left them naming a collection that no longer existed, so the guard
// silently became grouping without exclusion. Named explicitly here until the variables have
// owners. Every member takes a host-capacity slot as well, but that budget bounds load only.
[Xunit.CollectionDefinition(TestCollections.CliProcessEnvironment, DisableParallelization = true)]
[ProcessLocalTestCollection("Environment variables are process-local; each fixture owns its own repository root and build storage root.")]
public sealed class CliProcessEnvironmentCollection;

// Build-lease tests need a process-local isolated root but do not mutate cleanup-hook state.
[Xunit.CollectionDefinition(TestCollections.IsolatedDotnetRoot, DisableParallelization = true)]
[ProcessLocalTestCollection("The isolated build root and its leases are process-local; IsolatedDotnetRootFixture claims a separate root per test process.")]
public sealed class IsolatedDotnetRootCollection : Xunit.ICollectionFixture<IsolatedDotnetRootFixture>;

// Worker job registries, child-process lifetime and accounting, and slot-pinned gate processes.
[Xunit.CollectionDefinition(TestCollections.JobAccounting, DisableParallelization = true)]
public sealed class JobAccountingCollection : Xunit.ICollectionFixture<IsolatedDotnetRootFixture>;

// Remote slot claims, executor health and offer ledgers, and remote transport scenarios.
[Xunit.CollectionDefinition(TestCollections.GoalAcceptanceRemoteExecutorSlots, DisableParallelization = true)]
public sealed class GoalAcceptanceRemoteExecutorSlotsCollection : Xunit.ICollectionFixture<IsolatedDotnetRootFixture>;

// Candidate and baseline worktrees, baseline discovery, and their build and verdict caches.
[Xunit.CollectionDefinition(TestCollections.GoalAcceptanceBaselineWorktrees, DisableParallelization = true)]
public sealed class GoalAcceptanceBaselineWorktreesCollection : Xunit.ICollectionFixture<IsolatedDotnetRootFixture>;

// Gate lane admission, permits, and scheduling evidence produced under the isolated build root.
[Xunit.CollectionDefinition(TestCollections.GoalAcceptanceLaneScheduling, DisableParallelization = true)]
public sealed class GoalAcceptanceLaneSchedulingCollection : Xunit.ICollectionFixture<IsolatedDotnetRootFixture>;

internal static class JobAccountingCollectionFamily
{
    internal static IReadOnlySet<string> Members { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        TestCollections.JobAccounting,
        TestCollections.GoalAcceptanceRemoteExecutorSlots,
        TestCollections.GoalAcceptanceBaselineWorktrees,
        TestCollections.GoalAcceptanceLaneScheduling
    };

    internal static bool Contains(string? collection) => collection is not null && Members.Contains(collection);
}

// The canary's capture-file handles are duplicated as inheritable across CreateProcessW, so concurrent
// redirecting Process.Start calls can hold its log; see OwnedProcessGroup.cs lines 726-731.
[Xunit.CollectionDefinition(TestCollections.PostLandingCanary, DisableParallelization = true)]
public sealed class PostLandingCanaryCollection;

// ProcessSpawningSerialized classes declare the shared process-spawning resource through Isolation.
[Xunit.CollectionDefinition(TestCollections.ProcessSpawning, DisableParallelization = true)]
public sealed class ProcessSpawningCollection : Xunit.ICollectionFixture<IsolatedDotnetRootFixture>;

[Xunit.CollectionDefinition("MtpManagedProjectRebuild", DisableParallelization = true)]
public sealed class MtpManagedProjectRebuildCollection : Xunit.ICollectionFixture<IsolatedDotnetRootFixture>;

// Breakaway jobs, console parents, and capture files require the local host context.
[Xunit.CollectionDefinition("ProcessSpawningHostBound", DisableParallelization = true)]
public sealed class ProcessSpawningHostBoundCollection : Xunit.ICollectionFixture<IsolatedDotnetRootFixture>;

// Thread-pool saturation and test hooks are confined to this runner process; child environments
// and file writes use per-child settings and unique temporary roots, with no nested builds.
[Xunit.CollectionDefinition("ProcessSpawningProcessLocal", DisableParallelization = true)]
[ProcessLocalTestCollection("Thread-pool saturation and test hooks are process-local; child environments and scratch roots are isolated, with no nested builds.")]
public sealed class ProcessSpawningProcessLocalCollection;

// Process-spawning tests that only need the isolated dotnet root may overlap other collections.
[Xunit.CollectionDefinition("IsolatedProcessSpawning")]
public sealed class IsolatedProcessSpawningCollection : Xunit.ICollectionFixture<IsolatedDotnetRootFixture>;
// Extracted modules own their remaining collection definitions.
