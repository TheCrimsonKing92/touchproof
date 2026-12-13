using System.Globalization;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class ProviderCliTestHostGuard
{
    private const string TestHostAssembly = "Microsoft.Testing.Platform";

    internal static void ThrowIfTestHost(string cli)
    {
        // AssemblyTempRedirect assigns each test host a process-owned temp root. App copies
        // and self-relaunches inherit it even after the original process exits.
        if (AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == TestHostAssembly) ||
            File.Exists(Path.Combine(AppContext.BaseDirectory, TestHostAssembly + ".dll")) ||
            HasTestTempRoot())
        {
            throw new ProviderCliTestHostLaunchException(cli);
        }
    }

    private static bool HasTestTempRoot()
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var owner = Path.GetFileName(root);
        var parent = Path.GetFileName(Path.GetDirectoryName(root));
        return parent is TempRootJanitor.OwnedRootParentName or ".test-tmp" &&
            owner.StartsWith('p') &&
            int.TryParse(owner.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var pid) &&
            pid > 0;
    }
}

internal sealed class ProviderCliTestHostLaunchException(string cli) : InvalidOperationException(
    $"The test host blocked a real {cli} status probe. Inject the ProviderConnectionStatusAdapters 'run' delegate.");
