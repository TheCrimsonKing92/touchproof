using System.Text;
using System.Text.RegularExpressions;

internal sealed class FixtureIgnoreRules(bool ignoreCase)
{
    private readonly List<(string Directory, Regex Pattern, bool Negated, bool DirectoryOnly)> rules = [];

    internal int Count => rules.Count;

    internal bool Push(string file, string directory)
    {
        if (!Path.Exists(file)) return true;
        if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return false;
        var text = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(file)).TrimStart('\uFEFF');
        foreach (var line in text.Split('\n'))
        {
            var pattern = (line.EndsWith('\r') ? line[..^1] : line).TrimEnd(' ');
            if (pattern.Length == 0 || pattern[0] == '#') continue;
            var negated = pattern[0] == '!';
            if (negated) pattern = pattern[1..];
            var directoryOnly = pattern.EndsWith('/');
            if (directoryOnly) pattern = pattern[..^1];
            var anchored = pattern.StartsWith('/');
            if (anchored) pattern = pattern[1..];
            if (pattern.Length == 0) continue;
            if (pattern.Length > 128 || pattern.IndexOfAny(['\\', '[']) >= 0 || pattern.Contains("**", StringComparison.Ordinal) ||
                pattern.Any(c => c < ' ' || c > '~')) return false;

            var expression = Regex.Escape(pattern).Replace("\\*", "[^/]*", StringComparison.Ordinal)
                .Replace("\\?", "[^/]", StringComparison.Ordinal);
            var options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
            if (ignoreCase) options |= RegexOptions.IgnoreCase;
            if (!anchored && !pattern.Contains('/')) expression = "(?:[\\s\\S]*/)?" + expression;
            rules.Add((directory, new Regex("\\A" + expression + "\\z", options), negated, directoryOnly));
        }
        return true;
    }

    internal void PopTo(int count) => rules.RemoveRange(count, rules.Count - count);

    internal bool IsIgnored(string path, bool directory)
    {
        for (var i = rules.Count - 1; i >= 0; i--)
        {
            var rule = rules[i];
            if (rule.DirectoryOnly && !directory) continue;
            var relative = rule.Directory.Length == 0 ? path : path[(rule.Directory.Length + 1)..];
            if (rule.Pattern.IsMatch(relative)) return !rule.Negated;
        }
        return false;
    }
}
