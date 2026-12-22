using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum TaskIntentAdmissionBound
{
    TicksExamined,
    TaskChanged,
    WallCeiling
}

internal static class TaskIntentAdmissionLimits
{
    // Keep the wall-clock backstop large relative to observed conductor ticks of 287-619 seconds.
    internal static readonly TimeSpan WallCeiling = TimeSpan.FromMinutes(60);
    internal const int DefaultTicksExaminedLimit = 3;

    internal static string Token(this TaskIntentAdmissionBound bound) => bound switch
    {
        TaskIntentAdmissionBound.TicksExamined => "ticks-examined",
        TaskIntentAdmissionBound.TaskChanged => "task-changed",
        TaskIntentAdmissionBound.WallCeiling => "wall-ceiling",
        _ => throw new ArgumentOutOfRangeException(nameof(bound), bound, null)
    };

    internal static string? AttemptKey(DateTimeOffset? dispatchedAt) =>
        dispatchedAt?.ToUniversalTime().ToString("O");
}

// Version means a task's dispatch-admission revision, not the goal snapshot version.
public sealed record TaskIntentAdmissionReference(string StorePath, string GoalId, string TaskId, long Version,
    DateTimeOffset? DispatchedAt = null, string? GraphIdentity = null, string? StatePath = null);

public sealed record TaskIntentSuppressionReceipt(
    string DecisionKey, string GoalId, string TaskId, string IntentId, string Verb,
    long PreparedVersion, long TaskVersion, string IntentStatus, string Reason);

internal sealed record TaskIntentSuppressionWithdrawal(
    string GoalId, string TaskId, string IntentId, string? IntentOutcome, string SuppressedDecisionKey,
    string ResumedDecisionKey, DateTimeOffset? ResumedDispatchedAt, int ProcessId);

public sealed class TaskIntentDispatchSuppressedException(TaskIntentSuppressionReceipt receipt)
    : InvalidOperationException($"Task dispatch suppressed by operator intent '{receipt.IntentId}'.")
{
    public TaskIntentSuppressionReceipt Receipt { get; } = receipt;
}

public static class TaskIntentAdmission
{
    public const int SuppressedExitCode = 87;

    // Keep ownership on one thread even when the store callback performs asynchronous I/O.
    // Goal-only intake/application use the goal key; task intake retains its task key.
    // Native admission takes goal then task, never the inverse. No inherited handle.
    internal static T Serialize<T>(string storePath, string goalId, string? taskId, Func<T> action)
    {
        var path = Path.GetFullPath(storePath);
        if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
        var target = string.IsNullOrWhiteSpace(taskId) ? $"{path}\n{goalId}" : $"{path}\n{goalId}\n{taskId}";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target)));
        using var mutex = new Mutex(false, (OperatingSystem.IsWindows() ? "Global\\" : "") + "mcg-task-intent-" + key);
        var owned = false;
        try
        {
            try { owned = mutex.WaitOne(TimeSpan.FromSeconds(30)); }
            catch (AbandonedMutexException)
            {
                owned = true;
                // Existing dispatch recovery must reconcile the durable host/process identity first.
                throw new InvalidOperationException("Abandoned task admission requires owned-process recovery before launch.");
            }
            if (!owned) throw new TimeoutException("Task admission serialization did not become available.");
            return action();
        }
        finally { if (owned) mutex.ReleaseMutex(); }
    }

    public static T SerializeGoal<T>(string storePath, string goalId, Func<T> action) =>
        Serialize(storePath, goalId, null, action);

    public static Process Launch(TaskIntentAdmissionReference reference, string decisionKey, Func<Process> start)
        => Launch(reference, decisionKey, start, readIdentity: null);

    // A dispatch-scoped action is not another worker launch. The same task mutex linearizes it
    // against intent intake, and the canonical prepared revision must still authorize the action.
    internal static void ExecuteAuthorized(TaskIntentAdmissionReference reference, string decisionKey, Action action,
        Action<TaskIntentAdmissionEvent>? observe = null)
        => new RunningDispatchIntentWait(TimeProvider.System, Thread.Sleep, observe)
            .Execute(reference, decisionKey, action);

    internal static Process Launch(TaskIntentAdmissionReference reference, string decisionKey, Func<Process> start,
        Func<Process, SpawnProcessIdentityReadResult>? readIdentity)
        => Serialize(reference.StorePath, reference.GoalId, null, () =>
           Serialize(reference.StorePath, reference.GoalId, reference.TaskId, () =>
        {
            var store = SqliteOperatorIntentStore.OpenAdmissionAuthority(reference.StorePath);
            store.RequireAdmissionSchema();
            if (store.GetSuppression(decisionKey) is { } previousDenial)
            {
                if (previousDenial.GoalId != reference.GoalId || previousDenial.TaskId != reference.TaskId ||
                    previousDenial.PreparedVersion != reference.Version)
                    throw new InvalidOperationException("Task admission decision identity was reused for another preparation.");
                throw new TaskIntentDispatchSuppressedException(previousDenial);
            }
            if (store.HasLaunch(decisionKey))
                throw new InvalidOperationException("Task admission launch identity was already consumed.");
            var denial = store.RecordSuppression(reference, decisionKey, validateCommittedGraph: true);
            if (denial is not null) throw new TaskIntentDispatchSuppressedException(denial);
            var process = start();
            try
            {
                var read = (readIdentity ?? ReadLaunchIdentity)(process);
                if (read.Identity is not { } identity || identity.ProcessId != process.Id ||
                    identity.StartedAt == default || string.IsNullOrWhiteSpace(identity.ImagePath))
                    throw new InvalidOperationException("Launched worker image identity is unavailable.",
                        new InvalidOperationException(read.Evidence));
                store.RecordLaunch(reference, decisionKey, identity);
            }
            catch (Exception failure)
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    if (!process.WaitForExit(5000))
                        throw new TimeoutException("Unacknowledged worker did not exit after launch cleanup.");
                }
                catch (Exception cleanupFailure)
                {
                    throw new AggregateException("Task admission launch failed and worker cleanup failed.", failure, cleanupFailure);
                }
                // The start callback retains the handle for the caller's output/exit-artifact teardown.
                throw;
            }

            // The launch and its event correlation are durable before delivery is attempted.
            store.ReplaySuppressionWithdrawals(reference.GoalId);
            return process;
        }));

    private static SpawnProcessIdentityReadResult ReadLaunchIdentity(Process process)
    {
        if (OperatingSystem.IsWindows())
        {
            // Module enumeration depends on user-mode loader initialization. Read the actual
            // image and creation time from the same owned kernel handle, including liveness checks.
            var read = WindowsNativeProcessInspection.ReadLifecycleIdentity(process.Id, process.SafeHandle);
            var identity = read.Status == ProcessInspectionStatus.Available &&
                read.StartedAt is { } startedAt && !string.IsNullOrWhiteSpace(read.ExecutablePath)
                ? new SpawnProcessIdentity(process.Id, startedAt, read.ExecutablePath)
                : null;
            return new(identity, 1, $"status={read.Status}; source={read.Operation}; native_error_code={read.NativeError}");
        }

        return SpawnProcessIdentityReader.TryRead(process, out var portableIdentity)
            ? new(portableIdentity, 1, "status=read; source=process-identity")
            : new(null, 1, "status=unavailable; source=process-identity");
    }
}

public sealed partial class SqliteOperatorIntentStore
{
    private static bool HasTaskTarget(OperatorIntentRecord intent) =>
        !string.IsNullOrWhiteSpace(intent.TaskId) && intent.GoalId != Mcg.AgentOrchestrator.Core.OperatorIntentScopes.Workspace;

    [StoreSchemaSource("operator-intents", "src/Mcg.AgentOrchestrator.Execution/Persistence/TaskIntentAdmission.cs")]
    private static void SetupTaskAdmission(SqliteConnection conn)
    {
        RunNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS task_intent_admission (
                goal_id TEXT NOT NULL, task_id TEXT NOT NULL, revision INTEGER NOT NULL,
                latest_intent_id TEXT NOT NULL, PRIMARY KEY(goal_id, task_id));
            CREATE TABLE IF NOT EXISTS task_intent_suppressions (
                decision_key TEXT PRIMARY KEY, goal_id TEXT NOT NULL, task_id TEXT NOT NULL,
                intent_id TEXT NOT NULL, verb TEXT NOT NULL, prepared_version INTEGER NOT NULL,
                task_version INTEGER NOT NULL, intent_status TEXT NOT NULL, reason TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS task_intent_launches (
                decision_key TEXT PRIMARY KEY, goal_id TEXT NOT NULL, task_id TEXT NOT NULL,
                task_version INTEGER NOT NULL, process_id INTEGER NOT NULL,
                process_started_at TEXT NOT NULL, process_path TEXT NOT NULL, dispatched_at TEXT);
            CREATE TABLE IF NOT EXISTS task_intent_suppression_withdrawals (
                intent_id TEXT PRIMARY KEY, intent_outcome TEXT, suppressed_decision_key TEXT NOT NULL,
                resumed_decision_key TEXT NOT NULL, delivered INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS idx_task_intent_withdrawals_pending
                ON task_intent_suppression_withdrawals(resumed_decision_key) WHERE delivered = 0;
            CREATE TABLE IF NOT EXISTS task_intent_preparations (
                goal_id TEXT NOT NULL, task_id TEXT NOT NULL, dispatched_at TEXT NOT NULL,
                task_version INTEGER NOT NULL, PRIMARY KEY(goal_id, task_id, dispatched_at));
            INSERT OR IGNORE INTO task_intent_admission
                SELECT a.goal_id, a.task_id, COUNT(*),
                    (SELECT b.id FROM operator_intents b WHERE b.goal_id = a.goal_id AND b.task_id = a.task_id
                     ORDER BY b.created_at DESC, b.id DESC LIMIT 1)
                FROM operator_intents a
                WHERE a.task_id IS NOT NULL AND a.task_id <> '' AND a.goal_id <> '@workspace'
                GROUP BY a.goal_id, a.task_id;
            """);
    }

    private static void AdvanceAdmissionRevision(SqliteConnection conn, SqliteTransaction tx, OperatorIntentRecord intent)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO task_intent_admission VALUES ($goal, $task, 1, $intent)
            ON CONFLICT(goal_id, task_id) DO UPDATE SET revision = revision + 1, latest_intent_id = $intent;
            """;
        BindTarget(cmd, intent.GoalId, intent.TaskId!);
        cmd.Parameters.AddWithValue("$intent", intent.Id);
        cmd.ExecuteNonQuery();
    }

    internal void RequireAdmissionSchema()
    {
        using var conn = OpenConnection();
        var state = StoreSchemaVersions.Verify(conn, StoreSchemaRegistry.OperatorIntents);
        if (state != StoreSchemaState.Current) throw SchemaSetupRequired(_dbPath, state);
    }

    internal static SqliteOperatorIntentStore OpenAdmissionAuthority(string storePath)
    {
        var store = new SqliteOperatorIntentStore(storePath, Path.GetDirectoryName(storePath)!,
            readOnly: false, utcNow: null, initialize: false);
        store.RequireAdmissionSchema();
        return store;
    }

    public void BindPreparedAdmission(TaskIntentAdmissionReference reference, DateTimeOffset dispatchedAt)
    {
        EnsureWritable();
        ValidateAdmissionReference(reference);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO task_intent_preparations (goal_id,task_id,dispatched_at,task_version,graph_identity,state_path) VALUES ($goal,$task,$at,$version,$graph,$state)";
        BindTarget(cmd, reference.GoalId, reference.TaskId);
        cmd.Parameters.AddWithValue("$at", dispatchedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$version", reference.Version);
        cmd.Parameters.AddWithValue("$graph", (object?)reference.GraphIdentity ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$state", (object?)reference.StatePath ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public TaskIntentAdmissionReference GetPreparedAdmission(string goalId, string taskId, DateTimeOffset dispatchedAt)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT task_version,graph_identity,state_path FROM task_intent_preparations WHERE goal_id = $goal AND task_id = $task AND dispatched_at = $at";
        BindTarget(cmd, goalId, taskId);
        cmd.Parameters.AddWithValue("$at", dispatchedAt.ToString("O"));
        // Legacy unversioned preparations are conservatively fenced by any task intent.
        using var reader = cmd.ExecuteReader();
        return reader.Read()
            ? new(_dbPath, goalId, taskId, reader.GetInt64(0), dispatchedAt,
                reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2))
            : new(_dbPath, goalId, taskId, 0, dispatchedAt);
    }

    public TaskIntentAdmissionReference CaptureAdmission(string goalId, string taskId,
        string? graphIdentity = null, string? statePath = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT revision FROM task_intent_admission WHERE goal_id = $goal AND task_id = $task";
        BindTarget(cmd, goalId, taskId);
        return new(_dbPath, goalId, taskId, Convert.ToInt64(cmd.ExecuteScalar() ?? 0L),
            GraphIdentity: graphIdentity, StatePath: statePath);
    }

    public IReadOnlySet<string> ListHeldTaskIds(string goalId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT task_id FROM operator_intents WHERE goal_id = $goal AND task_id IS NOT NULL AND status IN ('Pending', 'Claimed')";
        cmd.Parameters.AddWithValue("$goal", goalId);
        using var reader = cmd.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    // A reference rebuilt from a persisted worker-build invocation carries no graph identity or state
    // path; those fields bind the preparation only when the caller supplies them.
    private static bool MatchesPreparation(TaskIntentAdmissionReference prepared, TaskIntentAdmissionReference reference) =>
        prepared with
        {
            GraphIdentity = reference.GraphIdentity is null ? null : prepared.GraphIdentity,
            StatePath = reference.StatePath is null ? null : prepared.StatePath
        } == reference;

    // Called under the task mutex. Terminal intent rows remain the source for obsolete-version receipts.
    public TaskIntentSuppressionReceipt? RecordSuppression(TaskIntentAdmissionReference reference, string decisionKey,
        bool validateCommittedGraph = false, bool includeGraphRepair = true)
        => EvaluateAdmission(reference, decisionKey, validateCommittedGraph, includeGraphRepair, running: false).Suppression;

    internal TaskIntentAdmissionEvaluation EvaluateRunningAdmission(TaskIntentAdmissionReference reference, string decisionKey)
        => EvaluateAdmission(reference, decisionKey, validateCommittedGraph: false, includeGraphRepair: false, running: true);

    private TaskIntentAdmissionEvaluation EvaluateAdmission(TaskIntentAdmissionReference reference, string decisionKey,
        bool validateCommittedGraph, bool includeGraphRepair, bool running)
    {
        EnsureWritable();
        ValidateAdmissionReference(reference);
        if (reference.DispatchedAt is { } at && !MatchesPreparation(GetPreparedAdmission(reference.GoalId, reference.TaskId, at), reference))
            throw new InvalidOperationException("Task admission version does not match its durable preparation.");
        using var conn = OpenAdmissionWriteConnection();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            WITH task_intents AS (
                SELECT id, verb, status, outcome, created_at,
                    ROW_NUMBER() OVER (ORDER BY rowid DESC) AS reverse_revision,
                    COUNT(*) OVER () AS intent_count
                FROM operator_intents WHERE goal_id = $goal AND task_id = $task)
            SELECT a.revision, i.id, i.verb, i.status, i.outcome
            FROM task_intent_admission a CROSS JOIN task_intents i
            WHERE a.goal_id = $goal AND a.task_id = $task
              AND (i.status IN ('Pending', 'Claimed') OR
                  (a.revision <> $version AND i.status IN ('Applied', 'Rejected') AND
                   (a.revision <> i.intent_count OR a.revision < $version OR i.reverse_revision <= a.revision - $version)))
            ORDER BY i.created_at, i.id;
            """;
        BindTarget(cmd, reference.GoalId, reference.TaskId);
        cmd.Parameters.AddWithValue("$version", reference.Version);
        // Enqueue advances the revision before the outcome is known. Inspect the whole
        // post-preparation window so a later rejection cannot hide an earlier Applied intent.
        // If legacy bookkeeping differs from the inbox count, retain every Applied barrier.
        TaskIntentSuppressionReceipt? pending = null, applied = null;
        var rejected = new List<TaskIntentAdmissionEvent>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var status = reader.GetString(3);
                if (status == "Rejected" || status == "Applied" && reader.GetString(2) == OperatorIntentVerbs.Adjudicate &&
                    OperatorRoutingNote.IsQueuedOutcome(reader.IsDBNull(4) ? null : reader.GetString(4)))
                {
                    rejected.Add(new("continued", reference.GoalId, reference.TaskId, reference.Version,
                        reference.DispatchedAt, reader.GetString(1), status,
                        reader.IsDBNull(4) ? null : reader.GetString(4), 0));
                    continue;
                }
                var candidate = new TaskIntentSuppressionReceipt(decisionKey, reference.GoalId, reference.TaskId,
                    reader.GetString(1), reader.GetString(2), reference.Version, reader.GetInt64(0), status,
                    status is "Pending" or "Claimed" ? "pending-task-intent" : "task-admission-version-changed");
                if (status is "Pending" or "Claimed") pending ??= candidate;
                else applied ??= candidate;
            }
        }
        // Running checks wait on unresolved intents, but an independent Applied change
        // remains dispositive even while a later intent is unresolved.
        var receipt = running ? applied : pending ?? applied;
        if (includeGraphRepair)
            receipt ??= ReadGraphSuppression(conn, tx, reference, decisionKey, validateCommittedGraph);
        if (receipt is not null)
        {
            using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT OR IGNORE INTO task_intent_suppressions VALUES ($key,$goal,$task,$intent,$verb,$prepared,$version,$status,$reason)";
            BindTarget(insert, receipt.GoalId, receipt.TaskId);
            insert.Parameters.AddWithValue("$key", decisionKey);
            insert.Parameters.AddWithValue("$intent", receipt.IntentId);
            insert.Parameters.AddWithValue("$verb", receipt.Verb);
            insert.Parameters.AddWithValue("$prepared", receipt.PreparedVersion);
            insert.Parameters.AddWithValue("$version", receipt.TaskVersion);
            insert.Parameters.AddWithValue("$status", receipt.IntentStatus);
            insert.Parameters.AddWithValue("$reason", receipt.Reason);
            insert.ExecuteNonQuery();
        }
        tx.Commit();
        return new(receipt, pending, rejected);
    }

    public TaskIntentSuppressionReceipt? GetSuppression(string decisionKey)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT decision_key,goal_id,task_id,intent_id,verb,prepared_version,task_version,intent_status,reason FROM task_intent_suppressions WHERE decision_key = $key";
        cmd.Parameters.AddWithValue("$key", decisionKey);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),
            reader.GetString(4),reader.GetInt64(5),reader.GetInt64(6),reader.GetString(7),reader.GetString(8)) : null;
    }

    private static void RecordSuppressionWithdrawals(SqliteCommand cmd)
    {
        // Selection holds have no prepared dispatch to discard. Prefer a concrete host
        // decision when both preparation and host receipts exist for the same intent.
        cmd.CommandText = """
            WITH rejected_suppressions AS (
                SELECT s.intent_id, i.outcome, s.decision_key,
                    ROW_NUMBER() OVER (PARTITION BY s.intent_id
                        ORDER BY s.decision_key LIKE 'prepared:%', s.rowid DESC) AS receipt_rank
                FROM task_intent_suppressions s JOIN operator_intents i ON i.id = s.intent_id
                WHERE s.goal_id = $goal AND s.task_id = $task
                  AND i.goal_id = $goal AND i.task_id = $task
                  AND s.reason = 'pending-task-intent' AND i.status = 'Rejected'
                  AND s.decision_key NOT LIKE 'selection:%'
                  AND NOT EXISTS (SELECT 1 FROM task_intent_suppression_withdrawals w WHERE w.intent_id = s.intent_id))
            INSERT INTO task_intent_suppression_withdrawals
                (intent_id, intent_outcome, suppressed_decision_key, resumed_decision_key)
            SELECT intent_id, outcome, decision_key, $key FROM rejected_suppressions WHERE receipt_rank = 1;
            """;
        cmd.ExecuteNonQuery();
    }

    internal void RecordLaunch(TaskIntentAdmissionReference reference, string decisionKey, SpawnProcessIdentity identity)
    {
        using var conn = OpenAdmissionWriteConnection();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO task_intent_launches (decision_key,goal_id,task_id,task_version,process_id,process_started_at,process_path,dispatched_at) VALUES ($key,$goal,$task,$version,$pid,$started,$path,$at)";
        BindTarget(cmd, reference.GoalId, reference.TaskId);
        cmd.Parameters.AddWithValue("$key", decisionKey);
        cmd.Parameters.AddWithValue("$version", reference.Version);
        cmd.Parameters.AddWithValue("$pid", identity.ProcessId);
        cmd.Parameters.AddWithValue("$started", identity.StartedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$path", identity.ImagePath);
        cmd.Parameters.AddWithValue("$at", (object?)reference.DispatchedAt?.ToString("O") ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        RecordSuppressionWithdrawals(cmd);
        tx.Commit();
    }

    public void ReplaySuppressionWithdrawals(string? goalId = null)
    {
        try
        {
            var pending = ReadPendingSuppressionWithdrawals(goalId);
            if (pending.Count == 0) return;

            var events = new SqliteRunEventStore(Path.Combine(Path.GetDirectoryName(_dbPath)!, "run-events.db"));
            var storePath = OperatingSystem.IsWindows() ? _dbPath.ToUpperInvariant() : _dbPath;
            foreach (var evt in pending)
            {
                var identity = JsonSerializer.Serialize(new { StorePath = storePath, evt.GoalId, evt.TaskId, evt.IntentId });
                var eventId = "task-intent-suppression-withdrawn:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
                if (events.ReadByEventIdAsync(eventId).GetAwaiter().GetResult() is null)
                {
                    var line = $"TASK_INTENT_DISPATCH_SUPPRESSION_WITHDRAWN goal={evt.GoalId} task={evt.TaskId} intent={evt.IntentId} suppressed_dispatch={evt.SuppressedDecisionKey} resumed_dispatch={evt.ResumedDecisionKey} dispatched_at={evt.ResumedDispatchedAt:O} process_id={evt.ProcessId}";
                    events.AppendAsync(new("task-intent.dispatch", evt.GoalId, "suppression-withdrawn", "Rejected",
                        line, JsonSerializer.Serialize(evt), EventId: eventId)).GetAwaiter().GetResult();
                }

                // An append followed by a crash is recognized by the same event id on replay.
                using var conn = OpenAdmissionWriteConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE task_intent_suppression_withdrawals SET delivered = 1 WHERE intent_id = $intent";
                cmd.Parameters.AddWithValue("$intent", evt.IntentId);
                cmd.ExecuteNonQuery();
            }
        }
        catch (Exception failure)
        {
            Console.Error.WriteLine($"Task intent suppression withdrawal event delivery failed: {failure.Message}");
        }
    }

    private IReadOnlyList<TaskIntentSuppressionWithdrawal> ReadPendingSuppressionWithdrawals(string? goalId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT l.goal_id, l.task_id, w.intent_id, w.intent_outcome, w.suppressed_decision_key,
                w.resumed_decision_key, l.dispatched_at, l.process_id
            FROM task_intent_suppression_withdrawals w
            JOIN task_intent_launches l ON l.decision_key = w.resumed_decision_key
            WHERE w.delivered = 0 AND ($goal IS NULL OR l.goal_id = $goal);
            """;
        cmd.Parameters.AddWithValue("$goal", (object?)goalId ?? DBNull.Value);
        using var reader = cmd.ExecuteReader();
        var pending = new List<TaskIntentSuppressionWithdrawal>();
        while (reader.Read())
            pending.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetDateTimeOffset(6), reader.GetInt32(7)));
        return pending;
    }

    internal bool HasLaunch(string decisionKey)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM task_intent_launches WHERE decision_key = $key";
        cmd.Parameters.AddWithValue("$key", decisionKey);
        return cmd.ExecuteScalar() is not null;
    }

    private SqliteConnection OpenAdmissionWriteConnection()
    {
        EnsureWritable();
        // Dispatch hosts open existing schema only; they never migrate/create an absent authority.
        RequireAdmissionSchema();
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = _dbPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        conn.Open();
        RunNonQuery(conn, "PRAGMA busy_timeout=30000");
        return conn;
    }

    private static void BindTarget(SqliteCommand cmd, string goalId, string taskId)
    {
        cmd.Parameters.AddWithValue("$goal", goalId);
        cmd.Parameters.AddWithValue("$task", taskId);
    }

    private void ValidateAdmissionReference(TaskIntentAdmissionReference reference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference.GoalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference.TaskId);
        if (reference.Version < 0) throw new ArgumentOutOfRangeException(nameof(reference));
        if (!string.Equals(Path.GetFullPath(reference.StorePath), _dbPath, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("Task admission reference belongs to another store.");
    }
}
