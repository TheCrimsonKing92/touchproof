using System.Globalization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static partial class TerminalGoalSweep
{
    // Capture ownership during discovery so a registry change cannot detach a failed store from its roots.
    internal static IReadOnlyList<string>? GetSharedGoalStorePaths(
        string stateDbPath, out string? failure, string? canonicalRepoRoot = null,
        OrchestratorProjectRegistry? projectRegistry = null,
        Dictionary<string, HashSet<string>>? repositoriesByStore = null)
    {
        failure = null;
        var repoRoot = canonicalRepoRoot ?? OrchestratorWorkspace.ResolveRepoRoot();
        var canonicalDb = OrchestratorWorkspace.ForDirectory(repoRoot).SqliteStatePath;
        if (!PathsEqual(stateDbPath, canonicalDb))
            return null;

        try
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { canonicalDb };
            AddStateStores(Path.Combine(repoRoot, ".orchestrator", "tenants"), repoRoot);
            AddStateStores(Path.Combine(repoRoot, ".orchestrator", "projects"), repoRoot);
            foreach (var project in (projectRegistry ?? OrchestratorProjectRegistry.CreateDefault()).ListProjects())
            {
                AddStateStores(project.ResolveWorkspace().OrchestratorDirectory, project.RootDirectory);
                // Unrelocated legacy goals must still protect shared build roots.
                AddStateStores(OrchestratorWorkspace.LegacyProjectDirectory(project.RootDirectory, project.Name),
                    project.RootDirectory);
            }
            return paths.ToArray();

            void AddStateStores(string directory, string repository)
            {
                if (!Directory.Exists(directory))
                    return;
                foreach (var file in Directory.EnumerateFiles(directory, "state.db", SearchOption.AllDirectories))
                {
                    var path = Path.GetFullPath(file);
                    paths.Add(path);
                    if (repositoriesByStore is null)
                        continue;
                    if (!repositoriesByStore.TryGetValue(path, out var owners))
                        repositoriesByStore[path] = owners = new(GoalBuildRootIndex.PathComparer);
                    owners.Add(GoalBuildRootIndex.Normalize(repository));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Text.Json.JsonException or InvalidDataException)
        {
            failure = $"shared goal store discovery failed: {ex.Message}";
            return null;
        }
    }

    private sealed record UnreadableGoalStore(string Path, string Failure);

    private static TerminalGoalSweepOwnedRootResult UnavailableIndex(
        string path, bool shared, string? repo, OrchestratorProjectRegistry? registry, string failure)
    {
        // Even without a usable index, report failures for every discoverable store.
        string? discoveryFailure = null;
        var stores = shared ? GetSharedGoalStorePaths(path, out discoveryFailure, repo, registry) : null;
        var failures = new List<string> { failure };
        if (stores is not null)
        {
            var others = stores.Where(store => !PathsEqual(store, path)).ToArray();
            failures.AddRange(ReadSharedGoalIds(others).Unreadable.Select(store => store.Failure));
        }
        if (discoveryFailure is not null)
            failures.Add(discoveryFailure);
        return new(0, 0, 0, 0, [], ReclaimedGoalRoots: [], GoalRootReclaimFailures: failures);
    }

    private static (HashSet<string> GoalIds, List<UnreadableGoalStore> Unreadable) ReadSharedGoalIds(
        IReadOnlyList<string> storePaths)
    {
        var goalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unreadable = new List<UnreadableGoalStore>();
        foreach (var path in storePaths)
        {
            try
            {
                var exists = File.Exists(path);
                if (!exists || !StateDbMigrations.IsUpToDate(path))
                {
                    // The root only supplies a diagnostic project name. Reclaim needs just the failure label.
                    if (exists && GoalStoreReadFailureLabeler.Describe(
                            path, Path.GetDirectoryName(path)!, null).Failure == "schema-behind" &&
                        SchemaBehindGoalIdReader.TryReadGoalIds(path, out var ids))
                    {
                        goalIds.UnionWith(ids);
                        continue;
                    }

                    unreadable.Add(new(path, $"shared goal store unavailable or not migrated: {path}"));
                    continue;
                }
                goalIds.UnionWith(ReadCurrentGoalIds(path));
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                unreadable.Add(new(path, $"shared goal store read failed: {path}: {ex.Message}"));
            }
        }
        return (goalIds, unreadable);
    }

    private static List<string> ReadCurrentGoalIds(string path)
    {
        using var connection = StateDbConnectionFactory.Open(path, StateDbConnectionProfile.FastFailRead);
        using var goals = connection.CreateCommand();
        goals.CommandText = "SELECT id FROM goals";
        using var reader = goals.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
    }

    private static bool TryReadGoalRetentionFacts(
        IReadOnlyList<string> storePaths, out IReadOnlyList<StoredGoalRetentionFact> facts)
    {
        var collected = new List<StoredGoalRetentionFact>();
        facts = collected;
        try
        {
            foreach (var path in storePaths)
            {
                if (!File.Exists(path) || !StateDbMigrations.IsUpToDate(path)) return false;
                using var connection = StateDbConnectionFactory.Open(path, StateDbConnectionProfile.FastFailRead);
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT id, status, updated_at FROM goals";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    if (reader.IsDBNull(0) || reader.IsDBNull(1) ||
                        !Enum.TryParse<GoalStatus>(reader.GetString(1), out var status) || !Enum.IsDefined(status))
                        return false;
                    DateTimeOffset? updated = !reader.IsDBNull(2) && DateTimeOffset.TryParse(reader.GetString(2),
                        CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed : null;
                    collected.Add(new StoredGoalRetentionFact(reader.GetString(0), status, updated));
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool PathsEqual(string left, string right) => string.Equals(
        Path.GetFullPath(left), Path.GetFullPath(right),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
