using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each test owns its attempt directory and output writer.
public sealed class GateStatsLaunchesByMethodTests : CliTaskQueryTestSupport
{
    [Fact]
    public void RanksAcrossAttemptsAndFiltersBeforeTop()
    {
        using var fixture = new Fixture();
        fixture.Write("old", 1, "alpha", Row("A", "Z", 4), Row("B", "A", 5));
        fixture.Write("new", 2, "alpha", Row("A", "Z", 2), Row("A", "a", 5));
        fixture.Write("new", 2, "beta", Row("A", "A", 5), Row("B", "Fast", 20),
            "LAUNCH_LOCK_BY_METHOD broken", "LAUNCH_LOCK_BY_CLASS invalid");
        Assert.Equal(new[] { "B.Fast", "A.Z", "A.A", "A.a", "B.A", "attempts=2\tskipped=1" }, fixture.Report());
        Assert.Equal(new[] { "A.Z", "A.A", "A.a", "attempts=2\tskipped=1" }, fixture.Report("--class", "A"));
        Assert.Equal(new[] { "A.Z", "attempts=2\tskipped=1" }, fixture.Report("--class", "A", "--top", "1"));
        Assert.Equal(new[] { "attempts=2\tskipped=1" }, fixture.Report("--class", "a"));
        Assert.Equal(new[] { "B.Fast", "A.A", "A.a", "A.Z", "attempts=1\tskipped=1" }, fixture.Report("--last", "1"));
    }

    [Theory]
    [InlineData("pid=42", "pid=no")]
    [InlineData("class=A", "class=")]
    [InlineData("method=Run", "")]
    [InlineData("method=Run", "method=")]
    [InlineData("method=Run", "method=Run method=X")]
    [InlineData("launches=4", "launches=-1")]
    [InlineData("launches=4", "launches=9223372036854775808")]
    [InlineData("git_launches=1", "git_launches=bad")]
    [InlineData("child_cpu_ms=1.25", "child_cpu_ms=NaN")]
    [InlineData("child_kernel_ms=1", "child_kernel_ms=-1")]
    public void SkipsMalformedOnce(string field, string replacement)
    {
        using var fixture = new Fixture();
        var valid = Row("A", "Run", 4);
        fixture.Write("goal", 1, "alpha", valid.Replace(field, replacement, StringComparison.Ordinal),
            Row("A", "Other", 1) + " future=value", "LAUNCH_LOCK_METHOD_SUMMARY pid=42 omitted=0");
        Assert.Equal(new[] { "A.Other", "attempts=1\tskipped=1" }, fixture.Report("--class", "A"));
    }

    [Theory]
    [InlineData("--by-site")]
    [InlineData("--by-shape")]
    [InlineData("--by-image")]
    [InlineData("--scanner-declines")]
    [InlineData("--by-method")]
    public void RejectsCompetingViews(string flag)
    {
        using var output = new StringWriter();
        var error = Assert.Throws<ArgumentException>(() =>
            CliGateStatsLaunchesCommand.Execute(["gate-stats", "launches", "--by-method", flag], ".", output));
        Assert.Equal(CliCommandHelp.GateStatsUsage, error.Message);
        Assert.Empty(output.ToString());
    }

    [Fact]
    public void RegisteredViewReadsPreservedRowsForMatchingProcess()
    {
        CliCommandHelp.ThrowIfInvalidFlags(["gate-stats", "launches", "--by-method", "--class", "A"]);
        Assert.Contains("[--by-method [--class <name>]]", CliCommandHelp.GateStatsUsage);
        using var fixture = new Fixture();
        var path = fixture.Write("goal", 1, "alpha");
        const string summary = "LAUNCH_LOCK_METHOD_SUMMARY pid=42 methods=1 reported=1 omitted=0";
        var log = string.Join(Environment.NewLine, "LAUNCH_LOCK_SUMMARY pid=42 launches=100",
            Row("A", "Run", 4), Row("B", "Wrong", 9).Replace("pid=42", "pid=7", StringComparison.Ordinal), summary);
        AcceptanceLaunchLockSummary.Preserve(log, null,
            Path.GetFileNameWithoutExtension(path).Replace(".launch-lock-summary", ".trx", StringComparison.Ordinal), path);
        Assert.Contains(summary, File.ReadAllLines(path));
        Assert.Equal(new[] { "A.Run", "attempts=1\tskipped=0" }, fixture.Report());
    }

    private static string Row(string name, string method, int count) => FormattableString.Invariant(
        $"LAUNCH_LOCK_BY_METHOD pid=42 class={name} method={method} launches={count} git_launches=1 child_cpu_ms=1.25 child_kernel_ms=1");

    private sealed class Fixture : IDisposable
    {
        private readonly string root = CreateTempDirectory();
        private string DirectoryPath => OrchestratorWorkspace.ForDirectory(root).OrchestratorDirectory;

        internal string Write(string goal, int day, string lane, params string[] lines)
        {
            var directory = Path.Combine(DirectoryPath, "acceptance-gate-attempts", goal);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory,
                $"attempt-0-202611{day:D2}120000000-00000000000000000000000000000000.{lane}.launch-lock-summary.txt");
            File.WriteAllLines(path, ["LAUNCH_LOCK_SUMMARY pid=42 launches=100", .. lines]);
            return path;
        }

        internal string[] Report(params string[] flags)
        {
            using var output = new StringWriter();
            CliGateStatsLaunchesCommand.Execute(["gate-stats", "launches", "--by-method", .. flags], DirectoryPath, output);
            return output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                .Where(line => line.StartsWith("class=", StringComparison.Ordinal) || line.StartsWith("attempts=", StringComparison.Ordinal))
                .Select(line =>
                {
                    if (line.StartsWith("attempts=", StringComparison.Ordinal)) return line;
                    var columns = line.Split('\t');
                    Assert.StartsWith("method=", columns[1]);
                    Assert.StartsWith("launches=", columns[2]);
                    Assert.StartsWith("git_launches=", columns[3]);
                    Assert.StartsWith("child_cpu_ms=", columns[4]);
                    return columns[0]["class=".Length..] + "." + columns[1]["method=".Length..];
                }).ToArray();
        }

        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
