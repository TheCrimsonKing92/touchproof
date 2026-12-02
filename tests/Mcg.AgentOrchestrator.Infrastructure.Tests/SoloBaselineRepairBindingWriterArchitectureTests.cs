using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using Guard = SoloBaselineRepairRevisionWaitWriterArchitectureTests;

// Parallel-safe: scans compiled methods without running their SQL.
public sealed class SoloBaselineRepairBindingWriterArchitectureTests
{
    private const string BindingTable = """["`\[]?solo_repair_(?:group|dependency)["`\]]?""";
    private static readonly Regex WriteSql = new(
        """\b(?:(?:INSERT(?:\s+OR\s+\w+)?|REPLACE)\s+INTO|UPDATE(?:\s+OR\s+\w+)?|DELETE\s+FROM)\s+(?:(?:\w+|"[^"]+"|`[^`]+`|\[[^\]]+\])\s*\.\s*)?"""
        + BindingTable + @"(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TableArgument = new(
        "^" + BindingTable + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    public void Production_binding_row_writes_belong_to_Apply() =>
        Assert.Equal(new[] { typeof(SoloBaselineRepairTransitions) }, Guard.FindProductionWriters(IsBindingWrite));

    [Fact]
    public void Guard_detects_group_and_dependency_writers_and_ignores_schema_and_readers()
    {
        Assert.Equal(new[] { typeof(GroupWriter) }, Guard.FindWriters([typeof(GroupWriter), typeof(Reader)], IsBindingWrite));
        Assert.Equal(new[] { typeof(DependencyWriter) },
            Guard.FindWriters([typeof(DependencyWriter), typeof(Reader)], IsBindingWrite));
        Assert.Equal(new[] { typeof(BuilderWriter) }, Guard.FindWriters([typeof(BuilderWriter), typeof(Reader)], IsBindingWrite));
    }

    private static bool IsBindingWrite(string sql) => WriteSql.IsMatch(sql) || TableArgument.IsMatch(sql);

    private static class GroupWriter
    {
        internal static void Prepare(SqliteCommand command) =>
            command.CommandText = """UPDATE OR REPLACE main."solo_repair_group" SET repair_goal = NULL""";
    }

    private static class DependencyWriter
    {
        internal static void Prepare(SqliteCommand command) =>
            command.CommandText = "INSERT INTO [solo_repair_dependency] (goal, group_key) VALUES ('dep', 'group')";
    }

    private static class BuilderWriter
    {
        internal static void Prepare(SqliteCommand command) => DeleteRows(command, "solo_repair_dependency");

        private static void DeleteRows(SqliteCommand command, string table) => command.CommandText = $"DELETE FROM {table}";
    }

    private static class Reader
    {
        internal static void PrepareSchema(SqliteCommand command) =>
            command.CommandText = "ALTER TABLE solo_repair_group ADD COLUMN state TEXT";

        internal static void PrepareInspection(SqliteCommand command) =>
            command.CommandText = "SELECT name FROM pragma_table_info('solo_repair_group')";

        internal static void PrepareRead(SqliteCommand command) =>
            command.CommandText = "SELECT group_key FROM solo_repair_dependency";
    }
}
