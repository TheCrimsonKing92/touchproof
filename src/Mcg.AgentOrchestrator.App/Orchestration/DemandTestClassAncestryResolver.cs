using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptanceTestClassSourceScannerFactAncestry;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class DemandTestClassAncestryResolver(
    IReadOnlyList<string> sources, Func<string, string?> readText, Func<string, AncestryFile?> readFacts)
{
    private const string Trivia = @"(?:\s|/\*[\s\S]*?\*/|//[^\r\n]*)+";
    private const string Escape = @"\\(?:u[0-9a-fA-F]{4}|U[0-9a-fA-F]{8})";
    private const string Identifier = @"(?<name>@?(?:[\p{L}\p{Nl}_]|" + Escape +
        @")(?:[\p{L}\p{Nl}\p{Nd}\p{Pc}\p{Mn}\p{Mc}\p{Cf}]|" + Escape + ")*)";

    private sealed record CandidateFiles(Dictionary<string, List<string>> ByName, List<string> WithGlobalUsing);
    private CandidateFiles? _candidates;

    internal DemandTestClassAncestryResolver(IReadOnlyList<string> sources, Func<string, string?> readText,
        Func<string, CompilationUnitSyntax?> readRoot) : this(sources, readText, path => ExtractReadable(readRoot(path)))
    {
    }

    internal int ParsedFileCount { get; private set; }

    internal HashSet<string> Resolve(string startFile, CompilationUnitSyntax root) =>
        Resolve([startFile], root.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Where(item => item.Modifiers.Any(SyntaxKind.PartialKeyword))
            .Select(item => item.Identifier.ValueText), _ => ExtractReadable(root), followStartClasses: true);

    internal HashSet<string> Resolve(IEnumerable<string> startFiles, string seedName) =>
        Resolve(startFiles, [seedName], readFacts, followStartClasses: false);

    private HashSet<string> Resolve(IEnumerable<string> startFiles, IEnumerable<string> seedNames,
        Func<string, AncestryFile?> readStart, bool followStartClasses)
    {
        var files = new Dictionary<string, AncestryFile?>(StringComparer.Ordinal);
        var needed = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>();
        foreach (var name in seedNames) Need(name);
        foreach (var path in startFiles)
        {
            if (Read(path, readStart) is not { } file) continue;
            if (followStartClasses)
                foreach (var item in file.Classes) NeedDependencies(item);
        }

        var candidates = _candidates ??= DiscoverCandidates(sources, readText);
        foreach (var path in candidates.WithGlobalUsing) Read(path, readFacts);

        while (pending.TryDequeue(out var name))
        {
            if (!candidates.ByName.TryGetValue(name, out var paths)) continue;
            foreach (var path in paths)
            {
                if (Read(path, readFacts) is not { } file) continue;
                foreach (var item in file.Classes)
                    if (SimpleName(item.LookupName) == name) NeedDependencies(item);
            }
        }

        ParsedFileCount = files.Count;
        return AcceptanceTestClassSourceScannerFactAncestry.Resolve(files.Values);

        AncestryFile? Read(string path, Func<string, AncestryFile?> read)
        {
            if (files.TryGetValue(path, out var file)) return file;
            file = read(path);
            files.Add(path, file);
            if (file is not null)
                foreach (var directive in file.GlobalUsings) NeedAttribute(directive.Target);
            return file;
        }

        void NeedDependencies(AncestryClass item)
        {
            if (item.BaseName is { } baseName) Need(baseName);
            foreach (var attribute in item.Attributes) NeedAttribute(attribute);
            foreach (var scope in item.Scopes)
                foreach (var directive in scope.Usings)
                    if (directive.Alias is not null) NeedAttribute(directive.Target);
        }

        void NeedAttribute(string name)
        {
            Need(name);
            Need(name + "Attribute");
        }

        void Need(string name)
        {
            var simpleName = SimpleName(name);
            if (needed.Add(simpleName)) pending.Enqueue(simpleName);
        }
    }

    private static AncestryFile? ExtractReadable(CompilationUnitSyntax? root) =>
        root is null || root.ContainsDiagnostics ? null : Extract(root);

    private static string SimpleName(string name) => name[(name.LastIndexOfAny(['.', ':']) + 1)..].TrimStart('@');

    private static CandidateFiles DiscoverCandidates(IReadOnlyList<string> sources, Func<string, string?> readText)
    {
        var byName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var withGlobalUsing = new List<string>();
        foreach (var path in sources)
        {
            if (readText(path) is not { } source) continue;
            var hasGlobalUsing = GlobalUsing().IsMatch(source);

            // Directives can separate declaration tokens or hide intervening source text.
            // Lex those files to recover active token adjacency without building a syntax tree.
            if (source.Contains('#'))
            {
                source = string.Join(' ', SyntaxFactory.ParseTokens(source).Select(token => token.Text));
                hasGlobalUsing = hasGlobalUsing || GlobalUsing().IsMatch(source);
            }
            if (hasGlobalUsing) withGlobalUsing.Add(path);

            // Text discovery also sees declaration-shaped strings and comments. Extract filters
            // those out, while matches that merely mention an identifier never trigger a parse.
            foreach (Match match in Declaration().Matches(source))
            {
                var spelling = match.Groups["name"].Value;
                var name = spelling.Contains('\\') ? SyntaxFactory.ParseToken(spelling).ValueText : spelling.TrimStart('@');
                if (!byName.TryGetValue(name, out var paths)) byName.Add(name, paths = []);
                if (paths.Count == 0 || paths[^1] != path) paths.Add(path);
            }
        }
        return new CandidateFiles(byName, withGlobalUsing);
    }

    [GeneratedRegex(@"\bglobal" + Trivia + @"using\b", RegexOptions.CultureInvariant)]
    private static partial Regex GlobalUsing();

    // Consume only the keyword so a match in a comment cannot hide the next keyword.
    [GeneratedRegex(@"\b(?:(?:class|struct|interface)(?=" + Trivia + Identifier + ")|record(?=" + Trivia +
        "(?:(?:class|struct)" + Trivia + ")?" + Identifier + ")|using(?=" + Trivia + Identifier +
        "(?:" + Trivia + @")?=))", RegexOptions.CultureInvariant)]
    private static partial Regex Declaration();
}
