using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case creates a private SQLite file and clock.
public sealed class CohortReceiptLandingLifecycleModelTests
{
    [Fact]
    public void Passed_prepares_and_replays_without_resetting_preparation_time()
    {
        using var db = new CohortReceiptTestDatabase();
        db.Clock.Advance(TimeSpan.FromMinutes(29));
        var prepare = new CohortReceiptEvent.Prepare(db.Binding);
        AssertExit("Passed", db.Apply(prepare), CohortReceiptTransitionKind.Applied, "Prepared");
        var prepared = db.Snapshot();
        Assert.Contains(JsonSerializer.Serialize(db.Clock.GetUtcNow().ToString("O")), prepared.Intent);

        // The receipt's Passed budget has expired, but the newly Prepared budget is still open.
        db.Clock.Advance(TimeSpan.FromMinutes(1));
        AssertExit("Passed", db.Apply(prepare), CohortReceiptTransitionKind.Replayed, "Prepared");
        Assert.Equal(prepared, db.Snapshot());
    }

    [Fact]
    public void Passed_deadline_invalidates_at_thirty_minutes_without_creating_intent()
    {
        using var db = new CohortReceiptTestDatabase();
        var deadline = new CohortReceiptEvent.Deadline(db.Binding.CohortId, db.Binding.ReceiptId);
        var passed = db.Snapshot();
        db.Clock.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromTicks(1));
        AssertRejected(db.Apply(deadline), CohortReceiptRejection.NotDue);
        Assert.Equal(passed, db.Snapshot());

        db.Clock.Advance(TimeSpan.FromTicks(1));
        AssertExit("Passed", db.Apply(deadline), CohortReceiptTransitionKind.Applied, "Invalidated");
        var invalidated = db.Snapshot();
        Assert.Equal("[]", invalidated.Intent);
        Assert.NotEqual(passed.Invalidations, invalidated.Invalidations);
        Assert.False(invalidated.HasLandingEvidence);
        AssertRejected(db.Apply(deadline), CohortReceiptRejection.TerminalBinding);
        Assert.Equal(invalidated, db.Snapshot());
    }

    [Fact]
    public void Recovery_discovers_expired_passed_receipts_without_an_intent()
    {
        using var db = new CohortReceiptTestDatabase();
        db.Clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Empty(db.Store.RecoverPreparedLandings(db.Root, TrunkBranchName.Default));
        Assert.Equal(AcceptanceCohortInvalidationReason.LandingStateChanged,
            db.Store.TryReadReceipt(db.Binding.CohortId)?.Invalidation?.Reason);
        var stored = db.Snapshot();
        Assert.Equal("[]", stored.Intent);
        Assert.False(stored.HasLandingEvidence);
    }

    [Fact]
    public void Prepare_at_passed_deadline_records_invalidation_and_denies_preparation()
    {
        using var db = new CohortReceiptTestDatabase();
        db.Clock.Advance(TimeSpan.FromMinutes(30));
        var result = db.Apply(new CohortReceiptEvent.Prepare(db.Binding));
        AssertRejected(result, CohortReceiptRejection.Expired);
        Assert.Equal(CohortReceiptState.Invalidated, result.State);
        var stored = db.Snapshot();
        Assert.Equal("[]", stored.Intent);
        Assert.NotEqual("[]", stored.Invalidations);
        Assert.False(stored.HasLandingEvidence);
    }

    [Fact]
    public void Prepared_completed_effects_finalize_and_replay_even_after_deadline()
    {
        using var db = new CohortReceiptTestDatabase();
        db.Prepare();
        db.Clock.Advance(TimeSpan.FromMinutes(30));
        var deadline = new CohortReceiptEvent.Deadline(
            db.Binding.CohortId, db.Binding.ReceiptId, db.Binding, CohortRefRestoration.CommitReachable);
        var prepared = db.Snapshot();
        AssertRejected(db.Apply(deadline), CohortReceiptRejection.EffectsLanded);
        Assert.Equal(prepared, db.Snapshot());
        var complete = new CohortReceiptEvent.CompleteEffects(db.Binding.CohortId, db.Binding.ReceiptId);

        AssertExit("Prepared", db.Apply(complete), CohortReceiptTransitionKind.Applied, "Finalized");
        var finalized = db.Snapshot();
        Assert.Contains("finalized", finalized.Intent);
        AssertExit("Prepared", db.Apply(complete), CohortReceiptTransitionKind.Replayed, "Finalized");
        Assert.Equal(finalized, db.Snapshot());
    }

    [Theory]
    [InlineData(true, "Invalidated")]
    [InlineData(false, "RecoveryEscalated")]
    public void Prepared_deadline_uses_preparation_time_and_observed_ref_restoration(bool restored, string exit)
    {
        using var db = new CohortReceiptTestDatabase();
        db.Clock.Advance(TimeSpan.FromMinutes(20));
        db.Prepare();
        var prepared = db.Snapshot();
        var deadline = new CohortReceiptEvent.Deadline(db.Binding.CohortId, db.Binding.ReceiptId, db.Binding,
            restored ? CohortRefRestoration.Proved : CohortRefRestoration.Unproved);

        db.Clock.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromTicks(1));
        AssertRejected(db.Apply(deadline), CohortReceiptRejection.NotDue);
        Assert.Equal(prepared, db.Snapshot());
        db.Clock.Advance(TimeSpan.FromTicks(1));
        AssertExit("Prepared", db.Apply(deadline), CohortReceiptTransitionKind.Applied, exit);

        var disposed = db.Snapshot();
        Assert.False(disposed.HasLandingEvidence);
        Assert.NotEqual(prepared.Invalidations, disposed.Invalidations);
        if (restored)
            Assert.Contains("invalidated", disposed.Intent);
        else
            Assert.Equal(prepared.Intent, disposed.Intent);
        AssertRejected(db.Apply(deadline), CohortReceiptRejection.TerminalBinding);
        Assert.Equal(disposed, db.Snapshot());
    }

    [Fact]
    public void M2_documents_the_enforced_writer_the_landing_bound_and_pending_slices()
    {
        var m2 = ReadM2();
        var rows = m2.Split('\n');
        Assert.Contains(rows, row => row.StartsWith("| Passed |", StringComparison.Ordinal) &&
            row.Contains("Prepared |") && row.Contains("CohortReceiptTransitions.Apply") &&
            row.Contains("Current") && row.Contains("30 minutes from receipt completion"));
        Assert.Contains(rows, row => row.StartsWith("| Passed or Prepared |", StringComparison.Ordinal) &&
            row.Contains("| Invalidated |") && row.Contains("CohortReceiptTransitions.Apply") && row.Contains("Current"));
        Assert.Contains(rows, row => row.StartsWith("| Prepared |", StringComparison.Ordinal) &&
            row.Contains("RecoveryEscalated") && row.Contains("CohortReceiptTransitions.Apply") &&
            row.Contains("Current") && row.Contains("30 minutes from preparation"));
        Assert.Contains(rows, row => row.Contains("LegacySchemaUpgrade") &&
            row.Contains("CohortReceiptTransitions.Apply") && row.Contains("Current"));
        Assert.Equal(TimeSpan.FromMinutes(30), CohortReceiptTransitions.LandingDispositionBudget);
        var followUp = Assert.Single(ReadDocument().Split('\n'),
            row => row.StartsWith("2. **Cohort receipts and invalidations.**", StringComparison.Ordinal));
        Assert.Contains("pending", followUp, StringComparison.OrdinalIgnoreCase);
        Assert.All(new[] { "attribution", "reprojection", "suppression", "fairness" },
            slice => Assert.Contains(slice, followUp, StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertExit(
        string from, CohortReceiptTransition result, CohortReceiptTransitionKind kind, string exit)
    {
        var states = Regex.Match(ReadM2(), @"Absent is idle\. (.+?) are non-terminal\. (.+?) are terminal for the attempt\.");
        Assert.True(states.Success, "M2 must declare non-terminal and terminal states.");
        Assert.Contains(from, Regex.Matches(states.Groups[1].Value, @"\w+").Select(match => match.Value));
        Assert.Contains(exit, Regex.Matches(states.Groups[exit == "Prepared" ? 1 : 2].Value, @"\w+").Select(match => match.Value));
        Assert.Equal(kind, result.Kind);
        Assert.Equal(exit, result.State.ToString());
    }

    private static void AssertRejected(CohortReceiptTransition result, CohortReceiptRejection rejection)
    {
        Assert.Equal(CohortReceiptTransitionKind.Rejected, result.Kind);
        Assert.Equal(rejection, result.Rejection);
    }

    private static string ReadDocument() =>
        File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md"));

    private static string ReadM2()
    {
        var document = ReadDocument();
        var start = document.IndexOf("## M2.", StringComparison.Ordinal);
        var end = document.IndexOf("## M3.", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "Expected the M2 section before M3.");
        return document[start..end];
    }
}

internal sealed class CohortReceiptTestDatabase : IDisposable
{
    private readonly CohortNormalizedFixture _fixture = new();

    internal CohortReceiptTestDatabase()
    {
        Store = new CohortAcceptanceStore(_fixture.StorePath, Clock);
        var receipt = Store.SaveGateReceipt(new AcceptanceCohortReceipt(
            "live-receipt", _fixture.Identity, AcceptanceCohortGateOutcome.Passed, Clock.GetUtcNow(),
            1, [], GateExitCode: 0, GateTestResultPaths: _fixture.Trx().TestResultPaths, ValidForLanding: true));
        Assert.True(receipt.HasAuthoritativeLandingEvidence);
        Binding = new CohortLandingBinding(receipt.Identity.Value, receipt.ReceiptId, new string('e', 40), new string('a', 40));
    }

    internal string Root => _fixture.Root;
    internal ManualClock Clock { get; } = new(CohortNormalizedFixture.Now);
    internal CohortAcceptanceStore Store { get; }
    internal CohortLandingBinding Binding { get; }

    internal CohortReceiptTransition Apply(CohortReceiptEvent transition) =>
        CohortReceiptTransitions.Apply(Store, transition, Clock);

    internal void Prepare() =>
        Assert.Equal(CohortReceiptTransitionKind.Applied, Apply(new CohortReceiptEvent.Prepare(Binding)).Kind);

    internal (string Intent, string Invalidations, bool HasLandingEvidence) Snapshot() =>
        (ReadRows("SELECT * FROM cohort_landing_intents WHERE cohort_id=$cohort;"),
         ReadRows("SELECT * FROM cohort_invalidations WHERE cohort_id=$cohort ORDER BY invalidation_id;"),
         Store.TryReadReceipt(Binding.CohortId)!.HasAuthoritativeLandingEvidence);

    private string ReadRows(string sql)
    {
        using var connection = Store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$cohort", Binding.CohortId);
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
        {
            var row = new object?[reader.FieldCount];
            for (var column = 0; column < row.Length; column++)
                row[column] = reader.IsDBNull(column) ? null : reader.GetValue(column);
            rows.Add(row);
        }
        return JsonSerializer.Serialize(rows);
    }

    public void Dispose() => _fixture.Dispose();

    internal sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan elapsed) => now += elapsed;
    }
}
