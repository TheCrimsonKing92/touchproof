using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

public enum ExperimentInterventionKind { ConfigFlag = 1, Policy, BriefOrPromptChange, ModelSwap, EvidenceOnlyCodeSpike }
public enum ExperimentBaselineKind { BeforeAfterWindow = 1, AlternatingGates, TwinGoal, GoalCohort }
public enum ExperimentStopUnit { Gates = 1, Goals, Ticks }
public enum ExperimentOutcomeState { Open = 1, Confirmed, Refuted, Inconclusive }

public sealed record ExperimentIntervention(ExperimentInterventionKind Kind, string Description, ExperimentFlagTarget? FlagTarget = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AppliedCommit = null);
public sealed record ExperimentBaseline(ExperimentBaselineKind Kind, DateTimeOffset? Since = null,
    DateTimeOffset? Until = null, string? TwinGoalId = null, string? ComparisonGoalId = null,
    IReadOnlyList<string>? BaselineGoalIds = null, IReadOnlyList<string>? ComparisonGoalIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? MinGateSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IncrementalMembers = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PairingRule = null);
public sealed record ExperimentStopRule(int Count, ExperimentStopUnit Unit, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ExperimentStopExtension>? Extensions = null);
public sealed record ExperimentCondition(string Metric, string Op, [property: JsonRequired] double ChangePercent);
public sealed record ExperimentDecisionRule(IReadOnlyList<ExperimentCondition> KeepIf, IReadOnlyList<ExperimentCondition> RevertIf,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ExperimentHostPrecondition>? HostPreconditions = null);
public sealed record ExperimentGuardrail(string Metric, ExperimentCondition BreachIf);
public sealed record ExperimentSpec(string Hypothesis, ExperimentIntervention Intervention, ExperimentBaseline Baseline,
    IReadOnlyList<string> Metrics, ExperimentGuardrail Guardrail, ExperimentStopRule StopRule,
    ExperimentDecisionRule DecisionRule, string? EpicId = null);
public sealed record ExperimentDecision(ExperimentOutcomeState Outcome, string Evidence, string Action, DateTimeOffset DecidedAt);
public sealed record ExperimentRecord(string Id, ExperimentSpec Spec, DateTimeOffset CreatedAt,
    ExperimentOutcomeState Outcome, ExperimentDecision? Decision);

public static class ExperimentMetrics
{
    public static IReadOnlyList<string> Menu { get; } = Array.AsReadOnly(new[]
    {
        "rounds-per-landing", "productive-rounds", "expected-overhead-rounds", "wasted-rounds", "landings-per-hour",
        "gate-seconds", "tick-cpu-ms", "hours-to-land"
    });
}

/// <summary>A pre-registered spec only permits capturing a flag's prior value, and at most one decision.</summary>
public sealed class ExperimentStore
{
    public static JsonSerializerOptions JsonOptions { get; } = CreateJsonOptions();
    private readonly string _connectionString;

    public ExperimentStore(string dbPath) : this(dbPath, readOnly: false)
    {
        Setup(dbPath);
    }

    private ExperimentStore(string dbPath, bool readOnly)
    {
        _connectionString = CreateConnectionString(dbPath, readOnly);
    }

    public static ExperimentStore OpenReadOnly(string dbPath)
    {
        if (!File.Exists(dbPath))
            throw SchemaSetupRequired(dbPath, StoreSchemaState.Missing);

        var store = new ExperimentStore(dbPath, readOnly: true);
        using var connection = store.Open();
        var state = StoreSchemaVersions.Verify(connection, StoreSchemaRegistry.Experiments);
        if (state != StoreSchemaState.Current)
            throw StoreSchemaDiagnostics.WithCompatibility(SchemaSetupRequired(dbPath, state), state,
                connection, StoreSchemaRegistry.Experiments, dbPath);
        return store;
    }

    private static InvalidOperationException SchemaSetupRequired(string dbPath, StoreSchemaState state) =>
        new($"Experiment store '{dbPath}' schema is {state} (expected version {StoreSchemaRegistry.Experiments.CurrentVersion}); run setup.");

    private static string CreateConnectionString(string dbPath, bool readOnly) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = dbPath, Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false, DefaultTimeout = 30
        }.ToString();

    public static void Setup(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        using var connection = new SqliteConnection(CreateConnectionString(dbPath, readOnly: false));
        connection.Open();
        var state = StoreSchemaVersions.Verify(connection, StoreSchemaRegistry.Experiments);
        if (state is StoreSchemaState.Newer or StoreSchemaState.Current)
            return;

        RunNonQuery(connection, "BEGIN IMMEDIATE");
        try
        {
            RunNonQuery(connection, """
                CREATE TABLE IF NOT EXISTS experiments (
                    id TEXT PRIMARY KEY, hypothesis TEXT NOT NULL, epic_id TEXT, created_at TEXT NOT NULL,
                    intervention_json TEXT NOT NULL, baseline_json TEXT NOT NULL, metrics_json TEXT NOT NULL,
                    guardrail_json TEXT NOT NULL, stop_rule_json TEXT NOT NULL, decision_rule_json TEXT NOT NULL,
                    outcome TEXT NOT NULL CHECK(outcome IN ('open','confirmed','refuted','inconclusive')), decision_json TEXT);
                """);
            StoreSchemaVersions.UpgradeToCurrent(connection, StoreSchemaRegistry.Experiments);
            RunNonQuery(connection, "COMMIT");
        }
        catch
        {
            try { RunNonQuery(connection, "ROLLBACK"); } catch { }
            throw;
        }
    }

    private static void RunNonQuery(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public async Task<ExperimentRecord> AddAsync(ExperimentSpec spec, CancellationToken cancellationToken = default)
    {
        var record = new ExperimentRecord(Guid.NewGuid().ToString("n"), spec, DateTimeOffset.UtcNow,
            ExperimentOutcomeState.Open, null);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO experiments VALUES ($id,$hypothesis,$epic,$created,$intervention,$baseline,$metrics,
                $guardrail,$stop,$rule,'open',NULL);
            """;
        command.Parameters.AddWithValue("$id", record.Id);
        command.Parameters.AddWithValue("$hypothesis", spec.Hypothesis);
        command.Parameters.AddWithValue("$epic", (object?)spec.EpicId ?? DBNull.Value);
        command.Parameters.AddWithValue("$created", record.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$intervention", JsonSerializer.Serialize(spec.Intervention, JsonOptions));
        command.Parameters.AddWithValue("$baseline", JsonSerializer.Serialize(spec.Baseline, JsonOptions));
        command.Parameters.AddWithValue("$metrics", JsonSerializer.Serialize(spec.Metrics, JsonOptions));
        command.Parameters.AddWithValue("$guardrail", JsonSerializer.Serialize(spec.Guardrail, JsonOptions));
        command.Parameters.AddWithValue("$stop", JsonSerializer.Serialize(spec.StopRule, JsonOptions));
        command.Parameters.AddWithValue("$rule", JsonSerializer.Serialize(spec.DecisionRule, JsonOptions));
        await command.ExecuteNonQueryAsync(cancellationToken);
        return record;
    }

    public async Task<ExperimentRecord?> ResolveAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference)) throw new ArgumentException("experiment: reference is required.");
        using var connection = Open();
        using var command = connection.CreateCommand();
        // substr is a literal prefix comparison: '%' and '_' never become wildcards.
        command.CommandText = "SELECT * FROM experiments WHERE id=$ref OR substr(id,1,length($ref))=$ref LIMIT 2";
        command.Parameters.AddWithValue("$ref", reference.ToLowerInvariant());
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var record = Read(reader);
        if (await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException($"Experiment reference '{reference}' is ambiguous.");
        return record;
    }

    public async Task<IReadOnlyList<ExperimentRecord>> ListAllAsync(CancellationToken cancellationToken = default)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM experiments ORDER BY created_at, id";
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var records = new List<ExperimentRecord>();
        while (await reader.ReadAsync(cancellationToken)) records.Add(Read(reader));
        return records;
    }

    public async Task<IReadOnlyList<ExperimentRecord>> ListOpenAsync(CancellationToken cancellationToken = default)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM experiments WHERE outcome='open' ORDER BY created_at, id";
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var records = new List<ExperimentRecord>();
        while (await reader.ReadAsync(cancellationToken)) records.Add(Read(reader));
        return records;
    }

    /// <summary>Capture the only mutable spec member once, with a conditional update on the stored intervention.</summary>
    public async Task<bool> RecordFlagPriorAsync(string id, bool prior, CancellationToken cancellationToken = default)
    {
        using var connection = Open();
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT intervention_json FROM experiments WHERE id=$id AND outcome='open'";
        read.Parameters.AddWithValue("$id", id);
        if (await read.ExecuteScalarAsync(cancellationToken) is not string oldJson) return false;
        var intervention = JsonSerializer.Deserialize<ExperimentIntervention>(oldJson, JsonOptions);
        if (intervention is not { Kind: ExperimentInterventionKind.ConfigFlag, FlagTarget.PriorValue: null } ||
            intervention.FlagTarget is null) return false;
        using var write = connection.CreateCommand();
        write.CommandText = "UPDATE experiments SET intervention_json=$new WHERE id=$id AND outcome='open' AND intervention_json=$old";
        write.Parameters.AddWithValue("$id", id);
        write.Parameters.AddWithValue("$old", oldJson);
        write.Parameters.AddWithValue("$new", JsonSerializer.Serialize(intervention with
            { FlagTarget = intervention.FlagTarget with { PriorValue = prior } }, JsonOptions));
        return await write.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>Commit a bound toggle destination before the host write, and reuse it on intent replay.</summary>
    public bool GetOrRecordFlagToggleDestination(string intentId, string idempotencyKey, string experimentId,
        ExperimentFlagTarget target, bool proposed)
    {
        using var connection = Open();
        RunNonQuery(connection, "PRAGMA synchronous=FULL");
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // This optional replay journal is initialized on first toggle. It does not change the
        // versioned experiment-record schema or require read-only experiment consumers to upgrade.
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS experiment_flag_toggle_destinations (
                intent_id TEXT PRIMARY KEY, idempotency_key TEXT NOT NULL,
                experiment_id TEXT NOT NULL, target_json TEXT NOT NULL,
                destination INTEGER NOT NULL CHECK(destination IN (0,1)));
            INSERT OR IGNORE INTO experiment_flag_toggle_destinations
                (intent_id, idempotency_key, experiment_id, target_json, destination)
            VALUES ($intent, $key, $experiment, $target, $destination);
            """;
        var targetJson = JsonSerializer.Serialize(target, JsonOptions);
        command.Parameters.AddWithValue("$intent", intentId);
        command.Parameters.AddWithValue("$key", idempotencyKey);
        command.Parameters.AddWithValue("$experiment", experimentId);
        command.Parameters.AddWithValue("$target", targetJson);
        command.Parameters.AddWithValue("$destination", proposed ? 1 : 0);
        command.ExecuteNonQuery();
        command.CommandText = """
            SELECT idempotency_key, experiment_id, target_json, destination
            FROM experiment_flag_toggle_destinations WHERE intent_id=$intent
            """;
        bool destination;
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read() || reader.GetString(0) != idempotencyKey ||
                reader.GetString(1) != experimentId || reader.GetString(2) != targetJson)
                throw new InvalidOperationException("toggle-destination-binding-mismatch");
            destination = reader.GetInt32(3) == 1;
        }
        transaction.Commit();
        return destination;
    }

    public async Task<IReadOnlyList<ExperimentMemberEvent>> AddMemberPairAsync(string experimentId,
        string baselineGoalId, string baselineSha256, string comparisonGoalId, string comparisonSha256,
        string reason, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baselineGoalId) || string.IsNullOrWhiteSpace(comparisonGoalId) ||
            string.Equals(baselineGoalId, comparisonGoalId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("rule goal-resolution: two distinct full goal ids are required.");
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("rule reason: text is required.");
        using var connection = Open();
        RunNonQuery(connection, "BEGIN IMMEDIATE");
        try
        {
            var open = new List<ExperimentRecord>();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT * FROM experiments WHERE outcome='open'";
                using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) open.Add(Read(reader));
            }
            if (!open.Any(record => record.Id == experimentId))
                throw new InvalidOperationException("rule experiment-open: experiment must exist and be open.");
            foreach (var record in open)
            {
                var baseline = record.Spec.Baseline;
                var references = (baseline.BaselineGoalIds ?? []).Concat(baseline.ComparisonGoalIds ?? []);
                var events = await ReadMemberEventsAsync(connection, record.Id, cancellationToken);
                foreach (var goalId in new[] { baselineGoalId, comparisonGoalId })
                    if (references.Any(reference => !string.IsNullOrWhiteSpace(reference) &&
                            goalId.StartsWith(reference.Trim(), StringComparison.OrdinalIgnoreCase)) ||
                        events.Any(member => string.Equals(member.GoalId, goalId, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException($"rule single-membership: goal '{goalId}' already belongs to open experiment '{record.Id}'.");
            }
            // Optional append-only journal: the versioned experiment schema remains unchanged.
            RunNonQuery(connection, """
                CREATE TABLE IF NOT EXISTS experiment_member_events (
                    event_id TEXT PRIMARY KEY, experiment_id TEXT NOT NULL, pair_id TEXT NOT NULL,
                    arm TEXT NOT NULL CHECK(arm IN ('baseline','comparison')), goal_id TEXT NOT NULL,
                    brief_sha256 TEXT NOT NULL, reason TEXT NOT NULL, added_at TEXT NOT NULL);
                """);
            var pairId = Guid.NewGuid().ToString("n");
            ExperimentMemberEvent[] added =
            [
                new(Guid.NewGuid().ToString("n"), pairId, "baseline", baselineGoalId, baselineSha256, reason.Trim(), at),
                new(Guid.NewGuid().ToString("n"), pairId, "comparison", comparisonGoalId, comparisonSha256, reason.Trim(), at)
            ];
            foreach (var member in added)
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO experiment_member_events VALUES ($event,$experiment,$pair,$arm,$goal,$sha,$reason,$at)";
                insert.Parameters.AddWithValue("$event", member.EventId);
                insert.Parameters.AddWithValue("$experiment", experimentId);
                insert.Parameters.AddWithValue("$pair", member.PairId);
                insert.Parameters.AddWithValue("$arm", member.Arm);
                insert.Parameters.AddWithValue("$goal", member.GoalId);
                insert.Parameters.AddWithValue("$sha", member.BriefSha256);
                insert.Parameters.AddWithValue("$reason", member.Reason);
                insert.Parameters.AddWithValue("$at", member.AddedAt.ToString("O"));
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            RunNonQuery(connection, "COMMIT");
            return added;
        }
        catch
        {
            try { RunNonQuery(connection, "ROLLBACK"); } catch { }
            throw;
        }
    }

    public async Task<IReadOnlyList<ExperimentMemberEvent>> ListMemberEventsAsync(string experimentId,
        CancellationToken cancellationToken = default)
    {
        using var connection = Open();
        return await ReadMemberEventsAsync(connection, experimentId, cancellationToken);
    }

    private static async Task<IReadOnlyList<ExperimentMemberEvent>> ReadMemberEventsAsync(SqliteConnection connection,
        string experimentId, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='experiment_member_events'";
        if (await command.ExecuteScalarAsync(cancellationToken) is null) return [];
        command.CommandText = """
            SELECT event_id,pair_id,arm,goal_id,brief_sha256,reason,added_at
            FROM experiment_member_events WHERE experiment_id=$id ORDER BY added_at,rowid
            """;
        command.Parameters.AddWithValue("$id", experimentId);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var events = new List<ExperimentMemberEvent>();
        while (await reader.ReadAsync(cancellationToken))
            events.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), DateTimeOffset.Parse(reader.GetString(6), System.Globalization.CultureInfo.InvariantCulture)));
        return events;
    }

    public async Task<bool> ExtendStopRuleAsync(string id, int newCount, string reason, DateTimeOffset at,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("reason: text is required.");
        using var connection = Open();
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT stop_rule_json FROM experiments WHERE id=$id AND outcome='open'";
        read.Parameters.AddWithValue("$id", id);
        if (await read.ExecuteScalarAsync(cancellationToken) is not string oldJson)
            throw new InvalidOperationException($"Experiment '{id}' is already decided or does not exist.");
        var rule = JsonSerializer.Deserialize<ExperimentStopRule>(oldJson, JsonOptions)
            ?? throw new InvalidDataException($"Experiment '{id}' has missing stored stop rule.");
        var effective = ExperimentStopTarget.Effective(rule);
        if (newCount <= effective)
            throw new ArgumentException($"count: must be greater than the current stop target {effective}.");
        var extension = new ExperimentStopExtension(effective, newCount, reason.Trim(), at);
        using var write = connection.CreateCommand();
        write.CommandText = "UPDATE experiments SET stop_rule_json=$new WHERE id=$id AND outcome='open' AND stop_rule_json=$old";
        write.Parameters.AddWithValue("$id", id);
        write.Parameters.AddWithValue("$old", oldJson);
        write.Parameters.AddWithValue("$new", JsonSerializer.Serialize(rule with
            { Extensions = [..(rule.Extensions ?? []), extension] }, JsonOptions));
        return await write.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task DecideAsync(string id, ExperimentOutcomeState outcome, string evidence, string action,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(outcome) || outcome == ExperimentOutcomeState.Open)
            throw new ArgumentException("outcome: expected confirmed, refuted or inconclusive.");
        if (string.IsNullOrWhiteSpace(evidence)) throw new ArgumentException("evidence: reference is required.");
        if (string.IsNullOrWhiteSpace(action)) throw new ArgumentException("action: text is required.");
        var decision = new ExperimentDecision(outcome, evidence, action, DateTimeOffset.UtcNow);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE experiments SET outcome=$outcome, decision_json=$decision WHERE id=$id AND outcome='open'";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$outcome", JsonNamingPolicy.KebabCaseLower.ConvertName(outcome.ToString()));
        command.Parameters.AddWithValue("$decision", JsonSerializer.Serialize(decision, JsonOptions));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException($"Experiment '{id}' is already decided or does not exist.");
    }

    public async Task<int> CountAsync(CancellationToken cancellationToken = default)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM experiments";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static ExperimentRecord Read(SqliteDataReader reader)
    {
        T Json<T>(int index) => JsonSerializer.Deserialize<T>(reader.GetString(index), JsonOptions)
            ?? throw new InvalidDataException($"Experiment '{reader.GetString(0)}' has missing stored data at column {index}.");
        var spec = new ExperimentSpec(reader.GetString(1), Json<ExperimentIntervention>(4), Json<ExperimentBaseline>(5),
            Json<string[]>(6), Json<ExperimentGuardrail>(7), Json<ExperimentStopRule>(8), Json<ExperimentDecisionRule>(9),
            reader.IsDBNull(2) ? null : reader.GetString(2));
        var outcome = JsonSerializer.Deserialize<ExperimentOutcomeState>($"\"{reader.GetString(10)}\"", JsonOptions);
        return new(reader.GetString(0), spec, DateTimeOffset.Parse(reader.GetString(3), System.Globalization.CultureInfo.InvariantCulture),
            outcome, reader.IsDBNull(11) ? null : Json<ExperimentDecision>(11));
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false));
        return options;
    }
}
