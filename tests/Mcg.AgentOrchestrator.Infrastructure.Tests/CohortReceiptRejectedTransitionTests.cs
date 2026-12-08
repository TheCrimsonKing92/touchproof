using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case creates a private SQLite file and clock.
public sealed class CohortReceiptRejectedTransitionTests
{
    [Fact]
    public void Invalidation_for_a_different_receipt_rejects_the_request()
    {
        using var db = new CohortReceiptTestDatabase();
        AssertRejectedWithoutWrites(db, Invalidate(db, "stale-receipt"), CohortReceiptRejection.ReceiptMismatch);
    }

    [Fact]
    public void Invalidation_with_a_stale_prepared_binding_rejects_the_request()
    {
        using var db = new CohortReceiptTestDatabase();
        FinalizedCohortLandingFixture.SeedHistoricalPrepared(db.Store, db.Receipt, new string('e', 40));
        using (var connection = db.Store.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE cohort_landing_intents SET receipt_id='stale-receipt' WHERE cohort_id=$cohort;";
            command.Parameters.AddWithValue("$cohort", db.Receipt.Identity.Value);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        AssertRejectedWithoutWrites(db, Invalidate(db, db.Receipt.ReceiptId), CohortReceiptRejection.ReceiptMismatch);
    }

    [Fact]
    public void Invalidation_without_an_intent_is_durable_and_replays()
    {
        using var db = new CohortReceiptTestDatabase();
        var invalidate = Invalidate(db, db.Receipt.ReceiptId);
        Assert.Equal(CohortReceiptTransitionKind.Applied, db.Apply(invalidate).Kind);
        var invalidated = db.Snapshot();
        Assert.Equal("[]", invalidated.Intent);
        Assert.NotEqual("[]", invalidated.Invalidations);
        Assert.False(invalidated.HasLandingEvidence);
        db.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(CohortReceiptTransitionKind.Replayed, db.Apply(invalidate).Kind);
        Assert.Equal(invalidated, db.Snapshot());
    }

    private static CohortReceiptEvent.Invalidate Invalidate(CohortReceiptTestDatabase db, string receiptId) =>
        new(db.Receipt.Identity.Value, AcceptanceCohortInvalidationReason.BindingChanged, "fixture invalidation", receiptId);

    private static void AssertRejectedWithoutWrites(
        CohortReceiptTestDatabase db, CohortReceiptEvent.Invalidate transition, CohortReceiptRejection rejection)
    {
        var before = db.Snapshot();
        var result = db.Apply(transition);
        Assert.Equal(CohortReceiptTransitionKind.Rejected, result.Kind);
        Assert.Equal(rejection, result.Rejection);
        Assert.Equal(before, db.Snapshot());
    }
}
