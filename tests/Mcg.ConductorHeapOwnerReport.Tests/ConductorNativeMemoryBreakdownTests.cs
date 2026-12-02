using System.Diagnostics;
using System.Globalization;
using Xunit;

namespace Mcg.ConductorHeapOwnerReport.Tests;

public sealed class ConductorNativeMemoryBreakdownTests
{
    [Fact]
    public void ClassifiesCurrentProcessUsingHeapDump()
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        int exit = ConductorHeapOwnerReportEntryPoint.Run(
            ["native", "--pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture), "--heap-dump"], output, error);

        Assert.True(exit == 0, error.ToString());
        Assert.Empty(error.ToString());
        var rows = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Contains(": ", StringComparison.Ordinal))
            .Select(line => line.Trim().Split(": ", 2))
            .ToDictionary(fields => fields[0], fields => long.Parse(fields[1], CultureInfo.InvariantCulture), StringComparer.Ordinal);
        Assert.Equal(rows["committed total"],
            rows["managed heap"] + rows["mapped images"] + rows["mapped (non-image)"] + rows["thread stacks"] + rows["other private"]);
        Assert.True(rows["managed heap"] > 0);
        Assert.True(rows["thread stacks"] > 0);
        Assert.True(rows["other private"] > 0);
        Assert.Equal(rows["other private"], rows["runtime loader and JIT heaps"] + rows["GC bookkeeping"] + rows["remainder"]);
        Assert.True(rows["process private bytes"] > 0);
        Assert.True(rows["GC heap size"] > 0);
    }

    [Fact]
    public async Task RejectsUnknownAndExitedProcessesWithoutRows()
    {
        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        _ = child.SafeHandle; // Keep the exited process object alive to prevent PID reuse.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await child.WaitForExitAsync(timeout.Token);
        foreach (int pid in new[] { child.Id, int.MaxValue })
        {
            using var output = new StringWriter(CultureInfo.InvariantCulture);
            using var error = new StringWriter(CultureInfo.InvariantCulture);
            Assert.Equal(1, ConductorHeapOwnerReportEntryPoint.Run(
                ["native", "--pid", pid.ToString(CultureInfo.InvariantCulture)], output, error));
            Assert.Empty(output.ToString());
            Assert.Contains($"Could not report on process {pid}:", error.ToString(), StringComparison.Ordinal);
            Assert.Contains("has exited", error.ToString(), StringComparison.Ordinal);
        }
    }
}
