using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ShadowStartGateStepTests : IDisposable
{
    private const string Trigger = "src/Mcg.AgentOrchestrator.Core/Conductor/Loop.cs";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    internal string Root => _root.FullName;
    private readonly ShadowStartBaseline _baseline;
    private readonly List<WorkerProcessDirectRunRequest> _requests = [];

    public ShadowStartGateStepTests()
    {
        _baseline = new(_root.FullName, "repo");
        var directory = _root.CreateSubdirectory("bin/Mcg.AgentOrchestrator.App/debug");
        var dll = Path.Combine(directory.FullName, "Mcg.AgentOrchestrator.App.dll");
        File.WriteAllText(dll, "");
        File.WriteAllText(Path.ChangeExtension(dll, OperatingSystem.IsWindows() ? ".exe" : null)!, "");
    }

    public void Dispose() => _root.Delete(true);

    internal static string Report(string tick, string assertion = "none") =>
        $"SHADOW_START result={(assertion == "none" ? "pass" : "fail")} assertion={assertion} " +
        $"wall_ms=9000 peak_working_set_bytes=700 first_tick_ms={tick} scratch=disposable";

    internal static Task<AcceptanceCheckResult?> RunAsync(ShadowStartBaseline baseline, string root,
        List<WorkerProcessDirectRunRequest> requests, string report, string[]? paths = null, ulong? busy = 2345,
        Func<Task>? duringLaunch = null)
    {
        var step = new ShadowStartGateStep
        {
            Baseline = baseline,
            ReadBusyMillicores = () => busy,
            Launch = async (request, _) =>
            {
                requests.Add(request);
                if (duringLaunch is not null) await duringLaunch();
                return new WorkerProcessRunResult(report.Contains("result=pass", StringComparison.Ordinal) ? 0 : 1, report, "");
            }
        };
        return step.RunAsync(paths ?? [Trigger], root, root, null,
            [new AcceptanceCheckResult("build", true, 0, "", ArtifactsPath: root)], TimeSpan.FromMinutes(5), default);
    }

    [Fact]
    public async Task TriggerRunsOnceAndRecordsOnlyAcceptedPasses()
    {
        Assert.Null(await RunAsync(_baseline, _root.FullName, _requests, Report("100"), ["docs/notes.md"]));
        Assert.Empty(_requests);
        await _baseline.RecordAsync(new(4000, 5000, 700, 100), default);
        var failure = await RunAsync(_baseline, _root.FullName, _requests, Report("100", "candidate-exit"), [Trigger, Trigger]);
        Assert.Single(_requests);
        Assert.False(failure!.Passed);
        Assert.Contains("assertion=candidate-exit", failure.ResultSummary);

        var slow = await RunAsync(_baseline, _root.FullName, _requests, Report("4001"));
        Assert.False(slow!.Passed);
        Assert.Contains("busy_millicores=2345", slow.ResultSummary);
        Assert.Contains("baseline_max_first_tick_ms=4000", slow.ResultSummary);
        Assert.Contains("delta_ms=+1", slow.ResultSummary);
        Assert.Single(_baseline.Read());

        var accepted = await RunAsync(_baseline, _root.FullName, _requests, Report("3999"));
        Assert.True(accepted!.Passed);
        Assert.Equal(new ShadowStartBaseline.Sample(3999, 9000, 700, 2345), _baseline.Read()[1]);
        Assert.Equal(3, _requests.Count);
    }

    [Fact]
    public async Task TimeoutReportsOnlyALowerBound()
    {
        await _baseline.RecordAsync(new(4000, 5000, 700, 100), default);
        var check = await RunAsync(_baseline, _root.FullName, _requests, Report("unavailable", "startup-ceiling"));
        Assert.False(check!.Passed);
        Assert.Contains("delta_ms=unavailable", check.ResultSummary);
        Assert.Contains("startup_allowance_ms=5000", check.ResultSummary);
        Assert.Contains("delta_ms_lower_bound=+1000", check.ResultSummary);
        Assert.Single(_baseline.Read());
    }

    [Fact]
    public async Task ConcurrentAppendDoesNotChangeThisRunsControl()
    {
        await _baseline.RecordAsync(new(4000, 5000, 700, 100), default);
        var check = await RunAsync(_baseline, _root.FullName, _requests, Report("4100"),
            duringLaunch: () => _baseline.RecordAsync(new(5000, 6000, 700, 100), default));
        Assert.False(check!.Passed);
        Assert.Contains("delta_ms=+100", check.ResultSummary);
        Assert.Equal(2, _baseline.Read().Length);
    }

    [Fact]
    public async Task RequiredWriteFailureBlocksAndPreservesPreviousWindow()
    {
        var previous = new ShadowStartBaseline.Sample(4000, 5000, 700, 100);
        await _baseline.RecordAsync(previous, default);
        var file = Assert.Single(Directory.GetFiles(Root, "*.json", SearchOption.AllDirectories));
        File.Delete(file + ".lock");
        Directory.CreateDirectory(file + ".lock");
        var result = await RunAsync(_baseline, Root, _requests, Report("1000"));
        Assert.False(result!.Passed);
        Assert.Equal("shadow-start-baseline-apparatus", result.FailureClassification);
        Assert.Contains("recorded=false", result.ResultSummary);
        Assert.Equal(previous, Assert.Single(_baseline.Read()));
    }
    [Fact]
    public async Task InvalidMeasurementsCannotSeedTheWindow()
    {
        foreach (var report in new[] { Report("unavailable"), Report("-1"), Report("100") + "\n" + Report("200") })
        {
            var check = await RunAsync(_baseline, _root.FullName, _requests, report);
            Assert.Equal("shadow-start-baseline-apparatus", check!.FailureClassification);
        }
        var missingLoad = await RunAsync(_baseline, _root.FullName, _requests, Report("100"), busy: null);
        Assert.False(missingLoad!.Passed);
        Assert.Empty(_baseline.Read());
    }
}
