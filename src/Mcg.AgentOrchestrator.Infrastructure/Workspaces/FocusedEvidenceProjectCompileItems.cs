using System.Xml;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class FocusedEvidenceProjectCompileItems
{
    internal static IEnumerable<string> Evaluate(string projectPath, string projectDirectory)
        => Evaluate(projectPath, projectDirectory, RepositoryProjectOwnership.DefaultListProjectFiles);

    internal static IEnumerable<string> Evaluate(
        string projectPath,
        string projectDirectory,
        Func<string, IEnumerable<string>> listProjectFiles)
    {
        var defaults = DirectorySources(projectDirectory);
        try
        {
            using var stream = File.OpenRead(projectPath);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            var root = XDocument.Load(reader).Root;
            if (root?.Name.LocalName != "Project") return defaults;

            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory));
            Dictionary<string, string>? sources = null;
            var memo = RepositoryProjectOwnership.CreateProjectFileMemo();
            foreach (var item in root.Descendants().Where(element => element.Name.LocalName == "Compile"))
            {
                if (item.Ancestors().Any(parent => parent.Name.LocalName == "Target")) continue;
                if (item.AncestorsAndSelf().Any(parent => parent.Attribute("Condition") != null ||
                    parent.Name.LocalName is "Choose" or "When" or "Otherwise")) return defaults;

                var remove = Expand(item.Attribute("Remove"), directory);
                var include = Expand(item.Attribute("Include"), directory);
                var exclude = Expand(item.Attribute("Exclude"), directory);
                if (remove is null || include is null || exclude is null || Expand(item.Attribute("Update"), directory) is null)
                    return defaults;
                if (remove.Length == 0 && include.Length == 0) continue;

                // Preserve the original spelling of default paths for source caches.
                sources ??= defaults.ToDictionary(path => Path.GetFullPath(path), StringComparer.OrdinalIgnoreCase);
                foreach (var path in MatchSources(directory, remove, sources.Keys).ToArray())
                {
                    // Umbrella selectors resolve here before routing to the nested owner.
                    if (RepositoryProjectOwnership.FindNestedProjectFile(directory, directory, path, memo, listProjectFiles) is null)
                        sources.Remove(path);
                }

                if (include.Length == 0) continue;
                var additions = MatchSources(directory, include, null).ToHashSet(StringComparer.OrdinalIgnoreCase);
                additions.ExceptWith(MatchSources(directory, exclude, additions).ToArray());
                foreach (var path in additions) sources.TryAdd(path, path);
            }

            return sources is null ? defaults : sources.Values;
        }
        catch (Exception error) when (error is XmlException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return defaults;
        }
    }

    private static string[]? Expand(XAttribute? attribute, string directory)
    {
        if (attribute is null) return [];
        var prefix = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        var value = attribute.Value
            .Replace("$(MSBuildThisFileDirectory)", prefix, StringComparison.OrdinalIgnoreCase)
            .Replace("$(MSBuildProjectDirectory)", directory, StringComparison.OrdinalIgnoreCase);
        if (value.Contains("$(", StringComparison.Ordinal) || value.Contains("@(", StringComparison.Ordinal) ||
            value.Contains("%(", StringComparison.Ordinal)) return null;

        return value.Replace('\\', '/').Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    // Remove and Exclude filter existing members. Only Include discovers new files.
    private static IEnumerable<string> MatchSources(string directory, string[] patterns, IEnumerable<string>? candidates)
    {
        foreach (var pattern in patterns)
        {
            var wildcard = pattern.IndexOfAny(['*', '?']);
            if (wildcard < 0)
            {
                var file = Path.GetFullPath(pattern, directory);
                if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && (candidates != null || File.Exists(file)))
                    yield return file;
                continue;
            }

            var start = pattern.LastIndexOf('/', wildcard) + 1;
            var folder = start == 0 ? directory : Path.GetFullPath(pattern[..start], directory);
            if (candidates is null && !Directory.Exists(folder)) continue;
            var glob = OwningProjectResolver.GlobPattern(pattern[start..]);
            foreach (var file in candidates ?? DirectorySources(folder))
            {
                var relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
                if (!Path.IsPathRooted(relative) && !relative.StartsWith("../", StringComparison.Ordinal) && glob.IsMatch(relative))
                    yield return file;
            }
        }
    }

    private static IEnumerable<string> DirectorySources(string directory) =>
        Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(segment =>
                segment.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("obj", StringComparison.OrdinalIgnoreCase)));
}
