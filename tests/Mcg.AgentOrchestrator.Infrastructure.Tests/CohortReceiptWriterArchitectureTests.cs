using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.SubscriptionPlanning;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: inspects compiled methods without invoking the SQL fixtures.
public sealed class CohortReceiptWriterArchitectureTests
{
    private const BindingFlags DeclaredMembers = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private static readonly IReadOnlyDictionary<ushort, OpCode> Opcodes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static).Where(field => field.FieldType == typeof(OpCode))
        .Select(field => (OpCode)field.GetValue(null)!).ToDictionary(opcode => unchecked((ushort)opcode.Value));

    private const string Table = """["`\[]?cohort_(?:landing_intents|invalidations)["`\]]?""";
    private static readonly Regex WriteSql = new(
        """\b(?:(?:INSERT(?:\s+OR\s+\w+)?|REPLACE)\s+INTO|UPDATE(?:\s+OR\s+\w+)?|DELETE\s+FROM)\s+(?:(?:\w+|"[^"]+"|`[^`]+`|\[[^\]]+\])\s*\.\s*)?"""
        + Table + @"(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TableArgument = new(
        "^" + Table + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    [Fact]
    public void Production_landing_intent_and_invalidation_writes_belong_to_Apply()
    {
        Assembly[] assemblies =
        [
            typeof(AgentOrchestratorKernel).Assembly, typeof(GoalAcceptanceVerifier).Assembly,
            typeof(CohortAcceptanceStore).Assembly, typeof(ProviderSmokeTester).Assembly,
            typeof(SubscriptionPlanBuilder).Assembly
        ];
        Assert.Equal(new[] { typeof(CohortReceiptTransitions) },
            FindWriters(assemblies.Distinct().SelectMany(assembly => assembly.GetTypes())));
    }

    [Theory]
    [InlineData(typeof(FixtureWriter))]
    [InlineData(typeof(FixtureWriterUsingBuilder))]
    public void Guard_finds_a_second_writer_and_ignores_schema_and_reads(Type secondWriter)
    {
        Assert.Equal(
            new[] { typeof(CohortReceiptTransitions), secondWriter }.OrderBy(type => type.FullName, StringComparer.Ordinal),
            FindWriters([typeof(CohortReceiptTransitions), typeof(CohortAcceptanceStoreSetup), typeof(FixtureReader), secondWriter]));
    }

    private static Type[] FindWriters(IEnumerable<Type> types) => types
        .Where(type => type.GetMethods(DeclaredMembers).Cast<MethodBase>()
            .Concat(type.GetConstructors(DeclaredMembers))
            .Concat(type.TypeInitializer is { } initializer ? [initializer] : Array.Empty<MethodBase>())
            .Any(WritesTargetRows))
        .Distinct().OrderBy(type => type.FullName, StringComparer.Ordinal).ToArray();

    private static bool WritesTargetRows(MethodBase method)
    {
        var bytes = method.GetMethodBody()?.GetILAsByteArray();
        if (bytes is null)
            return false;

        for (var index = 0; index < bytes.Length;)
        {
            var code = (ushort)bytes[index++];
            if (code == 0xfe)
                code = (ushort)(0xfe00 | bytes[index++]);
            var operand = Opcodes[code].OperandType;
            if (operand == OperandType.InlineString)
            {
                var sql = method.Module.ResolveString(BitConverter.ToInt32(bytes, index));
                if (WriteSql.IsMatch(sql) ||
                    (TableArgument.IsMatch(sql) && !IsSchemaColumnArgument(method, bytes, index + sizeof(int))))
                    return true;
            }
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
        return false;
    }

    private static bool IsSchemaColumnArgument(MethodBase method, byte[] bytes, int offset)
    {
        // The next two operands must be the column and definition strings, followed by the exact DDL helper.
        const int instructionSize = 1 + sizeof(int);
        if (method.DeclaringType != typeof(CohortAcceptanceStoreSetup) ||
            offset + 3 * instructionSize > bytes.Length ||
            bytes[offset] != OpCodes.Ldstr.Value ||
            bytes[offset + instructionSize] != OpCodes.Ldstr.Value ||
            bytes[offset + 2 * instructionSize] != OpCodes.Call.Value)
            return false;

        var target = method.Module.ResolveMethod(BitConverter.ToInt32(bytes, offset + 2 * instructionSize + 1));
        return target is MethodInfo { Name: "EnsureColumn", IsPrivate: true, IsStatic: true } helper &&
            helper.DeclaringType == typeof(CohortAcceptanceStoreSetup) && helper.ReturnType == typeof(void) &&
            helper.GetParameters().Select(parameter => parameter.ParameterType)
                .SequenceEqual([typeof(SqliteConnection), typeof(string), typeof(string), typeof(string)]);
    }

    private static class FixtureWriter
    {
        internal static void Write(SqliteCommand command) =>
            command.CommandText = """UPDATE OR REPLACE main."cohort_landing_intents" SET state='prepared';""";
    }

    private static class FixtureWriterUsingBuilder
    {
        internal static string Write() => DeleteRows("cohort_invalidations");

        private static string DeleteRows(string table) => $"DELETE FROM {table};";
    }

    private static class FixtureReader
    {
        internal static void PrepareSchema(SqliteCommand command) =>
            command.CommandText = "CREATE TABLE IF NOT EXISTS cohort_invalidations (cohort_id TEXT);";

        internal static void Read(SqliteCommand command) =>
            command.CommandText = "SELECT cohort_id FROM cohort_landing_intents;";
    }
}
