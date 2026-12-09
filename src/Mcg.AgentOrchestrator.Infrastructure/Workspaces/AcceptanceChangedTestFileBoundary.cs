using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class AcceptanceChangedTestFileBoundary
{
    private readonly string _projectDirectory;
    private readonly XElement? _project;

    private AcceptanceChangedTestFileBoundary(string projectDirectory, XElement? project)
    {
        _projectDirectory = projectDirectory;
        _project = project;
    }

    internal static AcceptanceChangedTestFileBoundary Read(string projectPath)
    {
        var directory = Path.GetDirectoryName(projectPath)!;
        try
        {
            var project = XDocument.Load(projectPath).Root;
            return new(directory, project?.Name.LocalName == "Project" ? project : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            return new(directory, null);
        }
    }

    internal bool IsBounded(string changedPath)
    {
        if (_project is null || IsDefiningFileOrResource(changedPath) || !IsUnder(changedPath, _projectDirectory))
            return false;

        try
        {
            // Conditions and Exclude can only narrow these possible matches. Treat a matching Update
            // or Remove as potentially affecting an item whose origin is outside this project file.
            var items = _project.Descendants().Where(element => element.Parent?.Name.LocalName == "ItemGroup");
            foreach (var item in items)
            {
                foreach (var attribute in item.Attributes().Where(attribute => attribute.Name.LocalName is "Include" or "Update" or "Remove"))
                {
                    var projectReference = item.Name.LocalName == "ProjectReference" && attribute.Name.LocalName == "Include";
                    foreach (var token in attribute.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        if (MaySelect(token, changedPath, projectReference)) return false;
                }
            }

            // Missing or unreadable changes keep the whole-project fallback.
            using var file = File.OpenRead(changedPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private bool MaySelect(string token, string changedPath, bool projectReference)
    {
        if (token.Contains("$(", StringComparison.Ordinal) || token.Contains("@(", StringComparison.Ordinal) || token.Contains('%'))
            return true;

        var pattern = token.Replace('\\', '/');
        var wildcard = pattern.IndexOfAny(['*', '?']);
        if (wildcard >= 0 && (projectReference || pattern[wildcard..].Split('/').Contains("..")))
            return true;

        var fullPattern = Path.GetFullPath(pattern, _projectDirectory);
        if (wildcard >= 0)
        {
            var expression = Regex.Escape(fullPattern.Replace('\\', '/'))
                .Replace(@"\*\.\*", @"\*", StringComparison.Ordinal)
                .Replace(@"\*\*/", "(?:.*/)?", StringComparison.Ordinal)
                .Replace(@"\*\*", ".*", StringComparison.Ordinal)
                .Replace(@"\*", "[^/]*", StringComparison.Ordinal)
                .Replace(@"\?", "[^/]", StringComparison.Ordinal);
            return Regex.IsMatch(changedPath.Replace('\\', '/'), @"\A" + expression + @"\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.Singleline);
        }

        if (fullPattern.Equals(changedPath, StringComparison.OrdinalIgnoreCase)) return true;

        // A referenced project nested under this project can consume its own neighboring files.
        return projectReference && Path.GetDirectoryName(fullPattern) is { } referenceDirectory &&
            IsUnder(referenceDirectory, _projectDirectory) && IsUnder(changedPath, referenceDirectory);
    }

    private static bool IsUnder(string path, string directory) =>
        path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool IsDefiningFileOrResource(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".cs" or ".csproj" or ".fsproj" or ".vbproj" or ".proj" or ".projitems" or ".shproj" or
        ".props" or ".targets" or ".sln" or ".slnx" or ".rsp" or ".resx" or ".resources" or
        ".json" or ".config" or ".editorconfig" or ".globalconfig" or ".runsettings";
}
