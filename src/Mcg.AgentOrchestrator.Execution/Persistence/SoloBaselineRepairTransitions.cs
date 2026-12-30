using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal abstract record SoloRepairCheckEvent(string Key)
{
    internal sealed record Claim(string Key) : SoloRepairCheckEvent(Key);
    internal sealed record Deadline(string Key) : SoloRepairCheckEvent(Key);
    internal sealed record AcknowledgeEffect(string Key, string Detail) : SoloRepairCheckEvent(Key);
    internal abstract record Evidence(string Key, SoloRepairCheckReceipt Receipt) : SoloRepairCheckEvent(Key);
    internal sealed record Stage(string Key, SoloRepairCheckReceipt Receipt) : Evidence(Key, Receipt);
    internal sealed record Complete(string Key, SoloRepairCheckReceipt Receipt) : Evidence(Key, Receipt);
}

internal enum SoloRepairCheckState { Requested, Claimed, ExecutionStaged, CheckCompleted, CheckUnresolved }
internal enum SoloRepairCheckTransitionKind { Applied, Replayed, Rejected }
internal enum SoloRepairCheckRejection { None, NoClaim, RequestMismatch, NotDue, AlreadyCompleted, ConflictingEvidence, ExpiredLateExecution }

internal readonly record struct SoloRepairCheckTransitionOutcome(
    SoloRepairCheckTransitionKind Kind, SoloRepairCheckState State,
    SoloRepairCheckRejection Rejection = SoloRepairCheckRejection.None)
{
    internal bool IsTerminal => State is SoloRepairCheckState.CheckCompleted or SoloRepairCheckState.CheckUnresolved;
}

internal sealed record SoloRepairAttributionEscalationCheckpoint(
    string FindingSet, string? PreviousDeliveryKey, string? MessageKey = null);

internal static class SoloBaselineRepairTransitions
{
    internal const int RevisionWaitTickLimit = 10;
    internal const int IntakeTickLimit = 10;
    internal const int AttributionBudgetMinutes = 60;
    private static readonly TimeSpan BindingBudget = TimeSpan.FromDays(7);
    private static readonly TimeSpan CheckBudget = TimeSpan.FromMinutes(60);
    internal static readonly TimeSpan MinimumLaunchBudget = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan AttributionBudget = TimeSpan.FromMinutes(AttributionBudgetMinutes);

    internal static SoloRepairAttributionTransitionOutcome Apply(
        SoloBaselineRepairStore store, SoloRepairAttributionEvent observation, TimeProvider clock,
        bool usePairWait = false, bool deferUnmovedPass = false)
    {
        var pair = observation.Pair;
        if (string.IsNullOrWhiteSpace(pair.Goal) || string.IsNullOrWhiteSpace(pair.FindingKey) ||
            string.IsNullOrWhiteSpace(pair.Candidate) || string.IsNullOrWhiteSpace(pair.Main) || observation.Tick == Guid.Empty)
            throw new ArgumentOutOfRangeException(nameof(observation), "Attribution requires a goal, finding, revision pair and tick.");

        using var db = store.Open();
        using var transaction = db.BeginTransaction(deferred: false);
        var outcome = ApplyAttribution(store, transaction, observation, clock.GetUtcNow().UtcTicks,
            usePairWait, deferUnmovedPass);
        transaction.Commit();
        return outcome;
    }

    internal static SoloRepairAttributionTransitionOutcome ApplyAttribution(SoloBaselineRepairStore store,
        SqliteTransaction transaction, SoloRepairAttributionEvent observation, long now, bool usePairWait,
        bool deferUnmovedPass = false)
    {
        var pair = observation.Pair;
        var tick = observation.Tick.ToString("D");
        var row = ReadAttribution(transaction.Connection!, transaction, pair);
        var currentPair = observation as SoloRepairAttributionEvent.CurrentPairObserved;
        observation = currentPair?.Evidence ?? observation;
        var observationId = SoloBaselineRepairStore.Digest(JsonSerializer.SerializeToUtf8Bytes(observation, observation.GetType()));
        if (row?.State is SoloRepairAttributionState.AttributionAccepted or SoloRepairAttributionState.AttributionEscalated
            or SoloRepairAttributionState.Withdrawn)
        {
            var replay = row.LastTick == tick && row.ObservationId == observationId;
            if (currentPair is not null && row.State != SoloRepairAttributionState.Withdrawn) SupersedeOtherAttributions(transaction, pair);
            return new(replay ? SoloRepairCheckTransitionKind.Replayed : SoloRepairCheckTransitionKind.Rejected,
                row.State, row.Disposition, row.FirstWaitAt,
                replay ? SoloRepairAttributionRejection.None : SoloRepairAttributionRejection.AlreadyTerminal);
        }

        // The admission walk may classify proof later in this pass. Its waiting
        // observations cannot refresh the stored evidence or re-evaluate the deadline.
        if (currentPair is not null && row?.LastTick == tick &&
            observation is SoloRepairAttributionEvent.WaitObserved or SoloRepairAttributionEvent.Unresolved &&
            row.ObservationId == observationId)
            return new(SoloRepairCheckTransitionKind.Replayed, row.State, row.Disposition, row.FirstWaitAt);

        if (observation is SoloRepairAttributionEvent.Withdrawn withdrawal)
        {
            if (row?.State is not (SoloRepairAttributionState.AttributionWaiting or SoloRepairAttributionState.ProofUnresolved))
                return new(SoloRepairCheckTransitionKind.Replayed, row?.State ?? SoloRepairAttributionState.Absent);
            var reason = $"Withdrawn: parent goal {pair.Goal} is {withdrawal.ParentStatus}.";
            WriteAttribution(transaction, pair, tick, now, row.FirstWaitAt, SoloRepairAttributionState.Withdrawn,
                observationId, row.RequestKey, row.Evidence, reason);
            return new(SoloRepairCheckTransitionKind.Applied, SoloRepairAttributionState.Withdrawn, reason, row.FirstWaitAt);
        }

        if (observation is SoloRepairAttributionEvent.Accepted accepted && !Qualifies(accepted) ||
            observation is SoloRepairAttributionEvent.UnmovedPairPassed { Request.MovedPair: true } or
                SoloRepairAttributionEvent.UnmovedPairPassed { Receipt.Outcome: not "passed" } or
                SoloRepairAttributionEvent.UnmovedPairPassed { Receipt.Proof: null })
            return new(SoloRepairCheckTransitionKind.Rejected, row?.State ?? SoloRepairAttributionState.Absent,
                FirstWaitAt: row?.FirstWaitAt, Rejection: SoloRepairAttributionRejection.InvalidOutcome);

        SupersedeOtherAttributions(transaction, pair);
        if (row is null && observation is SoloRepairAttributionEvent.Accepted)
            return new(SoloRepairCheckTransitionKind.Replayed, SoloRepairAttributionState.Absent);

        var (request, detail, proof) = observation switch
        {
            SoloRepairAttributionEvent.WaitObserved waiting => (waiting.Request, waiting.Detail, null),
            SoloRepairAttributionEvent.Unresolved unresolved => (unresolved.Request, unresolved.Detail, unresolved.Proof),
            SoloRepairAttributionEvent.UnmovedPairPassed passed => (passed.Request, passed.Receipt.Detail, passed.Receipt.Proof),
            SoloRepairAttributionEvent.Accepted settled => (settled.Request, settled.Reason.ToString(), settled.Receipt?.Proof),
            _ => throw new ArgumentOutOfRangeException(nameof(observation))
        };
        // An existing pair owns its recorded deadline. Re-checks of accepted attribution start their own lineage.
        var carriedFirstWaitAt = row is null && !usePairWait
            ? ReadAttributionFirstWait(transaction, pair) : null;
        var originalFirstWaitAt = row?.OriginalFirstWaitAt;
        var firstWaitAt = row?.FirstWaitAt ?? carriedFirstWaitAt ?? now;
        if (row is null && carriedFirstWaitAt is { } carried && now - carried >= AttributionBudget.Ticks &&
            observation is SoloRepairAttributionEvent.WaitObserved or SoloRepairAttributionEvent.Unresolved)
        {
            originalFirstWaitAt = carried;
            firstWaitAt = now;
        }
        var state = observation is SoloRepairAttributionEvent.Unresolved
            ? SoloRepairAttributionState.ProofUnresolved : SoloRepairAttributionState.AttributionWaiting;
        var requestKey = request?.Key ?? row?.RequestKey;
        var check = requestKey is null ? null : ReadCheck(transaction, requestKey);
        var reconciled = observation is (SoloRepairAttributionEvent.WaitObserved or SoloRepairAttributionEvent.Unresolved) &&
            request is not null && check is not null ? ReconcileAttributionProof(store, transaction, request, check) : null;
        var focusedResultUnresolved = originalFirstWaitAt is not null &&
            observation is SoloRepairAttributionEvent.Unresolved { Request: not null };

        string? disposition = null;
        if (observation is SoloRepairAttributionEvent.Accepted ||
            reconciled?.Outcome == "passed" && request!.MovedPair)
        {
            state = SoloRepairAttributionState.AttributionAccepted;
            disposition = reconciled is null ? detail : $"Reconciled focused attribution: {reconciled.Outcome}.";
        }
        // The coordinator must check the current revisions and scope before settling a recovered pass.
        else if (observation is SoloRepairAttributionEvent.UnmovedPairPassed ||
            reconciled?.Outcome == "passed" && !deferUnmovedPass)
        {
            state = SoloRepairAttributionState.AttributionEscalated;
            disposition = $"AttributionEscalated (FocusedPassedOnUnmovedPair), attribution {request!.Key}: {reconciled?.Detail ?? detail}";
        }
        // A recovered classification still needs the coordinator's current-pair and conflict checks.
        // Return it for that decision before evaluating the deadline on the resulting observation.
        else if (reconciled is null && (focusedResultUnresolved || now - firstWaitAt >= AttributionBudget.Ticks))
        {
            state = SoloRepairAttributionState.AttributionEscalated;
            var unresolvedDetail = observation is SoloRepairAttributionEvent.Unresolved
                ? detail : check?.Result?.Detail ?? detail;
            var reason = focusedResultUnresolved ? "after an inconclusive focused result"
                : $"at the {AttributionBudgetMinutes}-minute deadline";
            var context = usePairWait ? "The focused attribution re-check reached the bound."
                : "The total wait across revision pairs reached the bound.";
            if (originalFirstWaitAt is not null)
            {
                context = requestKey is null ? $"Revision pair {pair.Candidate} / {pair.Main}."
                    : $"Revision pair {pair.Candidate} / {pair.Main}, focused request {requestKey}.";
            }
            disposition = $"AttributionEscalated {reason} for finding {pair.FindingKey}. {context} {detail}";
            if (unresolvedDetail != detail) disposition += $" {unresolvedDetail}";
        }

        var staged = check?.StagedJson is { } stagedJson ? Deserialize(stagedJson) : null;
        var evidence = JsonSerializer.Serialize(new AttributionEvidence(detail,
            requestKey is null ? null : (check?.State ?? SoloRepairCheckState.Requested).ToString(),
            reconciled?.Detail ?? check?.Result?.Detail ?? staged?.Detail,
            reconciled?.Proof ?? proof ?? check?.Result?.Proof ?? staged?.Proof, originalFirstWaitAt));
        if (row is not null && row.FirstWaitAt == firstWaitAt && row.LastTick == tick &&
            row.ObservationId == observationId && row.State == state &&
            row.RequestKey == requestKey && row.Evidence == evidence)
            return new(SoloRepairCheckTransitionKind.Replayed, state, row.Disposition, firstWaitAt, Reconciled: reconciled);

        WriteAttribution(transaction, pair, tick, now, firstWaitAt, state, observationId, requestKey, evidence, disposition);
        return new(SoloRepairCheckTransitionKind.Applied, state, disposition, firstWaitAt, Reconciled: reconciled);
    }

    private sealed record AttributionEvidence(string Detail, string? Stage, string? CheckDetail, SoloAcceptanceArtifact? Proof,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? OriginalFirstWaitAt);

    private static bool Qualifies(SoloRepairAttributionEvent.Accepted accepted) => accepted.Reason switch
    {
        SoloRepairAttributionAcceptance.Classified => accepted.Receipt is { Outcome: "inherited" or "introduced", Proof: not null },
        SoloRepairAttributionAcceptance.UnmovedPairRetirement => accepted.Request is { MovedPair: false } &&
            accepted.Receipt is { Outcome: "passed", Proof: not null, Artifacts.Count: > 0 },
        SoloRepairAttributionAcceptance.MovedPairPass => accepted.Request is { MovedPair: true } &&
            accepted.Receipt is { Outcome: "passed", Proof: not null },
        SoloRepairAttributionAcceptance.ExactReplacement => true,
        _ => false
    };

    private static SoloRepairCheckReceipt? ReconcileAttributionProof(SoloBaselineRepairStore store,
        SqliteTransaction transaction, SoloRepairAttributionRequest request, CheckRow check)
    {
        var staged = check.StagedJson is { } json ? Deserialize(json) : null;
        var receipt = (check.Result ?? staged) is { } recorded
            ? store.VerifyCheckReceipt(request.Key, request.ProofIdentity, recorded)
            : ReadRecoveredAttribution(store, request);
        if (receipt is not { Outcome: "inherited" or "introduced" or "passed", Artifacts.Count: > 0 } ||
            !MatchesRequest(store, request.Key, receipt))
            return null;
        if (check.Result is null)
            RecordResult(transaction, request.Key, JsonSerializer.Serialize(receipt));
        return receipt;
    }

    private static SoloRepairCheckReceipt? ReadRecoveredAttribution(SoloBaselineRepairStore store, SoloRepairAttributionRequest request)
    {
        // The verifier can flush the envelope before the check owner stages it.
        var root = store.ResultDirectory(request.Key);
        var path = Path.Combine(root, "focused-result.json");
        try
        {
            if (!File.Exists(path))
            {
                var temporary = path + ".tmp";
                var recovered = SoloBaselineRepairStore.ReadVerifierResult(temporary, root, request.ProofIdentity);
                if (recovered is not { Outcome: "inherited" or "introduced" or "passed", Artifacts.Count: > 0 }) return null;
                // Leave the temporary file available to a verifier that is still publishing it.
                try { File.Copy(temporary, path, overwrite: false); }
                catch (IOException) when (File.Exists(path)) { }
            }
            return SoloBaselineRepairStore.ReadVerifierResult(path, root, request.ProofIdentity);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static void SupersedeOtherAttributions(SqliteTransaction transaction, SoloRepairAttributionPair pair) =>
        Write(transaction, """
            UPDATE solo_repair_attribution_wait SET state = $superseded
            WHERE goal = $key AND finding_key = $finding AND (candidate <> $candidate OR main <> $main)
                AND state IN ($waiting, $unresolved)
            """, pair.Goal, ("$finding", pair.FindingKey), ("$candidate", pair.Candidate), ("$main", pair.Main),
            ("$superseded", nameof(SoloRepairAttributionState.Superseded)),
            ("$waiting", nameof(SoloRepairAttributionState.AttributionWaiting)),
            ("$unresolved", nameof(SoloRepairAttributionState.ProofUnresolved)));

    private static long? ReadAttributionFirstWait(SqliteTransaction transaction, SoloRepairAttributionPair pair)
    {
        // The audit time identifies the unresolved lineage even when a pair received a later deadline.
        using var command = SoloBaselineRepairStore.Command(transaction.Connection!, """
            WITH unresolved_waits AS (
                SELECT COALESCE(json_extract(evidence, '$.OriginalFirstWaitAt'), first_wait_at_utc_ticks) AS original_wait
                FROM solo_repair_attribution_wait
                WHERE goal = $goal AND finding_key = $finding AND state <> $accepted
            )
            SELECT MIN(original_wait) FROM unresolved_waits
            WHERE original_wait >= COALESCE((
                    SELECT MAX(COALESCE(resolution_at_utc_ticks, disposition_at_utc_ticks))
                    FROM solo_repair_attribution_wait
                    WHERE goal = $goal AND finding_key = $finding AND state = $accepted
                ), 0)
            """, ("$goal", pair.Goal), ("$finding", pair.FindingKey),
            ("$accepted", nameof(SoloRepairAttributionState.AttributionAccepted)));
        command.Transaction = transaction;
        return command.ExecuteScalar() is long firstWaitAt ? firstWaitAt : null;
    }

    private static void WriteAttribution(SqliteTransaction transaction, SoloRepairAttributionPair pair,
        string tick, long now, long firstWaitAt, SoloRepairAttributionState state, string observationId,
        string? request, string evidence, string? disposition) =>
        Write(transaction, """
            INSERT INTO solo_repair_attribution_wait
                (goal, finding_key, candidate, main, state, first_wait_at_utc_ticks, first_tick, last_tick,
                 observation_id, request_key, evidence, disposition_detail, disposition_at_utc_ticks)
            VALUES ($key, $finding, $candidate, $main, $state, $firstWaitAt, $tick, $tick,
                    $observationId, $request, $evidence, $detail, $disposedAt)
            ON CONFLICT(goal, finding_key, candidate, main) DO UPDATE SET state = excluded.state,
                first_wait_at_utc_ticks = excluded.first_wait_at_utc_ticks,
                last_tick = excluded.last_tick, observation_id = excluded.observation_id,
                request_key = excluded.request_key, evidence = excluded.evidence,
                disposition_detail = excluded.disposition_detail, disposition_at_utc_ticks = excluded.disposition_at_utc_ticks
            """, pair.Goal, ("$finding", pair.FindingKey), ("$candidate", pair.Candidate), ("$main", pair.Main),
            ("$state", state.ToString()), ("$firstWaitAt", firstWaitAt), ("$tick", tick),
            ("$observationId", observationId),
            ("$request", (object?)request ?? DBNull.Value), ("$evidence", evidence), ("$detail", (object?)disposition ?? DBNull.Value),
            ("$disposedAt", disposition is null ? DBNull.Value : now));

    internal static SoloRepairAttributionTransitionOutcome ReadAttribution(SoloBaselineRepairStore store, SoloRepairAttributionPair pair)
    {
        using var db = store.Open();
        var row = ReadAttribution(db, null, pair);
        return new(SoloRepairCheckTransitionKind.Replayed, row?.State ?? SoloRepairAttributionState.Absent,
            row?.Disposition, row?.FirstWaitAt);
    }

    internal static string? ReadEscalatedAttribution(SoloBaselineRepairStore store, string goal, string? candidate, string? main)
    {
        if (candidate is null || main is null) return null;
        using var db = store.Open();
        using var command = EscalatedAttributionQuery(db, goal, candidate, main);
        using var rows = command.ExecuteReader();
        return rows.Read() ? rows.GetString(1) : null;
    }

    internal static IReadOnlyList<(string FindingKey, string Detail)> ReadEscalatedAttributionFindings(
        SoloBaselineRepairStore store, string goal, string? candidate, string? main)
    {
        if (candidate is null || main is null) return [];
        using var db = store.Open();
        using var command = EscalatedAttributionQuery(db, goal, candidate, main);
        using var rows = command.ExecuteReader();
        var findings = new List<(string FindingKey, string Detail)>();
        while (rows.Read()) findings.Add((rows.GetString(0), rows.GetString(1)));
        return findings;
    }

    private static SqliteCommand EscalatedAttributionQuery(SqliteConnection db, string goal, string candidate, string main) =>
        SoloBaselineRepairStore.Command(db, """
            SELECT finding_key, disposition_detail FROM solo_repair_attribution_wait
            WHERE goal = $goal AND candidate = $candidate AND main = $main AND state = $state
                AND disposition_detail IS NOT NULL
            ORDER BY finding_key
            """, ("$goal", goal), ("$candidate", candidate), ("$main", main),
            ("$state", nameof(SoloRepairAttributionState.AttributionEscalated)));

    internal static IReadOnlyList<string> ReadUnsharedAttributionEscalationDetails(
        SoloBaselineRepairStore store, string goal, string findingKey)
    {
        using var db = store.Open();
        // A legacy receipt keyed by detail cannot identify which finding was delivered if the detail was shared.
        // Resolved rows retain their original detail and still count toward that ambiguity.
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT DISTINCT own.disposition_detail FROM solo_repair_attribution_wait AS own
            WHERE own.goal = $goal AND own.finding_key = $finding AND own.disposition_detail IS NOT NULL
                AND (own.state = $escalated OR own.resolution IS NOT NULL)
                AND NOT EXISTS (
                    SELECT 1 FROM solo_repair_attribution_wait AS other
                    WHERE other.goal = own.goal AND other.finding_key <> own.finding_key
                        AND other.disposition_detail = own.disposition_detail
                )
            """, ("$goal", goal), ("$finding", findingKey),
            ("$escalated", nameof(SoloRepairAttributionState.AttributionEscalated)));
        using var rows = command.ExecuteReader();
        var details = new List<string>();
        while (rows.Read()) details.Add(rows.GetString(0));
        return details;
    }

    internal static string? ReadUnresolvedAttribution(
        SqliteConnection db, SqliteTransaction transaction, string goal, string candidate, string main)
    {
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT finding_key FROM solo_repair_attribution_wait
            WHERE goal = $goal AND candidate = $candidate AND main = $main
                AND state IN ($waiting, $unresolved, $escalated)
            ORDER BY finding_key LIMIT 1
            """, ("$goal", goal), ("$candidate", candidate), ("$main", main),
            ("$waiting", nameof(SoloRepairAttributionState.AttributionWaiting)),
            ("$unresolved", nameof(SoloRepairAttributionState.ProofUnresolved)),
            ("$escalated", nameof(SoloRepairAttributionState.AttributionEscalated)));
        command.Transaction = transaction;
        return (string?)command.ExecuteScalar();
    }

    internal static int ApplyOperatorResolution(SqliteTransaction transaction, SoloRepairAttributionPair pair,
        string resolution, string explanation, string evidence, string intentId, long now) =>
        Write(transaction, """
            UPDATE solo_repair_attribution_wait
            SET state = $accepted, resolution = $resolution, resolution_explanation = $explanation,
                resolution_evidence = $evidence, resolution_intent = $intent, resolution_at_utc_ticks = $now
            WHERE goal = $key AND finding_key = $finding AND candidate = $candidate AND main = $main
                AND state IN ($waiting, $unresolved, $escalated)
            """, pair.Goal, ("$finding", pair.FindingKey), ("$candidate", pair.Candidate), ("$main", pair.Main),
            ("$accepted", nameof(SoloRepairAttributionState.AttributionAccepted)),
            ("$waiting", nameof(SoloRepairAttributionState.AttributionWaiting)),
            ("$unresolved", nameof(SoloRepairAttributionState.ProofUnresolved)),
            ("$escalated", nameof(SoloRepairAttributionState.AttributionEscalated)),
            ("$resolution", resolution), ("$explanation", explanation), ("$evidence", evidence),
            ("$intent", intentId), ("$now", now));

    internal static SoloRepairOperatorResolution? ReadOperatorResolution(
        SoloBaselineRepairStore store, SoloRepairAttributionPair pair)
    {
        using var db = store.Open();
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT resolution, resolution_explanation, resolution_evidence, resolution_intent, resolution_at_utc_ticks
            FROM solo_repair_attribution_wait
            WHERE goal = $goal AND finding_key = $finding AND candidate = $candidate AND main = $main
                AND state = $accepted AND resolution IS NOT NULL
            """, ("$goal", pair.Goal), ("$finding", pair.FindingKey), ("$candidate", pair.Candidate), ("$main", pair.Main),
            ("$accepted", nameof(SoloRepairAttributionState.AttributionAccepted)));
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.GetString(0), row.GetString(1),
            JsonSerializer.Deserialize<string[]>(row.GetString(2))!, row.GetString(3), row.GetInt64(4)) : null;
    }

    internal static bool CarryOperatorResolution(SqliteTransaction transaction, SoloRepairAttributionPair source,
        SoloRepairAttributionPair destination, string resolution)
    {
        var accepted = nameof(SoloRepairAttributionState.AttributionAccepted);
        var written = Write(transaction, """
            INSERT INTO solo_repair_attribution_wait
                (goal, finding_key, candidate, main, state, first_wait_at_utc_ticks, first_tick, last_tick,
                 observation_id, evidence, disposition_detail, disposition_at_utc_ticks,
                 resolution, resolution_explanation, resolution_evidence, resolution_intent, resolution_at_utc_ticks,
                 resolution_carried_from_main)
            SELECT goal, finding_key, candidate, $destination, state, first_wait_at_utc_ticks, first_tick, last_tick,
                   observation_id, evidence, disposition_detail, disposition_at_utc_ticks,
                   resolution, resolution_explanation, resolution_evidence, resolution_intent, resolution_at_utc_ticks, main
            FROM solo_repair_attribution_wait
            WHERE goal = $key AND finding_key = $finding AND candidate = $candidate AND main = $source
                AND state = $accepted AND resolution = $resolution AND resolution_intent IS NOT NULL
            ON CONFLICT(goal, finding_key, candidate, main) DO UPDATE SET state = excluded.state,
                first_wait_at_utc_ticks = excluded.first_wait_at_utc_ticks, first_tick = excluded.first_tick,
                last_tick = excluded.last_tick, observation_id = excluded.observation_id, evidence = excluded.evidence,
                disposition_detail = excluded.disposition_detail, disposition_at_utc_ticks = excluded.disposition_at_utc_ticks,
                resolution = excluded.resolution, resolution_explanation = excluded.resolution_explanation,
                resolution_evidence = excluded.resolution_evidence, resolution_intent = excluded.resolution_intent,
                resolution_at_utc_ticks = excluded.resolution_at_utc_ticks,
                resolution_carried_from_main = excluded.resolution_carried_from_main
            WHERE solo_repair_attribution_wait.state IN ($waiting, $unresolved, $escalated, $superseded)
                AND solo_repair_attribution_wait.resolution IS NULL
            """, source.Goal, ("$finding", source.FindingKey), ("$candidate", source.Candidate),
            ("$source", source.Main), ("$destination", destination.Main), ("$accepted", accepted), ("$resolution", resolution),
            ("$waiting", nameof(SoloRepairAttributionState.AttributionWaiting)),
            ("$unresolved", nameof(SoloRepairAttributionState.ProofUnresolved)),
            ("$escalated", nameof(SoloRepairAttributionState.AttributionEscalated)),
            ("$superseded", nameof(SoloRepairAttributionState.Superseded)));
        if (written == 1) return true;

        // A move back to a pair already resolved by this intent can reuse its original audit row.
        using var replay = SoloBaselineRepairStore.Command(transaction.Connection!, """
            SELECT 1 FROM solo_repair_attribution_wait AS source
            JOIN solo_repair_attribution_wait AS destination
                ON destination.goal = source.goal AND destination.finding_key = source.finding_key
                AND destination.candidate = source.candidate AND destination.main = $destination
            WHERE source.goal = $goal AND source.finding_key = $finding AND source.candidate = $candidate
                AND source.main = $source AND source.state = $accepted AND destination.state = $accepted
                AND source.resolution = $resolution AND destination.resolution = $resolution
                AND destination.resolution_intent = source.resolution_intent
            """, ("$goal", source.Goal), ("$finding", source.FindingKey), ("$candidate", source.Candidate),
            ("$source", source.Main), ("$destination", destination.Main), ("$accepted", accepted), ("$resolution", resolution));
        replay.Transaction = transaction;
        return replay.ExecuteScalar() is not null;
    }

    internal static bool HasAutomaticAcceptance(SoloBaselineRepairStore store, SoloRepairAttributionPair pair)
    {
        using var db = store.Open();
        return ReadAutomaticAcceptanceEvidence(db, null, pair) is not null;
    }

    private static string? ReadAutomaticAcceptanceEvidence(SqliteConnection db, SqliteTransaction? transaction,
        SoloRepairAttributionPair pair)
    {
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT evidence FROM solo_repair_attribution_wait
            WHERE goal = $goal AND finding_key = $finding AND candidate = $candidate AND main = $main
                AND state = $accepted AND resolution IS NULL
            """, ("$goal", pair.Goal), ("$finding", pair.FindingKey), ("$candidate", pair.Candidate), ("$main", pair.Main),
            ("$accepted", nameof(SoloRepairAttributionState.AttributionAccepted)));
        command.Transaction = transaction;
        return command.ExecuteScalar() as string;
    }

    internal static bool CarryAutomaticAttribution(SqliteTransaction transaction, SoloRepairAttributionPair source,
        SoloRepairAttributionPair destination, long now)
    {
        var written = Write(transaction, """
            INSERT INTO solo_repair_attribution_wait
                (goal, finding_key, candidate, main, state, first_wait_at_utc_ticks, first_tick, last_tick,
                 observation_id, evidence, disposition_detail, disposition_at_utc_ticks)
            SELECT goal, finding_key, $destinationCandidate, $destinationMain, state, first_wait_at_utc_ticks,
                   first_tick, last_tick, observation_id, evidence, $detail, $now
            FROM solo_repair_attribution_wait
            WHERE goal = $key AND finding_key = $finding AND candidate = $sourceCandidate AND main = $sourceMain
                AND state = $accepted AND resolution IS NULL
            ON CONFLICT(goal, finding_key, candidate, main) DO UPDATE SET state = excluded.state,
                first_wait_at_utc_ticks = excluded.first_wait_at_utc_ticks, first_tick = excluded.first_tick,
                last_tick = excluded.last_tick, observation_id = excluded.observation_id,
                request_key = NULL, evidence = excluded.evidence, disposition_detail = excluded.disposition_detail,
                disposition_at_utc_ticks = excluded.disposition_at_utc_ticks
            WHERE solo_repair_attribution_wait.state IN ($waiting, $unresolved, $superseded)
                AND solo_repair_attribution_wait.resolution IS NULL
            """, source.Goal, ("$finding", source.FindingKey), ("$sourceCandidate", source.Candidate), ("$sourceMain", source.Main),
            ("$destinationCandidate", destination.Candidate), ("$destinationMain", destination.Main),
            ("$accepted", nameof(SoloRepairAttributionState.AttributionAccepted)), ("$now", now),
            ("$detail", $"Carried automatic attribution from {source.Candidate} / {source.Main}."),
            ("$waiting", nameof(SoloRepairAttributionState.AttributionWaiting)),
            ("$unresolved", nameof(SoloRepairAttributionState.ProofUnresolved)),
            ("$superseded", nameof(SoloRepairAttributionState.Superseded)));
        if (written == 1) return true;

        // Reuse an existing acceptance only when it already records the same evidence.
        var db = transaction.Connection!;
        return ReadAutomaticAcceptanceEvidence(db, transaction, source) is { } evidence &&
            ReadAutomaticAcceptanceEvidence(db, transaction, destination) == evidence;
    }

    internal static bool HasEscalatedAttribution(SoloBaselineRepairStore store, string goal)
    {
        using var db = store.Open();
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT 1 FROM solo_repair_attribution_wait WHERE goal = $goal AND state = $state LIMIT 1
            """, ("$goal", goal), ("$state", nameof(SoloRepairAttributionState.AttributionEscalated)));
        return command.ExecuteScalar() is not null;
    }

    private static AttributionRow? ReadAttribution(SqliteConnection db, SqliteTransaction? transaction, SoloRepairAttributionPair pair)
    {
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT state, first_wait_at_utc_ticks, last_tick, observation_id, request_key, evidence, disposition_detail,
                json_extract(evidence, '$.OriginalFirstWaitAt')
            FROM solo_repair_attribution_wait
            WHERE goal = $goal AND finding_key = $finding AND candidate = $candidate AND main = $main
            """, ("$goal", pair.Goal), ("$finding", pair.FindingKey), ("$candidate", pair.Candidate), ("$main", pair.Main));
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(Enum.Parse<SoloRepairAttributionState>(reader.GetString(0)), reader.GetInt64(1),
            reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetInt64(7)) : null;
    }

    private sealed record AttributionRow(SoloRepairAttributionState State, long FirstWaitAt, string LastTick, string ObservationId,
        string? RequestKey, string Evidence, string? Disposition, long? OriginalFirstWaitAt);

    internal static IReadOnlyList<string> OpenRevisionGoals(SoloBaselineRepairStore store)
    {
        using var db = store.Open();
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT goal FROM solo_repair_revision_wait WHERE state = 'AwaitingCurrentRevisions'
            """);
        using var reader = command.ExecuteReader();
        var goals = new List<string>();
        while (reader.Read()) goals.Add(reader.GetString(0));
        return goals;
    }

    internal sealed record OpenAttribution(SoloRepairAttributionPair Pair, bool Unresolved, string Evidence, string? RequestKey)
    {
        // Decode inside the coordinator's per-wait fault boundary.
        internal (string Detail, SoloAcceptanceArtifact? Proof) ReadEvidence()
        {
            var evidence = JsonSerializer.Deserialize<AttributionEvidence>(Evidence)
                ?? throw new JsonException("Missing attribution evidence.");
            return (evidence.Detail, evidence.Proof);
        }
    }

    internal static IReadOnlyList<OpenAttribution> OpenAttributions(SoloBaselineRepairStore store)
    {
        using var db = store.Open();
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT goal, finding_key, candidate, main, state, evidence, request_key
            FROM solo_repair_attribution_wait WHERE state IN ('AttributionWaiting', 'ProofUnresolved')
            ORDER BY first_wait_at_utc_ticks, goal, finding_key
            """);
        using var reader = command.ExecuteReader();
        var waits = new List<OpenAttribution>();
        while (reader.Read())
        {
            waits.Add(new(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)),
                reader.GetString(4) == nameof(SoloRepairAttributionState.ProofUnresolved),
                reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6)));
        }
        return waits;
    }

    internal static SoloRepairRevisionWaitTransitionOutcome Apply(
        SoloBaselineRepairStore store, SoloRepairRevisionWaitEvent waitEvent)
    {
        using var db = store.Open();
        using var transaction = db.BeginTransaction(deferred: false);
        var outcome = ApplyRevisionWait(transaction, waitEvent);
        transaction.Commit();
        return outcome;
    }

    internal static SoloRepairMissingRevisions? ReadEscalatedRevisionWait(SoloBaselineRepairStore store, string goal)
    {
        using var db = store.Open();
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT missing FROM solo_repair_revision_wait WHERE goal = $key AND state = $state
            """, ("$key", goal), ("$state", nameof(SoloRepairRevisionWaitState.RevisionWaitEscalated)));
        return command.ExecuteScalar() is long missing ? (SoloRepairMissingRevisions)missing : null;
    }

    private static SoloRepairRevisionWaitTransitionOutcome ApplyRevisionWait(
        SqliteTransaction transaction, SoloRepairRevisionWaitEvent waitEvent)
    {
        var row = ReadRevisionWait(transaction, waitEvent.Goal);
        var state = row?.State ?? SoloRepairRevisionWaitState.Absent;
        var missing = row?.Missing ?? SoloRepairMissingRevisions.None;
        var ticks = row?.Ticks ?? [];

        if (waitEvent is SoloRepairRevisionWaitEvent.Withdrawn withdrawal)
        {
            if (state != SoloRepairRevisionWaitState.AwaitingCurrentRevisions)
                return new(SoloRepairCheckTransitionKind.Replayed, state, ticks.Length, missing);
            Write(transaction, """
                UPDATE solo_repair_revision_wait SET state = 'Withdrawn', disposition_detail = $detail,
                    disposition_at_utc_ticks = $now WHERE goal = $key
                """, waitEvent.Goal, ("$detail", $"Withdrawn: parent goal {waitEvent.Goal} is {withdrawal.ParentStatus}."),
                ("$now", withdrawal.AtUtcTicks));
            return new(SoloRepairCheckTransitionKind.Applied, SoloRepairRevisionWaitState.Withdrawn, ticks.Length, missing);
        }
        if (state == SoloRepairRevisionWaitState.Withdrawn)
            return new(SoloRepairCheckTransitionKind.Rejected, state, ticks.Length, missing,
                SoloRepairRevisionWaitRejection.AlreadyWithdrawn);

        if (waitEvent is SoloRepairRevisionWaitEvent.MissingObserved observation)
        {
            if (observation.Missing == SoloRepairMissingRevisions.None ||
                (observation.Missing & ~(SoloRepairMissingRevisions.Candidate | SoloRepairMissingRevisions.Integration)) != 0)
                throw new ArgumentOutOfRangeException(nameof(waitEvent), "A missing revision observation must name the missing roles.");

            var previous = Array.Find(ticks, tick => tick.Tick == observation.Tick);
            if (previous is not null)
                return previous.Missing == observation.Missing
                    ? new(SoloRepairCheckTransitionKind.Replayed, state, ticks.Length, missing)
                    : new(SoloRepairCheckTransitionKind.Rejected, state, ticks.Length, missing,
                        SoloRepairRevisionWaitRejection.ConflictingObservation);
        }

        if (state == SoloRepairRevisionWaitState.RevisionWaitEscalated)
            return new(SoloRepairCheckTransitionKind.Rejected, state, ticks.Length, missing,
                SoloRepairRevisionWaitRejection.AlreadyEscalated);

        switch (waitEvent)
        {
            case SoloRepairRevisionWaitEvent.Resolved when state != SoloRepairRevisionWaitState.AwaitingCurrentRevisions:
                return new(SoloRepairCheckTransitionKind.Replayed, state, ticks.Length, missing);
            case SoloRepairRevisionWaitEvent.Resolved:
                state = SoloRepairRevisionWaitState.Resolved;
                missing = SoloRepairMissingRevisions.None;
                break;
            case SoloRepairRevisionWaitEvent.MissingObserved tick:
                var counted = new RevisionWaitTick(tick.Tick, tick.Missing);
                ticks = state == SoloRepairRevisionWaitState.AwaitingCurrentRevisions ? [.. ticks, counted] : [counted];
                state = ticks.Length == RevisionWaitTickLimit
                    ? SoloRepairRevisionWaitState.RevisionWaitEscalated
                    : SoloRepairRevisionWaitState.AwaitingCurrentRevisions;
                missing = tick.Missing;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(waitEvent));
        }

        Write(transaction, """
            INSERT INTO solo_repair_revision_wait (goal, state, missing, counted_ticks)
            VALUES ($key, $state, $missing, $ticks)
            ON CONFLICT(goal) DO UPDATE SET state = excluded.state, missing = excluded.missing, counted_ticks = excluded.counted_ticks
            """, waitEvent.Goal, ("$state", state.ToString()), ("$missing", (int)missing),
            ("$ticks", JsonSerializer.Serialize(ticks)));
        return new(SoloRepairCheckTransitionKind.Applied, state, ticks.Length, missing);
    }

    private static RevisionWaitRow? ReadRevisionWait(SqliteTransaction transaction, string goal)
    {
        using var command = SoloBaselineRepairStore.Command(transaction.Connection!, """
            SELECT state, missing, counted_ticks FROM solo_repair_revision_wait WHERE goal = $key
            """, ("$key", goal));
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        return new(Enum.Parse<SoloRepairRevisionWaitState>(reader.GetString(0)), (SoloRepairMissingRevisions)reader.GetInt32(1),
            JsonSerializer.Deserialize<RevisionWaitTick[]>(reader.GetString(2))
                ?? throw new JsonException("Solo repair revision wait ticks are missing."));
    }

    private sealed record RevisionWaitTick(Guid Tick, SoloRepairMissingRevisions Missing);
    private sealed record RevisionWaitRow(
        SoloRepairRevisionWaitState State, SoloRepairMissingRevisions Missing, RevisionWaitTick[] Ticks);

    internal static bool BindingDeadlineReached(long? startedAt, long now) =>
        startedAt is { } start && now - start >= BindingBudget.Ticks;

    internal static SoloRepairBindingTransitionOutcome Apply(
        SoloBaselineRepairStore store, SoloRepairBindingEvent bindingEvent, TimeProvider clock)
    {
        using var db = store.Open();
        using var transaction = db.BeginTransaction(deferred: false);
        var outcome = Apply(transaction, bindingEvent, clock.GetUtcNow().UtcTicks);
        transaction.Commit();
        return outcome;
    }

    internal static SoloRepairBindingTransitionOutcome Apply(
        SqliteTransaction transaction, SoloRepairBindingEvent bindingEvent, long now)
    {
        var key = bindingEvent.GroupKey;
        var group = ReadBinding(transaction, key);
        var state = group?.State ?? SoloRepairGroupState.Absent;
        switch (bindingEvent)
        {
            case SoloRepairBindingEvent.Reserve reserve:
                if (group is not null) return BindingReplay(state);
                Write(transaction, """
                    INSERT INTO solo_repair_group (group_key, intake_payload, state, reserved_at_utc_ticks, intake_ticks)
                    VALUES ($key, $payload, 'Reserved', $now, $ticks)
                    """, key, ("$payload", reserve.Payload), ("$now", now),
                    ("$ticks", JsonSerializer.Serialize(reserve.Tick is { } anchor ? new[] { anchor } : [])));
                return BindingApplied(SoloRepairGroupState.Reserved);
            case SoloRepairBindingEvent.Acknowledge acknowledge:
                return AcknowledgeBinding(transaction, acknowledge, group, now);
            case SoloRepairBindingEvent.RepairGoalInvalid invalid:
                if (group is not { State: SoloRepairGroupState.Bound })
                    return BindingRejected(state, SoloRepairBindingRejection.NotBound);
                if (group.Goal != invalid.RepairGoal || group.IntakeIdentity != invalid.IntakeIdentity)
                    return BindingRejected(state, SoloRepairBindingRejection.StaleIntakeIdentity);
                var retirementDetail = invalid.Fault.ToString();
                DisposeBinding(transaction, key, SoloRepairGroupState.Retired, retirementDetail, now);
                if (invalid.Fault == SoloRepairGoalFault.Abandoned)
                {
                    Write(transaction, """
                        UPDATE solo_repair_dependency
                        SET state = 'Withdrawn', generation = COALESCE(generation, 0) + 1,
                            disposition_detail = $detail, disposition_at_utc_ticks = $now
                        WHERE group_key = $key AND COALESCE(state, 'Linked') = 'Linked'
                        """, key, ("$detail", AbandonedRepairWithdrawalDetail(key, invalid.RepairGoal, retirementDetail)),
                        ("$now", now));
                }
                return BindingApplied(SoloRepairGroupState.Retired);
            case SoloRepairBindingEvent.Rebind rebind:
                return RebindRepair(transaction, rebind, group, now);
            case SoloRepairBindingEvent.Link link:
                return LinkDependent(transaction, link, group, now);
            case SoloRepairBindingEvent.Withdraw withdrawal:
                return WithdrawDependent(transaction, withdrawal, group, now);
            case SoloRepairBindingEvent.ReleaseEscalated release:
                return ReleaseEscalatedDependent(transaction, release, state, now);
            case SoloRepairBindingEvent.DeadlineObserved observation:
                if (observation.IntakeIdentity != group?.IntakeIdentity)
                    return BindingRejected(state, SoloRepairBindingRejection.StaleIntakeIdentity);
                if (observation.ExpectedGroupState != state)
                    return BindingRejected(state, SoloRepairBindingRejection.StaleGroupState);
                return ObserveBinding(transaction, observation, group);
            default:
                throw new ArgumentOutOfRangeException(nameof(bindingEvent));
        }
    }

    internal static bool HasAbandonedRepairWithdrawal(
        SoloBaselineRepairStore store, string key, string repair, string dependent)
    {
        var fault = SoloRepairGoalFault.Abandoned.ToString();
        using var db = store.Open();
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT EXISTS (
                SELECT 1 FROM solo_repair_dependency AS link
                JOIN solo_repair_group AS binding ON binding.group_key = link.group_key
                WHERE link.group_key = $key AND link.goal = $goal AND link.state = 'Withdrawn'
                    AND link.disposition_detail = $detail
                    AND binding.state = 'Retired' AND binding.repair_goal = $repair
                    AND binding.disposition_detail = $fault
            )
            """, ("$key", key), ("$goal", dependent), ("$repair", repair),
            ("$detail", AbandonedRepairWithdrawalDetail(key, repair, fault)), ("$fault", fault));
        return (long)command.ExecuteScalar()! != 0;
    }

    private static string AbandonedRepairWithdrawalDetail(string key, string repair, string retirementDetail) =>
        $"{SoloRepairWithdrawalReason.AbandonedRepairGoal}: {retirementDetail} repair {repair}; group {key} Retired ({retirementDetail})";

    private static SoloRepairBindingTransitionOutcome AcknowledgeBinding(SqliteTransaction transaction,
        SoloRepairBindingEvent.Acknowledge acknowledgment, RepairBindingRow? group, long now)
    {
        var key = acknowledgment.GroupKey;
        var state = group?.State ?? SoloRepairGroupState.Absent;
        if (group is null || state == SoloRepairGroupState.Bound && group.Goal != acknowledgment.RepairGoal)
            return BindingRejected(state, SoloRepairBindingRejection.ConflictingBinding);
        if (state == SoloRepairGroupState.Bound) return BindingReplay(state);
        if (state != SoloRepairGroupState.Reserved)
            return BindingRejected(state, SoloRepairBindingRejection.AlreadyDisposed);

        if (acknowledgment.Tick is { } tick && ObserveReservation(transaction, key, group, tick, now).Group
            == SoloRepairGroupState.IntakeEscalated)
            return BindingRejected(SoloRepairGroupState.IntakeEscalated, SoloRepairBindingRejection.AlreadyDisposed);

        Write(transaction, """
            UPDATE solo_repair_group SET repair_goal = $goal, state = 'Bound', bound_at_utc_ticks = $now
            WHERE group_key = $key
            """, key, ("$goal", acknowledgment.RepairGoal), ("$now", now));
        return WithdrawDependent(transaction,
            new(key, acknowledgment.RepairGoal, SoloRepairWithdrawalReason.SelfBinding,
                ReadLinkGeneration(transaction, key, acknowledgment.RepairGoal)),
            group with { Goal = acknowledgment.RepairGoal, State = SoloRepairGroupState.Bound }, now)
            with { Kind = SoloRepairCheckTransitionKind.Applied, Rejection = SoloRepairBindingRejection.None };
    }

    private static SoloRepairBindingTransitionOutcome RebindRepair(SqliteTransaction transaction,
        SoloRepairBindingEvent.Rebind rebind, RepairBindingRow? group, long now)
    {
        var state = group?.State ?? SoloRepairGroupState.Absent;
        if (group is null || !IsBindingDisposed(state))
            return BindingRejected(state, SoloRepairBindingRejection.NotBound);
        if (group.IntakeIdentity != rebind.PriorIntakeIdentity || string.IsNullOrWhiteSpace(rebind.IntakeIdentity) ||
            group.IntakeIdentity == rebind.IntakeIdentity || Array.Exists(group.PriorIntakes, prior => prior.Identity == rebind.IntakeIdentity))
            return BindingRejected(state, SoloRepairBindingRejection.StaleIntakeIdentity);
        if (string.IsNullOrWhiteSpace(rebind.SuccessorGoal) || group.Goal == rebind.SuccessorGoal)
            return BindingRejected(state, SoloRepairBindingRejection.ConflictingBinding);

        RetiredIntake[] priorIntakes = [.. group.PriorIntakes,
            new(group.IntakeIdentity, group.Goal, group.State, group.DispositionDetail, group.DispositionAt)];
        Write(transaction, """
            UPDATE solo_repair_group SET retired_goal = COALESCE(repair_goal, retired_goal), repair_goal = $goal,
                state = 'Bound', intake_identity = $identity, prior_intakes = $prior,
                bound_at_utc_ticks = $now, validated_at_utc_ticks = NULL,
                disposition_detail = NULL, disposition_at_utc_ticks = NULL
            WHERE group_key = $key
            """, rebind.GroupKey, ("$goal", rebind.SuccessorGoal), ("$identity", rebind.IntakeIdentity),
            ("$prior", JsonSerializer.Serialize(priorIntakes)), ("$now", now));
        Write(transaction, """
            UPDATE solo_repair_dependency SET group_fault_tick = NULL
            WHERE group_key = $key AND COALESCE(state, 'Linked') = 'Linked' AND group_fault_tick IS NOT NULL
            """, rebind.GroupKey);
        return WithdrawDependent(transaction,
            new(rebind.GroupKey, rebind.SuccessorGoal, SoloRepairWithdrawalReason.SelfBinding,
                ReadLinkGeneration(transaction, rebind.GroupKey, rebind.SuccessorGoal)),
            group with { Goal = rebind.SuccessorGoal, State = SoloRepairGroupState.Bound }, now)
            with { Kind = SoloRepairCheckTransitionKind.Applied, Rejection = SoloRepairBindingRejection.None };
    }

    private static SoloRepairBindingTransitionOutcome LinkDependent(SqliteTransaction transaction,
        SoloRepairBindingEvent.Link link, RepairBindingRow? group, long now)
    {
        var state = group?.State ?? SoloRepairGroupState.Absent;
        var row = ReadBindingLink(transaction, link.GroupKey, link.Dependent);
        var current = row?.State ?? SoloRepairLinkState.Absent;
        if (IsBindingDisposed(state) || current == SoloRepairLinkState.Escalated ||
            group is { ValidatedAt: null } && BindingDeadlineReached(group.BoundAt, now))
            return BindingRejected(state, SoloRepairBindingRejection.AlreadyDisposed, current);
        if (group?.Goal == link.Dependent)
            return BindingRejected(state, SoloRepairBindingRejection.SelfLink, current);
        if (current == SoloRepairLinkState.Linked) return BindingReplay(state, current);
        if (link.Generation != (row?.Generation ?? 0))
            return BindingRejected(state, SoloRepairBindingRejection.StaleLinkGeneration, current);

        Write(transaction, """
            INSERT INTO solo_repair_dependency (goal, group_key, state, linked_at_utc_ticks)
            VALUES ($goal, $key, 'Linked', $now)
            ON CONFLICT(goal, group_key) DO UPDATE SET state = excluded.state, linked_at_utc_ticks = excluded.linked_at_utc_ticks,
                group_fault_tick = NULL, satisfied_at_utc_ticks = NULL, disposition_detail = NULL, disposition_at_utc_ticks = NULL
            """, link.GroupKey, ("$goal", link.Dependent), ("$now", now));
        return BindingApplied(state, SoloRepairLinkState.Linked);
    }

    private static SoloRepairBindingTransitionOutcome WithdrawDependent(SqliteTransaction transaction,
        SoloRepairBindingEvent.Withdraw withdrawal, RepairBindingRow? group, long now)
    {
        var state = group?.State ?? SoloRepairGroupState.Absent;
        var row = ReadBindingLink(transaction, withdrawal.GroupKey, withdrawal.Dependent);
        var current = row?.State ?? SoloRepairLinkState.Absent;
        if (withdrawal.Reason == SoloRepairWithdrawalReason.SelfBinding && group?.Goal != withdrawal.Dependent)
            return BindingRejected(state, SoloRepairBindingRejection.NotBound, current);
        if (current == SoloRepairLinkState.Escalated)
            return BindingRejected(state, SoloRepairBindingRejection.AlreadyDisposed, current);
        if (row is not { State: SoloRepairLinkState.Linked }) return BindingReplay(state, current);
        if (row.Generation != withdrawal.Generation)
            return BindingRejected(state, SoloRepairBindingRejection.StaleLinkGeneration, current);
        Write(transaction, """
            UPDATE solo_repair_dependency SET state = 'Withdrawn', generation = $generation, disposition_detail = $detail,
                disposition_at_utc_ticks = $now WHERE group_key = $key AND goal = $goal
            """, withdrawal.GroupKey, ("$goal", withdrawal.Dependent), ("$generation", row.Generation + 1),
            ("$detail", withdrawal.Reason.ToString()), ("$now", now));
        return BindingApplied(state, SoloRepairLinkState.Withdrawn);
    }

    private static SoloRepairBindingTransitionOutcome ReleaseEscalatedDependent(SqliteTransaction transaction,
        SoloRepairBindingEvent.ReleaseEscalated release, SoloRepairGroupState group, long now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(release.RetirementAttempt);
        var row = ReadBindingLink(transaction, release.GroupKey, release.Dependent);
        var current = row?.State ?? SoloRepairLinkState.Absent;
        var prefix = $"{release.Reason} after Escalated (";
        var suffix = $"): {release.RetirementAttempt}";
        if (row is { State: SoloRepairLinkState.Withdrawn, DispositionDetail: { } detail } &&
            row.Generation == release.Generation + 1 && detail.StartsWith(prefix, StringComparison.Ordinal) &&
            detail.EndsWith(suffix, StringComparison.Ordinal))
            return BindingReplay(group, current);
        if (row is not { State: SoloRepairLinkState.Escalated })
            return BindingRejected(group, SoloRepairBindingRejection.NotEscalated, current);
        if (row.Generation != release.Generation)
            return BindingRejected(group, SoloRepairBindingRejection.StaleLinkGeneration, current);

        Write(transaction, """
            UPDATE solo_repair_dependency SET state = 'Withdrawn', generation = $generation,
                disposition_detail = $detail, disposition_at_utc_ticks = $now
            WHERE group_key = $key AND goal = $goal
            """, release.GroupKey, ("$goal", release.Dependent), ("$generation", row.Generation + 1),
            ("$detail", prefix + row.DispositionDetail + suffix), ("$now", now));
        return BindingApplied(group, SoloRepairLinkState.Withdrawn);
    }

    private static SoloRepairBindingTransitionOutcome ObserveBinding(SqliteTransaction transaction,
        SoloRepairBindingEvent.DeadlineObserved observation, RepairBindingRow? group)
    {
        var now = observation.ObservedAtUtcTicks;
        var key = observation.GroupKey;
        var state = group?.State ?? SoloRepairGroupState.Absent;
        var link = observation.Dependent is { } goal ? ReadBindingLink(transaction, key, goal) : null;
        var linkedGeneration = link is { State: SoloRepairLinkState.Linked } ? (long?)link.Generation : null;
        if (linkedGeneration != observation.LinkGeneration)
            return BindingRejected(state, SoloRepairBindingRejection.StaleLinkGeneration, link?.State ?? SoloRepairLinkState.Absent);

        var outcome = BindingReplay(state);
        if (group is { State: SoloRepairGroupState.Reserved })
            outcome = ObserveReservation(transaction, key, group, observation.Tick, now);
        else if (group is { State: SoloRepairGroupState.Bound })
        {
            var boundAt = group.BoundAt ?? now;
            if (group.ValidatedAt is null && BindingDeadlineReached(boundAt, now))
            {
                DisposeBinding(transaction, key, SoloRepairGroupState.RepairEscalated, "ValidationDeadline", now);
                outcome = BindingApplied(SoloRepairGroupState.RepairEscalated);
            }
            else
            {
                var validatedAt = group.ValidatedAt ?? (observation.Validated ? now : (long?)null);
                if (boundAt != group.BoundAt || validatedAt != group.ValidatedAt)
                {
                    Write(transaction, """
                        UPDATE solo_repair_group SET bound_at_utc_ticks = $bound, validated_at_utc_ticks = $validated
                        WHERE group_key = $key
                        """, key, ("$bound", boundAt), ("$validated", (object?)validatedAt ?? DBNull.Value));
                    outcome = BindingApplied(state);
                }
                outcome = outcome with { Satisfied = observation.Validated };
            }
        }

        if (observation.Dependent is not { } dependent) return outcome;
        if (link is not { State: SoloRepairLinkState.Linked })
        {
            var linkState = link?.State ?? SoloRepairLinkState.Absent;
            return outcome with { Link = linkState, Satisfied = outcome.Satisfied && linkState != SoloRepairLinkState.Escalated };
        }

        if (link.LinkedAt > now) return outcome with { Link = link.State, Satisfied = false };
        var usable = outcome.Satisfied && group?.Goal != dependent;
        var linkedAt = link.LinkedAt ?? now;
        var groupFault = outcome.Group == SoloRepairGroupState.Absent || IsBindingDisposed(outcome.Group);
        var faultTick = groupFault ? link.FaultTick ?? observation.Tick : (Guid?)null;
        var faultEscalation = faultTick is { } firstFault && firstFault != observation.Tick;
        if (faultEscalation || link.SatisfiedAt is null && BindingDeadlineReached(linkedAt, now))
        {
            DisposeBindingLink(transaction, key, dependent, SoloRepairLinkState.Escalated,
                faultEscalation ? "GroupUnavailable" : "LinkDeadline", now);
            return BindingApplied(outcome.Group, SoloRepairLinkState.Escalated);
        }

        var satisfiedAt = link.SatisfiedAt ?? (usable ? now : (long?)null);
        if (linkedAt != link.LinkedAt || faultTick != link.FaultTick || satisfiedAt != link.SatisfiedAt)
        {
            Write(transaction, """
                UPDATE solo_repair_dependency
                SET linked_at_utc_ticks = $linked, group_fault_tick = $fault, satisfied_at_utc_ticks = $satisfied
                WHERE group_key = $key AND goal = $goal
                """, key, ("$goal", dependent), ("$linked", linkedAt),
                ("$fault", (object?)faultTick?.ToString("N") ?? DBNull.Value), ("$satisfied", (object?)satisfiedAt ?? DBNull.Value));
            outcome = outcome with { Kind = SoloRepairCheckTransitionKind.Applied };
        }
        return outcome with { Link = SoloRepairLinkState.Linked, Satisfied = usable };
    }

    private static SoloRepairBindingTransitionOutcome ObserveReservation(
        SqliteTransaction transaction, string key, RepairBindingRow group, Guid tick, long now)
    {
        if (group.IntakeTicks.Contains(tick)) return BindingReplay(group.State);
        // The first tick is the anchor, followed by at most ten distinct owning observations.
        Guid[] ticks = [.. group.IntakeTicks, tick];
        Write(transaction, """
            UPDATE solo_repair_group SET intake_ticks = $ticks, reserved_at_utc_ticks = COALESCE(reserved_at_utc_ticks, $now)
            WHERE group_key = $key
            """, key, ("$ticks", JsonSerializer.Serialize(ticks)), ("$now", now));
        if (ticks.Length <= IntakeTickLimit) return BindingApplied(group.State);
        DisposeBinding(transaction, key, SoloRepairGroupState.IntakeEscalated, "IntakeDeadline", now);
        return BindingApplied(SoloRepairGroupState.IntakeEscalated);
    }

    private static void DisposeBinding(
        SqliteTransaction transaction, string key, SoloRepairGroupState state, string detail, long now) =>
        Write(transaction, """
            UPDATE solo_repair_group SET state = $state, disposition_detail = $detail, disposition_at_utc_ticks = $now
            WHERE group_key = $key
            """, key, ("$state", state.ToString()), ("$detail", detail), ("$now", now));

    private static void DisposeBindingLink(SqliteTransaction transaction, string key, string dependent,
        SoloRepairLinkState state, string detail, long now) =>
        Write(transaction, """
            UPDATE solo_repair_dependency SET state = $state, disposition_detail = $detail, disposition_at_utc_ticks = $now
            WHERE group_key = $key AND goal = $goal
            """, key, ("$goal", dependent), ("$state", state.ToString()), ("$detail", detail), ("$now", now));

    private static RepairBindingRow? ReadBinding(SqliteTransaction transaction, string key)
    {
        using var command = SoloBaselineRepairStore.Command(transaction.Connection!, """
            SELECT repair_goal, state, COALESCE(intake_identity, group_key), prior_intakes, intake_ticks,
                bound_at_utc_ticks, validated_at_utc_ticks, disposition_detail, disposition_at_utc_ticks
            FROM solo_repair_group WHERE group_key = $key
            """, ("$key", key));
        command.Transaction = transaction;
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        var goal = row.IsDBNull(0) ? null : row.GetString(0);
        return new(SoloRepairGroup.ReadState(row.IsDBNull(1) ? null : row.GetString(1), goal), goal, row.GetString(2),
            row.IsDBNull(3) ? [] : JsonSerializer.Deserialize<RetiredIntake[]>(row.GetString(3))!,
            row.IsDBNull(4) ? [] : JsonSerializer.Deserialize<Guid[]>(row.GetString(4))!,
            row.IsDBNull(5) ? null : row.GetInt64(5), row.IsDBNull(6) ? null : row.GetInt64(6),
            row.IsDBNull(7) ? null : row.GetString(7), row.IsDBNull(8) ? null : row.GetInt64(8));
    }

    private static RepairBindingLinkRow? ReadBindingLink(SqliteTransaction transaction, string key, string dependent)
    {
        using var command = SoloBaselineRepairStore.Command(transaction.Connection!, """
            SELECT COALESCE(state, 'Linked'), linked_at_utc_ticks, satisfied_at_utc_ticks, group_fault_tick,
                COALESCE(generation, 0), disposition_detail
            FROM solo_repair_dependency WHERE group_key = $key AND goal = $goal
            """, ("$key", key), ("$goal", dependent));
        command.Transaction = transaction;
        using var row = command.ExecuteReader();
        return row.Read() ? new(Enum.Parse<SoloRepairLinkState>(row.GetString(0)), row.IsDBNull(1) ? null : row.GetInt64(1),
            row.IsDBNull(2) ? null : row.GetInt64(2), row.IsDBNull(3) ? null : Guid.ParseExact(row.GetString(3), "N"),
            row.GetInt64(4), row.IsDBNull(5) ? null : row.GetString(5)) : null;
    }

    internal static long ReadLinkGeneration(SqliteTransaction transaction, string key, string dependent) =>
        ReadBindingLink(transaction, key, dependent)?.Generation ?? 0;

    private static SoloRepairBindingTransitionOutcome BindingApplied(SoloRepairGroupState group,
        SoloRepairLinkState link = SoloRepairLinkState.Absent) => new(SoloRepairCheckTransitionKind.Applied, group, link);

    private static SoloRepairBindingTransitionOutcome BindingReplay(SoloRepairGroupState group,
        SoloRepairLinkState link = SoloRepairLinkState.Absent) => new(SoloRepairCheckTransitionKind.Replayed, group, link);

    private static SoloRepairBindingTransitionOutcome BindingRejected(SoloRepairGroupState group,
        SoloRepairBindingRejection rejection, SoloRepairLinkState link = SoloRepairLinkState.Absent) =>
        new(SoloRepairCheckTransitionKind.Rejected, group, link, rejection);

    private static bool IsBindingDisposed(SoloRepairGroupState state) =>
        state is SoloRepairGroupState.IntakeEscalated or SoloRepairGroupState.Retired or SoloRepairGroupState.RepairEscalated;

    private sealed record RetiredIntake(
        string Identity, string? Goal, SoloRepairGroupState State, string? Detail, long? DisposedAt);

    private sealed record RepairBindingRow(SoloRepairGroupState State, string? Goal, string IntakeIdentity,
        RetiredIntake[] PriorIntakes, Guid[] IntakeTicks, long? BoundAt, long? ValidatedAt, string? DispositionDetail,
        long? DispositionAt);

    private sealed record RepairBindingLinkRow(
        SoloRepairLinkState State, long? LinkedAt, long? SatisfiedAt, Guid? FaultTick, long Generation, string? DispositionDetail);

    internal static bool AdmitsLaunch(SoloBaselineRepairStore store, string key, TimeProvider clock)
    {
        using var db = store.Open();
        using var transaction = db.BeginTransaction(deferred: true);
        var row = ReadCheck(transaction, key);
        return row?.Result is null && (row?.ClaimedAt is not { } claimedAt ||
            CheckBudget.Ticks - (clock.GetUtcNow().UtcTicks - claimedAt) >= MinimumLaunchBudget.Ticks);
    }

    internal static SoloRepairCheckTransitionOutcome Apply(
        SoloBaselineRepairStore store, SoloRepairCheckEvent checkEvent, TimeProvider clock)
    {
        using var db = store.Open();
        using var transaction = db.BeginTransaction(deferred: false);
        var outcome = ApplyInTransaction(store, checkEvent, clock.GetUtcNow().UtcTicks, transaction);
        transaction.Commit();
        return outcome;
    }

    internal static SoloRepairAttributionEscalationCheckpoint? ReadAttributionEscalationCheckpoint(
        SoloBaselineRepairStore store, string deliveryKey)
    {
        using var db = store.Open();
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT json_extract(result, '$.AttributionEscalation')
            FROM solo_repair_check WHERE request_key = $key
            """, ("$key", deliveryKey));
        return command.ExecuteScalar() is string checkpoint
            ? JsonSerializer.Deserialize<SoloRepairAttributionEscalationCheckpoint>(checkpoint)
                ?? throw new InvalidOperationException($"Invalid attribution escalation checkpoint {deliveryKey}.")
            : null;
    }

    internal static void RecordAttributionEscalationDelivery(SoloBaselineRepairStore store, string deliveryKey,
        string detail, SoloRepairAttributionEscalationCheckpoint checkpoint)
    {
        using var db = store.Open();
        using var transaction = db.BeginTransaction(deferred: false);
        var acknowledgment = ApplyInTransaction(store, new SoloRepairCheckEvent.AcknowledgeEffect(deliveryKey, detail),
            0, transaction);
        if (acknowledgment.Kind == SoloRepairCheckTransitionKind.Rejected)
            throw new InvalidOperationException($"Solo repair escalation {deliveryKey} acknowledgment rejected: {acknowledgment.Rejection}.");

        // The receipt retains first-delivery evidence. Its checkpoint follows the latest inbox contents.
        if (Write(transaction, """
            UPDATE solo_repair_check SET result = json_set(result, '$.AttributionEscalation', json($checkpoint))
            WHERE request_key = $key
            """, deliveryKey, ("$checkpoint", JsonSerializer.Serialize(checkpoint))) != 1)
            throw new InvalidOperationException($"Attribution escalation checkpoint {deliveryKey} was not recorded.");
        transaction.Commit();
    }

    private static SoloRepairCheckTransitionOutcome ApplyInTransaction(SoloBaselineRepairStore store,
        SoloRepairCheckEvent checkEvent, long now, SqliteTransaction transaction)
    {
        var key = checkEvent.Key;
        var row = ReadCheck(transaction, key);
        var state = row?.State ?? SoloRepairCheckState.Requested;

        if (checkEvent is SoloRepairCheckEvent.AcknowledgeEffect effect)
        {
            if (row is null)
            {
                var receipt = new SoloRepairCheckReceipt("passed", effect.Detail, []);
                Write(transaction, "INSERT INTO solo_repair_check (request_key, result) VALUES ($key, $result)",
                    key, ("$result", JsonSerializer.Serialize(receipt)));
                return Applied(SoloRepairCheckState.CheckCompleted);
            }

            // The effect key is its idempotency identity. Keep the first delivery's detail.
            return row is { ClaimedAt: null, Result: { Outcome: "passed", Proof: null } }
                ? Replayed(state)
                : Rejected(state, SoloRepairCheckRejection.ConflictingEvidence);
        }

        if (row is null)
        {
            if (checkEvent is not SoloRepairCheckEvent.Claim)
                return Rejected(state, SoloRepairCheckRejection.NoClaim);

            Write(transaction, "INSERT INTO solo_repair_check (request_key, claimed_at_utc_ticks) VALUES ($key, $now)",
                key, ("$now", now));
            return Applied(SoloRepairCheckState.Claimed);
        }

        if (checkEvent is SoloRepairCheckEvent.Evidence evidence && !MatchesRequest(store, key, evidence.Receipt))
            return Rejected(state, SoloRepairCheckRejection.RequestMismatch);

        if (row.Result is not null)
            return checkEvent is SoloRepairCheckEvent.Evidence
                ? Rejected(state, SoloRepairCheckRejection.AlreadyCompleted)
                : Replayed(state);

        var isIdenticalStage = checkEvent is SoloRepairCheckEvent.Stage stage && row.StagedJson is not null
            && JsonSerializer.Serialize(stage.Receipt) == JsonSerializer.Serialize(Deserialize(row.StagedJson));
        if (row.ClaimedAt is { } claimedAt && now - claimedAt >= CheckBudget.Ticks)
        {
            var result = row.StagedJson is { } stagedJson && MatchesRequest(store, key, Deserialize(stagedJson))
                ? stagedJson
                : JsonSerializer.Serialize(new SoloRepairCheckReceipt("unresolved",
                    "The Solo repair check reached its 60-minute deadline.", []));
            var terminal = RecordResult(transaction, key, result);
            return checkEvent switch
            {
                SoloRepairCheckEvent.Stage when isIdenticalStage => Replayed(terminal),
                SoloRepairCheckEvent.Evidence => Rejected(terminal, SoloRepairCheckRejection.ExpiredLateExecution),
                _ => Applied(terminal)
            };
        }

        if (checkEvent is SoloRepairCheckEvent.Stage && row.StagedJson is not null && !isIdenticalStage)
            return Rejected(state, SoloRepairCheckRejection.ConflictingEvidence);

        // Legacy claims have no historical time to recover. Persist the first valid observation.
        if (row.ClaimedAt is null)
        {
            Write(transaction, "UPDATE solo_repair_check SET claimed_at_utc_ticks = $now WHERE request_key = $key",
                key, ("$now", now));
            if (checkEvent is SoloRepairCheckEvent.Deadline) return Applied(state);
        }

        return checkEvent switch
        {
            SoloRepairCheckEvent.Claim => Replayed(state),
            SoloRepairCheckEvent.Deadline => Rejected(state, SoloRepairCheckRejection.NotDue),
            SoloRepairCheckEvent.Stage when isIdenticalStage => Replayed(state),
            SoloRepairCheckEvent.Stage incoming => Stage(transaction, key, incoming.Receipt),
            SoloRepairCheckEvent.Complete incoming =>
                Applied(RecordResult(transaction, key, JsonSerializer.Serialize(incoming.Receipt))),
            _ => throw new InvalidOperationException($"Unsupported check event {checkEvent.GetType().Name}.")
        };
    }

    private static bool MatchesRequest(SoloBaselineRepairStore store, string key, SoloRepairCheckReceipt receipt)
    {
        if (receipt.Proof is null) return true;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(store.ResultDirectory(key)));
        try
        {
            return Path.GetFullPath(receipt.Proof.Path).StartsWith(root + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static SoloRepairCheckTransitionOutcome Stage(SqliteTransaction transaction, string key, SoloRepairCheckReceipt receipt)
    {
        Write(transaction, "INSERT INTO solo_repair_check_execution (request_key, result) VALUES ($key, $result)",
            key, ("$result", JsonSerializer.Serialize(receipt)));
        return Applied(SoloRepairCheckState.ExecutionStaged);
    }

    private static SoloRepairCheckState RecordResult(SqliteTransaction transaction, string key, string result)
    {
        if (Write(transaction, "UPDATE solo_repair_check SET result = $result WHERE request_key = $key AND result IS NULL",
            key, ("$result", result)) != 1)
            throw new InvalidOperationException($"Could not record a terminal Solo repair check result for {key}.");
        Write(transaction, "DELETE FROM solo_repair_check_execution WHERE request_key = $key", key);
        return TerminalState(Deserialize(result));
    }

    private static CheckRow? ReadCheck(SqliteTransaction transaction, string key)
    {
        using var command = SoloBaselineRepairStore.Command(transaction.Connection!, """
            SELECT claimed.claimed_at_utc_ticks, claimed.result, staged.result
            FROM solo_repair_check AS claimed
            LEFT JOIN solo_repair_check_execution AS staged ON staged.request_key = claimed.request_key
            WHERE claimed.request_key = $key
            """, ("$key", key));
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new CheckRow(
            reader.IsDBNull(0) ? null : reader.GetInt64(0),
            reader.IsDBNull(1) ? null : Deserialize(reader.GetString(1)),
            reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private static int Write(SqliteTransaction transaction, string sql, string key, params (string, object)[] parameters)
    {
        using var command = SoloBaselineRepairStore.Command(transaction.Connection!, sql, [("$key", key), .. parameters]);
        command.Transaction = transaction;
        return command.ExecuteNonQuery();
    }

    private static SoloRepairCheckReceipt Deserialize(string json) =>
        JsonSerializer.Deserialize<SoloRepairCheckReceipt>(json) ?? throw new JsonException("A Solo repair check receipt is missing.");

    private static SoloRepairCheckState TerminalState(SoloRepairCheckReceipt receipt) =>
        receipt.Outcome == "unresolved" ? SoloRepairCheckState.CheckUnresolved : SoloRepairCheckState.CheckCompleted;

    private static SoloRepairCheckTransitionOutcome Applied(SoloRepairCheckState state) =>
        new(SoloRepairCheckTransitionKind.Applied, state);

    private static SoloRepairCheckTransitionOutcome Replayed(SoloRepairCheckState state) =>
        new(SoloRepairCheckTransitionKind.Replayed, state);

    private static SoloRepairCheckTransitionOutcome Rejected(SoloRepairCheckState state, SoloRepairCheckRejection reason) =>
        new(SoloRepairCheckTransitionKind.Rejected, state, reason);

    private sealed record CheckRow(long? ClaimedAt, SoloRepairCheckReceipt? Result, string? StagedJson)
    {
        internal SoloRepairCheckState State => Result is { } receipt ? TerminalState(receipt) :
            StagedJson is not null ? SoloRepairCheckState.ExecutionStaged : SoloRepairCheckState.Claimed;
    }
}
