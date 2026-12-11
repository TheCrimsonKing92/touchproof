// Parallel-safe: reads repository data and uses in-memory fixtures.
using System.Globalization;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using static InlineCopySourceDetector;

public sealed class InlineCopyGuardTests
{
    private const string BaselineDirectory = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests";
    private const string FixturePath = "src/InlineCopyFixture.cs";
    private const string RecursiveDelete = """DiskDirectory.Delete(recursive: true, path: "tree");""";
    private const string ReplaceCr = """text.Replace(newChar: ' ', oldChar: '\r');""";
    private const string TimestampedRotation = """
        if (new FileInfo(path).Length < 1024) return;
        var archive = path + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        System.IO.File.Move(path, archive);
        """;
    private const string NumberedRotation = """
        if (new FileInfo(path).Length >= 1024)
        {
            File.Delete(path + ".8");
            for (var n = 7; n > 0; n--)
                if (File.Exists(path + "." + n)) File.Move(path + "." + n, path + "." + (n + 1));
            File.Move(path, path + ".1");
        }
        """;

    [Theory]
    [InlineData(RecursiveDelete, "RecursiveDirectoryDelete")]
    [InlineData("""global::System.IO.Directory.Delete("tree", (true));""", "RecursiveDirectoryDelete")]
    [InlineData(ReplaceCr, "OneLineReplace")]
    [InlineData("""text?.Replace('\u000d', ' ');""", "OneLineReplace")]
    [InlineData(TimestampedRotation, "LogRotation")]
    [InlineData(NumberedRotation, "LogRotation")]
    public void New_inline_copies_are_unlisted(string body, string expectedKind)
    {
        var copy = Assert.Single(ScanFixture(body));
        Assert.Equal(expectedKind, copy.Kind.ToString());
        Assert.StartsWith("Unlisted:", Assert.Single(Validate(Counts([copy]), [])));
    }

    [Fact]
    public void Unrelated_or_nonrecursive_calls_are_allowed() =>
        Assert.Empty(ScanFixture("""
            DiskDirectory.Delete("tree", false);
            DiskDirectory.Delete("tree");
            text.Replace('\n', ' ');
            custom.Replace('\r', ' ');
            // DiskDirectory.Delete("tree", true);
            if (new FileInfo(path).Length > 1024) Console.WriteLine("too large");
            """));

    [Fact]
    public void Duplicate_copies_and_stale_entries_are_rejected_independently_of_formatting()
    {
        var original = Counts(ScanFixture(RecursiveDelete));
        var baseline = original.Select(entry => $"{entry.Key}\t{entry.Value}").ToArray();
        var formatted = RecursiveDelete.Replace("(", " ( /* fixture */ ", StringComparison.Ordinal);
        Assert.Empty(Validate(Counts(ScanFixture(formatted)), baseline));
        Assert.StartsWith("Excess:", Assert.Single(Validate(Counts(ScanFixture(RecursiveDelete + formatted)), baseline)));
        Assert.StartsWith("Stale:", Assert.Single(Validate(Counts(ScanFixture("")), baseline)));
    }

    [Fact]
    public void Ratchet_allows_removals_and_rejects_new_identities_or_multiplicity()
    {
        var first = Assert.Single(ScanFixture(RecursiveDelete)).Identity;
        var replacement = Assert.Single(ScanFixture(RecursiveDelete.Replace("tree", "other", StringComparison.Ordinal))).Identity;
        var trusted = new Dictionary<string, int> { [first] = 2 };
        Assert.Empty(ValidateShrinkOnly(trusted, new Dictionary<string, int> { [first] = 1 }));
        Assert.Equal(2, ValidateShrinkOnly(trusted, new Dictionary<string, int> { [first] = 3, [replacement] = 1 }).Count());
    }

    [Fact]
    public void Repository_src_matches_each_committed_baseline()
    {
        var root = VerifiedRepositoryRoot.Find();
        var snapshot = RepositorySourceSnapshotCache.Get(root);
        var paths = ReadGit(root, "ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", "src")
            .Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(IsSourcePath).Distinct(StringComparer.Ordinal);
        var copies = Scan(paths.Select(path => snapshot.GetSyntaxTree(path).WithFilePath(path)), References).ToLookup(copy => copy.Kind);
        var main = ReadGit(root, "rev-parse", "--verify", "--quiet", "refs/heads/main").Trim();
        if (main.Length == 0)
            main = ReadGit(root, "rev-parse", "--verify", "--quiet", "refs/remotes/origin/main").Trim();
        var mergeBase = main.Length == 0 ? "" : ReadGit(root, "merge-base", "HEAD", main).Trim();

        var failures = new List<string>();
        foreach (var kind in Enum.GetValues<Kind>())
        {
            var baselinePath = $"{BaselineDirectory}/{kind}Baseline.txt";
            var baseline = File.ReadAllLines(Path.Combine(root, baselinePath));
            var trusted = mergeBase.Length == 0 || ReadGit(root, "ls-tree", "--name-only", mergeBase, "--", baselinePath).Length == 0
                ? null
                : ReadGit(root, "show", $"{mergeBase}:{baselinePath}").ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            failures.AddRange(Validate(Counts(copies[kind]), baseline, trusted));
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static IEnumerable<MetadataReference> References => SharedTestSourcesCompilation.Base.References;

    private static IEnumerable<Occurrence> ScanFixture(string body) => Scan([CSharpSyntaxTree.ParseText($$"""
        using DiskDirectory = System.IO.Directory;
        static class Fixture
        {
            static void Run(string path, string text, Custom custom)
            {
                {{body}}
            }
        }
        sealed class Custom { public void Replace(char oldChar, char newChar) { } }
        """, path: FixturePath)], References);

    private static Dictionary<string, int> Counts(IEnumerable<Occurrence> copies) =>
        copies.GroupBy(copy => copy.Identity, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

    private static List<string> Validate(Dictionary<string, int> copies, string[] lines, string[]? trusted = null)
    {
        var failures = new List<string>();
        var baseline = ParseBaseline(lines, failures);
        foreach (var (identity, count) in copies.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (!baseline.TryGetValue(identity, out var expected))
                failures.Add($"Unlisted: {identity} ({count})");
            else if (count > expected)
                failures.Add($"Excess: {identity} has {count}, baseline has {expected}");
        }
        foreach (var (identity, expected) in baseline)
        {
            var count = copies.GetValueOrDefault(identity);
            if (count < expected)
                failures.Add($"Stale: {identity} has {count}, baseline has {expected}");
        }
        if (trusted is not null)
            failures.AddRange(ValidateShrinkOnly(ParseBaseline(trusted, failures), baseline));
        return failures;
    }

    private static Dictionary<string, int> ParseBaseline(string[] lines, List<string> failures)
    {
        var baseline = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var fields = line.Split('\t');
            if (fields.Length != 4 || !IsSourcePath(fields[0]) || string.IsNullOrWhiteSpace(fields[1]) ||
                fields[2].Length != 64 || !fields[2].All(char.IsAsciiHexDigitUpper) ||
                !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count <= 0)
                failures.Add($"Malformed baseline entry: {line}");
            else if (!baseline.TryAdd(string.Join('\t', fields, 0, 3), count))
                failures.Add($"Duplicate baseline entry: {line}");
        }
        return baseline;
    }

    private static IEnumerable<string> ValidateShrinkOnly(
        Dictionary<string, int> trusted, Dictionary<string, int> candidate)
    {
        foreach (var (identity, count) in candidate)
        {
            var previous = trusted.GetValueOrDefault(identity);
            if (count > previous)
                yield return $"Baseline increased: {identity} from {previous} to {count}";
        }
    }

    private static bool IsSourcePath(string path) =>
        path.StartsWith("src/", StringComparison.Ordinal) && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
        !path.Contains('\\') && path.Split('/').All(segment => segment.Length > 0 && segment is not "." and not "..");

    private static string ReadGit(string root, params string[] arguments)
    {
        var result = InfrastructureTestSupport.RunFixtureGit(root, arguments,
            () => GitCli.RunWithRawUtf8Output(root, arguments));
        if (arguments[0] == "rev-parse" && result.ProcessStarted && !result.DrainTimedOut &&
            result.ExitCode == 1 && result.Error.Length == 0)
            return "";
        Assert.True(result.Succeeded && !result.DrainTimedOut,
            $"git {string.Join(' ', arguments)} exited {result.ExitCode}: {result.Error}");
        return result.Output;
    }
}
