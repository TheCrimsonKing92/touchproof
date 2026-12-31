using System.Globalization;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AuthorScopeGrantEligibility
{
    internal const string AmendmentFork = "planner-brief-amendment";
    internal const string CriterionRewriteFork = "planner-criterion-rewrite";
    internal const string WorkerFork = "worker-file-request";
    internal const string Disposition = "scope-add:";
    internal const string Rejection = "author-grant-ineligible";
    internal const string DecisionAction = "author-scope-grant";
    internal static readonly StringComparer PathComparer = PlannerBriefAmendmentBriefEditor.ScopePathComparer;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly Regex Citation = new(
        """\x60(?<path>[^\x60\r\n]+?):(?<line>[0-9]+)\x60|(?<![\w:/\\.-])(?<path>[\w./\\:-]+):(?<line>[0-9]+)(?![\w:-])""",
        RegexOptions.CultureInvariant);
    private static readonly Regex QuotedPath = new(@"\x60(?<path>[^\x60\r\n]+)\x60", RegexOptions.CultureInvariant);
    private static readonly Regex RewriteCriterionIndex = new(
        @"\A\s*(?:(?<index>[0-9]+)[.)](?=\s|$)|criterion\s+#?\s*(?<index>[0-9]+)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RewritePathToken = new(
        """\x60[^\x60\r\n]+\x60|[\w./\\:*?\[\]-]*[/\\][\w./\\:*?\[\]-]+|[\w-]*(?:\.[\w-]+)+(?::[0-9]+)?|(?<bare>[\w-]+(?::[0-9]+)?)""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private const string WorkerRequestTarget = """(?:\x60[^\x60\r\n]+\x60|[\w./\\:-]+)""";
    private const string WorkerEditAction = "(?:edit|modify|change|update|touch|include|add)";
    // Bind targets to the request's action and its file list. Other citations supply evidence.
    private static readonly Regex FileRequest = new(
        $$"""
        \b(?:
            (?:(?:can|could|may|should)\s+(?:I|we|you|the\s+worker)\s+|(?:I|we)\s+(?:need|request)\s+to\s+|please\s+)
            (?:
                {{WorkerEditAction}}\s+
              | (?:grant|give)\s+(?:(?:me|us|the\s+worker)\s+)?(?:access|permission)\s+to\s+(?:(?:edit|modify|change|update|touch)\s+)?
              | (?:have|get)\s+(?:access|permission)\s+to\s+(?:(?:edit|modify|change|update|touch)\s+)?
              | (?:extend|expand)\s+(?:the\s+)?scope\s+to\s+(?:add|include)\s+
            )
          | (?:request(?:ing)?|need)\s+(?:access\s+to|permission\s+to\s+(?:edit|modify|change|update|touch))\s+
        )
        (?<target>{{WorkerRequestTarget}})
        (?:
            \s*(?:,\s*(?:and\s+)?|\s+and\s+)
            (?:(?:also|then)\s+)*(?:{{WorkerEditAction}}\s+)?
            (?<target>{{WorkerRequestTarget}})
        )*
        """,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace);
    private static readonly Regex PurposeAfterCitation = new(
        @"\G[ \t]+(?:in order )?to[ \t]+(?<purpose>[^\r\n?]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SymbolSpan = new(
        """
        ^[ \t]*(?:`{3,}|~{3,})[^\n]*(?:\n[\s\S]*?^[ \t]*(?:`{3,}|~{3,})[ \t\r]*$|[\s\S]*\z)
        | (?<!`)(?<ticks>`+)(?!`)(?<code>.+?)\k<ticks>(?!`)
        | (?<!\w)'(?<literal>[^'\r\n]+)'(?!\w)
        | "(?<literal>[^"\r\n]+)"
        """,
        RegexOptions.Multiline | RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant);
    private static readonly Regex FileOrLineReference = new(
        @"\A(?:[^:]+:[0-9]+(?:-[0-9]+)?|[^:()]*\.(?=[A-Za-z0-9]*[A-Za-z])[A-Za-z0-9]+)\z",
        RegexOptions.CultureInvariant);

    internal enum ReasonCode
    {
        InvalidOrOutsideRepository,
        ProtectedMetadata,
        Denylisted,
        MissingNotPermitted,
        MissingCitation,
        NewFileUncited,
        RepositoryUnavailable,
        UnnamedReversedExpectation,
        CeilingRaise
    }

    internal sealed record Reason(ReasonCode Code, string Path, string Detail)
    {
        internal string? OutsidePath { get; init; }
        public override string ToString() => $"{Path}={Regex.Replace(Code.ToString(), "(?<!^)[A-Z]", "-$0").ToLowerInvariant()} ({Detail})";
    }

    internal sealed record Result(string RequestedPath, string CanonicalPath, string BaseRevision, bool ExistsAtBase,
        string? Citation, string DenylistSource, IReadOnlyList<Reason> Reasons)
    {
        internal bool Eligible => Reasons.Count == 0;
        internal bool CitationSupplied { get; init; }
        internal AttributedFailureScopeGrounds.Grounds? Grounding { get; init; }
    }

    internal sealed record Candidate(string ForkKind, string Purpose, IReadOnlyList<Result> Paths, string? RejectionReason)
    {
        internal (string Current, string Proposed)? CriterionRewrite { get; init; }
        internal bool IsReviewerFinding { get; init; }
        internal bool AcceptsAmendment => ForkKind is AmendmentFork or CriterionRewriteFork;

        internal bool Eligible => RejectionReason is null && Paths.Count > 0 && Paths.All(path => path.Eligible);
        internal string Describe() => string.Join("\n", Paths.SelectMany(path => path.Eligible
            ? new[] { $"{path.CanonicalPath}=eligible ({path.Citation}, base {path.BaseRevision})" }
            : path.Reasons.Select(reason => reason.ToString())).Prepend(RejectionReason).Where(value => value is not null));
    }

    internal static Candidate? ForRequest(HumanInputRequest? request, Goal goal, Func<Goal, string>? checkout)
    {
        if (request is null || request.GoalId != goal.Id || request.TaskId is null || request.StoreReference is not null)
            return null;
        var brief = goal.AuthoritativeBrief.Text;
        var question = request.Question;
        var amendment = request.Kind == HumanWaitKind.PlannerBriefAmendment;
        if (!amendment && request.Kind != HumanWaitKind.SpecClarification)
            return null;
        var workerRequests = amendment ? null : FileRequest.Matches(question);
        var forkKind = amendment ? AmendmentFork : WorkerFork;
        (string Current, string Proposed)? rewrite = null;
        (string Path, bool Bare)[]? rewritePaths = null;
        var paths = amendment
            ? request.Amendment is { } proposal ? PlannerBriefAmendmentBriefEditor.GetScopeOnlyAdditions(proposal) : null
            : ExtractWorkerFileRequestPaths(workerRequests!, brief);
        if (amendment && paths is null && request.Amendment is { } payload)
        {
            rewrite = GetCriterionRewrite(payload, brief, out var rejection);
            if (rejection is not null)
                return new(CriterionRewriteFork, "", [], rejection);

            if (rewrite is { } criterion)
            {
                rewritePaths = ExtractRewritePaths(criterion.Proposed, brief);
                paths = rewritePaths.Select(path => path.Path).ToArray();
                if (paths.Length > 0)
                    forkKind = CriterionRewriteFork;
            }
        }
        if (paths is null || paths.Length == 0)
            return amendment ? new(forkKind, "", [], "not-scope-only") : null;

        var questionLines = question.Split('\n');
        var purposeLine = questionLines.FirstOrDefault(line => line.StartsWith("Defect:", StringComparison.Ordinal));
        var purposeAnchor = amendment ? Citation.Match(question) : workerRequests![0];
        var workerPurpose = purposeAnchor.Success
            ? PurposeAfterCitation.Match(question, purposeAnchor.Index + purposeAnchor.Length).Groups["purpose"].Value : "";
        var purposeText = purposeLine is not null ? purposeLine[7..] : workerPurpose.Length > 0 ? workerPurpose : question;
        var purpose = Regex.Replace(QuotedPath.Replace(Citation.Replace(purposeText, ""), ""),
            @"\s+", " ").Trim();
        if (purpose.Length == 0)
            purpose = "Requested file change";
        if (goal.Repositories is not null)
            return new(forkKind, purpose, [], "grant-multi-repository-unsupported");
        try
        {
            var directory = checkout?.Invoke(goal);
            if (directory is null)
                return new(forkKind, purpose, [], "grant-checkout-unavailable");
            var symbols = amendment ? RequestSymbols(purposeLine,
                questionLines.FirstOrDefault(line => line.StartsWith("Evidence:", StringComparison.Ordinal)),
                request.Amendment?.ProposedText) : null;
            var omittedSymbols = rewrite is { } change
                ? RequestSymbols(change.Current).Where(symbol => !NamesSymbol(change.Proposed, symbol)).ToArray()
                : Array.Empty<string>();
            var checkedPaths = EvaluatePaths(directory, brief, paths, question, rewritePaths, symbols, omittedSymbols,
                amendment ? null : goal, Regex.Replace(purposeText, @"\s+", " ").Trim());
            if (checkedPaths.Length == 0)
                return new(AmendmentFork, "", [], "not-scope-only");
            if (checkedPaths.FirstOrDefault(path => path.Grounding != null)?.Grounding is { } grounding)
                purpose += grounding.PurposeSuffix;
            var mixed = !amendment && checkedPaths.Any(path => path.Grounding is null) &&
                checkedPaths.Select(path => path.CanonicalPath).Distinct(PathComparer).Skip(1).Any();
            return new(forkKind, purpose, checkedPaths, mixed ? "mixed-file-request" : null)
                { CriterionRewrite = rewrite };
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(forkKind, purpose, [], $"grant-checkout-unavailable ({ex.Message})");
        }
    }

    private static string[] RequestSymbols(params string?[] fields)
    {
        var symbols = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields.OfType<string>())
        {
            foreach (Match span in SymbolSpan.Matches(field))
            {
                var code = span.Groups["code"];
                var value = (code.Success ? code : span.Groups["literal"]).Value.Trim();
                // Exclude the whole reference before tokenizing any directory or file name.
                if (value.Length == 0 || value.Contains('/') || value.Contains('\\') || FileOrLineReference.IsMatch(value))
                    continue;
                if (!code.Success)
                {
                    if (seen.Add(value))
                        symbols.Add(value);
                    continue;
                }
                foreach (var token in SyntaxFactory.ParseTokens(value))
                {
                    if (token.Kind() == SyntaxKind.IdentifierToken && seen.Add(token.ValueText))
                        symbols.Add(token.ValueText);
                }
            }
        }
        return symbols.ToArray();
    }

    private static bool NamesSymbol(string line, string symbol)
    {
        static bool IsWord(string text, int index) => CharUnicodeInfo.GetUnicodeCategory(text, index) is
            UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter or
            UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.NonSpacingMark or
            UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark or UnicodeCategory.DecimalDigitNumber or
            UnicodeCategory.ConnectorPunctuation;

        for (var start = line.IndexOf(symbol, StringComparison.Ordinal); start >= 0;
            start = line.IndexOf(symbol, start + 1, StringComparison.Ordinal))
        {
            var end = start + symbol.Length;
            var before = start >= 2 && char.IsSurrogatePair(line, start - 2) ? start - 2 : start - 1;
            if ((before < 0 || !IsWord(line, before)) && (end == line.Length || !IsWord(line, end)))
                return true;
        }
        return false;
    }

    private static (string Current, string Proposed)? GetCriterionRewrite(
        PlannerBriefAmendmentPayload amendment, string brief, out string? rejection)
    {
        rejection = null;
        var criteria = AcceptanceCriteriaParser.ParseDeclared(brief);
        if (amendment.CriterionIndex < 1 || amendment.CriterionIndex > criteria.Count ||
            amendment.ProposedText is not { } proposed || string.IsNullOrWhiteSpace(proposed))
            return null;

        var target = RewriteCriterionIndex.Match(proposed);
        if (target.Success && (!int.TryParse(target.Groups["index"].ValueSpan, out var index) ||
            index != amendment.CriterionIndex))
            return null;

        var current = criteria[amendment.CriterionIndex - 1];
        var currentOwnership = AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(current);
        var proposedOwnership = AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(proposed);
        // The brief editor carries the existing trailing region forward when it is omitted.
        if (proposedOwnership.Length > 0 &&
            !string.Equals(Regex.Replace(currentOwnership, @"\s+", " "), Regex.Replace(proposedOwnership, @"\s+", " "),
                StringComparison.Ordinal))
        {
            rejection = "criterion-owner-or-tag-changed";
            return null;
        }

        return (current, proposed);
    }

    private static (string Path, bool Bare)[] ExtractRewritePaths(string proposed, string brief)
    {
        var scope = ExplicitScope(brief);
        return RewritePathToken.Matches(proposed)
            .Select(token => (Text: token.Value.TrimEnd('.'), Bare: token.Groups["bare"].Success))
            .Select(token => (Path: (WorkerFilePath(token.Text) ?? token.Text.Trim('\x60')).Trim(), token.Bare))
            .Where(token =>
            {
                var normalized = PlannerBriefAmendmentBriefEditor.NormalizeScopePath(token.Path);
                return !scope.Any(item => PathComparer.Equals(item, normalized) || CoversDirectory(item, normalized));
            }).ToArray();
    }

    internal static Result Evaluate(string checkout, string brief, string path, string question) =>
        EvaluatePaths(checkout, brief, [path], question)[0];

    private static Result[] EvaluatePaths(string checkout, string brief, string[] paths, string question,
        (string Path, bool Bare)[]? rewritePaths = null, string[]? supplySymbols = null, string[]? omittedSymbols = null,
        Goal? workerGoal = null, string? purpose = null)
    {
        try
        {
            var root = ResolveFileSystemPath(Path.GetFullPath(checkout));
            var directories = ReadGit(root, "rev-parse", "--path-format=absolute", "--absolute-git-dir",
                "--git-common-dir", "--show-toplevel").TrimEnd('\r', '\n').ReplaceLineEndings("\n").Split('\n');
            if (directories.Length != 3 || !PathComparer.Equals(root, ResolveFileSystemPath(directories[2])))
                throw new InvalidOperationException("The goal checkout is not the repository root.");
            var metadata = directories[..2].Select(ResolveFileSystemPath).ToArray();
            var revision = ReadGit(root, "rev-parse", "--verify", "HEAD^{commit}").Trim();
            var denylist = LandingExecutor.LoadLandingDenylist(root, revision);
            var scope = ExplicitScope(brief, includeGlobDirectories: true);
            var citations = Citation.Matches(question)
                .Select(match => (Path: ReadCanonicalPath(root, match.Groups["path"].Value),
                    Line: int.TryParse(match.Groups["line"].ValueSpan, out var line) ? line : 0)).ToArray();
            if (rewritePaths is not null)
            {
                // Bare words can name files such as LICENSE, and dotted names can name test methods.
                var rootEntries = ReadGit(root, "ls-tree", "-z", "--format=%(objecttype)%x09%(path)", revision)
                    .Split('\0', StringSplitOptions.RemoveEmptyEntries);
                var rootNames = rootEntries.Select(entry => entry[(entry.IndexOf('\t') + 1)..]).ToHashSet(PathComparer);
                var rootFiles = rootEntries.Where(entry => !entry.StartsWith("tree\t", StringComparison.Ordinal))
                    .Select(entry => entry[(entry.IndexOf('\t') + 1)..]).ToHashSet(PathComparer);
                var citedPaths = citations.Select(citation => citation.Path.Relative).OfType<string>().ToHashSet(PathComparer);
                paths = rewritePaths.Where(token =>
                    {
                        var relative = token.Path.Replace('\\', '/');
                        return IsMetadata(relative) || (token.Bare ? rootFiles : rootNames).Contains(relative) ||
                            citedPaths.Contains(relative) || relative.Contains('/');
                    })
                    .Select(token => PlannerBriefAmendmentBriefEditor.NormalizeScopePath(token.Path))
                    .Distinct(PathComparer).ToArray();
            }
            var grounds = workerGoal is null ? null : AttributedFailureScopeGrounds.Read(workerGoal, revision, question);
            var evidence = grounds is null ? null : new AttributedFailureScopeGrounds.Evidence(root, revision, grounds);
            return paths.Select(path => CheckPath(root, revision, metadata, denylist, scope, citations, path,
                supplySymbols, omittedSymbols, evidence, purpose)).ToArray();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            return paths.Select(path => new Result(path, path, "", false, null, "",
                [new(ReasonCode.RepositoryUnavailable, path, ex.Message)])).ToArray();
        }
    }

    private static Result CheckPath(string root, string revision, string[] metadata,
        LandingExecutor.LoadedLandingDenylist denylist, string[] scope, (CanonicalPath Path, int Line)[] citations,
        string requested, string[]? supplySymbols, string[]? omittedSymbols, AttributedFailureScopeGrounds.Evidence? evidence,
        string? purpose)
    {
        var path = ReadCanonicalPath(root, requested);
        var canonical = path.Relative ?? path.Lexical ?? requested;
        var reasons = new List<Reason>();
        void Reject(ReasonCode code, string detail) => reasons.Add(new(code, canonical, detail));
        if (path.Error is { } error)
            reasons.Add(new(ReasonCode.InvalidOrOutsideRepository, canonical, error)
            {
                OutsidePath = path.OutsidePath
            });
        if (path.Lexical is { } lexical && (IsMetadata(lexical) ||
            metadata.Any(dir => IsWithin(dir, Path.Combine(root, lexical)))) ||
            path.Relative is { } resolved && IsMetadata(resolved) ||
            path.Absolute is { } absolute && metadata.Any(dir => IsWithin(dir, absolute)))
            Reject(ReasonCode.ProtectedMetadata, "Orchestrator or Git metadata");
        var identities = new[] { path.Lexical, path.Relative }.OfType<string>().Distinct(PathComparer).ToArray();
        var rules = denylist.Denylist.Match(identities).Concat(LandingDenylist.BuiltInDefault.Match(identities))
            .Select(hit => hit.RuleId).Distinct(StringComparer.Ordinal).ToArray();
        if (rules.Length != 0)
            Reject(ReasonCode.Denylisted, string.Join(", ", rules));
        if (identities.Any(identity => AuthorSourceSizeCeilingGrantPolicy.IsCeilingRaise(identity, purpose)))
            Reject(ReasonCode.CeilingRaise, AuthorSourceSizeCeilingGrantPolicy.Detail);
        if (path.Relative is null)
            return new(requested, canonical, revision, false, null, denylist.Source, reasons);

        var entry = ReadGit(root, "ls-tree", "-z", "--full-tree", revision, "--", $":(top,literal){canonical}");
        var exists = entry.StartsWith("100644 blob ", StringComparison.Ordinal) ||
            entry.StartsWith("100755 blob ", StringComparison.Ordinal);
        var newTest = !exists && entry.Length == 0 && IsUnder("tests", canonical);
        if (!exists && (entry.Length != 0 || (!newTest && !scope.Any(item => CoversDirectory(item, canonical)))))
            Reject(ReasonCode.MissingNotPermitted, "Expected a base-revision file or an allowed new-file location");

        var lines = citations.Where(citation => citation.Path.Error is null &&
            PathComparer.Equals(citation.Path.Relative, canonical)).Select(citation => citation.Line).ToArray();
        string? citation = null;
        string? content = null;
        var supplied = false;
        var searchDetail = "";
        if (exists && lines.Length == 0 && supplySymbols is not null && reasons.Count == 0)
        {
            if (supplySymbols.Length > 0)
            {
                content = ReadGit(root, "cat-file", "blob", $"{revision}:{canonical}");
                using var reader = new StringReader(content);
                for (var number = 1; reader.ReadLine() is { } line; number++)
                {
                    if (!supplySymbols.Any(symbol => NamesSymbol(line, symbol)))
                        continue;
                    citation = $"{canonical}:{number}";
                    supplied = true;
                    break;
                }
            }
            if (!supplied)
                searchDetail = supplySymbols.Length == 0 ? "; no symbols were named in the request"
                    : "; searched symbols: " + System.Text.Json.JsonSerializer.Serialize(supplySymbols);
        }
        else if (exists && lines.Length > 0)
        {
            content = ReadGit(root, "cat-file", "blob", $"{revision}:{canonical}");
            var lineCount = content.Count(character => character == '\n');
            if (content.Length > 0 && content[^1] != '\n')
                lineCount++;
            var cited = lines.FirstOrDefault(line => line > 0 && line <= lineCount);
            if (cited > 0)
                citation = $"{canonical}:{cited}";
        }
        if (citation is null && exists && reasons.Count == 0 && evidence?.Line(canonical) is { } groundedLine)
            return new(requested, canonical, revision, true, $"{canonical}:{groundedLine}", denylist.Source, reasons)
                { Grounding = evidence.Grounds };
        if (citation is null)
            Reject(newTest ? ReasonCode.NewFileUncited : ReasonCode.MissingCitation,
                exists ? $"Request must cite a line in this file at {revision}{searchDetail}" : $"No file to cite at {revision}");
        else if (reasons.Count == 0 && exists && IsUnder("tests", canonical) &&
            omittedSymbols is { Length: > 0 } && content is not null)
        {
            var reversed = omittedSymbols.Where(symbol => NamesSymbol(content, symbol)).ToArray();
            if (reversed.Length > 0 && !NamesDeclaration(content, supplySymbols ?? []))
                Reject(ReasonCode.UnnamedReversedExpectation,
                    $"condition (3): reversed a committed test expectation without naming a type or method declared " +
                    $"in this test file at {revision}. Omitted symbols: {System.Text.Json.JsonSerializer.Serialize(reversed)}");
        }
        return new(requested, canonical, revision, exists, citation, denylist.Source, reasons) { CitationSupplied = supplied };
    }

    private static bool NamesDeclaration(string content, string[] symbols)
    {
        foreach (var node in SyntaxFactory.ParseCompilationUnit(content).DescendantNodes())
        {
            var name = node switch
            {
                BaseTypeDeclarationSyntax type => type.Identifier.ValueText,
                DelegateDeclarationSyntax declaration => declaration.Identifier.ValueText,
                MethodDeclarationSyntax method => method.Identifier.ValueText,
                _ => null
            };
            if (!string.IsNullOrEmpty(name) && symbols.Any(symbol => NamesSymbol(symbol, name)))
                return true;
        }
        return false;
    }

    internal static bool NeedsReviewerGrant(string brief, string path)
    {
        var scope = ExplicitScope(brief);
        return scope.Length > 0 && !IsCovered(scope, PlannerBriefAmendmentBriefEditor.NormalizeScopePath(path));
    }

    private static bool IsCovered(string[] scope, string path) =>
        scope.Any(item => PathComparer.Equals(item, path) || CoversDirectory(item, path));

    private static string[] ExtractWorkerFileRequestPaths(MatchCollection requests, string brief)
    {
        var scope = ExplicitScope(brief);
        return requests.SelectMany(match => match.Groups["target"].Captures)
            .Select(capture => WorkerFilePath(capture.Value.TrimEnd('.')))
            .OfType<string>()
            .Select(PlannerBriefAmendmentBriefEditor.NormalizeScopePath)
            .Where(path => !IsCovered(scope, path))
            .Distinct(PathComparer).ToArray();
    }

    private static string? WorkerFilePath(string target)
    {
        if (Citation.Match(target) is { Success: true } citation)
        {
            var citedPath = citation.Groups["path"].Value;
            return citedPath.All(char.IsAsciiDigit) ? null : citedPath;
        }

        var path = target.Trim('\x60');
        return path.Contains('/') || path.Contains('\\') || Path.HasExtension(path) ? path : null;
    }

    private static string[] ExplicitScope(string brief, bool includeGlobDirectories = false)
    {
        var lines = brief.ReplaceLineEndings("\n").Split('\n');
        if (BriefScopeSectionSelector.FindScopeRegion(lines) is not { } region)
            return [];

        var scopeLines = lines[region.Start..region.End];
        var entries = GoalFileScopeInference.FromText("## Scope\n" + string.Join('\n', scopeLines))
            .Where(scope => scope.Provenance == FileScopeProvenance.Explicit).Select(scope => scope.Path);
        // Scope inference treats wildcards as evidence. For new-file placement, use the directory
        // prefix of standalone glob entries within the selected Scope section.
        if (includeGlobDirectories)
            entries = entries.Concat(scopeLines.Select(ExplicitGlobDirectory).OfType<string>());
        return entries.ToArray();
    }

    private static string? ExplicitGlobDirectory(string line)
    {
        var entry = line.Trim();
        if (entry.StartsWith("- ", StringComparison.Ordinal))
            entry = entry[2..].TrimStart();
        if (entry.Length >= 2 && entry[0] == '`' && entry[^1] == '`')
            entry = entry[1..^1];

        entry = entry.Replace('\\', '/');
        var wildcard = entry.IndexOfAny(['*', '?', '[']);
        if (wildcard < 0 || entry.Contains('`'))
            return null;

        var separator = entry.LastIndexOf('/', wildcard);
        var pathShape = entry.Replace('*', '_').Replace('?', '_').Replace('[', '_').Replace(']', '_');
        return separator > 0 && BriefScopeSectionSelector.IsRepositoryNeutralPath(pathShape + "/")
            ? entry[..(separator + 1)]
            : null;
    }

    private static bool CoversDirectory(string scope, string path)
    {
        var wildcard = scope.IndexOfAny(['*', '?', '[']);
        var directory = wildcard < 0 ? scope.EndsWith('/') ? scope.TrimEnd('/') : null
            : scope[..wildcard].Contains('/') ? scope[..scope.LastIndexOf('/', wildcard)] : "";
        return directory is not null && (directory.Length == 0 || IsUnder(directory, path) &&
            RepositoryPathOverlap.Classify(directory, path) == PathOverlapKind.DirectoryPrefix);
    }

    private static bool IsUnder(string directory, string path) => path.StartsWith(directory + "/", PathComparison);
    private static bool IsMetadata(string path) =>
        path.Split('/') is var parts && (parts[0].Equals(".orchestrator", StringComparison.OrdinalIgnoreCase) ||
            parts.Contains(".git", StringComparer.OrdinalIgnoreCase));

    private static bool IsWithin(string directory, string path)
    {
        directory = Path.TrimEndingDirectorySeparator(directory);
        return path.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    private sealed record CanonicalPath(string? Lexical, string? Relative, string? Absolute, string? Error,
        string? OutsidePath = null);

    private static CanonicalPath ReadCanonicalPath(string root, string input)
    {
        var raw = input.Trim().Replace('\\', '/');
        if (raw.Length == 0 || raw.StartsWith('/') || raw.Contains(':') || raw.Any(char.IsControl) ||
            raw.EndsWith('/') || raw.Split('/').Any(segment => segment is not ("." or "..") &&
                (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || segment.IndexOfAny(['*', '?', '[', '\x60']) >= 0 ||
                 OperatingSystem.IsWindows() && (segment.EndsWith('.') || segment.EndsWith(' ')))))
            return new(null, null, null, "Expected a literal repository-relative file path");
        string? lexical = null;
        try
        {
            var combined = Path.GetFullPath(raw, root);
            lexical = RelativeFile(root, combined, out var outside);
            if (lexical is null)
                return new(null, null, combined, "Path leaves or names the repository root", outside);
            var absolute = ResolveFileSystemPath(combined);
            var relative = RelativeFile(root, absolute, out outside);
            return new(lexical, relative, absolute, relative is null ? "Resolved path leaves or names the repository root" : null, outside);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new(lexical, null, null, ex.Message);
        }
    }

    private static string? RelativeFile(string root, string path, out string? outside)
    {
        var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        outside = relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? relative : null;
        return relative == "." || outside is not null ? null : relative;
    }

    private static string ResolveFileSystemPath(string path) => ResolveFullPath(Path.GetFullPath(path), 0);

    private static string ResolveFullPath(string path, int links)
    {
        if (links > 40)
            throw new IOException("Too many symbolic links in the path.");
        var current = Path.GetPathRoot(path)!;
        var segments = path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            var next = Path.Combine(current, segment);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(next); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                current = next;
                continue;
            }
            if (OperatingSystem.IsWindows())
            {
                var entry = new DirectoryInfo(current).EnumerateFileSystemInfos(segment)
                    .FirstOrDefault(item => PathComparer.Equals(item.Name, segment));
                next = entry?.FullName ?? throw new IOException("File name alias could not be resolved.");
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                FileSystemInfo link = (attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(next) : new FileInfo(next);
                var target = link.ResolveLinkTarget(returnFinalTarget: false) ?? throw new IOException("Unresolved file link.");
                next = ResolveFullPath(Path.GetFullPath(target.FullName), links + 1);
            }
            current = next;
        }
        return current;
    }

    internal static string ReadGit(string root, params string[] args)
    {
        var result = GitCli.RunWithRawUtf8Output(root, 10_000, args);
        return result.Succeeded && result.ProcessStarted && !result.DrainTimedOut
            ? result.Output : throw new InvalidOperationException($"Git {args[0]} failed: {result.Error}");
    }
}
