using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class GateClassSampleStore(string databasePath)
{
    internal const string FileName = "gate-class-samples.db";
    // Bump when either parser or the aggregation rules change.
    internal const int DerivationVersion = 1;
    internal string DatabasePath { get; } = Path.GetFullPath(databasePath);

    internal static GateClassSampleStore? ForGate(string gateId)
    {
        if (!Path.IsPathFullyQualified(gateId) ||
            Directory.GetParent(gateId)?.Parent is not { Parent: { } workspace } root ||
            root.Name != AcceptanceGateOutcomeLedger.AttemptRoot) return null;
        return new(Path.Combine(workspace.FullName, FileName));
    }

    internal sealed class Counts
    {
        internal decimal Launches { get; set; }
        internal decimal GitLaunches { get; set; }
        internal double? ChildMs { get; set; }
    }

    internal sealed class Samples
    {
        internal Counts Total { get; } = new();
        internal Dictionary<string, Counts> Classes { get; } = new(StringComparer.Ordinal);

        internal Counts ForClass(string? name) =>
            name is null ? Total : Classes.GetValueOrDefault(name) ?? new Counts();

        internal Counts AddClass(string name)
        {
            if (!Classes.TryGetValue(name, out var counts))
                Classes.Add(name, counts = new Counts());
            return counts;
        }
    }

    internal static Samples? Resolve(string gateId, GateClassSampleStore? store, out bool complete)
    {
        complete = true;
        if (store?.Read(gateId) is { } hit) return hit;

        // Check publication before discovery so a finishing gate cannot freeze a partial scan.
        complete = File.Exists(gateId + ".result.json");
        Samples? samples = null;
        foreach (var file in CostGoalLaunchSampleReader.Discover(gateId))
        {
            if (CostGoalLaunchSampleReader.ReadLines(file.Path) is not { } lines)
            {
                complete = false;
                continue;
            }
            samples ??= new Samples();
            foreach (var line in lines)
            {
                if (line.StartsWith(CostGoalLaunchSampleReader.ClassMarker, StringComparison.Ordinal) &&
                    CostGoalLaunchSampleReader.TryParseClass(line, out var launch))
                {
                    var counts = samples.AddClass(launch.Class);
                    counts.Launches += launch.Launches;
                    counts.GitLaunches += launch.GitCli;
                    samples.Total.Launches += launch.Launches;
                    samples.Total.GitLaunches += launch.GitCli;
                }
                else if (line.StartsWith(CostGoalCpuSampleReader.ClassMarker, StringComparison.Ordinal) &&
                    CostGoalCpuSampleReader.TryParse(line, out var cpu))
                {
                    // Preserve scan order independently for the aggregate and each class.
                    var counts = samples.AddClass(cpu.Class);
                    counts.ChildMs = (counts.ChildMs ?? 0) + cpu.ChildMs;
                    samples.Total.ChildMs = (samples.Total.ChildMs ?? 0) + cpu.ChildMs;
                }
            }
        }
        complete &= samples is not null;
        if (complete && samples is not null) store?.TryWrite(gateId, samples);
        return samples;
    }

    private SqliteConnection Open() => SqliteStoreConnectionPolicy.Open(
        DatabasePath, readOnly: false, SqliteStoreDurability.PreserveDefaults, foreignKeys: false,
        operationTag: "GateClassSampleStore.Open", busyTimeoutMilliseconds: 5_000);

    private static void BindAttempt(SqliteCommand command, string gateId, int version)
    {
        var directory = Path.GetFileName(Path.GetDirectoryName(gateId));
        command.Parameters.AddWithValue("$attempt", directory + "/" + Path.GetFileName(gateId));
        command.Parameters.AddWithValue("$version", version);
    }

    internal Samples? Read(string gateId, int version = DerivationVersion)
    {
        if (!File.Exists(DatabasePath)) return null;
        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT class, launches, git_launches, child_ms FROM gate_class_samples
                WHERE version=$version AND attempt=$attempt
                """;
            BindAttempt(command, gateId, version);
            using var reader = command.ExecuteReader();
            var samples = new Samples();
            var hasTotal = false;
            while (reader.Read())
            {
                var name = reader.GetString(0);
                hasTotal |= name.Length == 0;
                var counts = name.Length == 0 ? samples.Total : samples.AddClass(name);
                counts.Launches = reader.GetDecimal(1);
                counts.GitLaunches = reader.GetDecimal(2);
                counts.ChildMs = reader.IsDBNull(3) ? null : reader.GetDouble(3);
            }
            return hasTotal ? samples : null;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException
            or FormatException or OverflowException or InvalidCastException)
        {
            return null;
        }
    }

    internal bool TryWrite(string gateId, Samples samples, int version = DerivationVersion)
    {
        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            // Decimal sums can exceed Int64. SQLite's provider round-trips decimals as text.
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS gate_class_samples(
                    version INTEGER NOT NULL, attempt TEXT NOT NULL, class TEXT NOT NULL,
                    launches TEXT NOT NULL, git_launches TEXT NOT NULL, child_ms REAL,
                    PRIMARY KEY(version, attempt, class)) WITHOUT ROWID
                """;
            command.ExecuteNonQuery();
            using var transaction = connection.BeginTransaction();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT OR IGNORE INTO gate_class_samples(version, attempt, class, launches, git_launches, child_ms)
                VALUES($version, $attempt, $class, $launches, $git, $cpu)
                """;
            // Both parsers reject empty names. Claim the aggregate before inserting any classes.
            if (!Insert("", samples.Total)) return false;
            foreach (var (name, counts) in samples.Classes)
                Insert(name, counts);
            transaction.Commit();
            return true;

            bool Insert(string name, Counts counts)
            {
                command.Parameters.Clear();
                BindAttempt(command, gateId, version);
                command.Parameters.AddWithValue("$class", name);
                command.Parameters.AddWithValue("$launches", counts.Launches);
                command.Parameters.AddWithValue("$git", counts.GitLaunches);
                command.Parameters.AddWithValue("$cpu", (object?)counts.ChildMs ?? DBNull.Value);
                return command.ExecuteNonQuery() == 1;
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
