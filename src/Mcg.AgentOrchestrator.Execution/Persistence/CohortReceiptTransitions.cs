using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record CohortLandingBinding(
    string CohortId, string ReceiptId, string Commit, string? PriorIntegration);

internal abstract record CohortReceiptEvent
{
    internal abstract record ForReceipt(string CohortId, string ReceiptId) : CohortReceiptEvent;

    internal sealed record Prepare(CohortLandingBinding Binding)
        : ForReceipt(Binding.CohortId, Binding.ReceiptId);

    // The existing facade identifies the live receipt by cohort. Explicit requests can pin its id.
    internal sealed record Invalidate(
        string CohortId, AcceptanceCohortInvalidationReason Reason, string Detail, string? ReceiptId = null)
        : CohortReceiptEvent;

    // Callers report completed effects only after the tested commit reached the landing branch.
    internal sealed record CompleteEffects(string CohortId, string ReceiptId) : ForReceipt(CohortId, ReceiptId);

    internal sealed record RecoveryInvalidate(
        string CohortId, string ReceiptId, CohortLandingBinding? Binding, CohortRefRestoration Restoration)
        : ForReceipt(CohortId, ReceiptId);

    internal sealed record Deadline(
        string CohortId, string ReceiptId, CohortLandingBinding? Binding = null,
        CohortRefRestoration Restoration = CohortRefRestoration.NotApplicable)
        : ForReceipt(CohortId, ReceiptId);

    internal sealed record LegacySchemaUpgrade : CohortReceiptEvent;
}

internal enum CohortRefRestoration { NotApplicable, Proved, Unproved, CommitReachable, EvidenceUnavailable }
internal enum CohortReceiptState { Absent, Passed, Prepared, Finalized, Invalidated, RecoveryEscalated, TerminalOutcome }
internal enum CohortReceiptTransitionKind { Applied, Replayed, Rejected }
internal enum CohortReceiptRejection
{
    None, NoReceipt, ReceiptMismatch, NoLandingEvidence, ConflictingIntent,
    TerminalBinding, NotDue, Expired, NoPreparedIntent, EffectsLanded, RestorationRequired
}

internal readonly record struct CohortReceiptTransition(
    CohortReceiptTransitionKind Kind,
    CohortReceiptState State,
    CohortReceiptRejection Rejection = CohortReceiptRejection.None,
    AcceptanceCohortReceipt? Receipt = null);

internal static class CohortReceiptTransitions
{
    internal static readonly TimeSpan LandingDispositionBudget = TimeSpan.FromMinutes(30);

    private sealed record Intent(CohortLandingBinding Binding, string State, DateTimeOffset? PreparedAt);

    internal static CohortReceiptTransition Apply(
        CohortAcceptanceStore store, CohortReceiptEvent transition, TimeProvider clock)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = clock.GetUtcNow().ToUniversalTime();
        if (transition is CohortReceiptEvent.LegacySchemaUpgrade)
        {
            var changed = InvalidateLegacyIntents(connection, transaction, now);
            transaction.Commit();
            return new(changed ? CohortReceiptTransitionKind.Applied : CohortReceiptTransitionKind.Replayed,
                CohortReceiptState.Invalidated);
        }

        var (cohortId, expectedReceiptId) = transition switch
        {
            CohortReceiptEvent.ForReceipt bound => (bound.CohortId, bound.ReceiptId),
            CohortReceiptEvent.Invalidate invalidate => (invalidate.CohortId, invalidate.ReceiptId),
            _ => throw new ArgumentOutOfRangeException(nameof(transition))
        };
        var receipt = CohortAcceptanceStore.ReadReceipt(connection, cohortId, transaction);
        if (receipt is null)
        {
            return Reject(CohortReceiptState.Absent, CohortReceiptRejection.NoReceipt);
        }

        var intent = ReadIntent(connection, transaction, cohortId);
        var state = ReadState(receipt, intent);
        if (expectedReceiptId is not null && receipt.ReceiptId != expectedReceiptId)
        {
            return Reject(state, CohortReceiptRejection.ReceiptMismatch, receipt);
        }

        var result = transition switch
        {
            CohortReceiptEvent.Prepare prepare => ApplyPrepare(connection, transaction, receipt, intent, state, prepare, now),
            CohortReceiptEvent.Invalidate invalidate => ApplyInvalidation(connection, transaction, receipt, intent, state, invalidate, now),
            CohortReceiptEvent.CompleteEffects => ApplyCompletion(connection, transaction, receipt, intent, state, now),
            CohortReceiptEvent.RecoveryInvalidate recovery => ApplyRecovery(connection, transaction, receipt, intent, state, recovery, now),
            CohortReceiptEvent.Deadline deadline => ApplyDeadline(connection, transaction, receipt, intent, state, deadline, now),
            _ => throw new ArgumentOutOfRangeException(nameof(transition))
        };
        transaction.Commit();
        return result;
    }

    private static CohortReceiptTransition ApplyPrepare(
        SqliteConnection connection, SqliteTransaction transaction, AcceptanceCohortReceipt receipt,
        Intent? intent, CohortReceiptState state, CohortReceiptEvent.Prepare prepare, DateTimeOffset now)
    {
        if (IsClosed(state))
            return Reject(state, CohortReceiptRejection.TerminalBinding, receipt);
        if (intent is null ? state != CohortReceiptState.Passed : !receipt.HasAuthoritativeLandingEvidence)
            return Reject(state, CohortReceiptRejection.NoLandingEvidence, receipt);

        if (intent is not null)
        {
            if (IsDue(intent.PreparedAt, now))
                return Reject(state, CohortReceiptRejection.Expired, receipt);
            if (intent.Binding != prepare.Binding)
                return Reject(state, CohortReceiptRejection.ConflictingIntent, receipt);
            return new(CohortReceiptTransitionKind.Replayed, state, Receipt: receipt);
        }

        if (IsDue(receipt.CompletedAt, now))
        {
            var expired = RecordDisposition(connection, transaction, receipt, null,
                AcceptanceCohortInvalidationReason.LandingStateChanged, PassedDeadlineDetail, now);
            return expired with
            {
                Kind = CohortReceiptTransitionKind.Rejected,
                Rejection = CohortReceiptRejection.Expired
            };
        }

        InsertIntent(connection, transaction, prepare.Binding, now);
        return new(CohortReceiptTransitionKind.Applied, CohortReceiptState.Prepared, Receipt: receipt);
    }

    private static CohortReceiptTransition ApplyInvalidation(
        SqliteConnection connection, SqliteTransaction transaction, AcceptanceCohortReceipt receipt,
        Intent? intent, CohortReceiptState state, CohortReceiptEvent.Invalidate invalidate, DateTimeOffset now)
    {
        if (state == CohortReceiptState.RecoveryEscalated)
            return Reject(state, CohortReceiptRejection.TerminalBinding, receipt);
        if (intent is not null && intent.Binding.ReceiptId != receipt.ReceiptId)
            return Reject(state, CohortReceiptRejection.ReceiptMismatch, receipt);

        // An explicit invalidation can withdraw evidence for a completed landing.
        // Preserve the finalized intent as the record of the effects that already ran.
        return RecordDisposition(connection, transaction, receipt,
            state == CohortReceiptState.Prepared ? intent : null, invalidate.Reason, invalidate.Detail, now);
    }

    private static CohortReceiptTransition ApplyCompletion(
        SqliteConnection connection, SqliteTransaction transaction, AcceptanceCohortReceipt receipt,
        Intent? intent, CohortReceiptState state, DateTimeOffset now)
    {
        if (intent is null)
            return Reject(state, CohortReceiptRejection.NoPreparedIntent, receipt);
        if (intent.Binding.ReceiptId != receipt.ReceiptId)
            return Reject(state, CohortReceiptRejection.ReceiptMismatch, receipt);
        if (state is CohortReceiptState.Invalidated or CohortReceiptState.RecoveryEscalated)
            return Reject(state, CohortReceiptRejection.TerminalBinding, receipt);
        if (!receipt.HasAuthoritativeLandingEvidence)
            return Reject(state, CohortReceiptRejection.NoLandingEvidence, receipt);
        if (state == CohortReceiptState.Finalized)
            return new(CohortReceiptTransitionKind.Replayed, state, Receipt: receipt);

        UpdatePreparedIntent(connection, transaction, intent.Binding, "finalized", now);
        return new(CohortReceiptTransitionKind.Applied, CohortReceiptState.Finalized, Receipt: receipt);
    }

    private static CohortReceiptTransition ApplyRecovery(
        SqliteConnection connection, SqliteTransaction transaction, AcceptanceCohortReceipt receipt,
        Intent? intent, CohortReceiptState state, CohortReceiptEvent.RecoveryInvalidate recovery, DateTimeOffset now)
    {
        if (state == CohortReceiptState.Finalized)
            return Reject(state, CohortReceiptRejection.TerminalBinding, receipt);
        if (intent is null)
        {
            if (recovery.Binding is not null)
                return Reject(state, CohortReceiptRejection.NoPreparedIntent, receipt);
            if (recovery.Restoration != CohortRefRestoration.NotApplicable)
                return Reject(state, CohortReceiptRejection.RestorationRequired, receipt);
            return RecordDisposition(connection, transaction, receipt, null,
                AcceptanceCohortInvalidationReason.RecoveryEvidenceUnavailable,
                "Cohort landing receipt invalidated during recovery without a prepared intent.", now);
        }
        if (intent.Binding != recovery.Binding)
        {
            return Reject(state, CohortReceiptRejection.ConflictingIntent, receipt);
        }

        if (state == CohortReceiptState.RecoveryEscalated)
        {
            return recovery.Restoration == CohortRefRestoration.Unproved &&
                receipt.Invalidation?.Detail == RecoveryEscalatedDetail
                ? new(CohortReceiptTransitionKind.Replayed, state, Receipt: receipt)
                : Reject(state, CohortReceiptRejection.TerminalBinding, receipt);
        }

        if (state == CohortReceiptState.Invalidated)
        {
            var reason = recovery.Restoration switch
            {
                CohortRefRestoration.Proved => AcceptanceCohortInvalidationReason.LandingStateChanged,
                CohortRefRestoration.EvidenceUnavailable => AcceptanceCohortInvalidationReason.RecoveryEvidenceUnavailable,
                _ => (AcceptanceCohortInvalidationReason?)null
            };
            return reason is { } recordedReason && HasInvalidation(connection, transaction, receipt, recordedReason)
                ? new(CohortReceiptTransitionKind.Replayed, state, Receipt: receipt)
                : Reject(state, CohortReceiptRejection.TerminalBinding, receipt);
        }

        if (recovery.Restoration == CohortRefRestoration.EvidenceUnavailable &&
            (intent.Binding.ReceiptId != receipt.ReceiptId || !receipt.HasAuthoritativeLandingEvidence))
        {
            return RecordDisposition(connection, transaction, receipt, intent,
                AcceptanceCohortInvalidationReason.RecoveryEvidenceUnavailable,
                "Prepared cohort landing no longer has its exact authoritative receipt evidence.", now);
        }

        if (intent.Binding.ReceiptId != receipt.ReceiptId)
            return Reject(state, CohortReceiptRejection.ReceiptMismatch, receipt);
        return DisposePrepared(connection, transaction, receipt, intent, recovery.Restoration, now, deadlineOnly: false);
    }

    private static CohortReceiptTransition ApplyDeadline(
        SqliteConnection connection, SqliteTransaction transaction, AcceptanceCohortReceipt receipt,
        Intent? intent, CohortReceiptState state, CohortReceiptEvent.Deadline deadline, DateTimeOffset now)
    {
        if (IsClosed(state))
            return Reject(state, CohortReceiptRejection.TerminalBinding, receipt);
        if (state == CohortReceiptState.TerminalOutcome || (intent is not null && !receipt.HasAuthoritativeLandingEvidence))
            return Reject(state, CohortReceiptRejection.NoLandingEvidence, receipt);
        if (intent is null)
        {
            if (deadline.Binding is not null || deadline.Restoration != CohortRefRestoration.NotApplicable)
                return Reject(state, CohortReceiptRejection.NoPreparedIntent, receipt);
            if (!IsDue(receipt.CompletedAt, now))
                return Reject(state, CohortReceiptRejection.NotDue, receipt);
            return RecordDisposition(connection, transaction, receipt, null,
                AcceptanceCohortInvalidationReason.LandingStateChanged, PassedDeadlineDetail, now);
        }

        if (intent.Binding.ReceiptId != receipt.ReceiptId)
            return Reject(state, CohortReceiptRejection.ReceiptMismatch, receipt);
        if (intent.Binding != deadline.Binding)
            return Reject(state, CohortReceiptRejection.ConflictingIntent, receipt);
        return DisposePrepared(connection, transaction, receipt, intent, deadline.Restoration, now, deadlineOnly: true);
    }

    private const string PassedDeadlineDetail = "Passed cohort receipt exceeded its 30-minute landing disposition deadline.";
    private const string RecoveryEscalatedDetail =
        "RecoveryEscalated: Prepared cohort landing exceeded its 30-minute deadline and integration rollback failed.";

    private static CohortReceiptTransition DisposePrepared(
        SqliteConnection connection, SqliteTransaction transaction, AcceptanceCohortReceipt receipt,
        Intent intent, CohortRefRestoration restoration, DateTimeOffset now, bool deadlineOnly)
    {
        if (restoration == CohortRefRestoration.CommitReachable)
            return Reject(CohortReceiptState.Prepared, CohortReceiptRejection.EffectsLanded, receipt);

        var due = IsDue(intent.PreparedAt, now);
        if (!due && (deadlineOnly || restoration == CohortRefRestoration.Unproved))
            return Reject(CohortReceiptState.Prepared, CohortReceiptRejection.NotDue, receipt);

        return restoration switch
        {
            CohortRefRestoration.Proved => RecordDisposition(connection, transaction, receipt, intent,
                AcceptanceCohortInvalidationReason.LandingStateChanged, due
                    ? "Prepared cohort landing exceeded its 30-minute deadline and integration was safely restored or already clear."
                    : "Interrupted cohort landing integration was safely restored or already clear.", now),
            CohortRefRestoration.Unproved => RecordDisposition(connection, transaction, receipt, null,
                AcceptanceCohortInvalidationReason.RecoveryEvidenceUnavailable,
                RecoveryEscalatedDetail, now, CohortReceiptState.RecoveryEscalated),
            _ => Reject(CohortReceiptState.Prepared, CohortReceiptRejection.RestorationRequired, receipt)
        };
    }

    internal static bool IsDue(DateTimeOffset? anchor, DateTimeOffset now) =>
        anchor is null || now - anchor.Value >= LandingDispositionBudget;

    private static bool IsClosed(CohortReceiptState state) =>
        state is CohortReceiptState.Finalized or CohortReceiptState.Invalidated or CohortReceiptState.RecoveryEscalated;

    private static CohortReceiptTransition Reject(
        CohortReceiptState state, CohortReceiptRejection rejection, AcceptanceCohortReceipt? receipt = null) =>
        new(CohortReceiptTransitionKind.Rejected, state, rejection, receipt);

    private static CohortReceiptState ReadState(AcceptanceCohortReceipt receipt, Intent? intent) =>
        intent?.State switch
        {
            "finalized" when receipt.Invalidation is not null => CohortReceiptState.Invalidated,
            "finalized" => CohortReceiptState.Finalized,
            "invalidated" => CohortReceiptState.Invalidated,
            "prepared" => receipt.Invalidation is null ? CohortReceiptState.Prepared : CohortReceiptState.RecoveryEscalated,
            null when receipt.Invalidation is not null => CohortReceiptState.Invalidated,
            null when receipt.HasAuthoritativeLandingEvidence => CohortReceiptState.Passed,
            null => CohortReceiptState.TerminalOutcome,
            _ => throw new InvalidDataException($"Unknown cohort landing state '{intent.State}'.")
        };

    internal static (CohortLandingBinding Binding, DateTimeOffset? PreparedAt)? ReadPreparedLanding(
        CohortAcceptanceStore store, string cohortId, string receiptId)
    {
        using var connection = store.Open();
        var intent = ReadIntent(connection, null, cohortId, preparedOnly: true);
        return intent is not null && intent.Binding.ReceiptId == receiptId
            ? (intent.Binding, intent.PreparedAt)
            : null;
    }

    private static Intent? ReadIntent(
        SqliteConnection connection, SqliteTransaction? transaction, string cohortId, bool preparedOnly = false)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT receipt_id, combined_commit_revision, prior_integration_revision, state, updated_at
            FROM cohort_landing_intents WHERE cohort_id=$cohort AND
                ($preparedOnly=0 OR (state='prepared' AND NOT EXISTS
                    (SELECT 1 FROM cohort_invalidations WHERE cohort_id=$cohort)));
            """;
        command.Parameters.AddWithValue("$cohort", cohortId);
        command.Parameters.AddWithValue("$preparedOnly", preparedOnly);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        var binding = new CohortLandingBinding(cohortId, reader.GetString(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2));
        var parsed = DateTimeOffset.TryParse(reader.GetString(4), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var updatedAt);
        return new Intent(binding, reader.GetString(3), parsed ? updatedAt : null);
    }

    private static void InsertIntent(
        SqliteConnection connection, SqliteTransaction transaction, CohortLandingBinding binding, DateTimeOffset now)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO cohort_landing_intents(
                cohort_id, receipt_id, combined_commit_revision, prior_integration_revision, state, updated_at)
            VALUES ($cohort, $receipt, $commit, $prior, 'prepared', $now);
            """;
        BindIntent(command, binding, now);
        command.ExecuteNonQuery();
    }

    private static void UpdatePreparedIntent(
        SqliteConnection connection, SqliteTransaction transaction, CohortLandingBinding binding,
        string state, DateTimeOffset now)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE cohort_landing_intents SET state=$state, updated_at=$now
            WHERE cohort_id=$cohort AND receipt_id=$receipt AND state='prepared'
              AND combined_commit_revision=$commit AND prior_integration_revision IS $prior;
            """;
        BindIntent(command, binding, now);
        command.Parameters.AddWithValue("$state", state);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException($"Cohort landing intent could not transition to '{state}'.");
    }

    private static void BindIntent(SqliteCommand command, CohortLandingBinding binding, DateTimeOffset now)
    {
        command.Parameters.AddWithValue("$cohort", binding.CohortId);
        command.Parameters.AddWithValue("$receipt", binding.ReceiptId);
        command.Parameters.AddWithValue("$commit", binding.Commit);
        command.Parameters.AddWithValue("$prior", (object?)binding.PriorIntegration ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
    }

    private static CohortReceiptTransition RecordDisposition(
        SqliteConnection connection, SqliteTransaction transaction, AcceptanceCohortReceipt receipt,
        Intent? intentToInvalidate, AcceptanceCohortInvalidationReason reason, string detail, DateTimeOffset now,
        CohortReceiptState state = CohortReceiptState.Invalidated)
    {
        var cohortId = receipt.Identity.Value;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO cohort_invalidations(
                invalidation_id, cohort_id, reason, detail, invalidated_at,
                observed_main_revision, combined_tree_revision, manifest_identity, ordered_member_bindings_json)
            VALUES ($id, $cohort, $reason, $detail, $at, $main, $tree, $manifest, $members)
            ON CONFLICT(invalidation_id) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$id", InvalidationId(receipt, reason));
        command.Parameters.AddWithValue("$cohort", cohortId);
        command.Parameters.AddWithValue("$reason", reason.ToString());
        command.Parameters.AddWithValue("$detail", detail.Length <= 1024 ? detail : detail[..1024]);
        command.Parameters.AddWithValue("$at", now.ToString("O"));
        command.Parameters.AddWithValue("$main", receipt.Identity.ObservedMainRevision);
        command.Parameters.AddWithValue("$tree", receipt.Identity.CombinedTreeRevision);
        command.Parameters.AddWithValue("$manifest", receipt.Identity.ManifestIdentity);
        command.Parameters.AddWithValue("$members", JsonSerializer.Serialize(receipt.Identity.Members));
        if (command.ExecuteNonQuery() == 0)
            return new(CohortReceiptTransitionKind.Replayed, state, Receipt: receipt);

        if (intentToInvalidate is not null)
            UpdatePreparedIntent(connection, transaction, intentToInvalidate.Binding, "invalidated", now);

        var updated = CohortAcceptanceStore.ReadReceipt(connection, cohortId, transaction) ??
            throw new InvalidOperationException("Cohort receipt disappeared during invalidation.");
        return new(CohortReceiptTransitionKind.Applied, state, Receipt: updated);
    }

    private static bool HasInvalidation(
        SqliteConnection connection, SqliteTransaction transaction, AcceptanceCohortReceipt receipt,
        AcceptanceCohortInvalidationReason reason)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM cohort_invalidations WHERE invalidation_id=$id;";
        command.Parameters.AddWithValue("$id", InvalidationId(receipt, reason));
        return command.ExecuteScalar() is not null;
    }

    private static string InvalidationId(AcceptanceCohortReceipt receipt, AcceptanceCohortInvalidationReason reason)
    {
        var orderedBindings = receipt.Identity.Members.Select((member, ordinal) =>
            $"{ordinal}:{member.GoalId.Value}:{member.BranchRevision}:{member.CandidateRevision}");
        var payload = string.Join('\n', receipt.Identity.Value, reason.ToString(), receipt.Identity.ObservedMainRevision,
            receipt.Identity.CombinedTreeRevision, receipt.Identity.ManifestIdentity, string.Join('\n', orderedBindings));
        return $"cohort-invalidation-v1-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))}";
    }

    private static bool InvalidateLegacyIntents(
        SqliteConnection connection, SqliteTransaction transaction, DateTimeOffset now)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE cohort_landing_intents
            SET state='invalidated', updated_at=$now
            WHERE cohort_id NOT LIKE 'cohort-v2-%' AND state='prepared';
            """;
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        return command.ExecuteNonQuery() > 0;
    }
}
