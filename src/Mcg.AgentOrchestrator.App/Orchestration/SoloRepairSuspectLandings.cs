using System.Xml;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record SoloRepairSuspectLanding(string Revision, string Subject);

internal static class SoloRepairSuspectLandings
{
    private const int Limit = 20;

    internal static IReadOnlyList<SoloRepairSuspectLanding> Read(string executionDirectory, string? project, string baseline)
    {
        if (string.IsNullOrEmpty(baseline) || !GitRevisionReader.IsBranchObjectId(baseline) ||
            string.IsNullOrWhiteSpace(project)) return [];
        try
        {
            var paths = ProjectPaths(executionDirectory, project);
            if (paths.Count == 0) return [];

            // A path-limited log can omit the baseline, and git silently peels annotated tags.
            var tip = GitCli.RunWithRawUtf8Output(executionDirectory, "log", "--no-walk", "--no-ext-diff",
                "--first-parent", "--no-show-signature", "-z", "--format=%H", baseline, "--");
            if (!tip.Succeeded || tip.DrainTimedOut ||
                !tip.Output.Equals(baseline + "\0", StringComparison.OrdinalIgnoreCase)) return [];

            var log = GitCli.RunWithRawUtf8Output(executionDirectory,
                ["log", "--first-parent", "--no-ext-diff", "--no-show-signature", "--encoding=UTF-8",
                 "-z", "--format=%H%x00%s", "-n", Limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                 baseline, "--", .. paths]);
            if (!log.Succeeded || log.DrainTimedOut || !log.Output.EndsWith('\0') || log.Output.Contains('\uFFFD')) return [];

            var fields = log.Output[..^1].Split('\0');
            if (fields.Length % 2 != 0 || fields.Length > Limit * 2) return [];
            var landings = new List<SoloRepairSuspectLanding>();
            for (var i = 0; i < fields.Length; i += 2)
            {
                if (fields[i].Length != baseline.Length || !GitRevisionReader.IsBranchObjectId(fields[i])) return [];
                landings.Add(new(fields[i], fields[i + 1]));
            }
            return landings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> ProjectPaths(string root, string project)
    {
        try
        {
            root = Path.GetFullPath(root);
            var relative = project.Replace('\\', '/');
            if (!relative.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                relative.Split('/').Contains("..") || !ValidPath(relative)) return [];
            var file = Path.GetFullPath(relative, root);
            var directory = Path.GetDirectoryName(file)!;
            if (!File.Exists(file)) return [];
            var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (!AddDirectory(directory)) return [];
            var document = XDocument.Load(file);
            if (document.Root?.Name.LocalName != "Project") return [];
            foreach (var reference in document.Descendants().Where(element => element.Name.LocalName == "ProjectReference"))
            {
                var include = reference.Attribute("Include")?.Value.Replace('\\', '/');
                if (string.IsNullOrWhiteSpace(include) || !ValidPath(include)) return [];
                var target = Path.GetFullPath(include, directory);
                if (!AddDirectory(Path.GetDirectoryName(target)!) || !File.Exists(target)) return [];
            }
            return paths.ToArray();

            bool AddDirectory(string path)
            {
                var name = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (name is "." or ".." || name.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(name)) return false;
                paths.Add(":(literal)" + name);
                return true;
            }
        }
        catch (Exception ex) when (ex is XmlException or ArgumentException)
        {
            return [];
        }
    }

    private static bool ValidPath(string path) =>
        !Path.IsPathRooted(path) && path.IndexOfAny([':', '\0', '*', '?', ';']) < 0 &&
        !path.Split('/').Any(string.IsNullOrWhiteSpace) &&
        !path.Contains("$(", StringComparison.Ordinal) && !path.Contains("@(", StringComparison.Ordinal) &&
        !path.Contains("%(", StringComparison.Ordinal);
}
