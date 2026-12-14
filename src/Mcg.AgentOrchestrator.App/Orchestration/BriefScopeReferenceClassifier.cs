using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum BriefScopeReference { None, DirectoryHoldingScopeEntry, ReadOnlyReference }

internal static class BriefScopeReferenceClassifier
{
    internal static readonly Regex CodeSpan = new(@"`([^`\r\n]+)`", RegexOptions.CultureInvariant);
    private static readonly Regex Heading = new(@"^#{1,6}\s+(?<name>.+?)\s*#*\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex NewBeforePath = new(
        @"\b(?:create|add|new)(?:\s+(?:a|the|following|new|test|check|file|files|directory|directories|type|types|class|classes))*\s*:?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NewAfterPath = new(
        @"^\s*(?:\(\s*new\b|[—–-]\s*new\b|new\s+(?:file|directory|type)\b|is\s+new\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NewPathStatement = new(
        @"^\s*(?:is|will\s+be)\s+a\s+new\s+(?:file|directory)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RootFile = new(
        @"^(?:[\w.-]+\.[a-z0-9]+|\.[a-z][a-z0-9-]*|README|LICENSE|Makefile|Dockerfile)$", RegexOptions.CultureInvariant);
    // A bare name after "directory" or "folder" can also be the subject of a Scope predicate.
    private static readonly Regex QuestionDirectoryName = new(
        """
        \b(?:the\s+)?(?:root\s+)?(?:directory|folder)\s+
        (?: (?<quote>[`'"])(?<path>[\w.-]+)\k<quote>
          | (?<path>[\w.-]+)(?=\s*(?:[,:;?!]|$)|\s+(?:and|or)\b
                              |\s+(?:[\w-]+\s+)+(?:a|an|the|in|into|under|(?:its|their)(?:\s+own)?)\s+scope\b) )
        | (?:(?<quote>[`'"])(?<path>[\w.-]+)\k<quote>|\bthe\s+(?<path>[\w.-]+))\s+(?:root\s+)?(?:directory|folder)\b
        """,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace);

    internal sealed record PathReference(string Path, bool IsDirectory, bool IsNew, bool IsPattern);

    internal sealed class BriefReferences
    {
        internal List<PathReference> WhatToBuild { get; } = [];
        internal List<PathReference> AcceptanceCriteria { get; } = [];
        internal List<PathReference> Scope { get; } = [];
        internal List<string> ScopeLinesWithoutPaths { get; } = [];
        internal List<string> MeasuredPremise { get; } = [];
        internal List<(string Line, IReadOnlyList<PathReference> Paths)> PathLines { get; } = [];
        internal HashSet<string> NewPaths { get; } = new(StringComparer.Ordinal);
    }

    internal static BriefReferences ReadBrief(string objective)
    {
        var brief = new BriefReferences();
        var section = string.Empty;
        foreach (var (line, _) in AuthorBriefDraftChecks.UnfencedLines(objective))
        {
            var heading = Heading.Match(line);
            var inSection = !heading.Success;
            if (!inSection)
                section = heading.Groups["name"].Value.ToUpperInvariant();
            else if (section == "SCOPE" &&
                     (line.StartsWith("Out of scope", StringComparison.OrdinalIgnoreCase) ||
                      line.StartsWith("Verification ownership", StringComparison.OrdinalIgnoreCase)))
                section = string.Empty;

            var paths = ReadPaths(line, scope: inSection && section == "SCOPE", brief.NewPaths);
            if (paths.Count > 0)
                brief.PathLines.Add((line, paths));

            if (!inSection)
                continue;

            switch (section)
            {
                case "WHAT TO BUILD":
                    brief.WhatToBuild.AddRange(paths);
                    break;
                case "ACCEPTANCE CRITERIA":
                    brief.AcceptanceCriteria.AddRange(paths);
                    break;
                case "SCOPE":
                    brief.Scope.AddRange(paths);
                    if (paths.Count == 0)
                        brief.ScopeLinesWithoutPaths.Add(line);
                    break;
                case "MEASURED PREMISE":
                    brief.MeasuredPremise.Add(line);
                    break;
            }
        }

        return brief;
    }

    internal static BriefScopeReference Classify(BriefReferences brief, string path)
    {
        if (brief.Scope.Any(scope => IsUnder(scope.Path, path)))
            return BriefScopeReference.DirectoryHoldingScopeEntry;

        return brief.WhatToBuild.Any(reference => reference.Path == path) ||
            brief.NewPaths.Contains(path) || brief.Scope.Any(scope => scope.Path == path)
            ? BriefScopeReference.None
            : BriefScopeReference.ReadOnlyReference;
    }

    internal static IEnumerable<string> LinesMentioning(BriefReferences brief, string path) =>
        brief.PathLines.Where(line => line.Paths.Any(reference => reference.Path == path)).Select(line => line.Line);

    internal static string? ReadQuestionPath(string? question, string template, BriefReferences brief)
    {
        if (string.IsNullOrWhiteSpace(question))
            return null;

        const string placeholder = "{0}";
        var start = template.IndexOf(placeholder, StringComparison.Ordinal);
        var prefix = template[..start];
        var suffix = template[(start + placeholder.Length)..];
        question = question.Trim();
        if (question.StartsWith(prefix, StringComparison.Ordinal) && question.EndsWith(suffix, StringComparison.Ordinal))
        {
            var target = NormalizePath(question[prefix.Length..^suffix.Length]);
            if (IsSafePath(target) && !target.Contains("//", StringComparison.Ordinal))
                return target.TrimEnd('/');
            return null;
        }

        // A directory named in the question can compete even when the brief has no entries beneath it.
        var namedDirectories = QuestionDirectoryName.Matches(question)
            .Select(match => match.Groups["path"].Value).ToHashSet(StringComparer.Ordinal);
        var paths = question.Split([' ', '\t', '\r', '\n', '`', '\'', '"', '(', ')', '[', ']', ',', ';'],
                StringSplitOptions.RemoveEmptyEntries)
            .Select(token => ReadPath(token.TrimEnd('.', '?', ':', '!'), isNew: false, scope: true,
                isRootDirectory: IsQuestionDirectory))
            .Where(reference => reference is { IsPattern: false })
            .Select(reference => reference!.Path).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return paths.Length == 1 ? paths[0] : null;

        bool IsQuestionDirectory(string path) => namedDirectories.Contains(path) ||
            brief.PathLines.Any(line => line.Paths.Any(reference =>
                IsUnder(reference.Path, path) || (reference.IsDirectory && reference.Path == path)));
    }

    internal static bool Covers(PathReference scope, string path, HashSet<string> newPaths,
        Dictionary<string, BriefPathKind> trackedKinds)
    {
        if (scope.IsPattern)
        {
            var expression = Regex.Escape(scope.Path)
                .Replace(@"\*\*/", "(?:.*/)?", StringComparison.Ordinal)
                .Replace(@"\*\*", ".*", StringComparison.Ordinal)
                .Replace(@"\*", "[^/]*", StringComparison.Ordinal)
                .Replace(@"\?", "[^/]", StringComparison.Ordinal);
            return (!scope.IsNew || newPaths.Contains(path)) &&
                Regex.IsMatch(path, $"^{expression}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        }

        return scope.Path == path ||
            (scope.IsDirectory || trackedKinds.GetValueOrDefault(scope.Path) == BriefPathKind.Directory) &&
            (!scope.IsNew || newPaths.Contains(path)) && IsUnder(path, scope.Path);
    }

    private static bool IsUnder(string path, string directory) =>
        path.StartsWith(directory + "/", StringComparison.Ordinal);

    private static IReadOnlyList<PathReference> ReadPaths(string line, bool scope, HashSet<string> markedNewPaths)
    {
        var matches = CodeSpan.Matches(line);
        if (matches.Count == 0)
        {
            return scope && BriefScopeSectionSelector.WholeUnquotedPathToken(line) is { } bare &&
                ReadPath(bare, isNew: false, scope: true) is { } unquoted ? [unquoted] : [];
        }

        var paths = new List<PathReference>(matches.Count);
        var previousEnd = 0;
        var newGroup = false;
        foreach (Match match in matches)
        {
            var before = line[previousEnd..match.Index];
            previousEnd = match.Index + match.Length;
            newGroup = NewBeforePath.IsMatch(before) ||
                newGroup && before.Trim() is "," or "and" or ", and";
            var after = line.AsSpan(previousEnd);
            var isNew = newGroup || NewAfterPath.IsMatch(after);
            if (ReadPath(match.Groups[1].Value, isNew, scope) is not { } path)
                continue;

            paths.Add(path);
            // Statements in prose can disqualify a read-only reference without changing MissingPath handling.
            if (isNew || NewPathStatement.IsMatch(after))
                markedNewPaths.Add(path.Path);
        }

        return paths;
    }

    private static PathReference? ReadPath(string token, bool isNew, bool scope,
        Func<string, bool>? isRootDirectory = null)
    {
        var path = NormalizePath(token);
        var pattern = scope && path.IndexOfAny(['*', '?']) >= 0;
        var probe = pattern ? path.Replace('*', 'w').Replace('?', 'w') : path;
        var directory = path.EndsWith('/');
        if (!IsSafePath(probe) || probe.Contains("//", StringComparison.Ordinal) ||
            (!path.Contains('/') && (!scope || (!RootFile.IsMatch(probe) && isRootDirectory?.Invoke(path) != true))) ||
            (!scope && !directory && !Path.HasExtension(path) && !RootFile.IsMatch(path)))
            return null;

        return new(path.TrimEnd('/'), directory, isNew, pattern);
    }

    private static string NormalizePath(string token) => BoardFillCitation.Parse(token.Trim()).Path.Replace('\\', '/');

    internal static bool IsSafePath(string path) =>
        path.Length > 0 && path.IndexOfAny(['#', ',', ';', '\'', '"', '(', ')']) < 0 &&
        BriefScopeSectionSelector.IsSafePathToken(path.Contains('/') ? path : $"root/{path}");
}
