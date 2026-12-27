using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

internal static class SoloRepairReplaySupport
{
    internal static SoloRepairFinding Finding()
    {
        const string first = SoloRepairSample.First;
        var baseline = new string('a', 40);
        return new(new string('b', 40), baseline, baseline, "solo tests", first + "(value: 1)",
            SoloRepairSample.Project, $"Sample.Tests FullyQualifiedName~{first}",
            $"reviewer focused evidence: Sample.Tests FullyQualifiedName~{first}", true, "attempt",
            new("proof.json", "proof-digest"), [new("candidate.trx", "candidate-digest")],
            [new("baseline.trx", "baseline-digest")], null) { LaneEnvironmentVerified = true };
    }

    internal static long Count(string path, string table)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        // Workflow assertions count outstanding and escalated links. Withdrawn rows are audit records.
        command.CommandText = table == "solo_repair_dependency"
            ? "SELECT COUNT(*) FROM solo_repair_dependency WHERE state IS NOT 'Withdrawn'"
            : $"SELECT COUNT(*) FROM {table}";
        return Assert.IsType<long>(command.ExecuteScalar());
    }

    internal static void ExecuteSql(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
