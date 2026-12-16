using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class AssemblyDotnetBuildStorageRootIsolation
{
    // Keep the claim and its owner lock alive until process exit.
    private static IsolatedDotnetRootFixture? _baselineFixture;

    internal static string? BaselineRoot { get; private set; }

    internal static string DefaultRoot() => Path.GetFullPath(DotnetBuildStorageLayout.ResolveIsolatedRootBase(
        null,
        Environment.GetEnvironmentVariable("LOCALAPPDATA"),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Path.GetTempPath(),
        OperatingSystem.IsWindows()));

    internal static bool ShouldReplace(string? inherited, string defaultRoot) =>
        string.IsNullOrWhiteSpace(inherited) || string.Equals(
            Path.GetFullPath(inherited).TrimEnd('\\', '/'),
            Path.GetFullPath(defaultRoot).TrimEnd('\\', '/'),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    [ModuleInitializer]
    internal static void Install()
    {
        // Discovery does not use the build root or its process-owned registry.
        if (!DiscoveryExitHandlerPolicy.ShouldRegisterExitWork(Environment.GetCommandLineArgs()))
            return;

        try
        {
            var inherited = Environment.GetEnvironmentVariable(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable);
            if (ShouldReplace(inherited, DefaultRoot()))
            {
                Action<string> diagnostic = Console.Error.WriteLine;
                try
                {
                    _baselineFixture = new IsolatedDotnetRootFixture(IsolatedDotnetRootFixture.GetWindowsBasePath(), diagnostic);
                }
                catch (Exception exception)
                {
                    try { diagnostic($"test-build-storage-root baseline-fallback exceptionType={exception.GetType().Name}"); }
                    catch { }
                    _baselineFixture = new IsolatedDotnetRootFixture(null, diagnostic);
                }
            }

            var baseline = Environment.GetEnvironmentVariable(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable);
            if (string.IsNullOrWhiteSpace(baseline))
                throw new InvalidOperationException("The test host did not configure a baseline build storage root.");

            // A gate may supply the baseline itself. The registry belongs to this process in either case.
            var stateDirectory = Directory.CreateTempSubdirectory("mcg-assembly-owned-roots-");
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { stateDirectory.Delete(recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            };
            _ = PrivateOwnedRunRootBinding.Bind(new DotnetBuildStorageRoot(baseline), stateDirectory.FullName);
            BaselineRoot = baseline;
        }
        catch (Exception exception)
        {
            BaselineRoot = null;
            try { Console.Error.WriteLine($"test-build-storage-root baseline-failed exceptionType={exception.GetType().Name}"); }
            catch { }
            throw;
        }
    }
}

internal sealed class PrivateOwnedRunRootBinding : IDisposable
{
    private readonly DotnetBuildStorageRoot _storageRoot;
    private readonly IOwnedRunRootRegistrar? _priorRegistrar;

    private PrivateOwnedRunRootBinding(DotnetBuildStorageRoot storageRoot, OwnedRunRootRegistry registry)
    {
        _storageRoot = storageRoot;
        Registry = registry;
        _priorRegistrar = DotnetBuildEnvironmentManager.SetOwnedRunRootRegistrarForTests(storageRoot, registry);
    }

    public OwnedRunRootRegistry Registry { get; }

    public static PrivateOwnedRunRootBinding Bind(DotnetBuildStorageRoot storageRoot, string stateDirectory)
    {
        Directory.CreateDirectory(stateDirectory);
        var stateDbPath = Path.Combine(stateDirectory, "state.db");
        StateDbMigrations.EnsureUpToDate(stateDbPath);
        return new PrivateOwnedRunRootBinding(storageRoot, new OwnedRunRootRegistry(stateDbPath));
    }

    public void Dispose() =>
        DotnetBuildEnvironmentManager.SetOwnedRunRootRegistrarForTests(_storageRoot, _priorRegistrar);
}
