using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class EscapedFailureOutcomeSampleSource
{
    private readonly string runEventStorePath;
    private readonly EscapedFailureLedger ledger;

    private EscapedFailureOutcomeSampleSource(string runEventStorePath)
    {
        this.runEventStorePath = runEventStorePath;
        ledger = new(new SqliteRunEventStore(runEventStorePath, ensureSchema: false));
    }

    internal static EscapedFailureOutcomeSampleSource Open(string runEventStorePath) => new(runEventStorePath);

    internal OutcomeMetricSample Measure(string goalId)
    {
        if (!File.Exists(runEventStorePath))
            return new(null, 0);

        try
        {
            return new(ledger.CountAsync(goalId).GetAwaiter().GetResult(), 1);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new(null, 0);
        }
    }
}
