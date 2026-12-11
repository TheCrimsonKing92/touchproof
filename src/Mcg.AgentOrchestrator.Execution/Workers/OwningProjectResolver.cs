using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class OwningProjectResolver
{
    internal static string? FindOwningProject(string worktreeRoot, string absoluteFilePath)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreeRoot));
        var file = Path.GetFullPath(absoluteFilePath);
        var relative = Path.GetRelativePath(root, file);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        {
            return null;
        }

        var directory = Path.GetDirectoryName(file);
        while (!string.IsNullOrEmpty(directory))
        {
            if (Directory.Exists(directory))
            {
                foreach (var project in Directory.EnumerateFiles(directory, "*.csproj")
                    .OrderBy(candidate => candidate, StringComparer.Ordinal))
                {
                    if (Compiles(project, file)) return project;
                }
            }

            if (string.Equals(directory, root, StringComparison.OrdinalIgnoreCase)) break;
            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }

    private static bool Compiles(string project, string file)
    {
        var relative = Path.GetRelativePath(Path.GetDirectoryName(project)!, file).Replace('\\', '/');
        var included = Path.GetExtension(file).Equals(".cs", StringComparison.OrdinalIgnoreCase);
        XDocument document;
        try { document = XDocument.Load(project); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
        {
            return included;
        }

        foreach (var item in document.Descendants().Where(element => element.Name.LocalName == "Compile"))
        {
            if (Matches((string?)item.Attribute("Remove"), relative)) included = false;
            if (Matches((string?)item.Attribute("Include"), relative)) included = true;
        }

        return included;
    }

    internal static bool IsExplicitlyExcluded(string root, string file)
    {
        var directory = Path.GetDirectoryName(file);
        while (directory is not null)
        {
            if (Directory.Exists(directory))
            {
                foreach (var project in Directory.EnumerateFiles(directory, "*.csproj"))
                {
                    var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
                    // Malformed or unevaluated declarations cannot establish a safe exclusion.
                    var document = XDocument.Load(project);
                    // Imported items (including implicit SDK imports) can reinclude a locally removed
                    // source. Without evaluation, the project document cannot prove its exclusion.
                    if (document.Root?.Attribute("Sdk") is not null ||
                        document.Descendants().Any(element => element.Name.LocalName is "Import" or "Sdk")) continue;
                    var items = document.Descendants().Where(element => element.Name.LocalName == "Compile").ToArray();
                    if (items.Any(item => item.Attribute("Condition") is not null ||
                        item.Ancestors().Any(parent => parent.Attribute("Condition") is not null) ||
                        item.Attributes().Any(attribute => ContainsUnevaluatedExpression(attribute.Value)))) continue;
                    if (items.Any(item => Matches((string?)item.Attribute("Remove"), relative)) && !Compiles(project, file))
                        return true;
                }
            }
            if (string.Equals(directory, Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
                StringComparison.OrdinalIgnoreCase)) break;
            directory = Path.GetDirectoryName(directory);
        }
        return false;
    }

    private static bool Matches(string? patterns, string relative)
    {
        if (patterns is null) return false;
        foreach (var entry in patterns.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (ContainsUnevaluatedExpression(entry)) continue;
            var pattern = entry.Replace('\\', '/');
            while (pattern.StartsWith("./", StringComparison.Ordinal)) pattern = pattern[2..];
            if (GlobPattern(pattern).IsMatch(relative)) return true;
        }

        return false;
    }

    // 2026-12-11: static Regex.IsMatch keeps only 15 patterns, so a 450-file change checked against
    // dozens of Compile globs rebuilt a NonBacktracking regex per check and stalled two conductor
    // ticks past the 10-minute output-silence watchdog. Build each distinct glob once.
    private const int MaximumCachedGlobPatterns = 4096;
    private static readonly ConcurrentDictionary<string, Regex> GlobPatterns = new(StringComparer.Ordinal);

    internal static Regex GlobPattern(string pattern)
    {
        if (GlobPatterns.TryGetValue(pattern, out var cached)) return cached;
        if (GlobPatterns.Count >= MaximumCachedGlobPatterns) GlobPatterns.Clear();
        return GlobPatterns.GetOrAdd(pattern, static glob => new Regex(GlobToRegex(glob),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking));
    }

    private static bool ContainsUnevaluatedExpression(string value) =>
        value.Contains("$(", StringComparison.Ordinal) ||
        value.Contains("@(", StringComparison.Ordinal) ||
        value.Contains("%(", StringComparison.Ordinal);

    private static string GlobToRegex(string pattern)
    {
        var result = new StringBuilder("\\A");
        for (var index = 0; index < pattern.Length; index++)
        {
            if (pattern[index] == '*')
            {
                if (index + 1 < pattern.Length && pattern[index + 1] == '*')
                {
                    index++;
                    if (index + 1 < pattern.Length && pattern[index + 1] == '/')
                    {
                        index++;
                        result.Append("(?:.*/)?");
                    }
                    else result.Append(".*");
                }
                else result.Append("[^/]*");
            }
            else if (pattern[index] == '?') result.Append("[^/]");
            else result.Append(Regex.Escape(pattern[index].ToString()));
        }

        return result.Append("\\z").ToString();
    }
}
