using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

internal static class FinalizedCohortLandingFixture
{
    internal static int SeedFinalized(
        CohortAcceptanceStore store, AcceptanceCohortReceipt receipt, string commit, string? priorIntegration = null) =>
        SeedIntent(store, receipt, commit, priorIntegration, "finalized");

    internal static void SeedHistoricalPrepared(
        CohortAcceptanceStore store, AcceptanceCohortReceipt receipt, string commit, string? priorIntegration = null) =>
        SeedIntent(store, receipt, commit, priorIntegration, "prepared");

    private static int SeedIntent(
        CohortAcceptanceStore store, AcceptanceCohortReceipt receipt, string commit, string? priorIntegration, string state)
    {
        Assert.True(receipt.HasAuthoritativeLandingEvidence);
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction();
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO cohort_landing_intents
                (cohort_id, receipt_id, combined_commit_revision, prior_integration_revision, state, updated_at)
            VALUES ($cohort, $receipt, $commit, $prior, $state, $updated);
            """;
        insert.Parameters.AddWithValue("$cohort", receipt.Identity.Value);
        insert.Parameters.AddWithValue("$receipt", receipt.ReceiptId);
        insert.Parameters.AddWithValue("$commit", AcceptanceCohortMemberBinding.NormalizeRevision(commit, nameof(commit)));
        insert.Parameters.AddWithValue("$prior", priorIntegration is null ? DBNull.Value :
            AcceptanceCohortMemberBinding.NormalizeRevision(priorIntegration, nameof(priorIntegration)));
        insert.Parameters.AddWithValue("$state", state);
        insert.Parameters.AddWithValue("$updated", receipt.CompletedAt.ToUniversalTime().ToString("O"));
        Assert.Equal(1, insert.ExecuteNonQuery());

        var landedMembers = 0;
        if (state == "finalized")
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE cohort_members SET landed=1 WHERE cohort_id=$cohort;";
            update.Parameters.AddWithValue("$cohort", receipt.Identity.Value);
            landedMembers = update.ExecuteNonQuery();
            Assert.Equal(receipt.Identity.Members.Count, landedMembers);
        }

        transaction.Commit();
        return landedMembers;
    }
}
