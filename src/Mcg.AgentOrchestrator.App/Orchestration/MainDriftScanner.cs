using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// This scan recognizes C# declaration and reference shapes in patches. It does not
// resolve overloads, aliases, or references in other languages.
internal sealed class MainDriftScanner
{
    private const string Identifier = @"@?[\p{L}_][\p{L}\p{M}\p{Nd}\p{Pc}]*";
    private const string QualifiedName = Identifier + @"(?:\s*\.\s*" + Identifier + ")*";
    private const string DeclarationPrefix = @"^\s*(?:\[[^\]]*\]\s*)*(?:(?:public|protected|internal|private|static|partial|sealed|abstract|readonly|volatile|const|new|virtual|override|async|unsafe|extern|required|ref|file)\s+)*";
    // Track nested tuple parentheses with a balancing group.
    private const string TupleType = @"\((?>[^()]+|(?<tupleDepth>\()|(?<-tupleDepth>\)))*(?(tupleDepth)(?!))\)";
    private static readonly HashSet<string> ReservedKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const",
        "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern",
        "false", "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface",
        "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
        "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc",
        "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked",
        "unsafe", "ushort", "using", "virtual", "void", "volatile", "while"
    };
    private static readonly Regex Identifiers = new(Identifier);
    private static readonly Regex Hunk = new(@"^@@ -\d+(?:,\d+)? \+(?<line>\d+)(?:,\d+)? @@");
    private static readonly Regex Trivias = new(
        """"//[^\r\n]*|/\*[\s\S]*?\*/|(?<raw>"{3,})[\s\S]*?\k<raw>|(?:\$@|@\$|@)"(?:""|[^"])*"|\$?"(?:\\.|[^"\\\r\n])*"|'(?:\\.|[^'\\\r\n])*'"""");
    private static readonly Regex Delimiters = new(@"[{};()\[\]]");
    private static readonly Regex NamespaceHeader = new(@"^\s*namespace\s+(?<name>" + QualifiedName + @")\s*$");
    private static readonly Regex TypeHeader = new(DeclarationPrefix
        + @"(?:class|struct|interface|enum|record(?:\s+(?:class|struct))?)\s+(?<name>" + Identifier + @")\b");
    private static readonly Regex MemberHeader = new(DeclarationPrefix
        + "(?:" + QualifiedName + @"(?:\s*<[^;={}]*?>)?|" + TupleType + ")"
        + @"(?:\s*\??\s*\[[,\s]*\])*\??\s+(?<name>" + Identifier
        + @")(?:\s*<[^;={}]*?>)?\s*(?=\(|=>|=|$)");
    private static readonly Regex UsingStatic = new(@"\busing\s+static\s+(?:global\s*::\s*)?(?<name>" + QualifiedName + @")\s*;");
    private static readonly Regex BaseType = new(@"(?:^|,)\s*(?<name>" + QualifiedName + @")");
    private static readonly Regex Qualifier = new(@"(?<name>" + QualifiedName + @")\s*\.\s*\G", RegexOptions.RightToLeft);
    private static readonly Regex Dot = new(@"\.\s*\G", RegexOptions.RightToLeft);

    internal MainDriftReceipt Scan(GoalId goalId, string goalWorktree, string mainRevision, string goalRevision)
    {
        var main = ReadGit("rev-parse", "--verify", "--end-of-options", $"{mainRevision}^{{commit}}").Trim();
        var goal = ReadGit("rev-parse", "--verify", "--end-of-options", $"{goalRevision}^{{commit}}").Trim();
        var mergeBase = ReadGit("merge-base", main, goal).Trim();
        if (mergeBase == main)
            return new MainDriftReceipt(goalId, main, goal, mergeBase, [], []);

        var conflictPaths = ReadConflictPaths();
        var goalPatch = ReadGit("diff", "--no-color", "--no-ext-diff", "--no-textconv", "--no-renames",
            "--default-prefix", "-U1000000", mergeBase, goal, "--", "*.cs");
        var (removed, changed) = FindChangedDeclarations(goalPatch);
        var candidates = removed.Union(changed).ToLookup(declaration => declaration.Symbol.Name, StringComparer.Ordinal);
        var collisions = new HashSet<MainDriftSymbolCollision>();
        var overlaps = new HashSet<MainDriftSymbolOverlap>();
        if (candidates.Count > 0)
        {
            var mainPatches = ReadGit("log", "--no-color", "--no-ext-diff", "--no-textconv", "--no-renames",
                "--default-prefix", "--no-notes", "--no-decorate", "--no-show-signature", "--diff-merges=off",
                "-U0", "-p", "--format=%x00%H", $"{mergeBase}..{main}", "--", "*.cs");
            foreach (var patch in ReadPatches(mainPatches))
            {
                var added = patch.Lines.Where(line => line.Kind == '+').ToArray();
                if (patch.NewPath is not { } path || !added.Any(line =>
                        Identifiers.Matches(line.Text).Any(word => candidates.Contains(word.Value.TrimStart('@')))))
                    continue;

                var source = ReadSource(ReadGit("show", $"{patch.Commit}:{path}"));
                foreach (var reference in FindReferences(source, added, candidates))
                {
                    if (removed.Contains(reference))
                        collisions.Add(new MainDriftSymbolCollision(reference.Symbol.Name, reference.Path, patch.Commit, path));
                    if (changed.Contains(reference))
                        overlaps.Add(new MainDriftSymbolOverlap(reference.Symbol.Name, reference.Path, patch.Commit, path));
                }
            }
        }

        return new MainDriftReceipt(goalId, main, goal, mergeBase, conflictPaths, collisions
            .OrderBy(collision => collision.Identifier, StringComparer.Ordinal)
            .ThenBy(collision => collision.GoalPath, StringComparer.Ordinal)
            .ThenBy(collision => collision.MainCommit, StringComparer.Ordinal)
            .ThenBy(collision => collision.MainPath, StringComparer.Ordinal)
            .ToArray(), overlaps
            .OrderBy(overlap => overlap.Identifier, StringComparer.Ordinal)
            .ThenBy(overlap => overlap.GoalPath, StringComparer.Ordinal)
            .ThenBy(overlap => overlap.MainCommit, StringComparer.Ordinal)
            .ThenBy(overlap => overlap.MainPath, StringComparer.Ordinal)
            .ToArray());

        string ReadGit(params string[] args)
        {
            var result = GitCli.RunWithUtf8Output(goalWorktree, args);
            if (!result.Succeeded || result.DrainTimedOut)
                throw GitFailure(args[0], result);
            return result.Output;
        }

        string[] ReadConflictPaths()
        {
            var objects = ReadGit("rev-parse", "--path-format=absolute", "--git-path", "objects").TrimEnd('\r', '\n');
            var quarantine = CreateQuarantine(goalWorktree);
            try
            {
                var environment = new Dictionary<string, string>
                {
                    ["GIT_OBJECT_DIRECTORY"] = quarantine.FullName,
                    ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = objects
                };
                var result = GitCli.RunWithEnvironment(goalWorktree, environment,
                    "merge-tree", "--write-tree", "--name-only", "--no-messages", "-z", main, goal);
                var fields = result.Output.Split('\0');
                // NUL-delimited paths are literal. In particular, quotes in names are not escapes here.
                if (!result.ProcessStarted || result.DrainTimedOut || result.ExitCode is not (0 or 1)
                    || fields.Length < 2 || fields[0].Length != main.Length || !fields[0].All(Uri.IsHexDigit)
                    || fields[^1].Length != 0 || (result.ExitCode == 1 && fields.Length < 3))
                    throw GitFailure("merge-tree", result);

                return result.Succeeded ? [] : fields.Skip(1)
                    .Where(path => path.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            }
            finally
            {
                RecursiveDirectoryRemoval.Delete(quarantine.FullName);
            }
        }

        InvalidOperationException GitFailure(string subcommand, GitCli.GitResult result) =>
            new($"git {subcommand} failed while scanning main '{mainRevision}' and goal '{goalRevision}' "
                + $"(exit {result.ExitCode}): {result.Error.Trim()}");
    }

    private static DirectoryInfo CreateQuarantine(string goalWorktree)
    {
        // A worker's TEMP can point inside its own worktree.
        var tempRoot = OrchestratorTempRoot.GetRoot();
        if (!IsOutsideWorktree(tempRoot))
        {
            var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            tempRoot = localData.Length == 0 ? localData : OrchestratorTempRoot.GetRoot(localData);
            if (tempRoot.Length == 0 || !IsOutsideWorktree(tempRoot))
                throw new InvalidOperationException($"No merge-tree quarantine location outside '{goalWorktree}'.");
        }

        return Directory.CreateDirectory(Path.Combine(tempRoot, $"mcg-main-drift-{Guid.NewGuid():N}"));

        bool IsOutsideWorktree(string path)
        {
            var relative = Path.GetRelativePath(goalWorktree, path);
            return Path.IsPathRooted(relative) || relative == ".."
                || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
        }
    }

    private static (HashSet<GoalDeclaration> Removed, HashSet<GoalDeclaration> Changed)
        FindChangedDeclarations(string goalPatch)
    {
        var before = new HashSet<GoalDeclaration>();
        var after = new HashSet<Symbol>();
        var changed = new HashSet<GoalDeclaration>();
        foreach (var patch in ReadPatches(goalPatch))
        {
            if (patch.OldPath is { } oldPath)
                Collect(patch, oldPath, '-', '+');
            if (patch.NewPath is { } newPath)
                Collect(patch, newPath, '+', '-');
        }
        before.RemoveWhere(declaration => after.Contains(declaration.Symbol));
        return (before, changed);

        void Collect(Patch patch, string path, char changedKind, char otherKind)
        {
            var lines = patch.Lines.Where(line => line.Kind != otherKind).ToArray();
            var source = ReadSource(string.Join('\n', lines.Select(line => line.Text)));
            var lineIndex = 0;
            var lineEnd = source.Code.IndexOf('\n');
            foreach (var declaration in source.Declarations)
            {
                while (lineEnd >= 0 && lineEnd < declaration.Offset)
                {
                    lineIndex++;
                    lineEnd = source.Code.IndexOf('\n', lineEnd + 1);
                }

                var entry = new GoalDeclaration(declaration.Symbol, path);
                if (lines[lineIndex].Kind == changedKind)
                    changed.Add(entry);
                if (changedKind == '-')
                    before.Add(entry);
                else
                    after.Add(declaration.Symbol);
            }
        }
    }

    private static IEnumerable<GoalDeclaration> FindReferences(
        SourceFile source, PatchLine[] added, ILookup<string, GoalDeclaration> candidates)
    {
        var declarations = source.Declarations.Select(declaration => declaration.Offset).ToHashSet();
        var lineNumber = 1;
        var start = 0;
        foreach (var line in added)
        {
            while (lineNumber < line.Number && start < source.Code.Length)
            {
                var newline = source.Code.IndexOf('\n', start);
                start = newline >= 0 ? newline + 1 : source.Code.Length;
                lineNumber++;
            }
            var end = source.Code.IndexOf('\n', start);
            if (end < 0)
                end = source.Code.Length;

            foreach (Match word in Identifiers.Matches(source.Code[start..end]))
            {
                var offset = start + word.Index;
                if (declarations.Contains(offset))
                    continue;
                foreach (var candidate in candidates[word.Value.TrimStart('@')])
                {
                    if (RefersToOldLocation(source, offset, candidate.Symbol))
                        yield return candidate;
                }
            }
        }
    }

    private static bool RefersToOldLocation(SourceFile source, int offset, Symbol symbol)
    {
        var qualifier = Qualifier.Match(source.Code, offset);
        if (qualifier.Success)
        {
            var owner = NormalizeName(qualifier.Groups["name"].Value);
            if (owner is not ("this" or "base"))
                return NameMatches(symbol.Owner, owner);
        }
        else if (Dot.Match(source.Code, offset).Success)
        {
            return false;
        }

        return symbol.IsTopLevelType
            || source.StaticImports.Any(import => NameMatches(symbol.Owner, import))
            || source.Types.Any(type => type.Start <= offset && offset < type.End
                && (type.Name == symbol.Owner || type.Bases.Any(baseType => NameMatches(symbol.Owner, baseType))));
    }

    private static SourceFile ReadSource(string text)
    {
        var code = Trivias.Replace(text, match => string.Concat(match.Value.Select(ch => ch == '\n' ? '\n' : ' ')));
        var declarations = new List<Declaration>();
        var types = new List<TypeScope>();
        var blocks = new Stack<Frame?>();
        var fileNamespace = "";
        var start = 0;
        var grouping = 0;
        foreach (Match delimiter in Delimiters.Matches(code))
        {
            var token = code[delimiter.Index];
            if (token is '(' or '[')
            {
                grouping++;
                continue;
            }
            if (token is ')' or ']')
            {
                grouping--;
                continue;
            }
            if (grouping != 0)
                continue;

            var parent = blocks.Count > 0 ? blocks.Peek() : new Frame(fileNamespace, false, 0, []);
            var header = code[start..delimiter.Index];
            var headerStart = start;
            start = delimiter.Index + 1;
            if (token == '}')
            {
                if (blocks.TryPop(out var closed) && closed is { IsType: true })
                    types.Add(new TypeScope(closed.Name, closed.Start, delimiter.Index, closed.Bases));
                continue;
            }

            Frame? next = null;
            if (parent is not null)
            {
                var namespaceMatch = NamespaceHeader.Match(header);
                var typeMatch = TypeHeader.Match(header);
                if (namespaceMatch.Success && !parent.IsType)
                {
                    var qualified = JoinName(parent.Name, NormalizeName(namespaceMatch.Groups["name"].Value));
                    if (token == ';')
                        fileNamespace = qualified;
                    else
                        next = new Frame(qualified, false, start, []);
                }
                else if (typeMatch.Success)
                {
                    var type = AddDeclaration(typeMatch, !parent.IsType);
                    // The type's base list comes after its name and before any generic constraints.
                    var basesOffset = header.IndexOf(':', typeMatch.Length);
                    var bases = basesOffset < 0 ? [] : BaseType.Matches(header[(basesOffset + 1)..])
                        .Select(match => NormalizeName(match.Groups["name"].Value)).ToArray();
                    next = new Frame(JoinName(parent.Name, type), true, headerStart, bases);
                }
                else if (parent.IsType && MemberHeader.Match(header) is { Success: true } member
                    && !ReservedKeywords.Contains(member.Groups["name"].Value))
                {
                    AddDeclaration(member, isTopLevelType: false);
                }
            }
            if (token == '{')
                blocks.Push(next);

            string AddDeclaration(Match match, bool isTopLevelType)
            {
                var name = match.Groups["name"];
                var identifier = name.Value.TrimStart('@');
                declarations.Add(new Declaration(new Symbol(identifier, parent!.Name, isTopLevelType), headerStart + name.Index));
                return identifier;
            }
        }

        return new SourceFile(code, declarations, types,
            UsingStatic.Matches(code).Select(match => NormalizeName(match.Groups["name"].Value)).ToArray());
    }

    private static bool NameMatches(string qualified, string written) =>
        qualified == written || qualified.EndsWith("." + written, StringComparison.Ordinal);

    private static string NormalizeName(string name) =>
        string.Concat(name.Where(ch => !char.IsWhiteSpace(ch) && ch != '@'));

    private static string JoinName(string parent, string name) =>
        parent.Length == 0 ? name : $"{parent}.{name}";

    private static IEnumerable<Patch> ReadPatches(string text)
    {
        using var reader = new StringReader(text);
        var commit = "";
        Patch? patch = null;
        var inHunk = false;
        var newLine = 0;
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith('\0') || line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                if (patch is not null)
                    yield return patch;
                inHunk = false;
                if (line.StartsWith('\0'))
                {
                    commit = line[1..];
                    patch = null;
                }
                else
                {
                    patch = new Patch(commit);
                }
            }
            else if (patch is not null)
            {
                var hunk = Hunk.Match(line);
                if (hunk.Success)
                {
                    inHunk = true;
                    newLine = int.Parse(hunk.Groups["line"].Value, System.Globalization.CultureInfo.InvariantCulture);
                }
                else if (inHunk && line.Length > 0 && line[0] is ' ' or '+' or '-')
                {
                    patch.Lines.Add(new PatchLine(line[0], newLine, line[1..]));
                    if (line[0] != '-')
                        newLine++;
                }
                else if (!inHunk && line.StartsWith("--- ", StringComparison.Ordinal))
                {
                    patch.OldPath = ReadPath(line[4..]);
                }
                else if (!inHunk && line.StartsWith("+++ ", StringComparison.Ordinal))
                {
                    patch.NewPath = ReadPath(line[4..]);
                }
            }
        }
        if (patch is not null)
            yield return patch;

        static string? ReadPath(string field)
        {
            var path = GitCli.UnquotePath(field.TrimEnd('\t'));
            return path == "/dev/null" ? null : path[2..];
        }
    }

    private sealed class Patch(string commit)
    {
        public string Commit { get; } = commit;
        public string? OldPath { get; set; }
        public string? NewPath { get; set; }
        public List<PatchLine> Lines { get; } = [];
    }

    private readonly record struct PatchLine(char Kind, int Number, string Text);
    private readonly record struct Symbol(string Name, string Owner, bool IsTopLevelType);
    private readonly record struct Declaration(Symbol Symbol, int Offset);
    private readonly record struct GoalDeclaration(Symbol Symbol, string Path);
    private sealed record Frame(string Name, bool IsType, int Start, string[] Bases);
    private sealed record TypeScope(string Name, int Start, int End, string[] Bases);
    private sealed record SourceFile(string Code, List<Declaration> Declarations, List<TypeScope> Types, string[] StaticImports);
}
