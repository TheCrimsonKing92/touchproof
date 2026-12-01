using System.Globalization;

// Parallel-safe: reads the checked-in profiling report without writing any files.
public sealed class SelectionComputationBreakdownDocumentTests
{
    [Fact]
    public void RecordedProfile_IdentifiesDominantPhaseAndAccountsForElapsedTime()
    {
        var path = Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "triage",
            "selection-computation-profile-2026-11-30.md");
        var lines = File.ReadAllLines(path);
        var rows = lines.Where(line => line.StartsWith('|')).Select(Cells).ToArray();
        string[] phaseNames = ["file reads and hashing", "parsing", "index assembly", "closure walk", "git reads"];
        var phases = phaseNames.ToDictionary(name => name,
            name => Percent(Assert.Single(rows, row => row[0] == name)[1]), StringComparer.Ordinal);
        Assert.All(phases.Values, share => Assert.InRange(share, 0, 100));
        var residual = Percent(Assert.Single(rows, row => row[0] == "residual")[1]);
        Assert.InRange(phases.Values.Sum() + residual, 99.9, 100.1);

        var candidates = rows.Where(row => IsCommit(row[0])).ToArray();
        Assert.True(candidates.Select(row => row[0]).Distinct(StringComparer.Ordinal).Count() >= 3);
        Assert.All(candidates, row =>
        {
            Assert.True(Number(row[1]) > 0);
            Assert.True(IsCommit(row[3]));
        });
        var sampled = rows.SkipWhile(row => row[0] != "Sampled path").Skip(2)
            .Where(row => row.Length == 2 && row[1].EndsWith('%')).ToArray();
        Assert.NotEmpty(sampled);
        var dominant = sampled.MaxBy(row => Percent(row[1]))!;
        Assert.Contains($"**{dominant[0]}** dominates the full selection session.", lines);

        (string Header, int Columns)[] phaseComparisons =
        [
            ("Phase (sampled thread time)", 3),
            ("Phase (final sampled session)", 3),
            ("Phase (single-pass declarations and guard facts)", 3),
            ("Phase (matched optimized builds)", 5),
            ("Phase (parallel assembly source preparation)", 5)
        ];
        foreach (var (header, columns) in phaseComparisons)
        {
            var comparison = rows.SkipWhile(row => row[0] != header).Skip(2)
                .TakeWhile(row => row.Length == columns && row[1].EndsWith('%') && row[2].EndsWith('%')).ToArray();
            var pairedPhases = phaseNames.Append("residual").Select(name =>
                Assert.Single(comparison, row => row[0].Equals(name, StringComparison.OrdinalIgnoreCase))).ToArray();
            foreach (var column in new[] { 1, 2 })
            {
                var shares = pairedPhases.Select(row => Percent(row[column])).ToArray();
                Assert.All(shares, share => Assert.InRange(share, 0, 100));
                Assert.InRange(shares.Sum(), 99.9, 100.1);
            }
        }
    }

    private static bool IsCommit(string cell) => cell.Length == 40 && cell.All(Uri.IsHexDigit);

    private static string[] Cells(string line) => line.Trim('|').Split('|', StringSplitOptions.TrimEntries);

    private static double Percent(string cell)
    {
        Assert.EndsWith("%", cell);
        return Number(cell[..^1]);
    }

    private static double Number(string cell) => double.Parse(cell, CultureInfo.InvariantCulture);
}
