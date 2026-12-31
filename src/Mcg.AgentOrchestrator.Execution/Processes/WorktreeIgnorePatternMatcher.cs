using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class WorktreeIgnorePatternMatcher
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly WorktreeIgnorePatternCache Cache = new(4096);
    private readonly Regex pattern;
    private readonly bool ignoreCase;

    private WorktreeIgnorePatternMatcher(Regex pattern, bool ignoreCase)
    {
        this.pattern = pattern;
        this.ignoreCase = ignoreCase;
    }

    internal static bool TryCompile(string line, bool ignoreCase,
        [NotNullWhen(true)] out WorktreeIgnorePatternMatcher? matcher, [NotNullWhen(false)] out string? reason)
        => Cache.TryCompile(line, ignoreCase, out matcher, out reason);

    internal static bool CompileUncached(string line, bool ignoreCase,
        [NotNullWhen(true)] out WorktreeIgnorePatternMatcher? matcher, [NotNullWhen(false)] out string? reason)
    {
        matcher = null;
        reason = null;
        var translated = new StringBuilder(@"\A");
        for (var i = 0; i < line.Length; i++)
        {
            var character = line[i];
            string? problem;
            switch (character)
            {
                case '*':
                    if (!AppendAsterisk(line, ref i, translated))
                    {
                        reason = "unsupported double asterisk";
                        return false;
                    }
                    continue;
                case '?':
                    translated.Append("[^/]");
                    continue;
                case '[':
                    problem = AppendCharacterClass(line, ref i, ignoreCase, translated);
                    break;
                case '\\':
                    problem = EscapeProblem(line, i);
                    if (problem is null) translated.Append(Regex.Escape(line[++i].ToString()));
                    break;
                default:
                    problem = char.IsAscii(character) ? null : "non-ASCII character";
                    if (problem is null)
                        translated.Append(Regex.Escape((ignoreCase ? FoldAscii(character) : character).ToString()));
                    break;
            }
            if (problem is not null)
            {
                reason = $"unsupported ignore pattern: {problem}";
                return false;
            }
        }
        translated.Append(@"\z");
        matcher = new(new Regex(translated.ToString(), RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            ignoreCase);
        return true;
    }

    internal bool IsMatch(string relative)
    {
        if (ignoreCase)
            relative = string.Create(relative.Length, relative, static (buffer, source) =>
            {
                for (var i = 0; i < buffer.Length; i++) buffer[i] = FoldAscii(source[i]);
            });
        // Each wildcard or class consumes a UTF-8 byte, including in non-ASCII names.
        if (relative.Any(c => !char.IsAscii(c))) relative = Encoding.Latin1.GetString(Utf8.GetBytes(relative));
        return pattern.IsMatch(relative);
    }

    private static bool AppendAsterisk(string line, ref int index, StringBuilder translated)
    {
        if (index + 1 == line.Length || line[index + 1] != '*')
        {
            translated.Append("[^/]*");
            return true;
        }
        if (index > 0 && line[index - 1] != '/') return false;
        index++;
        if (index + 1 == line.Length && index > 1)
        {
            translated.Append(".+");
            return true;
        }
        if (index + 1 == line.Length || line[index + 1] != '/') return false;
        index++;
        translated.Append("(?:[^/]+/)*");
        return true;
    }

    private static string? EscapeProblem(string line, int index)
    {
        if (index + 1 == line.Length) return "trailing backslash";
        var escaped = line[index + 1];
        if (!char.IsAscii(escaped)) return "non-ASCII character after backslash";
        if (escaped == '/') return "escaped slash";
        if (char.IsAsciiLetterOrDigit(escaped)) return "escaped letter or digit";
        return null;
    }

    private static string? AppendCharacterClass(string line, ref int index, bool ignoreCase, StringBuilder translated)
    {
        translated.Append('[');
        if (++index < line.Length && line[index] is '!' or '^')
        {
            translated.Append("^/");
            index++;
        }

        // The first member may be ']', even in a negated class.
        while (index < line.Length)
        {
            var member = line[index];
            var escaped = member == '\\';
            if (escaped)
            {
                if (++index == line.Length) return "unterminated character class with trailing backslash";
                member = line[index];
                if (member != ']') return "escape inside character class";
            }
            if (!char.IsAscii(member)) return "non-ASCII character in character class";
            if (member == '/') return "slash in character class";
            if (member == '[' && index + 1 < line.Length && line[index + 1] is ':' or '.' or '=')
                return "named character class or POSIX bracket construct";

            if (index + 2 < line.Length && line[index + 1] == '-' && line[index + 2] != ']')
            {
                var last = line[index + 2];
                if (escaped || last == '\\') return "escape inside character class range";
                var problem = AppendRange(member, last, ignoreCase, translated);
                if (problem is not null) return problem;
                index += 2;
                if (index + 2 < line.Length && line[index + 1] == '-' && line[index + 2] != ']')
                    return "hyphen after range";
            }
            else
            {
                if (ignoreCase && char.IsAsciiLetterUpper(member)) return "uppercase class member under ignorecase";
                AppendClassByte(translated, member);
            }

            if (++index < line.Length && line[index] == ']')
            {
                translated.Append(']');
                return null;
            }
        }
        return "unterminated character class";
    }

    private static string? AppendRange(char first, char last, bool ignoreCase, StringBuilder translated)
    {
        if (!char.IsAscii(last)) return "non-ASCII character in character class range";
        if (first == '-' || last == '-') return "ambiguous range hyphen";
        var firstKind = RangeKind(first);
        var lastKind = RangeKind(last);
        if (firstKind == '\0' || lastKind == '\0') return "range endpoints must be ASCII letters or digits";
        if (firstKind != lastKind) return "mixed-kind range endpoints";
        if (first > last) return "descending range";

        if (ignoreCase)
        {
            first = FoldAscii(first);
            last = FoldAscii(last);
        }
        AppendClassByte(translated, first);
        translated.Append('-');
        AppendClassByte(translated, last);
        return null;
    }

    private static char RangeKind(char character) => character switch
    {
        >= 'a' and <= 'z' => 'a',
        >= 'A' and <= 'Z' => 'A',
        >= '0' and <= '9' => '0',
        _ => '\0',
    };

    // Encode members so metacharacters cannot become .NET class syntax.
    private static void AppendClassByte(StringBuilder translated, char character) =>
        translated.Append(@"\u00").Append(((int)character).ToString("X2", CultureInfo.InvariantCulture));

    private static char FoldAscii(char character) =>
        char.IsAsciiLetterUpper(character) ? (char)(character + ('a' - 'A')) : character;
}
