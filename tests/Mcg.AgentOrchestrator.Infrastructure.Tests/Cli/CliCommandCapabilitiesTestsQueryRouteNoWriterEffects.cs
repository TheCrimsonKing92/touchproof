using System.Reflection;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

// Parallel-safe: each execution owns its workspace and probe; console capture is async-local.
public sealed class CliCommandCapabilitiesTestsQueryRouteNoWriterEffects : CliTaskQueryTestSupport
{
    private static readonly IReadOnlyDictionary<string, string[][]> ServedForms =
        new Dictionary<string, string[][]>(StringComparer.OrdinalIgnoreCase)
        {
            ["tasks"] = [["tasks"], ["tasks", "abc10000"], ["tasks", "--goal", "abc10000", "role", "Developer"]],
            ["brief-export"] = [["brief-export", "abc10000", "--file", CliCommandCapabilitiesTestsQueryRouteConvention.BriefExportFileName]],
            ["planner-evidence"] = [["planner-evidence", "abc10000"]],
            ["task"] = [["task", "abc10000"]],
            ["verifications"] = [["verifications", "abc10000", "1"], ["verifications", "--goal", "abc10000", "1"], ["verifications", "1"]],
            ["agents"] = [["agents"]],
            ["provider-connections"] = [["provider-connections"], ["provider-connections", "--json"]],
            ["finding"] = [["finding", "query-route-finding"]],
            ["status"] = [["status", "abc10000"], ["status"],
                ["status", "abc10000", "--tasks-only"], ["status", "--tasks-only", "abc10000"], ["status", "--tasks-only"]],
            ["readiness"] = [["readiness", "abc10000"], ["readiness"]],
            ["goals"] = [["goals"], ["goals", "--active", "--json"], ["goals", "--epic", "Board"], ["goals", "--epic=Board"],
                ["goals", "subscribe", "abc10000", "--once"], ["goals", "subscribe", "--goal-prefix", "abc10000", "--once"]],
            ["monitor-goal"] = [["monitor-goal", "abc10000", "--once"], ["monitor-goal", "abc10000", "--once", "--format", "ndjson"]],
            ["monitor"] = [["monitor", "abc10000"], ["monitor"]],
            ["failure-clusters"] = [["failure-clusters"]],
            ["storage-health"] = [["storage-health"], ["storage-health", "--json"]],
            ["gate-stats"] = [["gate-stats", "lanes"], ["gate-stats", "lanes", "--last", "5", "--json"],
                ["gate-stats", "classes"], ["gate-stats", "classes", "--last", "5", "--lane", "infrastructure-tests-remainder", "--top", "3", "--json"],
                ["gate-stats", "compare", "--before", "2026-10-01T00:00:00Z", "--after", "2026-10-02T00:00:00Z"],
                ["gate-stats", "compare", "--before", "2026-10-01T00:00:00Z", "--after", "2026-10-02T00:00:00Z", "--last", "5", "--json"],
                ["gate-stats", "flakes"], ["gate-stats", "flakes", "--last", "5", "--top", "3", "--json"]],
            ["build-attribution"] = [["build-attribution"]],
            ["intent-coverage"] = [["intent-coverage"]],
            ["remote-executors"] = [["remote-executors"]],
            ["round-value"] = [["round-value"]],
            ["logs"] = [["logs", "abc10000", "1"], ["logs", "--goal", "abc10000", "1"], ["logs", "1", "--goal", "abc10000"], ["logs", "abc10000", "1", "stdout"]],
            ["doctor"] = [["doctor"]],
            ["tenant"] = [["tenant"]],
            ["board-simulate"] = [["board-simulate", "--day", "2026-10-15"]],
            ["epic-outcome-proposals"] = [["epic-outcome-proposals"], ["epic-outcome-proposals", "--json"]],
            ["epic-plan"] = [["epic-plan", "Board"], ["epic-plan", "Board", "--json"]],
            ["architecture"] = [["architecture"]],
            ["config"] = [["config", "agents"], ["config", "profiles"], ["config", "policy"], ["config", "doctor"]],
            ["model-outcomes"] = [["model-outcomes"]],
            ["backlog-list"] = [["backlog-list"]],
            ["backlog-show"] = [["backlog-show", "abc10000"]],
            ["backlog-similar"] = [["backlog-similar", "query"]],
            ["why"] = [["why", "abc10000"], ["why", "abc10000", "--json"]],
            ["goal-events"] = [["goal-events", "abc10000"]],
            ["timeline"] = [["timeline", "abc10000"]],
            ["next"] = [["next", "--full", "abc10000"], ["next", "abc10000"], ["next"],
                ["next", "abc10000", "--autonomy", "observe"], ["next", "abc10000", "--autonomy-policy", "observe"],
                ["next", "--autonomy", "observe"], ["next", "--autonomy-policy", "observe"]],
            ["loop-health"] = [["loop-health"], ["loop-health", "--last", "5"]],
            ["operator-inbox"] = [["operator-inbox"], ["operator-inbox", "abc10000"], ["operator-inbox", "abc10000", "--show-acknowledged"]],
            ["durations"] = [["durations"], ["durations", "--by-model", "--since", "2026-10-01"]],
            ["dispatch-value"] = [["dispatch-value"], ["dispatch-value", "--since", "2026-10-01"]],
            ["provenance"] = [["provenance"]],
            ["brief"] = [["brief", "abc10000", "1"], ["brief", "--goal", "abc10000", "1"]]
        };

    [Fact]
    public void ServedForms_IndependentTable_MatchesConventionExactly()
    {
        var field = typeof(CliCommandCapabilitiesTestsQueryRouteConvention)
            .GetField(nameof(ServedForms), BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        var convention = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string[][]>>(
            field.GetValue(null));

        Assert.Equal(convention.Keys.OrderBy(key => key, StringComparer.Ordinal),
            ServedForms.Keys.OrderBy(key => key, StringComparer.Ordinal));
        foreach (var (verb, forms) in convention)
        {
            var actual = ServedForms[verb];
            Assert.Equal(forms.Length, actual.Length);
            for (var index = 0; index < forms.Length; index++)
                Assert.True(forms[index].SequenceEqual(actual[index], StringComparer.Ordinal),
                    $"{verb}: argument form {index} differs from the convention.");
        }
    }

    [Fact]
    public void QueryOnlyVerbs_TableAndFourExemptions_CoverEveryVerb()
    {
        string[] exemptions =
            ["owner-digest", "context-usage", "impact-replay", "branch-report"];
        foreach (var verb in CliCommandCapabilities.QueryOnlyVerbs)
            Assert.True(ServedForms.ContainsKey(verb) ||
                exemptions.Contains(verb, StringComparer.OrdinalIgnoreCase),
                $"{verb}: needs a served form or a named exemption.");
    }

    public static TheoryData<string, string[]> ServedFormCases()
    {
        var cases = new TheoryData<string, string[]>();
        foreach (var (verb, forms) in ServedForms)
            foreach (var args in forms)
                cases.Add(verb, args);
        return cases;
    }

    [Theory]
    [MemberData(nameof(ServedFormCases))]
    public void ServedForm_Execution_HasNoWriterEffects(string verb, string[] args)
    {
        var root = CreateTempDirectory();
        try
        {
            if (verb == "brief-export")
                args = [.. args[..^1], Path.Combine(root, args[^1])];
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            var repository = new ProbeStateRepository(CreateSeed(workspace)) { ThrowOnOutbox = true };
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var profiles = WorkerProfileCatalog.Default();
            Goal? currentGoal = null;
            CaptureConsole(() =>
            {
                Assert.True(CliReadOnlyCommandRunner.TryExecute(
                    args, repository, workspace, new InMemoryModelProviderRegistry([]),
                    ref agents, ref profiles, ref currentGoal, out var changed),
                    $"{verb}: read-only execution declined '{string.Join(" ", args)}'.");
                Assert.False(changed);
            });

            Assert.Equal(0, repository.ListOutboxMessagesCount);
            Assert.Equal(0, repository.OutboxClaimAttempts);
            Assert.Equal(0, repository.MutationAttempts);
            Assert.Equal(0, repository.SaveAttempts);
            Assert.Equal(0, repository.MergeSaveAttempts);
            Assert.Equal(0, repository.FullLoadAttempts);
            Assert.All(repository.ObservedWriteOperationTags, tag => Assert.True(tag is null,
                $"{verb}: read-only execution of '{string.Join(" ", args)}' observed write tag '{tag}'."));
            Assert.Null(SqliteOrchestratorStateRepository.AmbientWriteOperationTag);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WriterPathForm_PersistentRunner_ObservesCliWriteOperationTag()
    {
        var root = CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            var repository = new ProbeStateRepository(CreateSeed(workspace));
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var profiles = WorkerProfileCatalog.Default();
            Goal? currentGoal = null;
            string[] args = ["status", "abc10000", "--tasks-only", "--tasks-only"];
            Assert.False(CliReadOnlyCommandRunner.IsReadOnlyCommand(args));
            CaptureConsole(() =>
            {
                // Repeated flags retain the writer scope and drain without opening a transaction.
                Assert.False(CliPersistentStateRunner.ExecuteCommand(
                    args, repository, workspace, ref agents, new InMemoryModelProviderRegistry([]),
                    ref profiles, ref currentGoal));
            });

            Assert.True(repository.ListOutboxMessagesCount >= 1);
            Assert.Equal(0, repository.MutationAttempts);
            Assert.Contains(repository.ObservedWriteOperationTags,
                tag => tag is not null && tag.StartsWith("cli:", StringComparison.Ordinal));
            Assert.Null(SqliteOrchestratorStateRepository.AmbientWriteOperationTag);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WriterPathForms_Execution_ReadOnlyRunnerDeclines()
    {
        string[][] forms =
        [
            ["status", "abc10000", "--tasks-only", "--tasks-only"],
            ["status", "abc10000", "extra", "--tasks-only"],
        ];
        foreach (var args in forms)
        {
            Assert.False(CliReadOnlyCommandRunner.IsReadOnlyCommand(args));
            var root = CreateTempDirectory();
            try
            {
                var workspace = OrchestratorWorkspace.ForDirectory(root);
                var repository = new ProbeStateRepository(CreateSeed(workspace)) { ThrowOnOutbox = true };
                IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
                var profiles = WorkerProfileCatalog.Default();
                Goal? currentGoal = null;
                CaptureConsole(() => Assert.False(CliReadOnlyCommandRunner.TryExecute(
                    args, repository, workspace, new InMemoryModelProviderRegistry([]),
                    ref agents, ref profiles, ref currentGoal, out _)));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static AgentOrchestratorKernel CreateSeed(OrchestratorWorkspace workspace)
    {
        StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
        new PortfolioStore(workspace.PortfolioStorePath).AddEpicAsync("Board").GetAwaiter().GetResult();
        _ = new BacklogStore(workspace.BacklogStorePath);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = workspace.BacklogStorePath,
            Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO backlog (id, title, body, status, created_at, updated_at, source_goal_id)
                VALUES ('abc10000eeeeeeeeeeeeeeeeeeeeeeee', 'Query route seed', '', 'Open',
                        '2026-10-07T00:00:00Z', '2026-10-07T00:00:00Z', NULL);
                """;
            command.ExecuteNonQuery();
        }
        _ = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);

        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(new TaskId("abc10000dddddddddddddddddddddddd"),
            "Query route task", AgentRole.Developer);
        kernel.CreateGoal(new GoalId("abc10000aaaaaaaaaaaaaaaaaaaaaaaa"), "Query route goal", [task]);
        var snapshot = kernel.ExportSnapshot();
        var goal = snapshot.Goals.Single();
        var verification = new TaskVerificationSnapshot("review", "", 0, "", "",
            DateTimeOffset.Parse("2026-10-07T00:00:00Z"), MergedReviewFindings:
            [new ReviewFinding("query-route-finding", ReviewFindingState.Open,
                new ReviewFindingLocation("sample.cs", "Query"), "Query route finding")]);
        return AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = [goal with { Tasks = [goal.Tasks.Single() with
            {
                VerificationHistory = [verification],
                LastProcess = new TaskProcessSnapshot(777, "worker", workspace.RootDirectory,
                    Path.Combine(workspace.RootDirectory, "worker.out.log"),
                    Path.Combine(workspace.RootDirectory, "worker.err.log"),
                    Path.Combine(workspace.RootDirectory, "worker.exit.txt"),
                    DateTimeOffset.Parse("2026-10-07T00:00:00Z"),
                    DateTimeOffset.Parse("2026-10-07T00:01:00Z"), 0)
            }] }]
        });
    }
}
