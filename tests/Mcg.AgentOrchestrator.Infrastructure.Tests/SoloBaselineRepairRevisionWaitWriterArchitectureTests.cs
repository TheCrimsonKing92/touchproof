using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.SubscriptionPlanning;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: inspects compiled methods and never invokes the SQL fixtures.
public sealed class SoloBaselineRepairRevisionWaitWriterArchitectureTests
{
    private const BindingFlags DeclaredMembers = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private static readonly IReadOnlyDictionary<ushort, OpCode> Opcodes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static).Where(field => field.FieldType == typeof(OpCode))
        .Select(field => (OpCode)field.GetValue(null)!).ToDictionary(opcode => unchecked((ushort)opcode.Value));

    private const string RevisionWaitTable = """["`\[]?solo_repair_revision_wait["`\]]?""";
    private static readonly Regex WriteSql = new(
        """\b(?:(?:INSERT(?:\s+OR\s+\w+)?|REPLACE)\s+INTO|UPDATE(?:\s+OR\s+\w+)?|DELETE\s+FROM)\s+(?:(?:\w+|"[^"]+"|`[^`]+`|\[[^\]]+\])\s*\.\s*)?"""
        + RevisionWaitTable + @"(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Reserve bare identifiers too, so passing the target to a generic SQL builder is covered.
    private static readonly Regex TableArgument = new(
        "^" + RevisionWaitTable + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    public void Production_revision_wait_row_writes_belong_to_Apply()
    {
        Assert.Equal(new[] { typeof(SoloBaselineRepairTransitions) }, FindProductionWriters(IsRevisionWaitWrite));
    }

    internal static Type[] FindProductionWriters(Func<string, bool> isWrite)
    {
        Assembly[] assemblies =
        [
            typeof(AgentOrchestratorKernel).Assembly, typeof(GoalAcceptanceVerifier).Assembly,
            typeof(SoloBaselineRepairStore).Assembly, typeof(ProviderSmokeTester).Assembly,
            typeof(SubscriptionPlanBuilder).Assembly
        ];
        return FindWriters(assemblies.Distinct().SelectMany(assembly => assembly.GetTypes()), isWrite);
    }

    [Fact]
    public void Guard_finds_the_fixture_writer_but_ignores_the_reader_and_schema_fixture()
    {
        Assert.Equal(new[] { typeof(FixtureWriter) }, FindWriters([typeof(FixtureReader), typeof(FixtureWriter)]));
        Assert.Equal(new[] { typeof(FixtureWriterUsingBuilder) },
            FindWriters([typeof(FixtureReader), typeof(FixtureWriterUsingBuilder)]));
    }

    private static Type[] FindWriters(IEnumerable<Type> types) => FindWriters(types, IsRevisionWaitWrite);

    private static bool IsRevisionWaitWrite(string sql) => WriteSql.IsMatch(sql) || TableArgument.IsMatch(sql);

    internal static Type[] FindWriters(IEnumerable<Type> types, Func<string, bool> isWrite) => types
        .Where(type => type.GetMethods(DeclaredMembers).Cast<MethodBase>()
            .Concat(type.GetConstructors(DeclaredMembers))
            .Concat(type.TypeInitializer is { } initializer ? [initializer] : Array.Empty<MethodBase>())
            .SelectMany(StringOperands).Any(isWrite))
        .Distinct().OrderBy(type => type.FullName, StringComparer.Ordinal).ToArray();

    private static IEnumerable<string> StringOperands(MethodBase method)
    {
        var bytes = method.GetMethodBody()?.GetILAsByteArray();
        if (bytes is null) yield break;
        for (var index = 0; index < bytes.Length;)
        {
            var code = (ushort)bytes[index++];
            if (code == 0xfe) code = (ushort)(0xfe00 | bytes[index++]);
            var operand = Opcodes[code].OperandType;
            if (operand == OperandType.InlineString)
                yield return method.Module.ResolveString(BitConverter.ToInt32(bytes, index));
            index += operand switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(bytes, index),
                OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI or OperandType.InlineMethod
                    or OperandType.InlineSig or OperandType.InlineString or OperandType.InlineTok
                    or OperandType.InlineType or OperandType.ShortInlineR => 4,
                _ => throw new InvalidOperationException($"Unsupported IL operand {operand}")
            };
        }
    }

    private static class FixtureWriter
    {
        internal static int Write(SqliteCommand command)
        {
            command.CommandText = """UPDATE OR REPLACE main."solo_repair_revision_wait" SET missing = 1""";
            return command.ExecuteNonQuery();
        }
    }

    private static class FixtureWriterUsingBuilder
    {
        internal static int Write(SqliteCommand command) => DeleteRows(command, "solo_repair_revision_wait");

        private static int DeleteRows(SqliteCommand command, string table)
        {
            command.CommandText = $"DELETE FROM {table}";
            return command.ExecuteNonQuery();
        }
    }

    private static class FixtureReader
    {
        internal static void PrepareSchema(SqliteCommand command) =>
            command.CommandText = "CREATE TABLE IF NOT EXISTS solo_repair_revision_wait (goal TEXT, missing INTEGER)";

        internal static void Read(SqliteCommand command) =>
            command.CommandText = "SELECT missing FROM solo_repair_revision_wait";
    }
}
