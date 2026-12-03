using Xunit;

namespace Mcg.ConductorHeapOwnerReport.Tests;

public sealed class ConductorHeapOwnerReportReadmeCommandTests
{
    [Fact]
    public void ParsesEveryDocumentedToolInvocation()
    {
        string[] lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "README.md"));
        string[][] commands = lines.Where(line => line.StartsWith("dotnet run ", StringComparison.Ordinal))
            .Select(line =>
            {
                int separator = line.IndexOf(" -- ", StringComparison.Ordinal);
                Assert.True(separator >= 0, line);
                return line[(separator + 4)..].Replace("$conductorPid", "1234", StringComparison.Ordinal)
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries);
            }).ToArray();

        Assert.Equal(5, commands.Length);
        var options = commands.Select(ConductorHeapOwnerReportArguments.Parse).ToArray();
        Assert.Contains(options, option => option.DumpPath == "conductor.gcdump" && option.Top == 20);
        Assert.Contains(options, option => option.DumpPath == "conductor.dmp");
        Assert.Contains(options, option => option.Pid == 1234 && !option.HeapDump);
        Assert.Contains(options, option => option.Pid == 1234 && option.HeapDump);
        Assert.Contains(options, option => option.Help);
    }

    [Theory]
    [InlineData("heap", "--top", "20")]
    [InlineData("heap", "file.gcdump", "--top", "0")]
    [InlineData("native", "--pid", "-1")]
    [InlineData("native", "--pid", "1", "--top", "1")]
    [InlineData("native", "--heap-dump")]
    public void RejectsConflictingOrInvalidArguments(params string[] args) =>
        Assert.Throws<ArgumentException>(() => ConductorHeapOwnerReportArguments.Parse(args));
}
