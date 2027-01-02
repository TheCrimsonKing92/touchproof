using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: all recorded events use private counters and providers.
public sealed class LaunchLockMethodAttributionTests
{
    [Fact]
    public void SeparatesMethodsAndPreservesExistingRows()
    {
        var control = RecordPair(false);
        var lines = RecordPair(true);
        Assert.Equal(control, lines.Where(line => !line.StartsWith("LAUNCH_LOCK_BY_METHOD ", StringComparison.Ordinal)
            && !line.StartsWith("LAUNCH_LOCK_METHOD_SUMMARY ", StringComparison.Ordinal)).ToArray());
        Assert.Equal(new[] { "method=First git_launches=1", "method=Second git_launches=0" },
            MethodRows(lines).Select(line =>
            {
                Assert.StartsWith("LAUNCH_LOCK_BY_METHOD pid=42 class=A ", line);
                return string.Join(' ', line.Split(' ').Where(field =>
                    field.StartsWith("method=", StringComparison.Ordinal) || field.StartsWith("git_launches=", StringComparison.Ordinal)));
            }).ToArray());
    }

    private static string[] RecordPair(bool install)
    {
        var method = "First";
        var git = "status";
        var attribution = new LaunchLockAttribution(_ => new LaunchLockSite("Caller.Run", git));
        attribution.SetProvider(() => "A");
        if (install) attribution.SetMethodProvider(() => method);
        var counters = new LaunchLockCounters();
        LaunchLockTelemetry.RecordInto(counters, attribution, LaunchLockEntryPoint.Start, 0, 0);
        method = "Second";
        git = "-";
        LaunchLockTelemetry.RecordInto(counters, attribution, LaunchLockEntryPoint.Start, 0, 0);
        return LaunchLockTelemetry.FormatTeardownLines(counters.Snapshot(), attribution, 42).ToArray();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("throws")]
    public void MissingOrFailingProviderKeepsClass(string? value)
    {
        var attribution = new LaunchLockAttribution();
        attribution.SetProvider(() => "A");
        Assert.Equal("unattributed", attribution.CaptureMethod());
        attribution.SetMethodProvider(() => value == "throws" ? throw new InvalidOperationException() : value);
        attribution.Record(LaunchLockEntryPoint.Start, 0);
        Assert.Contains("class=A method=unattributed ", Assert.Single(MethodRows(Format(attribution))));
    }

    [Fact]
    public void ChildUsesLaunchContext()
    {
        var attribution = new LaunchLockAttribution();
        var method = "First";
        attribution.SetProvider(() => "A");
        attribution.SetMethodProvider(() => method);
        attribution.Record(LaunchLockEntryPoint.Start, 0);
        var tracker = new LaunchLockChildCpuTracker(new LaunchLockClassCpuLedger());
        var token = Assert.IsType<LaunchLockChildCpuTracker.Token>(tracker.Capture(attribution));
        method = "Second";
        attribution.Record(LaunchLockEntryPoint.Start, 0);
        token.Exited(TimeSpan.FromMilliseconds(12), 3);
        var charged = Assert.Single(MethodRows(Format(attribution)), row => row.Contains("child_cpu_ms=12.000 ", StringComparison.Ordinal));
        Assert.Contains("class=A method=First ", charged);
        Assert.Contains("child_kernel_ms=3.000 ", charged);
    }

    [Fact]
    public void CapRetainsLateLeaderAndReportsOmissions()
    {
        var attribution = new LaunchLockAttribution();
        attribution.SetProvider(() => "A");
        var method = "";
        attribution.SetMethodProvider(() => method);
        for (var i = 0; i < 105; i++)
        {
            method = FormattableString.Invariant($"M{i:D3}");
            attribution.Record(LaunchLockEntryPoint.Start, 0);
        }
        attribution.Record(LaunchLockEntryPoint.Start, 0);
        var lines = Format(attribution);
        var rows = MethodRows(lines);
        Assert.Equal(100, rows.Length);
        Assert.Contains("method=M104 ", rows[0]);
        Assert.Contains("method=M098 ", rows[^1]);
        Assert.Contains("omitted=5", Assert.Single(lines, line => line.StartsWith("LAUNCH_LOCK_METHOD_SUMMARY ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("case-one")]
    [InlineData("case-two")]
    public void TheoryUsesDeclaredName(string argument)
    {
        Assert.Equal(nameof(TheoryUsesDeclaredName), LaunchLockTelemetry.Attribution.CaptureMethod());
        Assert.DoesNotContain(argument, LaunchLockTelemetry.Attribution.CaptureMethod(), StringComparison.Ordinal);
    }

    private static string[] Format(LaunchLockAttribution attribution) =>
        LaunchLockTelemetry.FormatTeardownLines(new LaunchLockCounters().Snapshot(), attribution, 42).ToArray();

    private static string[] MethodRows(string[] lines) =>
        lines.Where(line => line.StartsWith("LAUNCH_LOCK_BY_METHOD ", StringComparison.Ordinal)).ToArray();
}
