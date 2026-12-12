using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.OwnerConsole;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductSourceListPublisher
{
    internal const string FileName = "conduct-sources.json";
    private const int SchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static void Publish(OrchestratorProjectRegistry registry, string destination, string? homeRoot = null)
    {
        try
        {
            var path = Path.GetFullPath(destination);
            var mutexPath = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(mutexPath)));
            using var gate = new Mutex(initiallyOwned: false, $"Mcg.AgentOrchestrator.ConductSources.{key}");
            try { gate.WaitOne(); }
            catch (AbandonedMutexException) { /* The previous publisher left the mutex owned. */ }
            try
            {
                // Load the current registry under the publication mutex, including when a save triggered this call.
                homeRoot ??= OrchestratorHome.ResolveForProcess().SourceRootDirectory;
                WriteFile(path, ReadSources(registry, path, homeRoot));
            }
            finally { gate.ReleaseMutex(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or JsonException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine($"CONDUCT_SOURCES_PUBLISH_FAILED path={destination} reason={ex.Message.ReplaceLineEndings(" ")}");
        }
    }

    private static SourceList ReadSources(OrchestratorProjectRegistry registry, string path, string? homeRoot)
    {
        // An out-of-home registry command can reuse the home source from the last complete publication.
        var sources = new List<Source>();
        if (homeRoot is null)
        {
            var previousHome = ReadPreviousHome(path);
            var stateDirectory = Directory.GetParent(previousHome.Path)?.Parent;
            if (stateDirectory is not null && PathComparer.Equals(stateDirectory.Name, ".orchestrator"))
                homeRoot = stateDirectory.Parent?.FullName;
            if (homeRoot is null)
                sources.Add(previousHome);
        }

        var catalog = OwnerConsoleWorkspaceCatalog.ReadWorkspaceCatalog(homeRoot, tenant: null, registry);
        if (catalog.RegistryError is { } error) throw new InvalidOperationException(error.Message, error);
        var roots = new HashSet<string>(PathComparer);
        var paths = new HashSet<string>(sources.Select(source => source.Path), PathComparer);
        foreach (var entry in catalog.Projects.OrderBy(entry => entry.Name == "home" ? 0 : 1)
                     .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(entry => entry.Name, StringComparer.Ordinal)
                     .ThenBy(entry => entry.Workspace?.RootDirectory, StringComparer.Ordinal))
        {
            if (entry.Error is { } resolutionError)
                throw new InvalidOperationException(resolutionError.Message, resolutionError);
            var workspace = entry.Workspace ?? throw new InvalidOperationException($"Workspace '{entry.Name}' could not be resolved.");
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace.RootDirectory));
            var logPath = Path.GetFullPath(workspace.ConductEventsLogPath);
            if (roots.Add(root) && paths.Add(logPath))
                sources.Add(new(entry.Name, logPath));
        }
        return new(SchemaVersion, sources);
    }

    private static Source ReadPreviousHome(string path)
    {
        if (File.Exists(path) && JsonSerializer.Deserialize<SourceList>(File.ReadAllText(path), JsonOptions) is
            { SchemaVersion: SchemaVersion, Sources: { Count: > 0 } sources } && sources[0] is { Label: "home" } home
            && Path.IsPathFullyQualified(home.Path) && PathComparer.Equals(Path.GetFileName(home.Path), ConductEventLogWriter.CurrentFileName))
            return home with { Path = Path.GetFullPath(home.Path) };

        throw new InvalidOperationException("The home conduct log could not be resolved. Start a conductor from the orchestrator home.");
    }

    private static void WriteFile(string path, SourceList sources)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(sources, JsonOptions));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private sealed record Source(string Label, string Path);
    private sealed record SourceList(int SchemaVersion, IReadOnlyList<Source> Sources);
}
