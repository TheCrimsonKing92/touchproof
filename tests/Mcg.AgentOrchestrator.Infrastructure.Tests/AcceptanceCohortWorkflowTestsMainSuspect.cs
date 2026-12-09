using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Each scenario owns its temporary git repository, databases and build storage.
internal sealed class AcceptanceCohortWorkflowTestsMainSuspect : AcceptanceCohortWorkflowTests
{
    internal const string SharedSource = "tests/MainSuspectFixture/SharedMainRedTests.cs";
    internal const string TestA = "Fixture.SharedMainRedTests.FailsA";
    internal const string TestB = "Fixture.SharedMainRedTests.FailsB";

    internal static void AssertMembersUnrouted(Scenario scenario)
    {
        foreach (var goal in scenario.Goals)
        {
            Assert.Equal(GoalStatus.Verified, goal.Status);
            Assert.Null(goal.LatestAcceptanceFailure);
            Assert.Equal(0, scenario.Store.ReadOvertakeCount(goal.Id));
        }
    }

    internal static Scenario CreateScenario()
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        try
        {
            AddAcceptanceManifest(repo);
            var path = Path.Combine(repo, SharedSource);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "namespace Fixture; public class SharedMainRedTests { }");
            RunGit(repo, "add", SharedSource);
            RunGit(repo, "commit", "-m", "Seed shared failing test source on main");
            var kernel = new AgentOrchestratorKernel();
            var first = CreateCompletedGoal(kernel, "First main-suspect member", repo);
            var second = CreateCompletedGoal(kernel, "Second main-suspect member", repo);
            CreateWorktreeCandidate(repo, first.Id, "src/Mcg.AgentOrchestrator.Infrastructure/First.cs", "first");
            CreateWorktreeCandidate(repo, second.Id, "tests/Second.cs", "second");
            var verifier = FakeAcceptanceVerifier.Throws(new InvalidOperationException("The gate must not run."));
            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            var driver = new ConductorDriver(kernel, workspace, verifier,
                AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(),
                cleanupHooks: CreateIsolatedCleanupContext(repo).Hooks);
            return new Scenario(repo, kernel, workspace, driver, [first, second],
                ProjectSelection(driver, first, second), () => verifier.RunCount);
        }
        catch { DeleteDirectory(repo); throw; }
    }

    internal sealed class Scenario : IDisposable
    {
        internal Scenario(string repo, AgentOrchestratorKernel kernel, OrchestratorWorkspace workspace,
            ConductorDriver driver, Goal[] goals, ConductorAcceptanceCohortSelection selection, Func<int> runCount)
        {
            Repo = repo;
            Kernel = kernel;
            Workspace = workspace;
            Driver = driver;
            Goals = goals;
            Selection = selection;
            _runCount = runCount;
            Store = new CohortAcceptanceStore(Path.Combine(workspace.OrchestratorDirectory, "cohort-acceptance.db"));
            Events = new PostLandingCanaryEventStore(new SqliteRunEventStore(workspace.RunEventStorePath), workspace.RunEventStorePath);
            Circuit = new AcceptanceEngineCircuitBreaker(Events);
        }

        private readonly Func<int> _runCount;
        internal string Repo { get; }
        internal AgentOrchestratorKernel Kernel { get; }
        internal OrchestratorWorkspace Workspace { get; }
        internal ConductorDriver Driver { get; }
        internal Goal[] Goals { get; }
        internal ConductorAcceptanceCohortSelection Selection { get; }
        internal CohortAcceptanceStore Store { get; }
        internal PostLandingCanaryEventStore Events { get; }
        internal AcceptanceEngineCircuitBreaker Circuit { get; }
        internal int RunCount => _runCount();
        internal void Run()
        {
            var main = Selection.Members[0].MainRevision;
            var now = DateTimeOffset.UtcNow;
            Events.AppendOnceAsync(PostLandingCanaryEventKind.Failed,
                new(PostLandingCanaryEventPayload.CanaryTag, main, [],
                    ConductorAcceptanceCohortMainSuspect.FailureToken, 1, TestA, null, now,
                    SharedFailingTests: [TestA]),
                ConductorAcceptanceCohortMainSuspect.EventId(main, "fixture"), now).GetAwaiter().GetResult();
        }

        internal ConductEventRecord[] ReadLog() => File.ReadAllLines(Workspace.ConductEventsLogPath)
            .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!).ToArray();

        public void Dispose()
        {
            PostLandingCanaryEmergencyCircuit.Clear(Events.Identity);
            DeleteDirectory(Repo);
        }
    }
}
