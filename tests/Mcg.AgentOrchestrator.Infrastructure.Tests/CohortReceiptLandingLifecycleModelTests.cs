using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case creates a private SQLite file and clock.
public sealed class CohortReceiptLandingLifecycleModelTests
{
    [Fact]
    public void M2_documents_finalized_history_and_current_invalidation()
    {
        var m2 = ReadM2();
        var rows = m2.Split('\n');
        Assert.Contains("Finalized `cohort_landing_intents` rows remain as read-only history", m2, StringComparison.Ordinal);
        Assert.Contains(rows, row => row.StartsWith("| Finalized |", StringComparison.Ordinal) &&
            row.Contains("finalized intent retained", StringComparison.Ordinal) &&
            row.Contains("CohortAcceptanceStore.InvalidateLanding", StringComparison.Ordinal));
        Assert.Contains(rows, row => row.Contains("| Process restart | Same durable state |", StringComparison.Ordinal));
        var followUp = Assert.Single(ReadDocument().Split('\n'),
            row => row.StartsWith("2. **Cohort receipts and invalidations.**", StringComparison.Ordinal));
        Assert.Contains("pending", followUp, StringComparison.OrdinalIgnoreCase);
        Assert.All(new[] { "attribution", "reprojection", "suppression", "fairness" },
            slice => Assert.Contains(slice, followUp, StringComparison.OrdinalIgnoreCase));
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
        Receipt = Store.SaveGateReceipt(new AcceptanceCohortReceipt(
            "live-receipt", _fixture.Identity, AcceptanceCohortGateOutcome.Passed, Clock.GetUtcNow(),
            1, [], GateExitCode: 0, GateTestResultPaths: _fixture.Trx().TestResultPaths, ValidForLanding: true));
        Assert.True(Receipt.HasAuthoritativeLandingEvidence);
    }

    internal ManualClock Clock { get; } = new(CohortNormalizedFixture.Now);
    internal CohortAcceptanceStore Store { get; }
    internal AcceptanceCohortReceipt Receipt { get; }

    internal CohortReceiptTransition Apply(CohortReceiptEvent.Invalidate transition) =>
        CohortReceiptTransitions.Apply(Store, transition, Clock);

    internal (string Intent, string Invalidations, bool HasLandingEvidence) Snapshot() =>
        (ReadRows("SELECT * FROM cohort_landing_intents WHERE cohort_id=$cohort;"),
         ReadRows("SELECT * FROM cohort_invalidations WHERE cohort_id=$cohort ORDER BY invalidation_id;"),
         Store.TryReadReceipt(Receipt.Identity.Value)!.HasAuthoritativeLandingEvidence);

    private string ReadRows(string sql)
    {
        using var connection = Store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$cohort", Receipt.Identity.Value);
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
