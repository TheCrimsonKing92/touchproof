using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

[Collection(TestCollections.IsolatedDotnetRoot)]
public sealed class OwnedRunRootStorageBindingTests : IDisposable
{
    private const string RepositoryRootVariable = "MCG_ORCHESTRATOR_REPOSITORY_ROOT";
    private const string StorageRootVariable = DotnetBuildStorageLayout.IsolatedRootOverrideVariable;
    private readonly DirectoryInfo _testDirectory = Directory.CreateTempSubdirectory("mcg-owned-root-binding-");
    private readonly string? _previousRepositoryRoot = Environment.GetEnvironmentVariable(RepositoryRootVariable);
    private readonly string? _previousStorageRoot = Environment.GetEnvironmentVariable(StorageRootVariable);
    private readonly string _repositoryRoot;
    private readonly DotnetBuildStorageRoot _configuredRoot;
    private readonly DotnetBuildStorageRoot _foreignRoot;

    public OwnedRunRootStorageBindingTests()
    {
        _repositoryRoot = _testDirectory.CreateSubdirectory("repo").FullName;
        _configuredRoot = new DotnetBuildStorageRoot(Path.Combine(_testDirectory.FullName, "storage"));
        _foreignRoot = new DotnetBuildStorageRoot(Path.Combine(_configuredRoot.RootPath, "foreign"));
        Environment.SetEnvironmentVariable(RepositoryRootVariable, _repositoryRoot);
        Environment.SetEnvironmentVariable(StorageRootVariable, _configuredRoot.RootPath);
    }

    [Fact]
    public void Foreign_storage_root_default_factory_adds_no_rows_and_keeps_roots()
    {
        var dbPath = CreateStateStore(_repositoryRoot);
        Assert.Equal(0L, CountRegisteredRoots(dbPath));

        var attempts = new List<DotnetBuildEnvironment>();
        for (var index = 0; index < 3; index++)
        {
            attempts.Add(DotnetBuildEnvironmentManager.CreateAttempt(null, $"foreign-{index}", storageRoot: _foreignRoot));
            // Stable slots have two identities; the third creation reopens slot zero.
            attempts.Add(DotnetBuildEnvironmentManager.CreateStableSlotAttempt(index % 2, storageRoot: _foreignRoot));
        }

        Assert.Equal(0L, CountRegisteredRoots(dbPath));
        Assert.All(attempts, attempt => Assert.True(Directory.Exists(attempt.RootPath), attempt.RootPath));
    }

    [Fact]
    public void Configured_storage_root_default_factory_writes_pending_row()
    {
        var registry = new OwnedRunRootRegistry(CreateStateStore(_repositoryRoot));
        var configuredPath = OperatingSystem.IsWindows() ? _configuredRoot.RootPath.ToUpperInvariant() : _configuredRoot.RootPath;
        Environment.SetEnvironmentVariable(StorageRootVariable, configuredPath + Path.DirectorySeparatorChar);

        var attempt = DotnetBuildEnvironmentManager.CreateAttempt(null, "configured", storageRoot: _configuredRoot);

        AssertPendingRoot(registry, attempt);
    }

    [Fact]
    public void Explicit_hook_binding_on_foreign_root_still_registers()
    {
        var repositoryDbPath = CreateStateStore(_repositoryRoot);
        var boundRegistry = new OwnedRunRootRegistry(CreateStateStore(Path.Combine(_testDirectory.FullName, "bound-repo")));
        var previousRegistrar = DotnetBuildEnvironmentManager.SetOwnedRunRootRegistrarForTests(_foreignRoot, boundRegistry);
        try
        {
            var attempt = DotnetBuildEnvironmentManager.CreateAttempt(null, "explicit", storageRoot: _foreignRoot);

            AssertPendingRoot(boundRegistry, attempt);
            Assert.Equal(0L, CountRegisteredRoots(repositoryDbPath));
        }
        finally
        {
            DotnetBuildEnvironmentManager.SetOwnedRunRootRegistrarForTests(_foreignRoot, previousRegistrar);
        }
    }

    [Fact]
    public void Configured_storage_root_fixture_binding_keeps_fixture_rows_zero_and_roots()
    {
        var fixtureDb = CreateStateStore(_repositoryRoot);
        using var binding = PrivateOwnedRunRootBinding.Bind(
            _configuredRoot, _testDirectory.CreateSubdirectory("private-registry").FullName);

        var attempts = CreateConfiguredAttemptsAndSlots();

        Assert.Equal(0L, CountRegisteredRoots(fixtureDb));
        var expectedPaths = attempts.Select(attempt => Path.GetFullPath(attempt.RootPath))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var registeredPaths = binding.Registry.ReadBatch(0, expectedPaths.Length + 1, DateTimeOffset.MaxValue)
            .Select(row => row.CanonicalPath).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedPaths, registeredPaths);
        Assert.All(attempts, attempt => Assert.True(Directory.Exists(attempt.RootPath), attempt.RootPath));
    }

    [Fact]
    public void Configured_storage_root_without_fixture_binding_writes_fixture_rows()
    {
        var fixtureDb = CreateStateStore(_repositoryRoot);

        CreateConfiguredAttemptsAndSlots();

        Assert.True(CountRegisteredRoots(fixtureDb) > 0);
    }

    [Fact]
    public void Foreign_storage_root_enqueues_no_write_failure()
    {
        DotnetBuildEnvironmentManager.CreateAttempt(null, "foreign-missing-store", storageRoot: _foreignRoot);
        DotnetBuildEnvironmentManager.CreateStableSlotAttempt(0, storageRoot: _foreignRoot);

        Assert.Empty(DotnetBuildEnvironmentManager.DrainOwnedRunRootWriteFailures(10, _foreignRoot));
    }

    [Fact]
    public void Configured_storage_root_missing_store_enqueues_write_failure()
    {
        var attempt = DotnetBuildEnvironmentManager.CreateAttempt(null, "configured-missing-store", storageRoot: _configuredRoot);

        Assert.True(Directory.Exists(attempt.RootPath), attempt.RootPath);
        var failure = Assert.Single(DotnetBuildEnvironmentManager.DrainOwnedRunRootWriteFailures(10, _configuredRoot));
        Assert.Equal($"owned-root registration unavailable; created as unregistered path={Path.GetFullPath(attempt.RootPath)}", failure);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(RepositoryRootVariable, _previousRepositoryRoot);
        Environment.SetEnvironmentVariable(StorageRootVariable, _previousStorageRoot);
        DotnetBuildEnvironmentManager.DrainOwnedRunRootWriteFailures(10, _foreignRoot);
        DotnetBuildEnvironmentManager.DrainOwnedRunRootWriteFailures(10, _configuredRoot);
        _testDirectory.Delete(recursive: true);
    }

    private static string CreateStateStore(string repositoryRoot)
    {
        var stateDirectory = Directory.CreateDirectory(Path.Combine(repositoryRoot, ".orchestrator"));
        var dbPath = Path.Combine(stateDirectory.FullName, "state.db");
        StateDbMigrations.EnsureUpToDate(dbPath);
        return dbPath;
    }

    private List<DotnetBuildEnvironment> CreateConfiguredAttemptsAndSlots()
    {
        var attempts = new List<DotnetBuildEnvironment>();
        for (var index = 0; index < 3; index++)
        {
            attempts.Add(DotnetBuildEnvironmentManager.CreateAttempt(null, $"configured-{index}"));
            attempts.Add(DotnetBuildEnvironmentManager.CreateStableSlotAttempt(index % 2));
        }
        return attempts;
    }

    private static long CountRegisteredRoots(string dbPath)
    {
        using var connection = StateDbConnectionFactory.Open(dbPath, StateDbConnectionProfile.QueryOnlyRead);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM owned_roots";
        return (long)command.ExecuteScalar()!;
    }

    private static void AssertPendingRoot(OwnedRunRootRegistry registry, DotnetBuildEnvironment attempt)
    {
        var row = Assert.Single(registry.ReadBatch(0, 2, DateTimeOffset.MaxValue));
        Assert.Equal(Path.GetFullPath(attempt.RootPath), row.CanonicalPath);
        Assert.Equal(OwnedRunRootCleanupState.Pending, row.CleanupState);
    }
}
