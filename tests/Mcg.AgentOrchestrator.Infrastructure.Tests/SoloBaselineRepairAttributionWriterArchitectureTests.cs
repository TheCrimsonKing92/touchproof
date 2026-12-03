using System.Reflection;
using Mcg.AgentOrchestrator.App.SubscriptionPlanning;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class SoloBaselineRepairAttributionWriterArchitectureTests
{
    private const string TablePattern = """["`\[]?solo_repair_attribution_wait["`\]]?""";

    [Fact]
    public void Production_attribution_row_writes_belong_to_Apply()
    {
        Assembly[] assemblies =
        [
            typeof(AgentOrchestratorKernel).Assembly, typeof(GoalAcceptanceVerifier).Assembly,
            typeof(SoloBaselineRepairStore).Assembly, typeof(ProviderSmokeTester).Assembly,
            typeof(SubscriptionPlanBuilder).Assembly
        ];
        Assert.Equal(new[] { typeof(SoloBaselineRepairTransitions) },
            SoloBaselineRepairCheckWriterArchitectureTests.FindWriters(assemblies.SelectMany(assembly => assembly.GetTypes()), TablePattern));
    }

    [Fact]
    public void Guard_detects_writes_in_sql_and_table_arguments_and_accepts_schema_and_reads()
    {
        Assert.Equal(new[] { typeof(FixtureWriter) },
            SoloBaselineRepairCheckWriterArchitectureTests.FindWriters([typeof(FixtureReader), typeof(FixtureWriter)], TablePattern));
        Assert.Equal(new[] { typeof(FixtureWriterUsingBuilder) },
            SoloBaselineRepairCheckWriterArchitectureTests.FindWriters([typeof(FixtureReader), typeof(FixtureWriterUsingBuilder)], TablePattern));
    }

    private static class FixtureWriter
    {
        internal static int Write(SqliteCommand command)
        {
            command.CommandText = """UPDATE OR REPLACE main."solo_repair_attribution_wait" SET state = 'fixture'""";
            return command.ExecuteNonQuery();
        }
    }

    private static class FixtureWriterUsingBuilder
    {
        internal static int Write(SqliteCommand command) => DeleteRows(command, "solo_repair_attribution_wait");

        private static int DeleteRows(SqliteCommand command, string table)
        {
            command.CommandText = $"DELETE FROM {table}";
            return command.ExecuteNonQuery();
        }
    }

    private static class FixtureReader
    {
        internal static void PrepareSchema(SqliteCommand command) =>
            command.CommandText = "CREATE TABLE IF NOT EXISTS solo_repair_attribution_wait (state TEXT)";

        internal static void Read(SqliteCommand command) =>
            command.CommandText = "SELECT state FROM solo_repair_attribution_wait";
    }
}
