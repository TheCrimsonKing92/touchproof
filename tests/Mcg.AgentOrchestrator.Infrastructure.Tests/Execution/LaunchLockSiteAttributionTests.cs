using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: private telemetry except one real git launch attributed to this test class.
public sealed class LaunchLockSiteAttributionTests
{
    [Fact]
    public void GitLaunch_ConfigPairs_ReportsHelperAndSubcommand()
    {
        var attribution = LaunchLockTelemetry.Attribution;
        Assert.True(attribution.IsActive);
        var key = typeof(LaunchLockSiteAttributionTests).FullName!;
        var site = new LaunchLockSite("LaunchLockSiteAttributionTests.RunGit", "version");
        var before = attribution.SiteSnapshot().Where(row => row.Key == key && row.Site == site)
            .Sum(row => row.Launches);
        var root = Path.Combine(Path.GetTempPath(), "launch-site-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var result = RunGit(root);
            Assert.True(result.ProcessStarted, result.Error);
            Assert.Equal(0, result.ExitCode);
            var row = Assert.Single(attribution.SiteSnapshot().Where(row => row.Key == key && row.Site == site));
            Assert.Equal(before + 1, row.Launches);
            Assert.Contains($"LAUNCH_LOCK_BY_SITE pid=42 class={key} site={site.Site} git=version launches={before + 1}",
                LaunchLockSiteFormatter.FormatBySite(attribution.Snapshot().Where(row => row.Key == key).ToArray(),
                    attribution.SiteSnapshot(), 42));
            Assert.DoesNotContain(attribution.SiteSnapshot().Where(row => row.Key == key), row =>
                row.Site.Site.StartsWith("GitCli.", StringComparison.Ordinal) ||
                row.Site.Site.StartsWith("HandleList", StringComparison.Ordinal) ||
                row.Site.Site.StartsWith("LaunchLock", StringComparison.Ordinal) &&
                !row.Site.Site.StartsWith("LaunchLockSiteAttributionTests.", StringComparison.Ordinal));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("status", "-c", "a=b", "status")]
    [InlineData("log", "-c", "a=b", "-c", "x=y", "--no-pager", "log", "-1")]
    [InlineData("-")]
    [InlineData("-", "-c")]
    [InlineData("-", "-c", "a=b")]
    [InlineData("-", "--version")]
    public void GitArguments_ConfigPairs_SelectsFirstNonOption(string expected, params string[] args)
        => Assert.Equal(expected, LaunchLockSiteCapture.GitSubcommand(args));

    [Fact]
    public async Task RecordInto_StateMachines_ReportsSourceMethods()
    {
        var attribution = new LaunchLockAttribution();
        attribution.SetProvider(() => "A");
        await RecordAsync(attribution);
        Assert.Single(RecordIterator(attribution));
        Assert.Equal(new[]
        {
            new LaunchLockSite("LaunchLockSiteAttributionTests.RecordAsync", "-"),
            new LaunchLockSite("LaunchLockSiteAttributionTests.RecordIterator", "-")
        }, attribution.SiteSnapshot().Select(row => row.Site).OrderBy(row => row.Site, StringComparer.Ordinal));
    }

    [Fact]
    public async Task RecordInto_NoKey_NeverCapturesAndPreservesTeardownBytes()
    {
        var walks = 0;
        var attribution = new LaunchLockAttribution(_ =>
        {
            walks++;
            return new("Unexpected.Walk", "status");
        });
        var counters = new LaunchLockCounters();
        using (LaunchLockSiteCapture.BeginGit(["status"]))
        {
            LaunchLockTelemetry.RecordInto(counters, attribution, LaunchLockEntryPoint.GitCli, 2, 3, 4);
            attribution.SetProvider(() => null);
            LaunchLockTelemetry.RecordInto(counters, attribution, LaunchLockEntryPoint.GitCli, 2, 3, 4);
            attribution.SetProvider(() => throw new InvalidOperationException("no key"));
            LaunchLockTelemetry.RecordInto(counters, attribution, LaunchLockEntryPoint.GitCli, 2, 3, 4);
        }
        Assert.Equal(0, walks);
        Assert.Empty(attribution.SiteSnapshot());
        Assert.Empty(attribution.Snapshot());
        var snapshot = counters.Snapshot();
        var original = LaunchLockTelemetry.FormatSummary(snapshot, 42) + Environment.NewLine;
        var actual = string.Join(Environment.NewLine, LaunchLockTelemetry.FormatTeardownLines(snapshot, attribution, 42))
            + Environment.NewLine;
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(original), System.Text.Encoding.UTF8.GetBytes(actual));
        using var diagnostics = new StringWriter();
        await new AssemblyTempRootCleanupFixture(() => null, diagnostics, attribution: attribution).DisposeAsync();
        Assert.StartsWith("LAUNCH_LOCK_SUMMARY ", Assert.Single(
            diagnostics.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)));
    }

    [Fact]
    public void Teardown_Unattributed_CountsOnlyMissingProviderAndExcludedRows()
    {
        var site = "Initial";
        var attribution = new LaunchLockAttribution(_ => new LaunchLockSite(site, "-"));
        var process = new LaunchLockCounters();
        void Launch(int count)
        {
            for (var i = 0; i < count; i++)
                LaunchLockTelemetry.RecordInto(process, attribution, LaunchLockEntryPoint.GitCli, 0, 0);
        }

        Launch(3);
        attribution.SetProvider(() => null);
        Launch(1);
        attribution.SetProvider(() => throw new InvalidOperationException());
        Launch(1);
        var key = "Heavy";
        attribution.SetProvider(() => key);
        for (var i = 1; i <= 12; i++)
        {
            site = $"Helper.Run{i}";
            Launch(i);
        }
        for (var i = 1; i <= 49; i++)
        {
            key = $"Class{i}";
            Launch(13 + i);
        }
        key = "Excluded";
        for (var i = 1; i <= 11; i++)
        {
            site = $"Excluded.Run{i}";
            Launch(1);
        }
        key = "Smallest";
        Launch(2);

        var snapshot = process.Snapshot();
        Assert.Equal(1958, snapshot.Launches);
        var classes = attribution.Snapshot();
        var sites = attribution.SiteSnapshot();
        Assert.Equal("LAUNCH_LOCK_UNATTRIBUTED pid=42 no_provider=3 beyond_top_classes=13 beyond_top_sites=3",
            LaunchLockTelemetry.FormatUnattributed(attribution, classes, sites, 42));

        var expected = new List<string> { LaunchLockTelemetry.FormatSummary(snapshot, 42) };
        var images = attribution.ImageSnapshot();
        foreach (var row in LaunchLockTelemetry.ReportedClasses(classes))
        {
            expected.AddRange(LaunchLockTelemetry.FormatByClass([row], 42));
            expected.Add(LaunchLockImageCounters.Format(row.Key, images[row.Key], 42));
        }
        expected.AddRange(LaunchLockSiteFormatter.FormatBySite(classes, sites, 42));
        expected.AddRange(LaunchLockSiteFormatter.FormatByShape(classes, attribution.ShapeSnapshot(), 42));
        Assert.Equal(expected, LaunchLockTelemetry.FormatTeardownLines(snapshot, attribution, 42));

        var live = LaunchLockTelemetry.FormatTeardownLines(LaunchLockTelemetry.Process.Snapshot(),
            LaunchLockTelemetry.Attribution, 42);
        Assert.Matches(@"^LAUNCH_LOCK_UNATTRIBUTED pid=42 no_provider=\d+ beyond_top_classes=\d+ beyond_top_sites=\d+$",
            Assert.Single(live, line => line.StartsWith("LAUNCH_LOCK_UNATTRIBUTED ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task GitContext_NestedAndConcurrent_RestoresWithoutLeaking()
    {
        using (LaunchLockSiteCapture.BeginGit(["status"]))
        {
            Assert.Equal("status", LaunchLockSiteCapture.Capture(LaunchLockEntryPoint.GitCli).Git);
            using (LaunchLockSiteCapture.BeginGit(["log"]))
                Assert.Equal("log", LaunchLockSiteCapture.Capture(LaunchLockEntryPoint.GitCli).Git);
            Assert.Equal("status", LaunchLockSiteCapture.Capture(LaunchLockEntryPoint.GitCli).Git);
            Assert.Equal("-", LaunchLockSiteCapture.Capture(LaunchLockEntryPoint.Start).Git);
        }
        Assert.Equal("-", LaunchLockSiteCapture.Capture(LaunchLockEntryPoint.GitCli).Git);
        using var ready = new Barrier(2);
        var workers = new[] { "status", "log" }.Select(command => Task.Factory.StartNew(() =>
        {
            using (LaunchLockSiteCapture.BeginGit([command]))
            {
                Assert.True(ready.SignalAndWait(TimeSpan.FromSeconds(30)), "Both git contexts did not become ready.");
                Assert.Equal(command, LaunchLockSiteCapture.Capture(LaunchLockEntryPoint.GitCli).Git);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        await Task.WhenAll(workers);
        Assert.Equal("-", LaunchLockSiteCapture.Capture(LaunchLockEntryPoint.GitCli).Git);
    }

    [Fact]
    public void RecordInto_CaptureFailure_PreservesLaunchAndClassCounts()
    {
        var attribution = new LaunchLockAttribution(_ => throw new InvalidOperationException("capture"));
        attribution.SetProvider(() => "A");
        var counters = new LaunchLockCounters();
        LaunchLockTelemetry.RecordInto(counters, attribution, LaunchLockEntryPoint.Start, 0, 0, 1);
        Assert.Equal(1, counters.Snapshot().Launches);
        Assert.Equal(1, Assert.Single(attribution.Snapshot()).Launches);
        Assert.Equal(new LaunchLockSite("Unknown.Unknown", "-"), Assert.Single(attribution.SiteSnapshot()).Site);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static GitCli.GitResult RunGit(string root) =>
        GitCli.Run(root, "-c", "core.quotepath=false", "-c", "a.b=c", "version");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RecordAsync(LaunchLockAttribution attribution)
    {
        LaunchLockTelemetry.RecordInto(new(), attribution, LaunchLockEntryPoint.Start, 0, 0);
        await Task.CompletedTask;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IEnumerable<int> RecordIterator(LaunchLockAttribution attribution)
    {
        LaunchLockTelemetry.RecordInto(new(), attribution, LaunchLockEntryPoint.Start, 0, 0);
        yield return 1;
    }
}
