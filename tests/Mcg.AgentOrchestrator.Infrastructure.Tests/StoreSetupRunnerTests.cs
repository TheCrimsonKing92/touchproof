using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each test owns a unique directory and all connections disable pooling.
public sealed class StoreSetupRunnerTests
{
    [Fact]
    public void RehearsalBinding_ResolvesScratchRootToBackupStateDirectory()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var backupParent = Path.Combine(fixture.Workspace.OrchestratorDirectory, "backups");
        var backup = Directory.CreateDirectory(Path.Combine(backupParent, "pre-upgrade-fixture")).FullName;

        var rehearsal = ConductorHandoffRehearsal.Bind(backup);
        var binding = WorkspaceInvocationBinding.Parse(["conductor", "setup", .. rehearsal.SetupArguments]);
        string? ReadEnvironment(string name) => rehearsal.Environment.TryGetValue(name, out var value) ? value : null;
        var project = OrchestratorProjectSelection.FromArgs(binding.CommandArgs,
            ReadEnvironment(OrchestratorProjectSelection.ProjectEnvironmentVariable));
        var tenant = OrchestratorTenantSelection.FromArgs(project.CommandArgs,
            ReadEnvironment(OrchestratorTenantSelection.TenantEnvironmentVariable));
        binding.ValidateInheritedSelectors(ReadEnvironment(OrchestratorWorkspace.RepoRootEnvironmentVariable),
            ReadEnvironment(OrchestratorProjectSelection.ProjectEnvironmentVariable),
            ReadEnvironment(OrchestratorTenantSelection.TenantEnvironmentVariable), project, tenant);
        var registry = OrchestratorProjectRegistry.CreateDefault(ReadEnvironment);
        var workspace = SelectedProjectWorkspaceResolver.Resolve(registry.ResolveActiveProject(rehearsal.ScratchRoot,
            project.ProjectName), binding.RepositoryRoot, tenant.TenantName, registry);

        Assert.True(binding.DisposableFixture);
        Assert.Equal(backup, workspace.OrchestratorDirectory);
        Assert.Equal(Path.Combine(backup, "state.db"), workspace.SqliteStatePath);
        Assert.Equal(workspace.SqliteStatePath, rehearsal.StateStorePath);
        Assert.True(OrchestratorWorkspace.IsWithinDirectory(workspace.RootDirectory, backup));
        Assert.True(OrchestratorWorkspace.IsWithinDirectory(registry.RegistryDirectory, backup));
        binding.Verify(workspace);
        var startupContract = GoalAcceptanceVerifier.ValidateStartupContract(workspace.RootDirectory);
        Assert.Equal(1, startupContract.ManifestCheckCount);
        Assert.Equal("handoff-rehearsal", Assert.Single(startupContract.InfrastructureLaneNames));

        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = CliConductorCommand.Run(tenant.CommandArgs, workspace, output: output, error: error,
            verifyBinding: () => binding.Verify(workspace), invocationBinding: binding);
        Assert.True(exitCode == 0, error.ToString());
        Assert.Equal("wal", SqliteOrchestratorStateRepository.VerifyJournalMode(rehearsal.StateStorePath));
        Assert.Equal(backup, Assert.Single(Directory.GetFileSystemEntries(backupParent)));
        Assert.False(File.Exists(fixture.Workspace.SqliteStatePath));
    }

    [Fact]
    public void Registrations_VersionedInventory_CoversExactlyEligibleStores()
    {
        var versioned = StoreSchemaRegistry.Inventory.Where(entry => entry.CurrentVersion.HasValue)
            .Select(entry => entry.StoreName).Order(StringComparer.Ordinal).ToArray();
        Assert.NotEmpty(versioned);
        Assert.Equal(versioned, StoreSetupRunner.RegisteredStoreNames.Order(StringComparer.Ordinal).ToArray());
    }

    [Theory]
    [InlineData(16, true, "expand")]
    [InlineData(15, true, "breaking")]
    [InlineData(17, false, "unknown")]
    public void Plan_ClassifiesOnlyPendingDeclaredStateSteps(int recorded, bool wal, string compatibility)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        var directory = workspace.OrchestratorDirectory;
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "state.db");
        using (var connection = Open(path, SqliteOpenMode.ReadWriteCreate))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = wal ? "PRAGMA journal_mode=WAL" : "PRAGMA journal_mode=DELETE";
            Assert.Equal(wal ? "wal" : "delete", command.ExecuteScalar());
            command.CommandText = """
                CREATE TABLE schema_migrations (migration_number INTEGER PRIMARY KEY);
                WITH RECURSIVE numbers(number) AS (
                    VALUES (1) UNION ALL SELECT number + 1 FROM numbers WHERE number < $recorded
                )
                INSERT INTO schema_migrations SELECT number FROM numbers;
                """;
            command.Parameters.AddWithValue("$recorded", recorded);
            command.ExecuteNonQuery();
        }

        var state = StateDbMigrations.Plan(path, runtimeMigrationNumber: 17);
        Assert.True(state.RequiresMigration);
        Assert.Equal(compatibility, state.Compatibility);
        Assert.Equal(compatibility == "expand", state.IsAdditive);
        Assert.Equal(wal ? Enumerable.Range(recorded + 1, 17 - recorded).ToArray() : [],
            state.PendingSteps?.Select(step => step.Number).ToArray() ?? []);
        Assert.Equal(state, StateDbMigrations.Plan(path, runtimeMigrationNumber: 17));

        var livePlan = StoreSetupRunner.Plan(directory, includeState: true);
        var undeclared = Assert.Single(livePlan, entry => entry.StoreName == StoreSchemaRegistry.Portfolio.StoreName);
        Assert.True(undeclared.RequiresMigration);
        Assert.False(undeclared.IsAdditive);
        Assert.Equal("unknown", undeclared.Compatibility);

        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = CliConductorCommand.Run(["conductor", "setup", "--plan"], workspace, output: output, error: error);
        Assert.True(exitCode == 0, error.ToString());
        var parsed = new ConductorHandoffSchemaUpgrade(directory, workspace.RootDirectory).ParsePlan(output.ToString());
        Assert.NotNull(parsed);
        var reportedState = Assert.Single(parsed, entry => entry.StoreName == state.StoreName);
        var expectedState = Assert.Single(livePlan, entry => entry.StoreName == state.StoreName);
        Assert.Equal(expectedState.Compatibility, reportedState.Compatibility);
        Assert.Equal(expectedState.PendingSteps?.ToArray() ?? [], reportedState.PendingSteps?.ToArray() ?? []);
    }

    [Fact]
    public async Task Run_EmptyDirectory_CreatesOnlyVersionedStoresAndAllowsReadOnly()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        Assert.False(File.Exists(workspace.PortfolioStorePath));
        Assert.Contains("run setup", Assert.Throws<InvalidOperationException>(
            () => PortfolioStore.OpenReadOnly(workspace.PortfolioStorePath)).Message);

        var results = StoreSetupRunner.Run(workspace.OrchestratorDirectory);

        Assert.Equal(StoreSchemaRegistry.Inventory.Where(entry => entry.CurrentVersion.HasValue)
            .Select(entry => entry.StoreName), results.Select(result => result.StoreName));
        var portfolio = Assert.Single(results, result => result.StoreName == "portfolio");
        Assert.Equal(StoreSchemaRegistry.Portfolio.StoreName, portfolio.StoreName);
        Assert.Equal(workspace.PortfolioStorePath, portfolio.DatabasePath);
        Assert.Equal(StoreSchemaRegistry.Portfolio.CurrentVersion!.Value, portfolio.Version);
        var experiments = Assert.Single(results, result => result.StoreName == "experiments");
        Assert.Equal(workspace.ExperimentStorePath, experiments.DatabasePath);
        Assert.Equal(1, experiments.Version);
        var replay = Assert.Single(results, result => result.StoreName == "experiment-replay");
        Assert.Equal(Path.Combine(workspace.OrchestratorDirectory, "experiment-replay.db"), replay.DatabasePath);
        Assert.Equal(StoreSchemaRegistry.ExperimentReplay.CurrentVersion!.Value, replay.Version);
        var backlog = Assert.Single(results, result => result.StoreName == "backlog");
        Assert.Equal(workspace.BacklogStorePath, backlog.DatabasePath);
        Assert.Equal(StoreSchemaRegistry.Backlog.CurrentVersion!.Value, backlog.Version);
        var mergeTrain = Assert.Single(results, result => result.StoreName == "merge-train-acceptance");
        Assert.Equal(Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db"), mergeTrain.DatabasePath);
        Assert.Equal(2, mergeTrain.Version);
        var soloReceipts = Assert.Single(results, result => result.StoreName == "solo-inherited-receipts");
        Assert.Equal(Path.Combine(workspace.OrchestratorDirectory, "solo-inherited-receipts.db"), soloReceipts.DatabasePath);
        Assert.Equal(1, soloReceipts.Version);
        var dogfood = Assert.Single(results, result => result.StoreName == "dogfood-log");
        Assert.Equal(workspace.DogfoodLogStorePath, dogfood.DatabasePath);
        Assert.Equal(1, dogfood.Version);
        var authorClaims = Assert.Single(results, result => result.StoreName == "author-claims");
        Assert.Equal(Path.Combine(workspace.OrchestratorDirectory, "author-claims.db"), authorClaims.DatabasePath);
        Assert.True(File.Exists(authorClaims.DatabasePath));
        Assert.Equal(1, authorClaims.Version);
        var steward = Assert.Single(results, result => result.StoreName == "steward-triggers");
        Assert.Equal(Path.Combine(workspace.OrchestratorDirectory, "steward-triggers.db"), steward.DatabasePath);
        Assert.True(File.Exists(steward.DatabasePath));
        Assert.Equal(1, steward.Version);
        var judgePanel = Assert.Single(results, result => result.StoreName == "judge-panel");
        Assert.Equal(Path.Combine(workspace.OrchestratorDirectory, "judge-panel.db"), judgePanel.DatabasePath);
        Assert.True(File.Exists(judgePanel.DatabasePath));
        Assert.Equal(1, judgePanel.Version);
        var boardFill = Assert.Single(results, result => result.StoreName == "board-fill");
        Assert.Equal(Path.Combine(workspace.OrchestratorDirectory, "board-fill.db"), boardFill.DatabasePath);
        Assert.True(File.Exists(boardFill.DatabasePath));
        Assert.Equal(1, boardFill.Version);
        var glanceCircuit = Assert.Single(results, result => result.StoreName == "progressive-review-glance-circuit");
        Assert.Equal(Path.Combine(workspace.OrchestratorDirectory, "progressive-review-glance-circuit.db"), glanceCircuit.DatabasePath);
        Assert.Equal(1, glanceCircuit.Version);
        var collaborationItems = Assert.Single(results, result => result.StoreName == "collaboration-items");
        Assert.Equal(Path.Combine(workspace.OrchestratorDirectory, "collaboration-items.db"), collaborationItems.DatabasePath);
        Assert.Equal(1, collaborationItems.Version);
        var runEvents = Assert.Single(results, result => result.StoreName == "run-events");
        Assert.Equal(Path.Combine(workspace.OrchestratorDirectory, "run-events.db"), runEvents.DatabasePath);
        Assert.True(File.Exists(runEvents.DatabasePath));
        Assert.Equal(1, runEvents.Version);
        using var connection = Open(workspace.PortfolioStorePath, SqliteOpenMode.ReadOnly);
        Assert.Equal(StoreSchemaRegistry.Portfolio.CurrentVersion, StoreSchemaVersions.Read(connection, portfolio.StoreName));
        Assert.All(Directory.GetFiles(workspace.OrchestratorDirectory), path =>
            Assert.Contains(Path.GetFileName(path), new[] { "portfolio.db", "portfolio.db-wal", "portfolio.db-shm",
                "experiments.db", "experiment-replay.db", "backlog.db", "backlog.db-wal", "backlog.db-shm",
                "operator-intents.db", "operator-intents.db-wal", "operator-intents.db-shm",
                "operator-lessons.db", "operator-escapes.db", "driver-usage.db", "operator-directives.db", "cohort-acceptance.db", "merge-train-acceptance.db",
                "solo-inherited-receipts.db",
                "collaboration-items.db", "collaboration-items.db-wal", "collaboration-items.db-shm",
                "run-events.db", "run-events.db-wal", "run-events.db-shm",
                "dogfood-log.db", "dogfood-log.db-wal", "dogfood-log.db-shm", "author-claims.db", "steward-triggers.db", "judge-panel.db", "board-fill.db", "progressive-review-glance-circuit.db", "progressive-review-steering.db" }));
        Assert.Empty(await DogfoodLogStore.OpenReadOnly(workspace.DogfoodLogStorePath).ListRecentAsync());
        Assert.Empty(await ExperimentStore.OpenReadOnly(workspace.ExperimentStorePath).ListAllAsync());
        Assert.Empty(new ExperimentReplayStore(replay.DatabasePath, readOnly: true).Cases("home", DateTimeOffset.UtcNow));
        Assert.Empty(await PortfolioStore.OpenReadOnly(workspace.PortfolioStorePath).ListProjectsAsync());
        Assert.Empty(await BacklogStore.OpenReadOnly(workspace.BacklogStorePath).ListAsync());
        var intents = Assert.Single(results, result => result.StoreName == StoreSchemaRegistry.OperatorIntents.StoreName);
        Assert.Equal(Path.Combine(workspace.OrchestratorDirectory, SqliteOperatorIntentStore.DatabaseFileName), intents.DatabasePath);
        Assert.Equal(StoreSchemaRegistry.OperatorIntents.CurrentVersion!.Value, intents.Version);
        Assert.Empty(await SqliteOperatorIntentStore.OpenExisting(workspace.OrchestratorDirectory, workspace.LogDirectory)
            .ListActionableGoalIdsAsync());
        Assert.Equal((byte)2, File.ReadAllBytes(intents.DatabasePath)[18]);
        Assert.Equal((byte)2, File.ReadAllBytes(intents.DatabasePath)[19]);
        Assert.Equal(workspace.OperatorLessonsStorePath,
            Assert.Single(results, result => result.StoreName == "operator-lessons").DatabasePath);
        Assert.Equal(workspace.OperatorEscapesStorePath,
            Assert.Single(results, result => result.StoreName == "operator-escapes").DatabasePath);
        var directives = Assert.Single(results, result => result.StoreName == "operator-directives");
        Assert.Equal(workspace.OperatorDirectivesStorePath, directives.DatabasePath);
        Assert.Equal(1, directives.Version);
        foreach (var result in results)
        {
            using var store = Open(result.DatabasePath, SqliteOpenMode.ReadOnly);
            Assert.Equal(StoreSchemaRegistry.Inventory.Single(entry => entry.StoreName == result.StoreName)
                .CurrentVersion!.Value, result.Version);
            Assert.Equal(result.Version, StoreSchemaVersions.Read(store, result.StoreName));
        }
        Assert.Empty(SqliteOperatorLessonStore.OpenReadOnly(workspace.OperatorLessonsStorePath).List());
        Assert.Empty(SqliteOperatorEscapeStore.OpenReadOnly(workspace.OperatorEscapesStorePath).List());
        Assert.Empty(SqliteDriverUsageStore.OpenReadOnly(workspace.DriverUsageStorePath).ListAssociations());
    }

    [Fact]
    public void Run_SecondRun_PreservesRecordedVersionAndAppliedAt()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        var first = StoreSetupRunner.Run(workspace.OrchestratorDirectory);
        using (var connection = Open(workspace.PortfolioStorePath, SqliteOpenMode.ReadWrite))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE store_schema_versions SET applied_at = 'original'";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        Assert.Equal(first, StoreSetupRunner.Run(workspace.OrchestratorDirectory));
        Assert.Equal(1, Assert.Single(first, result => result.StoreName == StoreSchemaRegistry.ProgressiveReviewSteering.StoreName).Version);
        using var steering = Open(Path.Combine(workspace.OrchestratorDirectory, StoreSchemaRegistry.ProgressiveReviewSteering.Database), SqliteOpenMode.ReadOnly);
        Assert.Equal(1, StoreSchemaVersions.Read(steering, StoreSchemaRegistry.ProgressiveReviewSteering.StoreName));
        Assert.Equal(1, Assert.Single(first, result => result.StoreName == "dogfood-log").Version);
        using var dogfood = Open(workspace.DogfoodLogStorePath, SqliteOpenMode.ReadOnly);
        Assert.Equal(1, StoreSchemaVersions.Read(dogfood, StoreSchemaRegistry.DogfoodLog.StoreName));
        Assert.Equal(StoreSchemaRegistry.OperatorIntents.CurrentVersion!.Value,
            Assert.Single(first, result => result.StoreName == StoreSchemaRegistry.OperatorIntents.StoreName).Version);
        using var intents = Open(Path.Combine(workspace.OrchestratorDirectory, SqliteOperatorIntentStore.DatabaseFileName), SqliteOpenMode.ReadOnly);
        Assert.Equal(StoreSchemaRegistry.OperatorIntents.CurrentVersion,
            StoreSchemaVersions.Read(intents, StoreSchemaRegistry.OperatorIntents.StoreName));
        using var readBack = Open(workspace.PortfolioStorePath, SqliteOpenMode.ReadOnly);
        Assert.Equal(StoreSchemaRegistry.Portfolio.CurrentVersion, StoreSchemaVersions.Read(readBack, StoreSchemaRegistry.Portfolio.StoreName));
        using var query = readBack.CreateCommand();
        query.CommandText = "SELECT applied_at FROM store_schema_versions WHERE store_name = 'portfolio'";
        Assert.Equal("original", query.ExecuteScalar());
    }

    [Theory]
    [InlineData(4)]
    [InlineData(99)]
    public void Run_NewerVersion_RefusesWithoutDowngrade(int version)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        StoreSetupRunner.Run(workspace.OrchestratorDirectory);
        using (var connection = Open(workspace.PortfolioStorePath, SqliteOpenMode.ReadWrite))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE store_schema_versions SET version = $version";
            command.Parameters.AddWithValue("$version", version);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        Assert.Contains("runtime supports", Assert.Throws<InvalidOperationException>(() =>
            StoreSetupRunner.Run(workspace.OrchestratorDirectory)).Message);
        using var readBack = Open(workspace.PortfolioStorePath, SqliteOpenMode.ReadOnly);
        Assert.Equal(version, StoreSchemaVersions.Read(readBack, StoreSchemaRegistry.Portfolio.StoreName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_UnversionedFile_RequiresSetupThenAllowsReadOnly(bool versionTable)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        Directory.CreateDirectory(workspace.OrchestratorDirectory);
        using (var connection = Open(workspace.PortfolioStorePath, SqliteOpenMode.ReadWriteCreate))
        {
            if (versionTable)
            {
                StoreSchemaVersions.UpgradeToCurrent(connection, StoreSchemaRegistry.Portfolio);
                using var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM store_schema_versions";
                Assert.Equal(1, command.ExecuteNonQuery());
            }
        }
        Assert.True(File.Exists(workspace.PortfolioStorePath));
        Assert.Contains("run setup", Assert.Throws<InvalidOperationException>(
            () => PortfolioStore.OpenReadOnly(workspace.PortfolioStorePath)).Message);

        Assert.Equal(StoreSchemaRegistry.Portfolio.CurrentVersion!.Value, Assert.Single(StoreSetupRunner.Run(workspace.OrchestratorDirectory),
            result => result.StoreName == "portfolio").Version);
        Assert.Empty(await PortfolioStore.OpenReadOnly(workspace.PortfolioStorePath).ListProjectsAsync());
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }
}
