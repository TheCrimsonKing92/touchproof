using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

[LiveTreeStructural]
public sealed class WorkerPolicyClassificationTests
{
    [Fact]
    public void WorkerPolicyContainsExactlyTheClassifiedWorkerSections()
    {
        var root = FindRepositoryRoot();
        var agents = File.ReadAllText(Path.Combine(root, "AGENTS.md"), Encoding.UTF8);
        var policy = File.ReadAllText(Path.Combine(root, "docs", "worker-policy.md"), Encoding.UTF8);
        using var classification = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(root, "docs", "worker-policy-classification.json"), Encoding.UTF8));
        var rules = classification.RootElement.GetProperty("sections").EnumerateObject()
            .ToDictionary(rule => rule.Name, rule => rule.Value, StringComparer.Ordinal);

        const string anchorPattern = @"^<!-- shared-discipline:(?<id>[a-z0-9-]+) -->\r?$";
        const string headingPattern = @"^ {0,3}##(?!#)(?:[ \t][^\r\n]*)?\r?$";
        var anchors = Regex.Matches(agents, anchorPattern, RegexOptions.Multiline);
        var headings = Regex.Matches(agents, headingPattern, RegexOptions.Multiline)
            .ToDictionary(heading => heading.Index);
        var policyHeadings = Regex.Matches(policy, headingPattern, RegexOptions.Multiline)
            .Select(heading => heading.Value)
            .ToHashSet(StringComparer.Ordinal);
        var expected = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < anchors.Count; i++)
        {
            var anchor = anchors[i];
            var id = anchor.Groups["id"].Value;
            var headingStart = anchor.Index + anchor.Length + 1;
            Assert.True(headings.Remove(headingStart, out var heading), $"'{id}' must immediately precede an H2 heading.");
            Assert.True(seen.Add(id), $"Duplicate shared-discipline anchor '{id}'.");
            Assert.True(rules.TryGetValue(id, out var rule), $"'{id}' has no classification.");
            var reason = rule.GetProperty("reason").GetString();
            Assert.True(!string.IsNullOrWhiteSpace(reason) && reason.ReplaceLineEndings("") == reason,
                $"'{id}' must have a one-line classification reason.");
            var end = i + 1 < anchors.Count ? anchors[i + 1].Index : agents.Length;
            var section = agents[anchor.Index..end];

            switch (rule.GetProperty("classification").GetString())
            {
                case "worker-guidance":
                    Assert.True(policy.Contains(section, StringComparison.Ordinal),
                        $"Worker guidance '{id}' is missing or altered.");
                    expected.Append(section);
                    break;
                case "driver-and-operator-guidance":
                    Assert.True(!policy.Contains(anchor.Value, StringComparison.Ordinal) && !policyHeadings.Contains(heading!.Value),
                        $"Driver and operator guidance '{id}' appears in the worker policy.");
                    break;
                default:
                    Assert.Fail($"'{id}' has an unknown classification.");
                    break;
            }
        }

        Assert.True(headings.Count == 0, $"Unanchored H2 headings: {string.Join(", ", headings.Values.Select(heading => heading.Value))}");
        Assert.True(rules.Count == seen.Count, $"Stale classifications: {string.Join(", ", rules.Keys.Except(seen))}");
        Assert.True(string.Equals(expected.ToString(), policy, StringComparison.Ordinal),
            "The policy must equal the verbatim worker sections in AGENTS.md source order.");
        Assert.True(policy.Length * 5L <= agents.Length * 4L,
            $"Worker policy length {policy.Length} exceeds the allowed length {agents.Length * 4L / 5}.");
    }

    private static string FindRepositoryRoot([CallerFilePath] string sourceFilePath = "")
    {
        if (VerifiedRepositoryRoot.TryGetVerifiedRoot(out var verifiedRoot))
        {
            return verifiedRoot;
        }

        for (var directory = new DirectoryInfo(Path.GetDirectoryName(sourceFilePath)!);
             directory is not null;
             directory = directory.Parent)
        {
            var gitPath = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(gitPath) || File.Exists(gitPath))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException($"Could not locate the repository from '{sourceFilePath}'.");
    }
}
