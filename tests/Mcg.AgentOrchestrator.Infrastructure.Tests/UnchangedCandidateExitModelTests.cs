using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;

[LiveTreeStructural]
public sealed class UnchangedCandidateExitModelTests
{
    private const string Heading = "### Unchanged-candidate hold exits";
    private static readonly Dictionary<string, UnchangedCandidateFacts> Cases = new()
    {
        ["Proceed"] = new("goal"),
        ["Hold"] = new("goal") { Role = "Reviewer", PriorVerdict = "needs-work" },
        ["FindingRoute"] = new UnchangedCandidateFacts("goal")
        {
            Role = "Reviewer",
            PriorVerdict = "needs-work"
        }.WithRoutedFindingIds(["finding-1"]),
        ["DeveloperAutomaticRetry"] = new("goal")
        {
            Role = "Developer",
            PriorVerdict = "revision-requested",
            RecoveryRetry = nameof(RetryCause.ContractClarification)
        }
    };

    [Fact]
    public void Documented_exits_match_the_policy()
    {
        Validate(ReadSection());
    }

    public static IEnumerable<object[]> Defects()
    {
        foreach (var state in Cases.Keys)
        foreach (var defect in new[] { "missing", "exit", "escalation", "evidence" })
            yield return [state, defect];
    }

    [Theory]
    [MemberData(nameof(Defects))]
    public void Invalid_exit_rows_are_rejected(string state, string defect)
    {
        var lines = ReadSection();
        Validate(lines);
        var index = Array.FindIndex(lines, line => line.StartsWith($"| {state} (", StringComparison.Ordinal));
        Assert.True(index >= 0);
        var cells = lines[index].Split('|');
        switch (defect)
        {
            case "missing": cells = []; break;
            case "exit": cells[5] = "   "; break;
            case "escalation": cells[6] = "   "; break;
            case "evidence": cells[2] = " `wrong-evidence` "; break;
            default: throw new ArgumentException(nameof(defect));
        }
        lines[index] = string.Join('|', cells);

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Validate(lines));
    }

    private static string[] ReadSection()
    {
        var path = Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "state-model.md");
        var lines = File.ReadAllLines(path);
        var start = Array.IndexOf(lines, Heading);
        Assert.True(start >= 0, $"Missing {Heading} in {path}");
        return lines.Skip(start + 1).TakeWhile(line => !Regex.IsMatch(line, @"^#{1,3}\s")).ToArray();
    }

    private static void Validate(string[] lines)
    {
        var table = lines.Where(line => line.StartsWith('|')).ToArray();
        Assert.Equal("| State | Decision evidence | Owning writer | Bound | Exit | Bound escalation |", table.FirstOrDefault());
        var rows = table.Skip(2).Select(line =>
        {
            var cells = line.Trim('|').Split('|', StringSplitOptions.TrimEntries);
            Assert.Equal(6, cells.Length);
            return cells;
        }).ToDictionary(cells => cells[0].Split(' ')[0]);

        Assert.Equal(Cases.Count, rows.Count);
        foreach (var (state, facts) in Cases)
        {
            Assert.True(rows.TryGetValue(state, out var row), $"Missing {state}");
            var decision = UnchangedCandidatePolicy.Evaluate(facts);
            Assert.Equal($"{state} (rung {decision.DiscriminatingRung}, {decision.Action})", row[0]);
            Assert.Equal($"`{decision.DiscriminatingEvidence}`", row[1]);
            Assert.False(string.IsNullOrWhiteSpace(row[4]), $"{state} needs an exit");
            Assert.False(string.IsNullOrWhiteSpace(row[5]), $"{state} needs a bound escalation");
        }
    }
}
