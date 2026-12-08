using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record CohortLandingBinding(
    string CohortId, string ReceiptId, string Commit, string? PriorIntegration);

internal static class CohortReceiptEvent
{
    // The existing facade identifies the live receipt by cohort. Explicit requests can pin its id.
    internal sealed record Invalidate(
        string CohortId, AcceptanceCohortInvalidationReason Reason, string Detail, string? ReceiptId = null);
}

internal enum CohortReceiptState { Absent, Passed, Prepared, Finalized, Invalidated, RecoveryEscalated, TerminalOutcome }
internal enum CohortReceiptTransitionKind { Applied, Replayed, Rejected }
internal enum CohortReceiptRejection
{
    None, NoReceipt, ReceiptMismatch, TerminalBinding
}

internal readonly record struct CohortReceiptTransition(
    CohortReceiptTransitionKind Kind,
    CohortReceiptState State,
    CohortReceiptRejection Rejection = CohortReceiptRejection.None,
    AcceptanceCohortReceipt? Receipt = null);

internal static class CohortReceiptTransitions
{
    private sealed record Intent(CohortLandingBinding Binding, string State);

    internal static CohortReceiptTransition Apply(
        CohortAcceptanceStore store, CohortReceiptEvent.Invalidate transition, TimeProvider clock)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = clock.GetUtcNow().ToUniversalTime();
        var receipt = CohortAcceptanceStore.ReadReceipt(connection, transition.CohortId, transaction);
        if (receipt is null)
        {
            return Reject(CohortReceiptState.Absent, CohortReceiptRejection.NoReceipt);
        }

        var intent = ReadIntent(connection, transaction, transition.CohortId);
        var state = ReadState(receipt, intent);
        if (transition.ReceiptId is { } expectedReceiptId && receipt.ReceiptId != expectedReceiptId)
        {
            return Reject(state, CohortReceiptRejection.ReceiptMismatch, receipt);
        }

        var result = ApplyInvalidation(connection, transaction, receipt, intent, state, transition, now);
        transaction.Commit();
        return result;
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

    private static Intent? ReadIntent(
        SqliteConnection connection, SqliteTransaction transaction, string cohortId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT receipt_id, combined_commit_revision, prior_integration_revision, state
            FROM cohort_landing_intents WHERE cohort_id=$cohort;
            """;
        command.Parameters.AddWithValue("$cohort", cohortId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        var binding = new CohortLandingBinding(cohortId, reader.GetString(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2));
        return new Intent(binding, reader.GetString(3));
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
        Intent? intentToInvalidate, AcceptanceCohortInvalidationReason reason, string detail, DateTimeOffset now)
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
            return new(CohortReceiptTransitionKind.Replayed, CohortReceiptState.Invalidated, Receipt: receipt);

        if (intentToInvalidate is not null)
            UpdatePreparedIntent(connection, transaction, intentToInvalidate.Binding, "invalidated", now);

        var updated = CohortAcceptanceStore.ReadReceipt(connection, cohortId, transaction) ??
            throw new InvalidOperationException("Cohort receipt disappeared during invalidation.");
        return new(CohortReceiptTransitionKind.Applied, CohortReceiptState.Invalidated, Receipt: updated);
    }

    private static string InvalidationId(AcceptanceCohortReceipt receipt, AcceptanceCohortInvalidationReason reason)
    {
        var orderedBindings = receipt.Identity.Members.Select((member, ordinal) =>
            $"{ordinal}:{member.GoalId.Value}:{member.BranchRevision}:{member.CandidateRevision}");
        var payload = string.Join('\n', receipt.Identity.Value, reason.ToString(), receipt.Identity.ObservedMainRevision,
            receipt.Identity.CombinedTreeRevision, receipt.Identity.ManifestIdentity, string.Join('\n', orderedBindings));
        return $"cohort-invalidation-v1-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))}";
    }
}
