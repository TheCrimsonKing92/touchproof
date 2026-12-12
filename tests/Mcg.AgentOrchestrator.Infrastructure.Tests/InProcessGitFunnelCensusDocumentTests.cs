using System.Globalization;
using System.Text.RegularExpressions;

[LiveTreeStructural]
public sealed class InProcessGitFunnelCensusDocumentTests
{
    [Fact]
    public void Census_PreservesRankAndDocumentsRegisteredCoverage()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var path = Path.Combine(root, "docs", "triage", "git-funnel-fallthrough-census-2026-12-10.md");
        var document = File.ReadAllText(path);
        var funnel = File.ReadAllText(Path.Combine(root, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests",
            "InProcessGitFunnel.cs"));
        var firstShape = funnel.IndexOf("private static string? IdentifyShape(", StringComparison.Ordinal);
        Assert.True(firstShape >= 0, "The funnel must identify the registered shape names.");
        var endShapes = funnel.IndexOf("private static bool ArgumentsRefused(", firstShape, StringComparison.Ordinal);
        Assert.True(endShapes > firstShape);
        var identifiedShapes = funnel[firstShape..endShapes];
        var servedShapes = new Dictionary<(string Command, string MaskedShape), string>
        {
            [("worktree", "worktree <value> <value> <value> <value>")] = "worktree-remove-double-force",
            [("show-ref", "show-ref")] = "show-ref-list",
            [("config", "config <value>")] = "config-get",
            [("rev-list", "rev-list <value> <value> <value> <value>")] = "rev-list-parents-n",
            [("log", "log --format=<value>")] = "log-format",
            [("log", "log <value> --format=<value>")] = "log-operand-format",
            [("rev-parse", "rev-parse <value> <value>")] = "rev-parse-abbrev-head",
            [("remote", "remote <value> <value> <value>")] = "remote-add",
            [("ls-tree", "ls-tree -r <value>")] = "ls-tree-recursive",
            [("log", "log <value> <value> --format=<value>")] = "log-revision-limited-format",
            [("stash", "stash <value>")] = "stash-list-empty",
            [("symbolic-ref", "symbolic-ref -q <value>")] = "symbolic-ref-head-quiet"
        };

        var denominator = Regex.Match(document, @"adjusted denominator is \*\*(\d+)\*\*");
        Assert.True(denominator.Success, "The census must state the eligible launch denominator.");
        var previous = int.MaxValue;
        var eligible = 0;
        var served = 0;
        foreach (var row in File.ReadLines(path).Where(line => line.StartsWith("| ", StringComparison.Ordinal)).Skip(2))
        {
            Assert.DoesNotMatch(@"(?i)[a-z]:/|\\|Users", row);
            var cells = row.Trim('|').Split('|', StringSplitOptions.TrimEntries);
            Assert.Equal(7, cells.Length);
            Assert.StartsWith("`", cells[1]);
            Assert.EndsWith("`", cells[1]);
            var launches = int.Parse(cells[2], CultureInfo.InvariantCulture);
            Assert.InRange(launches, 1, previous);
            previous = launches;

            var realOnly = ReasonCount(cells[5], "real-only");
            var unsupported = ReasonCount(cells[5], "unsupported-shape");
            var disposition = cells[6];
            if (!disposition.StartsWith("unserved: not funnel-routed", StringComparison.Ordinal))
                eligible += launches - realOnly;
            if (disposition == "served")
            {
                Assert.True(unsupported > 0, $"No unsupported-shape launches in {row}");
                Assert.True(servedShapes.Remove((cells[0], cells[1][1..^1]), out var name), $"Unmapped served row: {row}");
                Assert.True(InProcessGitFunnel.ServedShapes.Contains(name) ||
                    identifiedShapes.Contains($"\"{name}\"", StringComparison.Ordinal), $"Unregistered shape: {name}");
                served += unsupported;
            }
            else
            {
                Assert.StartsWith("unserved: ", disposition);
                Assert.True(disposition.Length > "unserved: ".Length, $"Missing reason in {row}");
            }
        }

        Assert.Empty(servedShapes);
        Assert.Equal(int.Parse(denominator.Groups[1].Value, CultureInfo.InvariantCulture), eligible);
        Assert.True(eligible > 0 && 5 * served >= 2 * eligible, $"Census coverage is {served} of {eligible} launches.");
    }

    private static int ReasonCount(string reasons, string reason)
    {
        var count = Regex.Match(reasons, $@"(?:^|, ){reason} (\d+)(?:,|$)");
        return count.Success ? int.Parse(count.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
    }
}
