using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class PlannerProjectRelativeCitation(int anchorIndex, string projectDirectory)
{
    internal static PlannerProjectRelativeCitation? FindOnLine(
        string section, MatchCollection citations, int firstIndex, string workingDirectory,
        Func<string, string?> normalizeCitedPath)
    {
        var lineEnd = section.AsSpan(citations[firstIndex].Index).IndexOfAny('\r', '\n');
        var end = lineEnd < 0 ? section.Length : citations[firstIndex].Index + lineEnd;
        for (var i = firstIndex; i < citations.Count && citations[i].Index < end; i++)
        {
            var path = normalizeCitedPath(citations[i].Groups["citation"].Value.Trim());
            if (path is null || !path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                path.Contains('*') || path.Contains('?'))
                continue;

            try
            {
                var anchor = Path.IsPathFullyQualified(path)
                    ? path
                    : Path.Combine(workingDirectory, path.Replace('/', Path.DirectorySeparatorChar));
                if (Path.GetDirectoryName(Path.GetFullPath(anchor)) is { } directory)
                    return new PlannerProjectRelativeCitation(i, directory);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // An unusable project cannot supply the base for this line.
            }
        }

        return null;
    }

    internal string ResolveCandidate(int index, string citedPath, string workingDirectory, string fallback)
    {
        var path = citedPath.Replace('\\', '/');
        if (index == anchorIndex ||
            !(path.StartsWith("../", StringComparison.Ordinal) || path.StartsWith("./", StringComparison.Ordinal)))
            return fallback;

        try
        {
            // Plan-wide markers compare candidates in the working directory's original spelling.
            var fullPath = Path.GetFullPath(Path.Combine(projectDirectory, path));
            return Path.Combine(workingDirectory, Path.GetRelativePath(workingDirectory, fullPath));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return fallback;
        }
    }
}
