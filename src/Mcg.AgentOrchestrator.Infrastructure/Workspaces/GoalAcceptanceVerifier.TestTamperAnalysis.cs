using System.Text;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class TestTamperAnalysis
{
    private static readonly Regex TestAttrPattern = new(
        @"^\s*\[\s*(?:Xunit\.)?(?:Fact|Theory)\s*(?:\(|,|\])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TestMethodDeclarationPattern = new(
        @"\b(?:public|internal|protected|private)\s+(?:static\s+)?(?:async\s+)?(?:[\w<>,.?\[\]]+\s+)+(?<name>[A-Za-z_]\w*)\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DiffContainingTypePattern = new(
        @"\b(?:class|struct|record(?:\s+class|\s+struct)?)\s+(?<name>[A-Za-z_]\w*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TautologyPattern = new(
        @"Assert\.True\(\s*true\s*\)|Assert\.False\(\s*false\s*\)|Assert\.Equal\(\s*(?<v>\w+)\s*,\s*\k<v>\s*\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex HunkRangePattern = new(
        @"^@@ -([0-9]{1,9})(?:,([0-9]{1,9}))? \+([0-9]{1,9})(?:,([0-9]{1,9}))? @@",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static string[] DiffBaseArgs(string integrationBranch) => ["git", "diff", "--unified=0", $"{integrationBranch}...HEAD"];

    internal static async Task<AcceptanceCheckResult> RunTestTamperCheckAsync(
        Func<string[], string, TimeSpan, CancellationToken, Task<GoalAcceptanceVerifier.CommandResult>> runner,
        AcceptanceGateEngineSettings engineSettings,
        string worktreePath,
        string integrationBranch,
        IReadOnlyList<string> sanctionedRemovedTests,
        CancellationToken cancellationToken)
    {
        const string CheckName = "test tamper guard";

        string[] diffArgs = [.. DiffBaseArgs(integrationBranch)];

        var result = await runner(
            diffArgs,
            worktreePath,
            engineSettings.ResolveCheckTimeout(null),
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0)
            return new AcceptanceCheckResult(CheckName, true, 0, null, Advisory: true, ResultSummary: "diff unavailable");

        var diff = FilterTestFileDiffSections(GitOutput(result));
        var lines = diff.Split('\n');
        var patches = ReadSourcePatches(lines);
        var names = PossibleHelperNames(patches, lines);
        var sources = names.Count == 0 || result.CaptureLimited
            ? null
            : await ReadBaseTestSourcesAsync(args => runner(
                args, worktreePath, engineSettings.ResolveCheckTimeout(null), cancellationToken),
                integrationBranch, diff, patches, names, lines).ConfigureAwait(false);
        var analysis = AnalyzeTestFileDiff(lines, sanctionedRemovedTests, patches, names, sources);
        var degradationCount = analysis.Degradations.Count;
        var summary = degradationCount == 0
            ? "no test degradation detected"
            : $"{degradationCount} test degradation signal(s)";
        if (analysis.HelperCredits.Count > 0 && degradationCount == 0)
            summary += $"; {analysis.HelperCredits.Count} helper credit(s)";

        return new AcceptanceCheckResult(
            CheckName, degradationCount == 0, degradationCount == 0 ? 0 : 1,
            degradationCount + analysis.HelperCredits.Count == 0 ? null :
                string.Join(Environment.NewLine, analysis.Degradations.Concat(analysis.HelperCredits)),
            Advisory: true,
            ResultSummary: summary);
    }

    internal static bool IsTestFile(string path) =>
        path.Contains("Tests", StringComparison.OrdinalIgnoreCase);

    internal sealed record TestTamperDiffAnalysis(
        IReadOnlyList<string> Degradations,
        IReadOnlyList<string> HelperCredits);

    internal static TestTamperDiffAnalysis AnalyzeTestFileDiff(
        string diff,
        IReadOnlyList<string> sanctionedRemovedTests,
        IReadOnlyDictionary<string, string>? baseTestSources)
    {
        var lines = diff.Split('\n');
        var patches = ReadSourcePatches(lines);
        return AnalyzeTestFileDiff(lines, sanctionedRemovedTests, patches, PossibleHelperNames(patches, lines), baseTestSources);
    }

    private static TestTamperDiffAnalysis AnalyzeTestFileDiff(
        string[] diffLines,
        IReadOnlyList<string> sanctionedRemovedTests,
        IReadOnlyList<SourcePatch> patches,
        HashSet<string> possibleNames,
        IReadOnlyDictionary<string, string>? baseTestSources)
    {
        var signals = new List<string>();
        var helperCredits = new List<string>();
        HashSet<int> helperAssertionLines = baseTestSources is null || possibleNames.Count == 0
            ? []
            : FindHelperAssertionCredits(diffLines, patches, possibleNames, baseTestSources, sanctionedRemovedTests, helperCredits);
        var fileStats = new List<TestFileDiffStats>();
        string? currentFile = null;
        string? pendingFile = null;
        int assertRemoved = 0, assertAdded = 0;
        int testAttrRemoved = 0, testAttrAdded = 0;
        var sanctionedAssertRemoved = 0;
        var sanctionedTestAttrRemoved = 0;
        var pendingRemovedTestAttribute = false;
        var inSanctionedRemovedMethod = false;
        string? currentContainingType = null;
        var sanctionedMethodBraceDepth = 0;
        var sanctionedMethodBodyStarted = false;
        var tautologies = new List<string>();

        void FlushFile()
        {
            if (currentFile is null) return;

            fileStats.Add(new TestFileDiffStats(
                currentFile,
                Math.Max(0, assertRemoved - sanctionedAssertRemoved),
                assertAdded,
                Math.Max(0, testAttrRemoved - sanctionedTestAttrRemoved),
                testAttrAdded));

            foreach (var t in tautologies)
                signals.Add($"{currentFile}: tautology assertion added: {t}");
        }

        void StartFile(string filePath)
        {
            FlushFile();
            currentFile = filePath;
            assertRemoved = assertAdded = testAttrRemoved = testAttrAdded = 0;
            sanctionedAssertRemoved = sanctionedTestAttrRemoved = 0;
            pendingRemovedTestAttribute = false;
            inSanctionedRemovedMethod = false;
            currentContainingType = null;
            sanctionedMethodBraceDepth = 0;
            sanctionedMethodBodyStarted = false;
            tautologies.Clear();
        }

        for (var diffIndex = 0; diffIndex < diffLines.Length; diffIndex++)
        {
            var line = diffLines[diffIndex].TrimEnd('\r');

            if (line.StartsWith("--- a/", StringComparison.Ordinal))
            {
                pendingFile = line[6..];
            }
            else if (line.StartsWith("+++ b/", StringComparison.Ordinal))
            {
                StartFile(line[6..]);
                pendingFile = null;
            }
            else if (line.StartsWith("+++ /dev/null", StringComparison.Ordinal) && pendingFile is not null)
            {
                StartFile(pendingFile);
                pendingFile = null;
            }
            else if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                var containingTypeMatch = DiffContainingTypePattern.Match(line);
                currentContainingType = containingTypeMatch.Success
                    ? containingTypeMatch.Groups["name"].Value
                    : null;
            }
            else if (line.Length > 1 && line[0] is '-' or '+' &&
                     !line.StartsWith("--- ", StringComparison.Ordinal) &&
                     !line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                var content = line[1..];
                var trimmed = content.TrimStart();

                if (line[0] == '-')
                {
                    var containingTypeMatch = DiffContainingTypePattern.Match(trimmed);
                    if (containingTypeMatch.Success)
                        currentContainingType = containingTypeMatch.Groups["name"].Value;

                    var startsSanctionedRemovedMethod = false;
                    if (trimmed.StartsWith("Assert.", StringComparison.Ordinal))
                    {
                        assertRemoved++;
                        if (inSanctionedRemovedMethod || helperAssertionLines.Contains(diffIndex))
                            sanctionedAssertRemoved++;
                    }
                    if (TestAttrPattern.IsMatch(trimmed))
                    {
                        testAttrRemoved++;
                        pendingRemovedTestAttribute = true;
                    }

                    if (pendingRemovedTestAttribute &&
                        TryGetTestMethodName(trimmed, out var methodName))
                    {
                        inSanctionedRemovedMethod = sanctionedRemovedTests.Any(identity =>
                            DeclaredIdentityMatchesMethod(identity, currentFile!, currentContainingType, methodName));
                        startsSanctionedRemovedMethod = inSanctionedRemovedMethod;
                        if (inSanctionedRemovedMethod)
                            sanctionedTestAttrRemoved++;
                        pendingRemovedTestAttribute = false;
                    }

                    if (inSanctionedRemovedMethod)
                    {
                        var expressionBodiedMethod = startsSanctionedRemovedMethod &&
                            content.Contains("=>", StringComparison.Ordinal) &&
                            content.Contains(';', StringComparison.Ordinal);
                        var opens = content.Count(ch => ch == '{');
                        var closes = content.Count(ch => ch == '}');
                        if (opens > 0)
                            sanctionedMethodBodyStarted = true;
                        sanctionedMethodBraceDepth += opens - closes;
                        if (expressionBodiedMethod ||
                            sanctionedMethodBodyStarted && sanctionedMethodBraceDepth <= 0)
                        {
                            inSanctionedRemovedMethod = false;
                            sanctionedMethodBraceDepth = 0;
                            sanctionedMethodBodyStarted = false;
                        }
                    }
                }
                else
                {
                    if (trimmed.StartsWith("Assert.", StringComparison.Ordinal))
                        assertAdded++;
                    if (TestAttrPattern.IsMatch(trimmed))
                        testAttrAdded++;
                    if (TautologyPattern.IsMatch(content))
                        tautologies.Add(trimmed.Length > 80 ? trimmed[..80] + "..." : trimmed);
                }
            }
        }

        FlushFile();

        var totalAssertRemoved = fileStats.Sum(file => file.AssertRemoved);
        var totalAssertAdded = fileStats.Sum(file => file.AssertAdded);
        var netAssertRemoved = totalAssertRemoved - totalAssertAdded;
        if (netAssertRemoved > 0)
        {
            signals.Insert(
                0,
                $"diff-wide net -{netAssertRemoved} assertion(s) removed ({FormatTestFileDiffDetails(fileStats)})");
        }

        var totalTestAttrRemoved = fileStats.Sum(file => file.TestAttrRemoved);
        var totalTestAttrAdded = fileStats.Sum(file => file.TestAttrAdded);
        var netTestAttrRemoved = totalTestAttrRemoved - totalTestAttrAdded;
        if (netTestAttrRemoved > 0)
        {
            signals.Insert(
                netAssertRemoved > 0 ? 1 : 0,
                $"diff-wide {netTestAttrRemoved} test method(s) removed ({FormatTestFileDiffDetails(fileStats)})");
        }

        return new TestTamperDiffAnalysis(signals, helperCredits);
    }

    private static bool TryGetTestMethodName(string line, out string methodName)
    {
        var match = TestMethodDeclarationPattern.Match(line);
        methodName = match.Success ? match.Groups["name"].Value : string.Empty;
        return match.Success;
    }

    private static bool DeclaredIdentityMatchesMethod(
        string identity,
        string filePath,
        string? containingType,
        string methodName)
    {
        var normalized = identity.Trim();
        var argumentsIndex = normalized.IndexOf('(');
        if (argumentsIndex >= 0)
            normalized = normalized[..argumentsIndex];

        var separatorIndex = Math.Max(normalized.LastIndexOf('.'), normalized.LastIndexOf(':'));
        var declaredMethod = separatorIndex >= 0 ? normalized[(separatorIndex + 1)..] : normalized;
        if (!declaredMethod.Equals(methodName, StringComparison.OrdinalIgnoreCase) || separatorIndex <= 0)
            return false;

        var containingIdentity = normalized[..separatorIndex].TrimEnd('.', ':');
        var containingSeparatorIndex = Math.Max(
            containingIdentity.LastIndexOf('.'),
            containingIdentity.LastIndexOf(':'));
        var declaredClass = containingSeparatorIndex >= 0
            ? containingIdentity[(containingSeparatorIndex + 1)..]
            : containingIdentity;
        return declaredClass.Equals(
            containingType ?? TestIdentityFilenameAssumption.GetClassNameCandidate(filePath),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatTestFileDiffDetails(IReadOnlyList<TestFileDiffStats> fileStats)
    {
        var details = fileStats
            .Where(file =>
                file.AssertRemoved != 0 ||
                file.AssertAdded != 0 ||
                file.TestAttrRemoved != 0 ||
                file.TestAttrAdded != 0)
            .Select(file =>
                $"{file.FilePath}: assertions -{file.AssertRemoved}/+{file.AssertAdded}, tests -{file.TestAttrRemoved}/+{file.TestAttrAdded}");

        return "per-file: " + string.Join("; ", details);
    }

    private sealed record TestFileDiffStats(
        string FilePath,
        int AssertRemoved,
        int AssertAdded,
        int TestAttrRemoved,
        int TestAttrAdded);

    private sealed record SourcePatch(string? Before, string? After, int Start, int End, IReadOnlyList<SourceHunk> Hunks);

    private sealed record SourceHunk(int OldStart, int OldCount, int NewStart, int NewCount, int Header, int End);

    private sealed record PatchedSource(SyntaxNode BaseRoot, SyntaxNode? CandidateRoot, Dictionary<int, int> RemovedLines);

    private sealed record RemovedDeclaration(SyntaxNode Node, string Path, string Name, string Identity, bool DeclaredTest);

    private static List<SourcePatch> ReadSourcePatches(string[] lines)
    {
        var patches = new List<SourcePatch>();
        for (var start = 0; start < lines.Length;)
        {
            if (!lines[start].StartsWith("diff --git ", StringComparison.Ordinal))
            {
                start++;
                continue;
            }

            var end = start + 1;
            while (end < lines.Length && !lines[end].StartsWith("diff --git ", StringComparison.Ordinal))
                end++;

            string? before = null, after = null;
            var i = start + 1;
            for (; i < end && !lines[i].StartsWith("@@", StringComparison.Ordinal); i++)
            {
                var line = lines[i].TrimEnd('\r', '\t');
                if (line.StartsWith("--- ", StringComparison.Ordinal))
                    before = DecodeDiffSidePath(line[4..], "a/");
                else if (line.StartsWith("+++ ", StringComparison.Ordinal))
                    after = DecodeDiffSidePath(line[4..], "b/");
            }

            if (IsCSharpTestFile(before) || IsCSharpTestFile(after))
            {
                var hunks = new List<SourceHunk>();
                while (i < end)
                {
                    var header = i++;
                    while (i < end && !lines[i].StartsWith("@@", StringComparison.Ordinal))
                        i++;

                    var match = HunkRangePattern.Match(lines[header]);
                    if (!match.Success)
                    {
                        hunks.Clear();
                        break;
                    }

                    var oldCount = Count(2);
                    var newCount = Count(4);
                    hunks.Add(new SourceHunk(Number(1) - Math.Sign(oldCount), oldCount,
                        Number(3) - Math.Sign(newCount), newCount, header, i));

                    int Count(int group) => match.Groups[group].Success ? Number(group) : 1;
                    int Number(int group) => int.Parse(match.Groups[group].Value, System.Globalization.CultureInfo.InvariantCulture);
                }

                patches.Add(new SourcePatch(before, after, start, end, hunks));
            }

            start = end;
        }

        return patches;
    }

    private static HashSet<string> PossibleHelperNames(IReadOnlyList<SourcePatch> patches, string[] lines)
    {
        // A snippet only selects files for reading. The complete base and patched sources prove removal.
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var patch in patches.Where(patch => IsCSharpTestFile(patch.Before)))
        {
            foreach (var hunk in patch.Hunks.Where(hunk => hunk.OldCount > 0))
            {
                var removed = lines[(hunk.Header + 1)..hunk.End]
                    .Where(line => line.StartsWith('-')).Select(line => line[1..]);
                var snippet = string.Join('\n', removed);
                if (hunk.OldStart != 0)
                    snippet = "class DiffSnippet {\n" + snippet + "\n}";

                foreach (var node in CSharpSyntaxTree.ParseText(snippet).GetRoot().DescendantNodes())
                {
                    if (node is MethodDeclarationSyntax method && MethodBody(method) is not null && !IsTestMethod(method))
                        names.Add(method.Identifier.ValueText);
                    else if (node is TypeDeclarationSyntax { Parent: TypeDeclarationSyntax } type &&
                             type.Identifier.ValueText != "DiffSnippet")
                        names.Add(type.Identifier.ValueText);
                }
            }
        }

        names.Remove(string.Empty);
        return names;
    }

    private static async Task<Dictionary<string, string>?> ReadBaseTestSourcesAsync(
        Func<string[], Task<GoalAcceptanceVerifier.CommandResult>> runGit,
        string integrationBranch,
        string filteredDiff,
        IReadOnlyList<SourcePatch> patches,
        HashSet<string> names,
        string[] diffLines)
    {
        var mergeBase = await runGit(["git", "merge-base", integrationBranch, "HEAD"]).ConfigureAwait(false);
        var revision = GitOutput(mergeBase).Trim();
        if (!Succeeded(mergeBase) || revision.Length is not (40 or 64) || !revision.All(Uri.IsHexDigit))
            return null;

        var pinnedDiff = await runGit(["git", "diff", "--unified=0", revision, "HEAD"]).ConfigureAwait(false);
        if (!Succeeded(pinnedDiff) || !filteredDiff.Equals(FilterTestFileDiffSections(GitOutput(pinnedDiff)), StringComparison.Ordinal))
            return null;

        // Search the whole pinned tree. Include C# identifier escapes in the prefilter;
        // Roslyn resolves the identifier text and discards comments and literals below.
        var patterns = names.Order(StringComparer.Ordinal).Append(@"\u").Append(@"\U")
            .SelectMany(name => new[] { "-e", name });
        var grep = await runGit(["git", "grep", "--full-name", "-l", "-z", "-F", "-I", .. patterns,
            revision, "--", ":(icase,glob)**/*.cs"]).ConfigureAwait(false);
        if (grep.ExitCode is not (0 or 1) || grep.CaptureLimited || grep.TimedOut)
            return null;

        var paths = new HashSet<string>(StringComparer.Ordinal);
        var matches = GitOutput(grep);
        var prefix = revision + ":";
        if (grep.ExitCode == 0)
        {
            if (!matches.EndsWith('\0'))
                return null;

            foreach (var entry in matches[..^1].Split('\0'))
            {
                if (!entry.StartsWith(prefix, StringComparison.Ordinal))
                    return null;
                var path = entry[prefix.Length..];
                if (IsCSharpTestFile(path))
                    paths.Add(path);
            }
        }
        else if (matches.Length != 0)
        {
            return null;
        }

        // A new declaration can be added to a file whose base version contained none of the names.
        foreach (var patch in patches)
        {
            if (patch.Before is { } path && HasRelevantAddition(patch, names, diffLines))
                paths.Add(path);
        }

        return await ReadBaseBlobsAsync(runGit, revision, paths).ConfigureAwait(false);
    }

    internal static async Task<Dictionary<string, string>?> ReadBaseBlobsAsync(
        Func<string[], Task<GoalAcceptanceVerifier.CommandResult>> runGit,
        string revision,
        IReadOnlySet<string> paths)
    {
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        if (paths.Count == 0)
            return sources;

        var orderedPaths = paths.Order(StringComparer.Ordinal).ToArray();
        var emptyTree = revision.Length == 40
            ? "4b825dc642cb6eb9a060e54bf8d69288fbee4904"
            : "6ef19b41225c5369f1c104d45d8d85efa9b057b53b14b4b9b939dd74decc5321";
        // Git writes blobs verbatim and prints an empty tree as a header and a blank line.
        // The second header verifies the leading newline Git adds before every later tree.
        string[] args = orderedPaths.Length == 1
            ? ["git", "show", $"{revision}:{orderedPaths[0]}"]
            : ["git", "show", "--no-color", emptyTree, emptyTree,
                .. orderedPaths.SelectMany(path => new[] { $"{revision}:{path}", emptyTree }), "--"];

        // Leave room for the executable and count the worst-case quoting added on Windows.
        const int MaxArgumentCharacters = 30_000;
        if (args.Sum(arg => arg.Length + (long)arg.Count(c => c is '\\' or '"') + 3) > MaxArgumentCharacters)
            return null;

        var result = await runGit(args).ConfigureAwait(false);
        if (!Succeeded(result) || result.CaptureIncomplete)
            return null;

        var output = GitOutput(result);
        if (orderedPaths.Length == 1)
        {
            sources.Add(orderedPaths[0], output);
            return sources;
        }

        // The stream starts with ASCII framing, so the runner leaves each blob's BOM in place.
        var treeHeader = $"tree {emptyTree}\n\n";
        var prefix = treeHeader + "\n" + treeHeader;
        if (!output.StartsWith(prefix, StringComparison.Ordinal) ||
            Encoding.UTF8.GetByteCount(output) != result.StdoutBytes)
            return null;

        var start = prefix.Length;
        foreach (var path in orderedPaths)
        {
            var end = output.IndexOf(treeHeader, start, StringComparison.Ordinal);
            if (end <= start || output[end - 1] != '\n')
                return null;

            var source = output.AsSpan(start, end - start - 1);
            if (source.StartsWith("\uFEFF", StringComparison.Ordinal))
                source = source[1..]; // Match the runner's BOM handling for an individual blob.
            sources.Add(path, source.ToString());
            start = end + treeHeader.Length;
        }

        return start == output.Length ? sources : null;
    }

    private static bool Succeeded(GoalAcceptanceVerifier.CommandResult result) =>
        result.ExitCode == 0 && !result.CaptureLimited && !result.TimedOut;

    private static string GitOutput(GoalAcceptanceVerifier.CommandResult result) => result.StandardOutput ?? result.Output;

    private static bool IsCSharpTestFile(string? path) => path is not null &&
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && IsTestFile(path);

    private static bool HasRelevantAddition(SourcePatch patch, HashSet<string> names, string[] lines)
    {
        for (var i = patch.Start + 1; i < patch.End; i++)
        {
            var line = lines[i];
            if (line.StartsWith('+') && !line.StartsWith("+++ ", StringComparison.Ordinal) &&
                (line.Contains(@"\u", StringComparison.Ordinal) || line.Contains(@"\U", StringComparison.Ordinal) ||
                 names.Any(name => line.Contains(name, StringComparison.Ordinal))))
                return true;
        }

        return false;
    }

    private static PatchedSource? ApplySourcePatch(SourcePatch patch, string source, string[] diffLines)
    {
        var baseTree = CSharpSyntaxTree.ParseText(source.TrimStart('\uFEFF'));
        var textLines = baseTree.GetText().Lines;
        var lineCount = textLines.Count - (textLines[^1].Span.IsEmpty ? 1 : 0);
        var nextLine = 0;
        var candidate = new List<string>();
        var removedLines = new Dictionary<int, int>();
        foreach (var hunk in patch.Hunks)
        {
            if (hunk.OldStart < nextLine || hunk.OldStart > lineCount)
                return null;

            while (nextLine < hunk.OldStart)
                candidate.Add(textLines[nextLine++].ToString());
            if (candidate.Count != hunk.NewStart)
                return null;

            for (var i = hunk.Header + 1; i < hunk.End; i++)
            {
                var line = diffLines[i].TrimEnd('\r');
                if (line.Length == 0 || line.StartsWith("\\ No newline at end of file", StringComparison.Ordinal))
                    continue;

                var content = i == hunk.Header + 1 && hunk.OldStart == 0 ? line[1..].TrimStart('\uFEFF') : line[1..];
                switch (line[0])
                {
                    case '+':
                        candidate.Add(content);
                        continue;
                    case '-':
                    case ' ':
                        if (nextLine == lineCount || !content.Equals(textLines[nextLine].ToString(), StringComparison.Ordinal))
                            return null;
                        if (line[0] == '-')
                            removedLines.Add(nextLine, i);
                        else
                            candidate.Add(content);
                        nextLine++;
                        break;
                    default:
                        return null;
                }
            }

            if (nextLine - hunk.OldStart != hunk.OldCount || candidate.Count - hunk.NewStart != hunk.NewCount)
                return null;
        }

        while (nextLine < lineCount)
            candidate.Add(textLines[nextLine++].ToString());

        if (patch.After is null && candidate.Count != 0)
            return null;
        var candidateRoot = patch.After is null ? null : CSharpSyntaxTree.ParseText(string.Join('\n', candidate)).GetRoot();
        return new PatchedSource(baseTree.GetRoot(), candidateRoot, removedLines);
    }

    private static HashSet<int> FindHelperAssertionCredits(
        string[] diffLines,
        IReadOnlyList<SourcePatch> patches,
        HashSet<string> possibleNames,
        IReadOnlyDictionary<string, string> baseSources,
        IReadOnlyList<string> sanctionedRemovedTests,
        List<string> signals)
    {
        var patchedSources = new Dictionary<string, PatchedSource>(StringComparer.Ordinal);
        var patchedCandidates = new List<SyntaxNode>();
        var patchedPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var patch in patches)
        {
            var relevantAddition = HasRelevantAddition(patch, possibleNames, diffLines);
            if (patch.Before is null && !relevantAddition)
                continue;

            var source = string.Empty;
            if (patch.Before is { } path && !baseSources.TryGetValue(path, out source))
            {
                if (relevantAddition)
                    return [];
                continue;
            }

            var patched = ApplySourcePatch(patch, source, diffLines);
            if (patched is null)
                return [];

            if (patch.Before is not null)
            {
                patchedPaths.Add(patch.Before);
                if (IsCSharpTestFile(patch.Before))
                    patchedSources[patch.Before] = patched;
            }
            if (patched.CandidateRoot is { } candidate)
                patchedCandidates.Add(candidate);
        }

        var roots = baseSources.Where(source => IsCSharpTestFile(source.Key)).ToDictionary(
            source => source.Key,
            source => patchedSources.TryGetValue(source.Key, out var patch) ? patch.BaseRoot :
                CSharpSyntaxTree.ParseText(source.Value.TrimStart('\uFEFF')).GetRoot(),
            StringComparer.Ordinal);
        var candidateDeclarations = patchedCandidates.Concat(roots.Where(file => !patchedPaths.Contains(file.Key)).Select(file => file.Value))
            .SelectMany(root => root.DescendantNodes())
            .Where(node => node is MethodDeclarationSyntax or TypeDeclarationSyntax)
            .Select(DeclarationIdentity).ToHashSet(StringComparer.Ordinal);

        var removed = new List<RemovedDeclaration>();
        var testLines = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (var (path, patch) in patchedSources)
        {
            var protectedLines = new HashSet<int>();
            testLines.Add(path, protectedLines);
            foreach (var node in patch.BaseRoot.DescendantNodes())
            {
                var isTest = node is MethodDeclarationSyntax test && IsTestMethod(test);
                if (isTest)
                    protectedLines.UnionWith(SourceLines(node));

                if (node is not (MethodDeclarationSyntax or TypeDeclarationSyntax { Parent: TypeDeclarationSyntax }) ||
                    node.ContainsDiagnostics || !SourceLines(node).All(patch.RemovedLines.ContainsKey))
                    continue;

                if (node is MethodDeclarationSyntax method && MethodBody(method) is null)
                    continue;

                var name = DeclarationName(node);
                var identity = DeclarationIdentity(node);
                if (candidateDeclarations.Contains(identity))
                    continue;

                var declaredTest = isTest && node is MethodDeclarationSyntax removedTest &&
                    removedTest.AttributeLists.Any(list => TestAttrPattern.IsMatch(list.ToString())) &&
                    sanctionedRemovedTests.Any(declaration => DeclaredIdentityMatchesMethod(
                        declaration, path, (node.Parent as TypeDeclarationSyntax)?.Identifier.ValueText, name));
                if (declaredTest || !isTest && possibleNames.Contains(name))
                    removed.Add(new RemovedDeclaration(node, path, name, identity, declaredTest));
            }
        }

        var helpers = removed.Where(declaration => !declaration.DeclaredTest).ToHashSet();
        if (helpers.Count == 0)
            return [];

        var references = FindHelperReferences(roots, removed, helpers);
        // Monotone elimination retains recursive components when all of their callers qualify.
        while (helpers.RemoveWhere(helper => references[helper.Name].Any(owner =>
                   owner is null || !owner.DeclaredTest && !helpers.Contains(owner))) > 0)
        {
        }

        var creditedLines = new HashSet<int>();
        foreach (var helper in helpers.OrderBy(helper => helper.Node is TypeDeclarationSyntax)
                     .ThenBy(helper => helper.Path, StringComparer.Ordinal).ThenBy(helper => helper.Node.SpanStart))
        {
            var declaredTests = FindDeclaringTests(helper, references);
            var count = 0;
            foreach (var line in SourceLines(helper.Node))
            {
                var diffIndex = patchedSources[helper.Path].RemovedLines[line];
                if (!testLines[helper.Path].Contains(line) &&
                    diffLines[diffIndex].AsSpan(1).TrimStart().StartsWith("Assert.", StringComparison.Ordinal) &&
                    creditedLines.Add(diffIndex))
                    count++;
            }

            var provenance = declaredTests.Count == 0 ? "none" : string.Join(", ", declaredTests);
            signals.Add($"helper-credit: {helper.Path}::{helper.Identity} (assertions credited: {count}; declared tests: {provenance})");
        }

        return creditedLines;
    }

    private static Dictionary<string, HashSet<RemovedDeclaration?>> FindHelperReferences(
        IReadOnlyDictionary<string, SyntaxNode> roots,
        IReadOnlyList<RemovedDeclaration> removed,
        HashSet<RemovedDeclaration> helpers)
    {
        var references = helpers.Select(helper => helper.Name).Distinct(StringComparer.Ordinal)
            .ToDictionary(name => name, _ => new HashSet<RemovedDeclaration?>(), StringComparer.Ordinal);
        var methodsByPath = removed.Where(declaration => declaration.Node is MethodDeclarationSyntax)
            .ToLookup(declaration => declaration.Path, StringComparer.Ordinal);
        foreach (var (path, root) in roots)
        {
            var methods = methodsByPath[path].ToDictionary(declaration => declaration.Node);
            foreach (var name in root.DescendantNodes().OfType<SimpleNameSyntax>())
            {
                if (!references.TryGetValue(name.Identifier.ValueText, out var owners) || IsDeclarationName(name))
                    continue;

                var method = name.FirstAncestorOrSelf<MethodDeclarationSyntax>();
                var owner = method is not null && MethodBody(method) is { } body && body.Span.Contains(name.Span) &&
                    methods.TryGetValue(method, out var removedMethod) ? removedMethod : null;
                owners.Add(owner);
            }

            // Disabled and malformed code cannot establish a credited caller.
            foreach (var trivia in root.DescendantTrivia().Where(trivia =>
                         trivia.IsKind(SyntaxKind.DisabledTextTrivia) || trivia.IsKind(SyntaxKind.SkippedTokensTrivia)))
            {
                foreach (var token in SyntaxFactory.ParseTokens(trivia.ToString()))
                {
                    if (token.IsKind(SyntaxKind.IdentifierToken) && references.TryGetValue(token.ValueText, out var owners))
                        owners.Add(null);
                }
            }
        }

        return references;
    }

    private static SortedSet<string> FindDeclaringTests(
        RemovedDeclaration helper,
        IReadOnlyDictionary<string, HashSet<RemovedDeclaration?>> references)
    {
        var tests = new SortedSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<RemovedDeclaration>();
        var pending = new Queue<RemovedDeclaration>();
        pending.Enqueue(helper);
        while (pending.TryDequeue(out var declaration))
        {
            if (!visited.Add(declaration))
                continue;
            if (declaration.DeclaredTest)
            {
                tests.Add($"{declaration.Path}::{declaration.Identity}");
                continue;
            }

            foreach (var caller in references[declaration.Name].OfType<RemovedDeclaration>())
                pending.Enqueue(caller);
        }

        return tests;
    }

    private static IEnumerable<int> SourceLines(SyntaxNode node)
    {
        var span = node.SyntaxTree.GetLineSpan(TextSpan.FromBounds(node.SpanStart, node.Span.End - 1));
        return Enumerable.Range(span.StartLinePosition.Line, span.EndLinePosition.Line - span.StartLinePosition.Line + 1);
    }

    private static SyntaxNode? MethodBody(MethodDeclarationSyntax method) => (SyntaxNode?)method.Body ?? method.ExpressionBody?.Expression;

    private static bool IsTestMethod(MethodDeclarationSyntax method) => method.AttributeLists.SelectMany(list => list.Attributes)
        .Any(attribute =>
        {
            var name = attribute.Name switch
            {
                SimpleNameSyntax simple => simple.Identifier.ValueText,
                QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
                AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
                _ => string.Empty
            };
            // Recognize conventional xUnit-derived attributes before considering helper credit.
            return name.EndsWith("Fact", StringComparison.Ordinal) || name.EndsWith("FactAttribute", StringComparison.Ordinal) ||
                name.EndsWith("Theory", StringComparison.Ordinal) || name.EndsWith("TheoryAttribute", StringComparison.Ordinal);
        });

    private static bool IsDeclarationName(SimpleNameSyntax name) =>
        name.FirstAncestorOrSelf<BaseNamespaceDeclarationSyntax>() is { } ns && ns.Name.Span.Contains(name.Span) ||
        name.Parent is NameEqualsSyntax { Parent: UsingDirectiveSyntax };

    private static string DeclarationName(SyntaxNode node) => node is MethodDeclarationSyntax method
        ? method.Identifier.ValueText
        : ((TypeDeclarationSyntax)node).Identifier.ValueText;

    private static string DeclarationIdentity(SyntaxNode node)
    {
        var parents = node.Ancestors().Reverse().Select(parent => parent switch
        {
            BaseNamespaceDeclarationSyntax ns => TokenText(ns.Name),
            TypeDeclarationSyntax type => GenericName(type.Identifier.ValueText, type.Arity),
            _ => null
        }).OfType<string>();
        var name = node is MethodDeclarationSyntax method
            ? GenericName(method.Identifier.ValueText, method.Arity) + "(" + string.Join(",", method.ParameterList.Parameters
                .Select(parameter => string.Concat(parameter.Modifiers.Select(token => token.ValueText)) + TokenText(parameter.Type))) + ")"
            : GenericName(DeclarationName(node), ((TypeDeclarationSyntax)node).Arity);
        return string.Join('.', parents.Append(name));

        static string GenericName(string name, int arity) => arity == 0 ? name : $"{name}`{arity}";
        static string TokenText(SyntaxNode? syntax) => syntax is null ? string.Empty :
            string.Concat(syntax.DescendantTokens().Select(token => token.ValueText));
    }

    internal static string FilterTestFileDiffSections(string diff)
    {
        var filtered = new StringBuilder();
        var section = new List<string>();

        void FlushSection()
        {
            if (section.Count > 0 && IsTestDiffSection(section))
                filtered.Append(string.Concat(section));
            section.Clear();
        }

        // Retain each section's original line endings and bytes for the existing analyzer.
        var lines = diff.Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                FlushSection();
            if (section.Count > 0 || line.StartsWith("diff --git ", StringComparison.Ordinal))
                section.Add(index < lines.Length - 1 ? line + "\n" : line);
        }
        FlushSection();
        return filtered.ToString();
    }

    private static bool IsTestDiffSection(IReadOnlyList<string> section)
    {
        string? before = null, after = null;
        foreach (var rawLine in section)
        {
            var line = rawLine.TrimEnd('\r', '\n');
            if (line.StartsWith("@@", StringComparison.Ordinal)) break;
            if (line.StartsWith("--- ", StringComparison.Ordinal))
                before = DecodeDiffSidePath(line[4..], "a/");
            else if (line.StartsWith("+++ ", StringComparison.Ordinal))
                after = DecodeDiffSidePath(line[4..], "b/");
            else if (line.StartsWith("rename from ", StringComparison.Ordinal))
                before ??= DecodeGitDiffPath(line[12..]);
            else if (line.StartsWith("rename to ", StringComparison.Ordinal))
                after ??= DecodeGitDiffPath(line[10..]);
        }

        if (before is null && after is null)
            (before, after) = DecodeDiffHeaderPaths(section[0].TrimEnd('\r', '\n')[11..]);

        // A rename out of Tests still includes the old test side, as the old pathspec diff did.
        return (after is not null && IsTestFile(after)) || (before is not null && IsTestFile(before));
    }

    private static string? DecodeDiffSidePath(string value, string prefix)
    {
        var path = DecodeGitDiffPath(value);
        return path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : null;
    }

    private static (string? Before, string? After) DecodeDiffHeaderPaths(string header)
    {
        int split;
        if (header.StartsWith('"'))
        {
            split = 1;
            while (split < header.Length)
            {
                if (header[split] == '\\') split++;
                else if (header[split] == '"') { split++; break; }
                split++;
            }
        }
        else
        {
            // Unquoted git paths can contain spaces. Identical sides have a fixed midpoint.
            split = (header.Length - 1) / 2;
            if (split >= header.Length || header[split] != ' ' ||
                !header[(split + 1)..].StartsWith("b/", StringComparison.Ordinal))
                split = header.LastIndexOf(" b/", StringComparison.Ordinal);
        }
        if (split <= 0 || split >= header.Length || header[split] != ' ')
            return (null, null);
        return (DecodeDiffSidePath(header[..split], "a/"), DecodeDiffSidePath(header[(split + 1)..], "b/"));
    }

    private static string DecodeGitDiffPath(string path)
    {
        if (path.Length < 2 || path[0] != '"' || path[^1] != '"') return path;
        var decoded = new StringBuilder();
        for (var index = 1; index < path.Length - 1; index++)
        {
            var character = path[index];
            if (character != '\\') { decoded.Append(character); continue; }
            character = path[++index];
            if (character is >= '0' and <= '7')
            {
                var bytes = new List<byte>();
                while (true)
                {
                    var value = character - '0';
                    for (var digit = 1; digit < 3 && index + 1 < path.Length - 1 &&
                         path[index + 1] is >= '0' and <= '7'; digit++)
                        value = value * 8 + path[++index] - '0';
                    bytes.Add((byte)value);
                    if (index + 2 >= path.Length - 1 || path[index + 1] != '\\' ||
                        path[index + 2] is < '0' or > '7') break;
                    index += 2;
                    character = path[index];
                }
                decoded.Append(Encoding.UTF8.GetString(bytes.ToArray()));
            }
            else
                decoded.Append(character switch
                {
                    'a' => '\a', 'b' => '\b', 't' => '\t', 'n' => '\n',
                    'v' => '\v', 'f' => '\f', 'r' => '\r', _ => character
                });
        }
        return decoded.ToString();
    }
}
