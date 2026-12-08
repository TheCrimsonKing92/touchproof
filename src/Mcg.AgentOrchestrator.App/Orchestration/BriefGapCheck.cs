using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum BriefGapKind { CriterionOwnership, MissingPath, UnresolvedCitation, OutOfScopePath }
internal enum BriefPathKind { Missing, File, Directory }

internal sealed record BriefGap(BriefGapKind Kind, string Subject, string Question, string? Criterion)
{
    internal const string TopicPrefix = "brief-gap-v";

    internal string TopicKey(int version)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Kind}:{Subject}"))).ToLowerInvariant();
        return $"{TopicPrefix}{version}-{hash[..13]}";
    }
}

internal interface IBriefGapRepository
{
    string ResolveBaseRevision();
    BriefPathKind GetPathKind(string revision, string path);
    int? TrackedLineCount(string revision, string path);
}

internal sealed class GitBriefGapRepository(string repositoryRoot, string integrationBranch) : IBriefGapRepository
{
    private readonly GitAuthorBriefDraftRepository _citations = new(repositoryRoot, integrationBranch);

    public string ResolveBaseRevision() =>
        Require(GitCli.Run(repositoryRoot, "rev-parse", "--verify", "--end-of-options", $"{integrationBranch}^{{commit}}"),
            $"resolve integration branch '{integrationBranch}'").Trim();

    public BriefPathKind GetPathKind(string revision, string path)
    {
        var entry = Require(GitCli.Run(repositoryRoot, "ls-tree", "--full-tree", "-z", revision, "--", $":(literal){path}"),
            $"inspect '{path}' at '{revision}'");
        if (entry.Length == 0)
            return BriefPathKind.Missing;

        // The mode distinguishes trees from files and gitlinks without reading the blob.
        return entry.StartsWith("040000 ", StringComparison.Ordinal) ? BriefPathKind.Directory : BriefPathKind.File;
    }

    public int? TrackedLineCount(string revision, string path) => _citations.TrackedLineCount(revision, path);

    private static string Require(GitCli.GitResult result, string operation) =>
        result.Succeeded && !result.DrainTimedOut
            ? result.Output
            : throw new InvalidOperationException($"Cannot {operation} (git exit {result.ExitCode}): {result.Error.Trim()}");
}

internal static class BriefGapCheck
{
    private const string OwnershipQuestion = "Acceptance criterion {0} is missing {1}. Who owns it and which role executes its verification?";
    private const string MissingPathQuestion = "Repository path '{0}' does not exist at base revision '{1}'. What existing path should be used, or should this path be marked new?";
    private const string CitationQuestion = "Source citation '{0}' does not resolve at base revision '{1}'. What citation should replace it?";
    private const string ScopeQuestion = "Repository path '{0}' is outside every Scope entry. Which Scope entry should cover it, or what in-scope path should replace it?";

    private static readonly Regex Heading = new(@"^#{1,6}\s+(?<name>.+?)\s*#*\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex CodeSpan = new(@"`([^`\r\n]+)`", RegexOptions.CultureInvariant);
    private static readonly Regex NewBeforePath = new(
        @"\b(?:create|add|new)(?:\s+(?:a|the|following|new|test|check|file|files|directory|directories|type|types|class|classes))*\s*:?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NewAfterPath = new(
        @"^\s*(?:\(\s*new\b|[—–-]\s*new\b|new\s+(?:file|directory|type)\b|is\s+new\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RoleDeclaration = new(
        @"(?:^|[;.]\s*)(?:the\s+)?(?:operator|developer|tester|reviewer|planner|researcher|acceptance(?:[ -]gate)?|gate)\s+(?<verb>owns|executes)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TestCategory = new(
        @"\btest\s+(?:class(?:es)?|files?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RootFile = new(
        @"^(?:[\w.-]+\.[a-z0-9]+|\.[a-z][a-z0-9-]*|README|LICENSE|Makefile|Dockerfile)$", RegexOptions.CultureInvariant);

    private sealed record PathReference(string Path, bool IsDirectory, bool IsNew, bool IsPattern);

    internal static IReadOnlyList<BriefGap> Run(string objective, string? revision, IBriefGapRepository repository)
    {
        var gaps = new List<BriefGap>();
        var criteria = AcceptanceCriteriaParser.ParseDeclared(objective);
        var removals = DeclaredTestRemovalSet.FromObjective(objective);
        for (var index = 0; index < criteria.Count; index++)
        {
            if (removals.GetOrdinaryIndex(index + 1) is null)
                continue;

            var criterion = criteria[index];
            var trailing = AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(criterion);
            var verbs = RoleDeclaration.Matches(trailing).Select(match => match.Groups["verb"].Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var owns = verbs.Contains("owns");
            var executes = verbs.Contains("executes");
            if (owns && executes)
                continue;

            var missing = owns ? "an executing role" : executes ? "an owner" : "an owner and an executing role";
            var number = (index + 1).ToString(CultureInfo.InvariantCulture);
            gaps.Add(new(BriefGapKind.CriterionOwnership, number,
                string.Format(CultureInfo.InvariantCulture, OwnershipQuestion, number, missing), criterion));
        }

        var sections = ReadSections(objective);
        var buildPaths = sections["What to build"].Concat(sections["Acceptance criteria"])
            .SelectMany(line => ReadPaths(line, scope: false)).ToArray();
        var scopeLines = sections["Scope"];
        var scopePaths = scopeLines.SelectMany(line => ReadPaths(line, scope: true)).ToArray();
        var describedTestFiles = scopeLines.Any(line => TestCategory.IsMatch(line) && !ReadPaths(line, scope: true).Any());
        var allPaths = buildPaths.Concat(scopePaths.Where(path => !path.IsPattern))
            .GroupBy(reference => reference.Path, StringComparer.Ordinal);
        var newPaths = new HashSet<string>(StringComparer.Ordinal);
        var trackedKinds = new Dictionary<string, BriefPathKind>(StringComparer.Ordinal);
        foreach (var references in allPaths)
        {
            var path = references.Key;
            if (references.Any(reference => reference.IsNew))
                newPaths.Add(path);
            if (revision is null)
                continue;

            var kind = repository.GetPathKind(revision, path);
            trackedKinds.Add(path, kind);
            if (kind == BriefPathKind.Missing && !newPaths.Contains(path))
            {
                gaps.Add(new(BriefGapKind.MissingPath, path,
                    string.Format(CultureInfo.InvariantCulture, MissingPathQuestion, path, revision), null));
            }
        }

        foreach (var path in buildPaths.Select(reference => reference.Path).Distinct(StringComparer.Ordinal))
        {
            if (scopePaths.Any(scope => Covers(scope, path, newPaths, trackedKinds)) ||
                describedTestFiles && path.StartsWith("tests/", StringComparison.Ordinal) &&
                path.EndsWith("Tests.cs", StringComparison.Ordinal))
                continue;

            gaps.Add(new(BriefGapKind.OutOfScopePath, path,
                string.Format(CultureInfo.InvariantCulture, ScopeQuestion, path), null));
        }

        if (revision is not null)
            CheckCitations(sections["Measured premise"], revision, repository, gaps);

        return gaps;
    }

    private static Dictionary<string, List<string>> ReadSections(string objective)
    {
        var sections = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Measured premise"] = [], ["What to build"] = [], ["Acceptance criteria"] = [], ["Scope"] = []
        };
        List<string>? current = null;
        foreach (var (line, _) in AuthorBriefDraftChecks.UnfencedLines(objective))
        {
            var heading = Heading.Match(line);
            if (heading.Success)
                sections.TryGetValue(heading.Groups["name"].Value, out current);
            else if (current == sections["Scope"] &&
                     (line.StartsWith("Out of scope", StringComparison.OrdinalIgnoreCase) ||
                      line.StartsWith("Verification ownership", StringComparison.OrdinalIgnoreCase)))
                current = null;
            else
                current?.Add(line);
        }
        return sections;
    }

    private static IEnumerable<PathReference> ReadPaths(string line, bool scope)
    {
        var matches = CodeSpan.Matches(line);
        var previousEnd = 0;
        var newGroup = false;
        foreach (Match match in matches)
        {
            var before = line[previousEnd..match.Index];
            previousEnd = match.Index + match.Length;
            newGroup = NewBeforePath.IsMatch(before) ||
                newGroup && before.Trim() is "," or "and" or ", and";
            var isNew = newGroup || NewAfterPath.IsMatch(line[previousEnd..]);
            if (ReadPath(match.Groups[1].Value, isNew, scope) is { } path)
                yield return path;
        }

        if (scope && matches.Count == 0 && BriefScopeSectionSelector.WholeUnquotedPathToken(line) is { } bare &&
            ReadPath(bare, isNew: false, scope: true) is { } unquoted)
            yield return unquoted;
    }

    private static PathReference? ReadPath(string token, bool isNew, bool scope)
    {
        var path = BoardFillCitation.Parse(token.Trim()).Path.Replace('\\', '/');
        var pattern = scope && path.IndexOfAny(['*', '?']) >= 0;
        var probe = pattern ? path.Replace('*', 'w').Replace('?', 'w') : path;
        var directory = path.EndsWith('/');
        if (!IsSafePath(probe) || probe.Contains("//", StringComparison.Ordinal) ||
            (!directory && !path.Contains('/') && !RootFile.IsMatch(probe)) ||
            (!scope && !directory && !Path.HasExtension(path) && !RootFile.IsMatch(path)))
            return null;

        return new(path.TrimEnd('/'), directory, isNew, pattern);
    }

    private static bool Covers(PathReference scope, string path, HashSet<string> newPaths,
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
            (!scope.IsNew || newPaths.Contains(path)) &&
            path.StartsWith(scope.Path + "/", StringComparison.Ordinal);
    }

    private static void CheckCitations(List<string> lines, string revision, IBriefGapRepository repository, List<BriefGap> gaps)
    {
        var text = string.Join('\n', lines);
        var provided = AuthorBriefDraftProvidedPremise.Find(text);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var counts = new Dictionary<string, int?>(StringComparer.Ordinal);
        string? previousPath = null;
        foreach (Match match in CodeSpan.Matches(text))
        {
            if (provided.Any(premise => premise.Contains(match.Index)))
                continue;

            var token = match.Groups[1].Value.Trim();
            var parsed = BoardFillCitation.Parse(token);
            if (!parsed.HasLineSuffix)
                continue;

            var path = parsed.IsContinuation ? previousPath : parsed.Path.Replace('\\', '/');
            if (path is not null && !IsSafePath(path))
                continue;

            previousPath = path;
            var start = CanonicalLine(parsed.Start!);
            var end = CanonicalLine(parsed.End ?? parsed.Start!);
            var subject = $"{path}:{start}" + (start == end ? "" : $"-{end}");
            if (!seen.Add(subject))
                continue;

            if (path is not null && !counts.TryGetValue(path, out _))
                counts[path] = repository.TrackedLineCount(revision, path);
            if (path is not null && counts[path] is { } count && parsed.InRange(count))
                continue;

            gaps.Add(new(BriefGapKind.UnresolvedCitation, subject,
                string.Format(CultureInfo.InvariantCulture, CitationQuestion, subject, revision), null));
        }
    }

    private static string CanonicalLine(string value) => value.TrimStart('0') is { Length: > 0 } number ? number : "0";

    private static bool IsSafePath(string path) =>
        path.Length > 0 && path.IndexOfAny(['#', ',', ';', '\'', '"', '(', ')']) < 0 &&
        BriefScopeSectionSelector.IsSafePathToken(path.Contains('/') ? path : $"root/{path}");
}
