using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum StateSchemaColumnSeedKind
{
    ConstantDefault,
    Computed,
    Unknowable
}

internal sealed class StateSchemaColumnSeed
{
    private StateSchemaColumnSeed(
        string table, string column, StateSchemaColumnSeedKind kind,
        string? defaultSql = null, string? reason = null, Action<SqliteConnection>? seed = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        Table = table;
        Column = column;
        Kind = kind;
        DefaultSql = defaultSql;
        Reason = reason;
        Seed = seed;
    }

    internal string Table { get; }
    internal string Column { get; }
    internal StateSchemaColumnSeedKind Kind { get; }
    internal string? DefaultSql { get; }
    internal string? Reason { get; }
    internal Action<SqliteConnection>? Seed { get; }

    internal bool Targets(string table, string column) =>
        SqliteIdentifierEquals(Table, table) && SqliteIdentifierEquals(Column, column);

    internal static StateSchemaColumnSeed ConstantDefault(string table, string column, string defaultSql, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultSql);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(table, column, StateSchemaColumnSeedKind.ConstantDefault, defaultSql: defaultSql, reason: reason);
    }

    // Keep seed logic and helpers with the schema. Read bounded batches and fill only missing values
    // from each row's own data. Setup owns the connection and transaction.
    internal static StateSchemaColumnSeed Computed(string table, string column, Action<SqliteConnection> seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        var method = seed.Method;
        if (!seed.HasSingleTarget || seed.Target is not null || !method.IsStatic ||
            method.ReturnType != typeof(void) ||
            method.GetParameters() is not [{ ParameterType: var parameter }] || parameter != typeof(SqliteConnection) ||
            method.IsDefined(typeof(AsyncStateMachineAttribute), inherit: false))
        {
            throw new ArgumentException("A computed seed must be a single synchronous static method taking a SqliteConnection.", nameof(seed));
        }

        return new(table, column, StateSchemaColumnSeedKind.Computed, seed: seed);
    }

    internal static StateSchemaColumnSeed Unknowable(string table, string column, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(table, column, StateSchemaColumnSeedKind.Unknowable, reason: reason);
    }

    private static bool SqliteIdentifierEquals(string left, string right)
    {
        if (left.Length != right.Length)
            return false;

        // SQLite folds ASCII letters only when comparing identifiers.
        for (var index = 0; index < left.Length; index++)
        {
            var first = left[index];
            var second = right[index];
            if (first == second)
                continue;
            if (!char.IsAscii(first) || !char.IsAscii(second) || char.ToUpperInvariant(first) != char.ToUpperInvariant(second))
                return false;
        }
        return true;
    }
}
