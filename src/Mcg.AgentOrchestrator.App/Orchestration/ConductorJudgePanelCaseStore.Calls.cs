using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorJudgePanelCaseStore
{
    internal bool ReserveCall(PanelCase claim, string judge, PanelJudgeResult? skip = null,
        string? workerProfileName = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!OwnsClaim(connection, transaction, claim)) { transaction.Commit(); return false; }
        var health = ReadHealth(connection, transaction, judge);
        var episode = health.SuspensionEpisode;
        // ClaimNext permits one in-flight case, and each case can reserve a judge only once.
        if (episode is not null && !health.IsProbeEligible(ReadClaimedAt(connection, transaction, claim.Id)))
            skip = new(judge, PanelJudgeOutcome.Skipped, null, "", "", Reason: "judge-suspended",
                WorkerProfileName: workerProfileName);

        if (skip is null && (long)Scalar(connection, transaction,
                "SELECT COUNT(*) FROM panel_calls WHERE case_id = $id AND launched = 1", ("$id", claim.Id))! >=
            ConductorJudgePanelBudgets.MaxJudgeCallsPerCase) { transaction.Commit(); return false; }
        var inserted = Execute(connection, transaction, """
            INSERT OR IGNORE INTO panel_calls(case_id, judge, launched, outcome, result_json, probe_episode)
            VALUES ($id, $judge, $launched, $outcome, $json, $episode)
            """, ("$id", claim.Id), ("$judge", judge), ("$launched", skip is null ? 1 : 0),
            ("$outcome", skip is null ? null : PanelV0Contract.Token(skip.Outcome)),
            ("$json", skip is null ? null : JsonSerializer.Serialize(skip)),
            ("$episode", skip is null ? episode : null));
        transaction.Commit();
        return inserted == 1 && skip is null;
    }

    internal void RecordResult(PanelCase claim, PanelJudgeResult result)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (OwnsClaim(connection, transaction, claim))
            Execute(connection, transaction, """
                UPDATE panel_calls SET result_json = $json, outcome = $outcome
                WHERE case_id = $id AND judge = $judge AND result_json IS NULL
                """, ("$json", JsonSerializer.Serialize(result)), ("$outcome", PanelV0Contract.Token(result.Outcome)),
                ("$id", claim.Id), ("$judge", result.Judge));
        transaction.Commit();
    }

    // Used for clean shutdown and expired ownership. Preserve partial receipts; never re-launch reserved calls.
    internal void Preserve(PanelCase claim, string reason, DateTimeOffset now)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!OwnsClaim(connection, transaction, claim)) { transaction.Commit(); return; }
        var judges = new List<string>();
        using (var select = Command(connection, transaction,
                   "SELECT judge FROM panel_calls WHERE case_id = $id AND result_json IS NULL", ("$id", claim.Id)))
        using (var reader = select.ExecuteReader())
            while (reader.Read()) judges.Add(reader.GetString(0));
        foreach (var judge in judges)
        {
            var result = new PanelJudgeResult(judge, PanelJudgeOutcome.TimedOut, null, "", "", Reason: reason);
            Execute(connection, transaction, """
                UPDATE panel_calls SET result_json = $json, outcome = 'timed-out'
                WHERE case_id = $id AND judge = $judge AND result_json IS NULL
                """, ("$json", JsonSerializer.Serialize(result)), ("$id", claim.Id), ("$judge", judge));
        }
        // A ready case may never be claimed again during a named watch. Settle its probes before releasing ownership.
        foreach (var (result, launched, probeEpisode) in ReadCompletedCalls(connection, transaction, claim.Id))
            if (launched && probeEpisode is not null)
                ApplyCallHealth(connection, transaction, claim.Id, result, probeEpisode, now);

        Execute(connection, transaction,
            "UPDATE panel_cases SET status = 'ready', claim_token = NULL, claimed_at = NULL WHERE case_id = $id",
            ("$id", claim.Id));
        transaction.Commit();
    }

    internal void ExpireStale(DateTimeOffset now, string? activeId)
    {
        var before = now - ConductorJudgePanelBudgets.ClaimExpiry;
        using var connection = Open();
        var expired = ReadCases(connection, "SELECT case_id FROM panel_cases WHERE status = 'in-flight'")
            .Where(item => item.Id != activeId).ToArray();
        foreach (var claim in expired)
        {
            var at = Scalar(connection, null, "SELECT claimed_at FROM panel_cases WHERE case_id = $id", ("$id", claim.Id));
            if (at is string text && DateTimeOffset.Parse(text) < before) Preserve(claim, "claim-expired", now);
        }
    }

    internal PanelJudgeHealth Health(string judge)
    {
        using var connection = Open();
        return ReadHealth(connection, null, judge);
    }

    internal void Complete(PanelCase claim, PanelCaseTerminal terminal, string? reason, DateTimeOffset? now = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!OwnsClaim(connection, transaction, claim)) { transaction.Commit(); return; }
        var completedAt = now ?? ReadClaimedAt(connection, transaction, claim.Id);
        foreach (var (result, launched, probeEpisode) in ReadCompletedCalls(connection, transaction, claim.Id))
            if (launched)
                ApplyCallHealth(connection, transaction, claim.Id, result, probeEpisode, completedAt);

        Execute(connection, transaction, """
            UPDATE panel_cases SET status = 'terminal', terminal = $terminal, reason = $reason,
                claim_token = NULL, claimed_at = NULL, completed_at = $completedAt WHERE case_id = $id
            """, ("$terminal", PanelV0Contract.Token(terminal)), ("$reason", reason), ("$id", claim.Id),
            ("$completedAt", completedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
        transaction.Commit();
    }

    private static void ApplyCallHealth(SqliteConnection connection, SqliteTransaction transaction, string caseId,
        PanelJudgeResult result, string? probeEpisode, DateTimeOffset now)
    {
        if (result.Outcome == PanelJudgeOutcome.Skipped) return;
        var health = ReadHealth(connection, transaction, result.Judge);
        // A persisted reservation can change health only for the episode it was admitted under.
        if (probeEpisode != health.SuspensionEpisode) return;
        var failures = result.Outcome switch
        {
            PanelJudgeOutcome.Valid => 0,
            _ when probeEpisode is not null => Increment(health.ConsecutiveFailures),
            PanelJudgeOutcome.InvalidOutput or PanelJudgeOutcome.EmptyOutput or PanelJudgeOutcome.InvocationFailed =>
                Increment(health.ConsecutiveFailures),
            _ => health.ConsecutiveFailures
        };
        var suspended = result.Outcome != PanelJudgeOutcome.Valid &&
            (probeEpisode is not null || failures >= ConductorJudgePanelBudgets.SuspendAfterConsecutiveProtocolFailures);
        var suspendedAt = suspended ? now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : null;
        Execute(connection, transaction, """
            INSERT INTO panel_judge_health
                (judge, consecutive_failures, state, suspended_case_id, suspended_at, suspension_count)
            VALUES ($judge, $failures, $state, $id, $at, $count)
            ON CONFLICT(judge) DO UPDATE SET consecutive_failures = excluded.consecutive_failures,
                state = excluded.state, suspended_case_id = excluded.suspended_case_id,
                suspended_at = excluded.suspended_at, suspension_count = excluded.suspension_count
            """, ("$judge", result.Judge), ("$failures", failures), ("$state", suspended ? "suspended" : "active"),
            ("$id", suspended ? caseId : null), ("$at", suspendedAt),
            ("$count", suspended ? Increment(health.SuspensionCount) : health.SuspensionCount));
    }

    private static int Increment(int value) => value == int.MaxValue ? value : value + 1;

    private static DateTimeOffset ReadClaimedAt(SqliteConnection connection, SqliteTransaction transaction, string id) =>
        DateTimeOffset.Parse((string)Scalar(connection, transaction,
            "SELECT claimed_at FROM panel_cases WHERE case_id = $id", ("$id", id))!, CultureInfo.InvariantCulture);

    internal IReadOnlyList<PanelCase> Unreported()
    {
        using var connection = Open();
        return ReadCases(connection, "SELECT case_id FROM panel_cases WHERE status = 'terminal' AND event_written = 0 ORDER BY rowid");
    }
    internal void MarkReported(string id)
    {
        using var connection = Open();
        Execute(connection, null, "UPDATE panel_cases SET event_written = 1 WHERE case_id = $id", ("$id", id));
    }
    internal void SetIdleReason(string reason)
    {
        using var connection = Open();
        Execute(connection, null,
            "INSERT INTO panel_meta VALUES ('idle-reason', $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            ("$value", reason));
    }
    internal string? IdleReason()
    {
        using var connection = Open();
        return Scalar(connection, null, "SELECT value FROM panel_meta WHERE key = 'idle-reason'") as string;
    }
    private static bool OwnsClaim(SqliteConnection connection, SqliteTransaction transaction, PanelCase claim) =>
        claim.ClaimToken is not null && (long)Scalar(connection, transaction,
            "SELECT COUNT(*) FROM panel_cases WHERE case_id = $id AND status = 'in-flight' AND claim_token = $token",
            ("$id", claim.Id), ("$token", claim.ClaimToken))! == 1;

    private static PanelJudgeHealth ReadHealth(SqliteConnection connection, SqliteTransaction? transaction, string judge)
    {
        using var select = Command(connection, transaction,
            """
            SELECT consecutive_failures, state, suspended_case_id, suspended_at, suspension_count
            FROM panel_judge_health WHERE judge = $judge
            """, ("$judge", judge));
        using var reader = select.ExecuteReader();
        return reader.Read() ? new(judge, reader.GetInt32(0),
            reader.GetString(1) == "suspended" ? PanelJudgeHealthState.Suspended : PanelJudgeHealthState.Active,
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
            reader.GetInt32(4)) : new(judge, 0, PanelJudgeHealthState.Active, null);
    }
}
