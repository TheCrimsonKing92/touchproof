using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace Mcg.TestAnalyzers.Tests;

public sealed class WallClockEnforcementTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ManifestDiagnosticsMatchBaseline()
    {
        var timer = Stopwatch.StartNew();
        var root = VerifiedRepositoryRoot.Find();
        var manifest = WallClockManifest.ForTestHost(root);
        var projects = manifest.Projects();
        var diagnostics = new List<ClockOccurrence>();
        foreach (var project in projects)
            diagnostics.AddRange(await manifest.AnalyzeProject(project, TestContext.Current.CancellationToken));

        var baseline = WallClockBaseline.Read(Path.Combine(root, WallClockBaselineCap.RepositoryPath));
        var mismatch = WallClockBaseline.Compare(diagnostics, baseline, WallClockBaselineCap.Total);
        timer.Stop();

        var configuration = GetType().Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        output.WriteLine(FormattableString.Invariant(
            $"MCG0001 enforcement took {timer.Elapsed.TotalSeconds:F3} s across {projects.Count} manifest projects ({configuration}, {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture})."));
        foreach (var project in projects)
            output.WriteLine(project);

        Assert.True(mismatch is null, mismatch);
    }
}
