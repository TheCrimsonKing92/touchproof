using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Mcg.AgentOrchestrator.App.Orchestration.AuthorScopeGrantEligibility;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AttributedFailureScopeGrounds
{
    internal sealed record Grounds(string ReceiptId, string[] FailingTests, string[] Classes)
    {
        internal string PurposeSuffix => $" [Attributed failure receipt_id={ReceiptId}, failing classes: " +
            string.Join(", ", Classes.Select(name => name.Split('.').Last()).Distinct().Order(StringComparer.Ordinal)) +
            ". In grounded test files every Assert line must stay byte-identical and only setup and fixture lines may change.]";
    }

    internal static Grounds? Read(Goal goal, string revision, string question)
    {
        // Select the latest route before validating it so malformed evidence supersedes older routes.
        var lines = goal.Timeline.Reverse()
            .Where(entry => entry.GoalId == goal.Id && entry.Kind == ProgressKind.TaskRetried)
            .Select(entry => AttributedFailureDiagnosisOutcome.Lines(entry.Message))
            .FirstOrDefault(record => record[0].StartsWith("ATTRIBUTED_FAILURE_ROUTE", StringComparison.Ordinal));
        if (lines is null) return null;
        var header = Regex.Match(lines[0],
            @"\AATTRIBUTED_FAILURE_ROUTE source=\S+ candidate_sha=(\S+) receipt_id=([\w-]+) signature=\S+\z");
        if (!header.Success || !revision.Equals(header.Groups[1].Value, StringComparison.OrdinalIgnoreCase) ||
            lines.Length < 2 || !lines[1].StartsWith("failing_tests=", StringComparison.Ordinal))
            return null;

        var receipt = header.Groups[2].Value;
        foreach (Match quote in Regex.Matches(question,
            @"\breceipt(?:[_ -]?id)?(?:\s*[:=]\s*|\s+)[\x60""']?([\w-]+)", RegexOptions.IgnoreCase))
        {
            if (quote.Groups[1].Value != receipt) return null;
        }

        var tests = lines[1]["failing_tests=".Length..].Split(',', StringSplitOptions.TrimEntries);
        var classes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var test in tests)
        {
            var parts = test.Split(new[] { '(', '[' }, 2)[0].Split('.');
            if (parts.Length < 2 || !parts.All(SyntaxFacts.IsValidIdentifier)) return null;
            classes.Add(string.Join(".", parts[..^1]));
        }
        return new(receipt, tests, classes.Order(StringComparer.Ordinal).ToArray());
    }

    internal sealed class Evidence
    {
        private readonly string root;
        private readonly string revision;
        private readonly AttributedFailureScopeGitReads _reads;
        private readonly Lazy<Dictionary<string, List<ClassDeclarationSyntax>>> _tests;
        private readonly Lazy<string> _base;
        internal Grounds Grounds { get; }

        internal Evidence(string root, string revision, Grounds grounds)
        {
            this.root = root;
            this.revision = revision;
            Grounds = grounds;
            _reads = new(root);
            _tests = new(FindTests);
            _base = new(() => _reads.MergeBase(revision) ??
                ReadGit(root, "merge-base", $"refs/heads/{TrunkBranchName.Default}", revision).Trim());
        }

        private HashSet<string>? _changed;
        private HashSet<string>? _changedNames;

        internal int? Line(string path)
        {
            try
            {
                if (path.StartsWith("tests/", StringComparison.Ordinal))
                    return _tests.Value.TryGetValue(path, out var matches) ? LineOf(matches[0]) : null;
                if (!path.StartsWith("src/", StringComparison.Ordinal)) return null;
                _changed ??= _reads.ChangedSourcePaths(_base.Value, revision) ??
                    ReadGit(root, "diff", "--no-renames", "--name-only", "-z", _base.Value, revision, "--", "src/")
                    .Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
                if (_changed.Contains(path)) return 1;
                if (!path.EndsWith(".cs", StringComparison.Ordinal)) return null;

                var references = _tests.Value.Values.SelectMany(classes => classes)
                    .SelectMany(type => type.DescendantNodes().OfType<SimpleNameSyntax>())
                    .Select(name => name.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
                var types = Parse(revision, path).DescendantNodes().OfType<BaseTypeDeclarationSyntax>()
                    .Where(type => references.Contains(type.Identifier.ValueText)).ToArray();
                if (types.Length == 0) return null;
                _changedNames ??= ChangedReferences();
                var match = types.FirstOrDefault(type => _changedNames.Contains(type.Identifier.ValueText));
                return match is null ? null : LineOf(match);
            }
            catch (InvalidOperationException)
            {
                // Unavailable Git evidence leaves ordinary citation handling in control.
                return null;
            }
            finally
            {
                _reads.EndRead();
            }
        }

        private static int LineOf(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

        private CompilationUnitSyntax Parse(string commit, string path) =>
            SyntaxFactory.ParseCompilationUnit(_reads.ReadBlob(commit, path) ??
                ReadGit(root, "cat-file", "blob", $"{commit}:{path}"));

        private Dictionary<string, List<ClassDeclarationSyntax>> FindTests()
        {
            var grounds = Grounds;
            var args = grounds.Classes.SelectMany(name => new[] { "-e", name.Split('.').Last() }).ToArray();
            var files = ReadGit(root, ["grep", "-l", "-z", "-F", "-w", .. args, revision, "--", "tests/**/*.cs", "tests/*.cs"]);
            var declarations = new List<(string Path, string FullName, ClassDeclarationSyntax Type)>();
            foreach (var file in files.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var path = file[(revision.Length + 1)..];
                foreach (var type in Parse(revision, path).DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    var names = type.AncestorsAndSelf().Reverse().Select(node => node switch
                    {
                        BaseNamespaceDeclarationSyntax ns => ns.Name.ToString(),
                        TypeDeclarationSyntax parent => parent.Identifier.ValueText,
                        _ => null
                    }).OfType<string>();
                    declarations.Add((path, string.Join(".", names), type));
                }
            }

            var result = new Dictionary<string, List<ClassDeclarationSyntax>>(StringComparer.Ordinal);
            foreach (var identity in grounds.Classes)
            {
                var matches = declarations.Where(item => identity.Contains('.')
                    ? item.FullName == identity : item.Type.Identifier.ValueText == identity).ToArray();
                if (matches.Select(item => item.FullName).Distinct().Count() != 1 ||
                    (matches.Length > 1 && matches.Any(item => !item.Type.Modifiers.Any(SyntaxKind.PartialKeyword))))
                    continue;
                foreach (var item in matches)
                {
                    if (!result.TryGetValue(item.Path, out var types)) result[item.Path] = types = [];
                    types.Add(item.Type);
                }
            }
            return result;
        }

        // Parse complete blobs so multiline comments and literals retain their lexical context.
        private HashSet<string> ChangedReferences()
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            var paths = ReadGit(root, "diff", "--name-only", "--no-renames", "-z", _base.Value, revision, "--", "*.cs");
            foreach (var path in paths.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var patch = ReadGit(root, "diff", "--no-renames", "--no-ext-diff", "--no-textconv", "-U0",
                    _base.Value, revision, "--", $":(literal){path}");
                var hunks = Regex.Matches(patch, @"(?m)^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@");
                foreach (var (commit, index) in new[] { (_base.Value, 1), (revision, 3) })
                {
                    var lines = new HashSet<int>();
                    foreach (Match hunk in hunks)
                    {
                        var start = int.Parse(hunk.Groups[index].Value, System.Globalization.CultureInfo.InvariantCulture);
                        var count = hunk.Groups[index + 1];
                        lines.UnionWith(Enumerable.Range(start, count.Success
                            ? int.Parse(count.Value, System.Globalization.CultureInfo.InvariantCulture) : 1));
                    }
                    if (lines.Count == 0) continue;
                    foreach (var name in Parse(commit, path).DescendantNodes().OfType<SimpleNameSyntax>())
                        if (lines.Contains(LineOf(name))) names.Add(name.Identifier.ValueText);
                }
            }
            return names;
        }
    }
}
