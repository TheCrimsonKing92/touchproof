using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class BriefScopeGrantEditor
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private static readonly Regex LineEnding = new(@"\r\n|[\r\n]");

    internal static string? Prepare(Goal goal, OperatorScopeGrant grant, string checkout) =>
        PrepareEdit(goal, grant, checkout)(goal.AuthoritativeBrief.Text);

    internal static OperatorScopeGrantBriefEdit PrepareEdit(Goal goal, OperatorScopeGrant grant, string checkout)
    {
        if (goal.IsTerminal)
            throw new InvalidOperationException("grant-terminal-goal: the goal's brief can no longer be revised.");
        if (goal.Repositories is not null)
            throw new InvalidOperationException("grant-multi-repository-unsupported: a grant requires a single checkout.");
        if (string.IsNullOrWhiteSpace(grant.Purpose))
            throw new InvalidOperationException("empty-purpose: --grant-purpose requires a purpose.");
        if (grant.Purpose.Any(IsInvalidLineCharacter))
            throw new InvalidOperationException("invalid-characters: the purpose must fit on one Scope line.");

        var path = NormalizePath(grant.Path);
        var root = Path.GetFullPath(checkout);
        if (!Directory.Exists(root))
            throw new InvalidOperationException("grant-checkout-unavailable: the goal checkout does not exist.");
        var candidate = Path.GetFullPath(path, root);
        if (!IsInsideCheckout(root, candidate))
            throw new InvalidOperationException("outside-checkout: the grant must be inside the checkout and outside Git metadata.");

        var attributes = InspectPath(root, candidate, new HashSet<string>(PathComparer));
        if ((attributes & FileAttributes.Directory) == FileAttributes.Directory)
            throw new InvalidOperationException("directory-target: the grant must identify a file.");
        if (!BriefScopeSectionSelector.IsRepositoryNeutralPath(path))
            throw new InvalidOperationException("invalid-characters: the path must be a literal file token in Scope.");
        if (attributes is null && !grant.IsNew)
            throw new InvalidOperationException("missing-not-new: the grant file does not exist; use --grant-new for a new file.");

        return brief => InsertScopeGrant(brief, path, grant);
    }

    private static string? InsertScopeGrant(string brief, string path, OperatorScopeGrant grant)
    {
        var lines = LineEnding.Split(brief);
        if (BriefScopeSectionSelector.FindScopeRegion(lines) is not { } region)
            throw new InvalidOperationException("grant-scope-region-missing: the current brief needs a Scope region.");
        var scope = "## Scope\n" + string.Join('\n', lines[region.Start..region.End]);
        var existing = GoalFileScopeInference.FromText(scope);
        if (existing.Any(scopeEntry => StringComparer.OrdinalIgnoreCase.Equals(scopeEntry.Path, path)))
            return null;

        var entry = $"- {(grant.IsNew ? "new file " : "")}`{path}` — {grant.Purpose.Trim()}";
        var entryScopes = GoalFileScopeInference.FromText("## Scope\n" + entry);
        if (entryScopes.Count != 1 || !PathComparer.Equals(entryScopes[0].Path, path))
            throw new InvalidOperationException("invalid-characters: the Scope line must parse as exactly the granted file.");

        var insertionLine = region.End;
        while (insertionLine > region.Start && string.IsNullOrWhiteSpace(lines[insertionLine - 1]))
            insertionLine--;
        var revised = InsertLine(brief, insertionLine, entry);
        if (!GoalFileScopeInference.FromText(revised).Any(scopeEntry =>
                scopeEntry.Provenance == FileScopeProvenance.Explicit && PathComparer.Equals(scopeEntry.Path, path)))
            throw new InvalidOperationException("invalid-characters: file scope inference did not admit the granted path.");
        return revised;
    }

    private static string NormalizePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(IsInvalidLineCharacter))
            throw new InvalidOperationException("invalid-characters: the grant needs a nonempty path without control characters.");
        var relative = value.Trim().Replace('\\', '/');
        if (relative.StartsWith('/') || (relative.Length >= 2 && char.IsAsciiLetter(relative[0]) && relative[1] == ':'))
            throw new InvalidOperationException("absolute: --grant-file requires a repository-relative path.");

        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Contains("..", StringComparer.Ordinal))
            throw new InvalidOperationException("parent-segment: grant paths cannot contain '..'.");
        segments = segments.Where(segment => segment != ".").ToArray();
        if (segments.Length == 0 || segments.Contains(".git", StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("outside-checkout: the grant must be inside the checkout and outside Git metadata.");

        var path = string.Join('/', segments);
        if (path.Contains('`') ||
            segments.Any(segment => segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                (OperatingSystem.IsWindows() && segment.EndsWith('.'))))
            throw new InvalidOperationException("invalid-characters: the path must be a literal file token in Scope.");
        return path;
    }

    private static bool IsInvalidLineCharacter(char value) => char.IsControl(value) || value is '\u2028' or '\u2029';

    private static bool IsInsideCheckout(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative is not ("." or "..") &&
            !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
            !Path.IsPathRooted(relative) &&
            !relative.Split(Path.DirectorySeparatorChar).Contains(".git", StringComparer.OrdinalIgnoreCase);
    }

    private static FileAttributes? InspectPath(string root, string candidate, HashSet<string> resolvingLinks)
    {
        var segments = Path.GetRelativePath(root, candidate).Split(Path.DirectorySeparatorChar);
        var current = root;
        FileAttributes? attributes = FileAttributes.Directory;
        foreach (var segment in segments)
        {
            if ((attributes & FileAttributes.Directory) != FileAttributes.Directory)
                throw new InvalidOperationException("directory-target: an ancestor of the grant path is a file.");

            current = Path.Combine(current, segment);
            try
            {
                try { attributes = File.GetAttributes(current); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return null;
                }
                if ((attributes & FileAttributes.ReparsePoint) != FileAttributes.ReparsePoint)
                    continue;
                if (!resolvingLinks.Add(current))
                    throw new InvalidOperationException("link-escape: the grant path contains a link cycle.");
                FileSystemInfo link = (attributes & FileAttributes.Directory) == FileAttributes.Directory
                    ? new DirectoryInfo(current)
                    : new FileInfo(current);
                var target = link.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null || !IsInsideCheckout(root, target.FullName) ||
                    (attributes = InspectPath(root, target.FullName, resolvingLinks)) is null)
                    throw new InvalidOperationException("link-escape: a grant link must resolve inside the checkout.");
                resolvingLinks.Remove(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw new InvalidOperationException("link-escape: the grant path could not be safely resolved.", ex);
            }
        }
        return attributes;
    }

    private static string InsertLine(string brief, int line, string entry)
    {
        var endings = LineEnding.Matches(brief);
        if (endings.Count == 0)
            return brief + "\n" + entry;
        var previous = endings[Math.Min(line, endings.Count) - 1];
        if (line > endings.Count)
            return brief + previous.Value + entry;
        return brief.Insert(previous.Index + previous.Length, entry + previous.Value);
    }
}
