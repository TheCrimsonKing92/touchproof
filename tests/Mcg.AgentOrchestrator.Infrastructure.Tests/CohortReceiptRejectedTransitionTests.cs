using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case creates a private SQLite file and clock.
public sealed class CohortReceiptRejectedTransitionTests
{
    [Theory]
    [InlineData("Finalized")]
    [InlineData("Invalidated")]
    [InlineData("InvalidatedWithoutIntent")]
    [InlineData("RecoveryEscalated")]
    public void Prepare_and_deadline_reject_terminal_bindings_without_writes(string terminal)
    {
        using var db = new CohortReceiptTestDatabase();
        if (terminal != "InvalidatedWithoutIntent")
            db.Prepare();

        db.Clock.Advance(TimeSpan.FromMinutes(30));
        CohortReceiptEvent seal = terminal switch
        {
            "Finalized" => new CohortReceiptEvent.CompleteEffects(db.Binding.CohortId, db.Binding.ReceiptId),
            "RecoveryEscalated" => Deadline(db, CohortRefRestoration.Unproved),
            _ => Invalidate(db, db.Binding.ReceiptId)
        };
        var sealedBinding = db.Apply(seal);
        Assert.Equal(CohortReceiptTransitionKind.Applied, sealedBinding.Kind);
        Assert.Equal(terminal == "InvalidatedWithoutIntent" ? "Invalidated" : terminal, sealedBinding.State.ToString());

        AssertRejectedWithoutWrites(db, new CohortReceiptEvent.Prepare(db.Binding), CohortReceiptRejection.TerminalBinding);
        AssertRejectedWithoutWrites(db, Deadline(db, CohortRefRestoration.Proved), CohortReceiptRejection.TerminalBinding);
        if (terminal != "Finalized")
        {
            Assert.False(db.Snapshot().HasLandingEvidence);
            var complete = new CohortReceiptEvent.CompleteEffects(db.Binding.CohortId, db.Binding.ReceiptId);
            AssertRejectedWithoutWrites(db, complete, terminal == "InvalidatedWithoutIntent"
                ? CohortReceiptRejection.NoPreparedIntent
                : CohortReceiptRejection.TerminalBinding);
        }
    }

    [Fact]
    public void Invalidation_for_a_different_receipt_rejects_the_request()
    {
        using var db = new CohortReceiptTestDatabase();
        db.Prepare();
        AssertRejectedWithoutWrites(db, Invalidate(db, "stale-receipt"), CohortReceiptRejection.ReceiptMismatch);
        AssertRejectedWithoutWrites(db, new CohortReceiptEvent.RecoveryInvalidate(
            db.Binding.CohortId, "stale-receipt", db.Binding, CohortRefRestoration.Proved), CohortReceiptRejection.ReceiptMismatch);
    }

    [Fact]
    public void Invalidation_with_a_stale_prepared_binding_rejects_the_request()
    {
        using var db = new CohortReceiptTestDatabase();
        db.Prepare();
        using (var connection = db.Store.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE cohort_landing_intents SET receipt_id='stale-receipt' WHERE cohort_id=$cohort;";
            command.Parameters.AddWithValue("$cohort", db.Binding.CohortId);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        AssertRejectedWithoutWrites(db, Invalidate(db, db.Binding.ReceiptId), CohortReceiptRejection.ReceiptMismatch);
        AssertRejectedWithoutWrites(db, new CohortReceiptEvent.CompleteEffects(
            db.Binding.CohortId, db.Binding.ReceiptId), CohortReceiptRejection.ReceiptMismatch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Complete_effects_requires_the_exact_prepared_intent(bool prepared)
    {
        using var db = new CohortReceiptTestDatabase();
        if (prepared)
            db.Prepare();
        var complete = new CohortReceiptEvent.CompleteEffects(
            db.Binding.CohortId, prepared ? "wrong-receipt" : db.Binding.ReceiptId);
        AssertRejectedWithoutWrites(db, complete,
            prepared ? CohortReceiptRejection.ReceiptMismatch : CohortReceiptRejection.NoPreparedIntent);
    }

    [Fact]
    public void Prepare_rejects_a_conflicting_commit_or_prior_integration_revision()
    {
        using var db = new CohortReceiptTestDatabase();
        db.Prepare();
        AssertRejectedWithoutWrites(db, new CohortReceiptEvent.Prepare(
            db.Binding with { Commit = new string('f', 40) }), CohortReceiptRejection.ConflictingIntent);
        AssertRejectedWithoutWrites(db, new CohortReceiptEvent.Prepare(
            db.Binding with { PriorIntegration = null }), CohortReceiptRejection.ConflictingIntent);
    }

    [Fact]
    public void Expired_preparation_retry_cannot_authorize_ref_moves()
    {
        using var db = new CohortReceiptTestDatabase();
        db.Prepare();
        db.Clock.Advance(TimeSpan.FromMinutes(30));
        AssertRejectedWithoutWrites(db, new CohortReceiptEvent.Prepare(db.Binding), CohortReceiptRejection.Expired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Invalidation_without_an_intent_is_durable_and_replays(bool recovery)
    {
        using var db = new CohortReceiptTestDatabase();
        CohortReceiptEvent invalidate = recovery
            ? new CohortReceiptEvent.RecoveryInvalidate(
                db.Binding.CohortId, db.Binding.ReceiptId, null, CohortRefRestoration.NotApplicable)
            : Invalidate(db, db.Binding.ReceiptId);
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
        new(db.Binding.CohortId, AcceptanceCohortInvalidationReason.BindingChanged, "fixture invalidation", receiptId);

    private static CohortReceiptEvent.Deadline Deadline(CohortReceiptTestDatabase db, CohortRefRestoration restoration) =>
        new(db.Binding.CohortId, db.Binding.ReceiptId, db.Binding, restoration);

    private static void AssertRejectedWithoutWrites(
        CohortReceiptTestDatabase db, CohortReceiptEvent transition, CohortReceiptRejection rejection)
    {
        var before = db.Snapshot();
        var result = db.Apply(transition);
        Assert.Equal(CohortReceiptTransitionKind.Rejected, result.Kind);
        Assert.Equal(rejection, result.Rejection);
        Assert.Equal(before, db.Snapshot());
    }
}
