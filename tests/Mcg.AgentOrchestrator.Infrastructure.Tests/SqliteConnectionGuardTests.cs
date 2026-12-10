using System.Globalization;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: reads repository source and uses in-memory fixtures.
public sealed class SqliteConnectionGuardTests
{
    private const string BaselinePath =
        "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/SqliteConnectionBaseline.txt";
    private const string PolicyPath = "src/Mcg.AgentOrchestrator.Execution/Persistence/SqliteStoreConnectionPolicy.cs";
    private const string FixturePath = "src/Fixture.cs";
    private const string Construction = """var connection = new SqliteConnection("fixture");""";
    private static readonly Regex InlineConstruction = new(@"\bnew\s+SqliteConnection\s*\(", RegexOptions.CultureInvariant);

    [Fact]
    public void Unbaselined_construction_is_reported() =>
        Assert.Equal($"Unlisted: {FixturePath} (1)", Assert.Single(Validate(ScanFixture(Construction), [])));

    [Fact]
    public void File_at_its_baseline_count_is_accepted() =>
        Assert.Empty(Validate(ScanFixture(Construction), [$"{FixturePath}|1"]));

    [Fact]
    public void Excess_construction_is_reported_even_with_whitespace_between_tokens() =>
        Assert.Equal($"Excess: {FixturePath} has 2, baseline has 1",
            Assert.Single(Validate(ScanFixture(Construction + "new\n SqliteConnection (fixture);"), [$"{FixturePath}|1"])));

    [Fact]
    public void Baseline_entries_above_actual_count_or_for_absent_files_are_stale() =>
        Assert.Equal([$"Stale: {FixturePath} has 1, baseline has 2", "Stale: src/Missing.cs has 0, baseline has 1"],
            Validate(ScanFixture(Construction), [$"{FixturePath}|2", "src/Missing.cs|1"]));

    [Fact]
    public void Only_the_exact_policy_path_is_exempt() =>
        Assert.Equal("Unlisted: src/SqliteStoreConnectionPolicy.cs (1)", Assert.Single(Validate(
            Scan([(PolicyPath, Construction), ("src/SqliteStoreConnectionPolicy.cs", Construction)]), [])));

    [Fact]
    public void Baseline_rejects_malformed_and_duplicate_entries() =>
        Assert.Equal([$"Duplicate baseline entry: {FixturePath}", $"Malformed baseline entry: {PolicyPath}|1",
                "Malformed baseline entry: src/Zero.cs|0"],
            Validate(ScanFixture(Construction), [$"{FixturePath}|1", $"{FixturePath}|1", $"{PolicyPath}|1", "src/Zero.cs|0"]));

    [Fact]
    public void Accepted_baseline_allows_reductions_and_rejects_growth_even_when_counts_match()
    {
        string[] trusted = [$"{FixturePath}|2", "src/Removed.cs|1"];
        Assert.Empty(Validate(ScanFixture(Construction), [$"{FixturePath}|1"], trusted));
        Assert.Equal([$"Baseline increased: {FixturePath} from 2 to 3", "Baseline increased: src/New.cs from 0 to 1"],
            Validate(Scan([(FixturePath, Construction + Construction + Construction), ("src/New.cs", Construction)]),
                [$"{FixturePath}|3", "src/New.cs|1"], trusted));
    }

    [Fact]
    public void Repository_src_matches_the_committed_baseline()
    {
        var root = VerifiedRepositoryRoot.Find();
        var listing = ReadGit(root, "ls-files", "-z", "--cached", "--deduplicate", "--", "src");
        Assert.EndsWith("\0", listing);
        var paths = listing.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(PolicyPath, paths);
        var sources = paths.Where(IsGuardedPath).Select(path => (Relative: path, Full: Path.Combine(root, path)));
        var counts = Scan(sources.Where(path => File.Exists(path.Full))
            .Select(path => (path.Relative, File.ReadAllText(path.Full))));
        var failures = Validate(counts, File.ReadAllLines(Path.Combine(root, BaselinePath)), ReadTrustedBaseline(root));
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static bool IsGuardedPath(string path) =>
        path != PolicyPath && path.StartsWith("src/", StringComparison.Ordinal) &&
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !path.Contains('\\') &&
        path.Split('/').All(segment => segment.Length > 0 && segment is not "." and not "..");

    private static Dictionary<string, int> ScanFixture(string text) => Scan([(FixturePath, text)]);

    private static Dictionary<string, int> Scan(IEnumerable<(string Path, string Text)> sources)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (path, text) in sources)
        {
            if (!IsGuardedPath(path))
                continue;
            var count = InlineConstruction.Count(text);
            if (count > 0)
                counts.Add(path, count);
        }
        return counts;
    }

    private static List<string> Validate(
        Dictionary<string, int> actual, string[] candidateLines, string[]? trustedLines = null)
    {
        var failures = new List<string>();
        var candidate = ParseBaseline(candidateLines, failures);
        foreach (var (path, count) in actual.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (!candidate.TryGetValue(path, out var allowed))
                failures.Add($"Unlisted: {path} ({count})");
            else if (count > allowed)
                failures.Add($"Excess: {path} has {count}, baseline has {allowed}");
        }
        var trusted = trustedLines is null ? null : ParseBaseline(trustedLines, failures);
        foreach (var (path, allowed) in candidate)
        {
            var count = actual.GetValueOrDefault(path);
            if (count < allowed)
                failures.Add($"Stale: {path} has {count}, baseline has {allowed}");
            if (trusted?.GetValueOrDefault(path) is int previous && allowed > previous)
                failures.Add($"Baseline increased: {path} from {previous} to {allowed}");
        }
        return failures;
    }

    private static Dictionary<string, int> ParseBaseline(string[] lines, List<string> failures)
    {
        var baseline = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var fields = line.Split('|');
            if (fields.Length != 2 || !IsGuardedPath(fields[0]) ||
                !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count <= 0)
                failures.Add($"Malformed baseline entry: {line}");
            else if (!baseline.TryAdd(fields[0], count))
                failures.Add($"Duplicate baseline entry: {fields[0]}");
        }
        return baseline;
    }

    private static string[]? ReadTrustedBaseline(string root)
    {
        var main = ReadGit(root, "rev-parse", "--verify", "--quiet", "refs/heads/main");
        if (main.Length == 0)
            main = ReadGit(root, "rev-parse", "--verify", "--quiet", "refs/remotes/origin/main");
        if (main.Length == 0)
            return null;

        var commit = main.Trim();
        if (ReadGit(root, "ls-tree", "--name-only", commit, "--", BaselinePath).Length == 0)
            return null;
        using var reader = new StringReader(ReadGit(root, "show", $"{commit}:{BaselinePath}"));
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        return lines.ToArray();
    }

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
