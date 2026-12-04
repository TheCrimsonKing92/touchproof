using System.Text.RegularExpressions;

internal static partial class StateSchemaStatementClassifier
{
    private static readonly HashSet<string> ColumnConstraints = new(StringComparer.OrdinalIgnoreCase)
    {
        "AS", "CHECK", "COLLATE", "CONSTRAINT", "DEFAULT", "GENERATED", "NOT", "NULL",
        "PRIMARY", "REFERENCES", "UNIQUE"
    };

    internal static bool IsExpand(string statement)
    {
        // SQLite's legacy trace prefixes nested SQL from pragma_table_info(...) with "-- ".
        if (NestedTableInfoTrace().IsMatch(statement))
            return true;

        var tokens = Tokenize(statement);
        if (tokens.Length == 0 || tokens.Contains(";"))
            return false;

        var position = 0;
        if (Take(tokens, ref position, "SELECT"))
            return position < tokens.Length;
        if (Take(tokens, ref position, "PRAGMA"))
            return Take(tokens, ref position, "table_info") && Take(tokens, ref position, "(") &&
                (TakeIdentifier(tokens, ref position) || TakeMatching(tokens, ref position, StringLiteral())) &&
                Take(tokens, ref position, ")") && position == tokens.Length;

        if (Take(tokens, ref position, "CREATE"))
        {
            var index = Take(tokens, ref position, "INDEX");
            if (!index && !Take(tokens, ref position, "TABLE"))
                return false;
            if (!Take(tokens, ref position, "IF") || !Take(tokens, ref position, "NOT") ||
                !Take(tokens, ref position, "EXISTS") || !TakeQualifiedIdentifier(tokens, ref position))
                return false;
            if (index && (!Take(tokens, ref position, "ON") || !TakeIdentifier(tokens, ref position)))
                return false;
            if (!TakeParenthesized(tokens, ref position))
                return false;
            return position == tokens.Length ||
                (index && Take(tokens, ref position, "WHERE") && position < tokens.Length);
        }

        return TryReadAddedColumn(tokens, out _, out _, out _);
    }

    internal static bool TryReadAddedColumn(string statement, out string table, out string column, out string? defaultLiteral) =>
        TryReadAddedColumn(Tokenize(statement), out table, out column, out defaultLiteral);

    private static bool TryReadAddedColumn(string[] tokens, out string table, out string column, out string? defaultLiteral)
    {
        table = column = "";
        defaultLiteral = null;
        var position = 0;
        if (!Take(tokens, ref position, "ALTER") || !Take(tokens, ref position, "TABLE") ||
            !TakeQualifiedIdentifier(tokens, ref position))
        {
            return false;
        }

        var tableToken = tokens[position - 1];
        if (!Take(tokens, ref position, "ADD"))
            return false;
        Take(tokens, ref position, "COLUMN");
        if (!TakeIdentifier(tokens, ref position))
            return false;
        var columnToken = tokens[position - 1];
        if (!IsCompatibleColumn(tokens, ref position, out defaultLiteral))
            return false;

        table = UnquoteIdentifier(tableToken);
        column = UnquoteIdentifier(columnToken);
        return true;
    }

    private static string[] Tokenize(string statement)
    {
        var tokens = SqlToken().Matches(statement).Select(match => match.Value)
            .Where(token => !token.StartsWith("--", StringComparison.Ordinal) &&
                            !token.StartsWith("/*", StringComparison.Ordinal))
            .ToArray();
        return tokens.Length > 0 && tokens[^1] == ";" ? tokens[..^1] : tokens;
    }

    private static string UnquoteIdentifier(string token) => token[0] switch
    {
        '"' => token[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal),
        '`' => token[1..^1].Replace("``", "`", StringComparison.Ordinal),
        '[' => token[1..^1],
        _ => token
    };

    private static bool IsCompatibleColumn(string[] tokens, ref int position, out string? defaultLiteral)
    {
        defaultLiteral = null;
        var startOfType = position;
        while (position < tokens.Length && !ColumnConstraints.Contains(tokens[position]) &&
               TakeIdentifier(tokens, ref position))
        {
        }

        if (position > startOfType && Take(tokens, ref position, "("))
        {
            if (!TakeNumber(tokens, ref position) ||
                (Take(tokens, ref position, ",") && !TakeNumber(tokens, ref position)) ||
                !Take(tokens, ref position, ")"))
                return false;
        }

        var notNull = false;
        var hasDefault = false;
        while (position < tokens.Length)
        {
            if (Take(tokens, ref position, "NOT"))
            {
                if (!Take(tokens, ref position, "NULL"))
                    return false;
                notNull = true;
            }
            else if (Take(tokens, ref position, "NULL"))
            {
                continue;
            }
            else if (Take(tokens, ref position, "COLLATE"))
            {
                if (!TakeIdentifier(tokens, ref position))
                    return false;
            }
            else if (Take(tokens, ref position, "DEFAULT"))
            {
                if (hasDefault || !TakeConstant(tokens, ref position, out defaultLiteral))
                    return false;
                hasDefault = true;
            }
            else
            {
                return false;
            }
        }
        return !notNull || defaultLiteral is not null;
    }

    private static bool TakeConstant(string[] tokens, ref int position, out string? literal)
    {
        literal = null;
        var opening = position;
        while (Take(tokens, ref position, "("))
        {
        }
        var parentheses = position - opening;
        var start = position;
        if (!Take(tokens, ref position, "NULL"))
        {
            if (!TakeMatching(tokens, ref position, StringLiteral()) && !TakeNumber(tokens, ref position))
                return false;
            literal = string.Concat(tokens[start..position]);
        }
        for (var i = 0; i < parentheses; i++)
        {
            if (!Take(tokens, ref position, ")"))
                return false;
        }
        return true;
    }

    private static bool TakeParenthesized(string[] tokens, ref int position)
    {
        if (!Take(tokens, ref position, "("))
            return false;
        var depth = 1;
        while (position < tokens.Length)
        {
            if (Take(tokens, ref position, "("))
                depth++;
            else if (Take(tokens, ref position, ")"))
            {
                if (--depth == 0)
                    return true;
            }
            else
                position++;
        }
        return false;
    }

    private static bool TakeQualifiedIdentifier(string[] tokens, ref int position) =>
        TakeIdentifier(tokens, ref position) &&
        (!Take(tokens, ref position, ".") || TakeIdentifier(tokens, ref position));

    private static bool TakeIdentifier(string[] tokens, ref int position) =>
        TakeMatching(tokens, ref position, Identifier());

    private static bool TakeNumber(string[] tokens, ref int position)
    {
        if (!Take(tokens, ref position, "+"))
            Take(tokens, ref position, "-");
        return TakeMatching(tokens, ref position, Number());
    }

    private static bool TakeMatching(string[] tokens, ref int position, Regex regex)
    {
        if (position == tokens.Length || !regex.IsMatch(tokens[position]))
            return false;
        position++;
        return true;
    }

    private static bool Take(string[] tokens, ref int position, string expected)
    {
        if (position == tokens.Length || !tokens[position].Equals(expected, StringComparison.OrdinalIgnoreCase))
            return false;
        position++;
        return true;
    }

    private const string IdentifierPattern = """(?:[\p{L}_][\p{L}\p{N}_$]*|"(?:""|[^"])*"|`(?:``|[^`])*`|\[[^\]]*\])""";
    private const string NumberPattern = """(?:0[xX][0-9a-fA-F]+|(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?)""";
    private const string StringPattern = """(?:[xX]'(?:[0-9a-fA-F]{2})*'|'(?:''|[^'])*')""";

    [GeneratedRegex("""\A-- PRAGMA table_info='(?:''|[^'\r\n])*'\z""")]
    private static partial Regex NestedTableInfoTrace();

    [GeneratedRegex("""--[^\r\n]*|/\*[\s\S]*?\*/|""" + StringPattern + "|" + NumberPattern + "|" + IdentifierPattern + """|\S""")]
    private static partial Regex SqlToken();

    [GeneratedRegex("^(?:" + IdentifierPattern + ")$")]
    private static partial Regex Identifier();

    [GeneratedRegex("^(?:" + NumberPattern + ")$")]
    private static partial Regex Number();

    [GeneratedRegex("^(?:" + StringPattern + ")$")]
    private static partial Regex StringLiteral();
}
