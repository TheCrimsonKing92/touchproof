using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.Usage;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: the CLI child has its own temporary workspace and data root.
public sealed class CliContextUsageCommandTests
{
    [Fact]
    public void FiltersRoleAndInclusiveOffsetTimestamp()
    {
        var goal = ContextUsageTestFixture.CreateGoal();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = CliContextUsageCommand.Run(
            ["context-usage", "--role", "tester", "--since", "2026-09-15T07:07:00-05:00"],
            () => [goal], output, error);

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, error.ToString());
        Assert.Contains("Tester | gpt-5 | dispatches=2 reported-input=2", output.ToString());
        Assert.DoesNotContain("Developer |", output.ToString());

        output.GetStringBuilder().Clear();
        code = CliContextUsageCommand.Run(["context-usage", "--role", "researcher"],
            () => [goal], output, error);
        Assert.Equal(0, code);
        Assert.Contains("rows=0", output.ToString());
    }

    [Fact]
    public void TextAndJsonReportReducedAndFullDeveloperRows()
    {
        var goal = ContextUsageTestFixture.CreateMixedPackageGoal();
        using var output = new StringWriter();
        using var error = new StringWriter();

        Assert.Equal(0, CliContextUsageCommand.Run(["context-usage"], () => [goal], output, error));
        var text = output.ToString();
        Assert.Contains("Developer | claude-opus-5-5 | dispatches=3 reported-input=3 package=full |", text);
        Assert.Contains("Developer | claude-opus-5-5 | dispatches=2 reported-input=2 package=reduced |", text);

        output.GetStringBuilder().Clear();
        Assert.Equal(0, CliContextUsageCommand.Run(["context-usage", "--json"], () => [goal], output, error));
        Assert.Empty(error.ToString());
        using var document = JsonDocument.Parse(output.ToString());
        var rows = document.RootElement.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal("Developer", row.GetProperty("role").GetString()));
        var full = Assert.Single(rows, row => row.GetProperty("package").GetString() == "full");
        var reduced = Assert.Single(rows, row => row.GetProperty("package").GetString() == "reduced");
        Assert.Equal(3, full.GetProperty("dispatchCount").GetInt32());
        Assert.Equal(2, reduced.GetProperty("dispatchCount").GetInt32());
    }

    [Fact]
    public void JsonMatchesComputedFiguresAndKeepsUnavailableStatisticsNull()
    {
        var goal = ContextUsageTestFixture.CreateGoal();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = CliContextUsageCommand.Run(["context-usage", "--json"],
            () => [goal], output, error);
        Assert.Equal(0, code);
        using var document = JsonDocument.Parse(output.ToString());
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("until").ValueKind);
        var rows = document.RootElement.GetProperty("rows");
        Assert.Equal(2, rows.GetArrayLength());
        var developer = rows.EnumerateArray().Single(row => row.GetProperty("role").GetString() == "Developer");
        Assert.Equal(6, developer.GetProperty("dispatchCount").GetInt32());
        Assert.Equal(4, developer.GetProperty("reportedInputCount").GetInt32());
        Assert.Equal(25000, developer.GetProperty("input").GetProperty("median").GetDouble());
        Assert.Equal(40000, developer.GetProperty("input").GetProperty("p90").GetInt64());
        Assert.Equal(15000, developer.GetProperty("uncached").GetProperty("median").GetDouble());
        Assert.Equal(20000, developer.GetProperty("harnessOverhead").GetProperty("median").GetDouble());
        var tester = rows.EnumerateArray().Single(row => row.GetProperty("role").GetString() == "Tester");
        Assert.Equal(3, tester.GetProperty("dispatchCount").GetInt32());
        var coverage = document.RootElement.GetProperty("coverage");
        Assert.Equal(9, coverage.GetProperty("live").GetInt32());
        Assert.Equal(0, coverage.GetProperty("archived").GetInt32());
        Assert.Equal(2, coverage.GetProperty("unknownUsage").GetInt32());

        output.GetStringBuilder().Clear();
        code = CliContextUsageCommand.Run(
            ["context-usage", "--since", "2026-09-15T12:04:00Z", "--role", "Developer", "--json"],
            () => [goal], output, error);
        Assert.Equal(0, code);
        using var filtered = JsonDocument.Parse(output.ToString());
        var row = Assert.Single(filtered.RootElement.GetProperty("rows").EnumerateArray());
        Assert.Equal(2, row.GetProperty("dispatchCount").GetInt32());
        Assert.Equal(0, row.GetProperty("reportedInputCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("input").GetProperty("median").ValueKind);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("harnessOverhead").GetProperty("p90").ValueKind);
    }

    [Fact]
    public void ClassifiesQueryOnlyAndRejectsUnknownOrMalformedFlagsBeforeLoading()
    {
        Assert.Equal(CliCommandCapability.QueryOnly,
            CliCommandCapabilities.Classify(["context-usage"]));
        var exception = Assert.Throws<ArgumentException>(() =>
            CliCommandHelp.ThrowIfInvalidFlags(["context-usage", "--bogus"]));
        Assert.Contains(CliCommandHelp.ContextUsageUsage, exception.Message);

        var loads = 0;
        using var output = new StringWriter();
        using var error = new StringWriter();
        foreach (var args in new string[][] {
            ["context-usage", "--bogus"],
            ["context-usage", "--since", "2026-09-15"],
            ["context-usage", "--role"] })
        {
            Assert.Equal(1, CliContextUsageCommand.Run(args, () =>
            {
                loads++;
                return [ContextUsageTestFixture.CreateGoal()];
            }, output, error));
        }
        Assert.Equal(0, loads);
        Assert.Contains(CliCommandHelp.ContextUsageUsage, error.ToString());
    }

    [Fact]
    public void UsageExceptionsWithSinceAndUntilPassesFlagCheckAndPrintsReport()
    {
        string[] args =
        [
            "context-usage", "--since", "2026-12-05T00:00:00Z",
            "--until", "2026-12-05T18:30:00Z", "--usage-exceptions"
        ];
        using var output = new StringWriter();
        using var error = new StringWriter();

        CliCommandHelp.ThrowIfInvalidFlags(args);
        var code = CliContextUsageCommand.Run(
            args, () => throw new InvalidOperationException("Expected the exceptions loader."), output, error,
            loadExceptions: (since, until, _) =>
            {
                Assert.Equal(new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero), since);
                Assert.Equal(new DateTimeOffset(2026, 12, 5, 18, 30, 0, TimeSpan.Zero), until);
                return new UsageCoverageExceptionReport([], [], new(0, 0, 0));
            });

        Assert.Equal(0, code);
        Assert.Empty(error.ToString());
        Assert.StartsWith("Usage coverage exceptions: matched=0 matched-input=0 unmatched=0", output.ToString());
    }

    [Fact]
    public void StartupAcceptsUsageExceptionsWithAndWithoutUntil()
    {
        var root = Directory.CreateTempSubdirectory("context-usage-cli-");
        try
        {
            foreach (var args in new string[][]
            {
                ["context-usage", "--usage-exceptions"],
                ["context-usage", "--usage-exceptions", "--until", "2026-12-05T18:00:00+00:00"]
            })
            {
                var result = RunContextUsageCli(root.FullName, args);
                Assert.DoesNotContain("Unknown option", result.StandardOutput, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Unknown option", result.StandardError, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(CliCommandHelp.ContextUsageUsage, result.StandardError, StringComparison.Ordinal);
                Assert.True(result.ExitCode == 0 || result.StandardError.Contains("State database is missing.", StringComparison.Ordinal),
                    $"The app did not reach context usage. Exit {result.ExitCode}\n{result.StandardOutput}\n{result.StandardError}");
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static CliChildProcessResult RunContextUsageCli(string workingDirectory, IReadOnlyList<string> args)
    {
        var appPath = Path.Combine(AppContext.BaseDirectory, "Mcg.AgentOrchestrator.App.dll");
        Assert.True(File.Exists(appPath), $"Missing CLI assembly at {appPath}");
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.Environment[OrchestratorWorkspace.RepoRootEnvironmentVariable] = workingDirectory;
        startInfo.Environment[OrchestratorDataRoot.EnvironmentVariable] = Path.Combine(workingDirectory, "data");
        startInfo.Environment[DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable] =
            Path.Combine(workingDirectory, ".orchestrator", "test-dotnet");
        startInfo.Environment.Remove(OrchestratorProjectSelection.ProjectEnvironmentVariable);
        startInfo.Environment.Remove(OrchestratorTenantSelection.TenantEnvironmentVariable);
        startInfo.ArgumentList.Add("exec");
        startInfo.ArgumentList.Add(appPath);
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        return CliChildProcessRunner.Run(startInfo);
    }
}
