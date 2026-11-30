using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed class SqliteDriverUsageStore(string path, bool readOnly = false)
{
    public const string DatabaseFileName = "driver-usage.db";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _path = Path.GetFullPath(path);

    public static SqliteDriverUsageStore OpenReadOnly(string path)
    {
        var store = new SqliteDriverUsageStore(path, readOnly: true);
        using var connection = store.Open(SqliteOpenMode.ReadOnly);
        return store;
    }

    public static void Setup(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var connection = Connect(path, SqliteOpenMode.ReadWriteCreate);
        using var command = connection.CreateCommand();
        command.CommandText = "BEGIN IMMEDIATE";
        command.ExecuteNonQuery();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS driver_sessions (
                id TEXT PRIMARY KEY, association_json TEXT NOT NULL, collection_json TEXT, last_collection_intent_id TEXT);
            CREATE TABLE IF NOT EXISTS driver_usage_records (
                association_id TEXT NOT NULL REFERENCES driver_sessions(id), source_line INTEGER NOT NULL,
                record_key TEXT NOT NULL, observation_json TEXT NOT NULL, PRIMARY KEY (association_id, source_line));
            CREATE INDEX IF NOT EXISTS idx_driver_usage_record_key ON driver_usage_records(record_key, association_id);
            """;
        command.ExecuteNonQuery();
        StoreSchemaVersions.UpgradeToCurrent(connection, StoreSchemaRegistry.DriverUsage);
        command.CommandText = "COMMIT";
        command.ExecuteNonQuery();
    }

    public bool Register(string intentId, DriverSessionAssociation association)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(intentId);
        if (!association.IsValid) throw new ArgumentException("Invalid driver-session association.", nameof(association));
        using var connection = Open(SqliteOpenMode.ReadWrite);
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO driver_sessions (id, association_json) VALUES ($id, $association) ON CONFLICT(id) DO NOTHING";
        command.Parameters.AddWithValue("$id", intentId);
        command.Parameters.AddWithValue("$association", JsonSerializer.Serialize(association, Json));
        return command.ExecuteNonQuery() == 1;
    }

    public IReadOnlyDictionary<string, DriverSessionAssociation> ListAssociations()
    {
        using var connection = Open(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, association_json FROM driver_sessions ORDER BY id";
        using var reader = command.ExecuteReader();
        var associations = new Dictionary<string, DriverSessionAssociation>(StringComparer.Ordinal);
        while (reader.Read()) associations.Add(reader.GetString(0), Read<DriverSessionAssociation>(reader.GetString(1)));
        return associations;
    }

    public DriverSessionAssociation? FindAssociation(string associationId)
    {
        using var connection = Open(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT association_json FROM driver_sessions WHERE id = $id";
        command.Parameters.AddWithValue("$id", associationId);
        return command.ExecuteScalar() is string json ? Read<DriverSessionAssociation>(json) : null;
    }

    public DriverUsageCollection? ReadCollection(string associationId)
    {
        using var connection = Open(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT session.collection_json, record.observation_json
            FROM driver_sessions session LEFT JOIN driver_usage_records record ON session.id = record.association_id
            WHERE session.id = $id AND session.collection_json IS NOT NULL ORDER BY record.source_line
            """;
        command.Parameters.AddWithValue("$id", associationId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var collection = Read<DriverUsageCollection>(reader.GetString(0));
        var observations = new List<DriverUsageObservation>();
        do
        {
            if (!reader.IsDBNull(1)) observations.Add(Read<DriverUsageObservation>(reader.GetString(1)));
        } while (reader.Read());
        return collection with { Observations = observations };
    }

    public IReadOnlySet<string> FindSharedRecordKeys(string associationId, IReadOnlyCollection<string> otherAssociations)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (otherAssociations.Count == 0) return keys;
        using var connection = Open(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT local_record.record_key FROM driver_usage_records local_record
            JOIN driver_usage_records other ON other.record_key = local_record.record_key
            WHERE local_record.association_id = $id AND other.association_id IN (SELECT value FROM json_each($others))
            """;
        command.Parameters.AddWithValue("$id", associationId);
        command.Parameters.AddWithValue("$others", JsonSerializer.Serialize(otherAssociations, Json));
        using var reader = command.ExecuteReader();
        while (reader.Read()) keys.Add(reader.GetString(0));
        return keys;
    }

    public bool RecordCollection(string associationId, string intentId, DriverUsageCollection collection)
    {
        using var connection = Open(SqliteOpenMode.ReadWrite);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", associationId);
        command.CommandText = "SELECT COALESCE(last_collection_intent_id, '') FROM driver_sessions WHERE id = $id";
        var lastIntent = (string?)command.ExecuteScalar() ?? throw new InvalidOperationException("Unknown driver-session association.");
        if (lastIntent == intentId) return false;

        var incoming = collection.Observations.ToDictionary(record => record.Line,
            record => (record.RecordKey, Json: JsonSerializer.Serialize(record, Json)));
        var retained = new HashSet<long>();
        var changedSource = false;
        command.CommandText = "SELECT source_line, observation_json FROM driver_usage_records WHERE association_id = $id";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var line = reader.GetInt64(0);
                retained.Add(line);
                if (!incoming.TryGetValue(line, out var current) || current.Json != reader.GetString(1)) changedSource = true;
            }
        }

        if (changedSource)
        {
            // The source changed or became unavailable. Retain the prior observations for audit and stop attribution.
            collection = collection with { SourceChanged = true,
                Limitations = [.. collection.Limitations, "previously collected source records changed or disappeared"] };
        }
        else
        {
            command.CommandText = """
                INSERT INTO driver_usage_records (association_id, source_line, record_key, observation_json)
                VALUES ($id, $line, $key, $observation)
                """;
            var line = command.Parameters.Add("$line", SqliteType.Integer);
            var key = command.Parameters.Add("$key", SqliteType.Text);
            var observation = command.Parameters.Add("$observation", SqliteType.Text);
            foreach (var (ordinal, incomingRecord) in incoming)
            {
                if (retained.Contains(ordinal)) continue;
                line.Value = ordinal;
                key.Value = incomingRecord.RecordKey;
                observation.Value = incomingRecord.Json;
                command.ExecuteNonQuery();
            }
            command.Parameters.Remove(line);
            command.Parameters.Remove(key);
            command.Parameters.Remove(observation);
        }

        command.CommandText = "UPDATE driver_sessions SET collection_json = $collection, last_collection_intent_id = $intent WHERE id = $id";
        command.Parameters.AddWithValue("$collection", JsonSerializer.Serialize(collection with { Observations = [] }, Json));
        command.Parameters.AddWithValue("$intent", intentId);
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    private SqliteConnection Open(SqliteOpenMode mode)
    {
        if (readOnly && mode != SqliteOpenMode.ReadOnly) throw new InvalidOperationException("Driver usage store is read-only.");
        var schema = StoreSchemaRegistry.DriverUsage;
        if (!File.Exists(_path)) throw new InvalidOperationException($"Driver usage store '{_path}' is missing. Run conductor setup.");
        var connection = Connect(_path, mode);
        try
        {
            var state = StoreSchemaVersions.Verify(connection, schema);
            if (state != StoreSchemaState.Current)
                throw StoreSchemaDiagnostics.WithCompatibility(new InvalidOperationException(
                    $"Driver usage store '{_path}' schema is {state}. Run conductor setup."), state, connection, schema, _path);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, ForeignKeys = true
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Json) ??
        throw new InvalidDataException("Invalid driver usage store row.");
}
