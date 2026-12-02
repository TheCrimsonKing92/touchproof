using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class GateHostSamplerWallTimeComparisonTests(ITestOutputHelper output) : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mcg-gate-sampler-");

    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact]
    public async Task DisableScopeResolvesNullSuppressesGateRowsAndRestoresPreviousSampler()
    {
        var previous = GateHostSampler.Current;
        var clock = new CountingTimeProvider();
        var native = new GateHostSampler.WindowsNativeReader();
        var lines = new List<string>();
        var sampler = new GateHostSampler(clock, native, (_, batch) => lines.AddRange(batch));
        var replacement = new GateHostSampler(clock, native);
        var attemptId = Guid.NewGuid().ToString("N");
        var storePath = GateHostSampleLedger.ResolveStorePath(_root.FullName);
        using var probe = PushQuietHostHealthProbe();

        using (GateHostSampler.PushSampler(sampler))
        {
            Assert.Same(sampler, GateHostSampler.Current);
            using (GateHostSampler.DisableSampler())
            {
                await Task.Yield();
                Assert.Null(GateHostSampler.Current);
                using (GateHostSampler.PushSampler(replacement))
                {
                    Assert.Same(replacement, GateHostSampler.Current);
                    using (GateHostSampler.DisableSampler())
                        Assert.Null(GateHostSampler.Current);
                    Assert.Same(replacement, GateHostSampler.Current);
                }
                Assert.Null(GateHostSampler.Current);

                using var gate = AcceptanceGatePhaseAccountant.Start(clock, null, _ => { });
                gate.BindHostHealthLedger(_root.FullName, attemptId);
                gate.TransitionTo(AcceptanceGatePhaseNames.GatePlan);
                gate.MarkCompleted(passed: true);
            }
            Assert.Same(sampler, GateHostSampler.Current);
        }

        Assert.Same(previous, GateHostSampler.Current);
        Assert.Empty(lines);
        Assert.Equal(0, clock.TimersCreated);
        Assert.Empty(ReadAttemptRowKinds(storePath, attemptId));
    }

    [Fact(Skip = "Requires the real Windows host sampler and child launches.", SkipUnless = nameof(IsWindows))]
    public async Task GateWallTimeWithSamplerOnMatchesSamplerOffWithinNoise()
    {
        const int pairs = 6;
        var onTicks = new long[pairs];
        var offTicks = new long[pairs];
        var storePath = GateHostSampleLedger.ResolveStorePath(_root.FullName);
        var child = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var probe = PushQuietHostHealthProbe();
        var sampler = new GateHostSampler(TimeProvider.System, new GateHostSampler.WindowsNativeReader());
        using var samplerScope = GateHostSampler.PushSampler(sampler);

        // Warm both paths before collecting the alternating measurements.
        await RunRoundAsync(sampling: false);
        await RunRoundAsync(sampling: true);
        for (var pair = 0; pair < pairs; pair++)
        {
            if (pair % 2 == 0)
            {
                offTicks[pair] = await RunRoundAsync(sampling: false);
                onTicks[pair] = await RunRoundAsync(sampling: true);
            }
            else
            {
                onTicks[pair] = await RunRoundAsync(sampling: true);
                offTicks[pair] = await RunRoundAsync(sampling: false);
            }
        }

        var onMedian = MedianTicks(onTicks);
        var offMedian = MedianTicks(offTicks);
        var tolerance = Math.Max(0.05 * offMedian, Stopwatch.Frequency * 0.050);
        var difference = Math.Abs(onMedian - offMedian);
        var measurements = $"Sampler on (ms) [{string.Join(", ", onTicks.Select(ticks => FormatMilliseconds(ticks)))}], " +
            $"median {FormatMilliseconds(onMedian)}. Sampler off (ms) " +
            $"[{string.Join(", ", offTicks.Select(ticks => FormatMilliseconds(ticks)))}], median {FormatMilliseconds(offMedian)}. " +
            $"Absolute difference {FormatMilliseconds(difference)} ms, allowed {FormatMilliseconds(tolerance)} ms.";
        output.WriteLine(measurements);
        Assert.True(difference <= tolerance, measurements);

        async Task<long> RunRoundAsync(bool sampling)
        {
            var attemptId = Guid.NewGuid().ToString("N");
            using var disabled = sampling ? null : GateHostSampler.DisableSampler();
            Assert.Same(sampling ? sampler : null, GateHostSampler.Current);

            var stopwatch = Stopwatch.StartNew();
            using (var gate = AcceptanceGatePhaseAccountant.Start(TimeProvider.System, null, _ => { }))
            {
                gate.BindHostHealthLedger(_root.FullName, attemptId);
                gate.TransitionTo(AcceptanceGatePhaseNames.GatePlan);
                gate.TransitionTo(AcceptanceGatePhaseNames.LaneExecution);
                for (var launch = 0; launch < 8; launch++)
                    await LaunchChildAsync(child);
                // Give the sampler's five-second timer the same opportunity to fire in each round.
                await Task.Delay(TimeSpan.FromSeconds(5.5));
                gate.TransitionTo(AcceptanceGatePhaseNames.Finalize);
                gate.MarkCompleted(passed: true);
            }
            stopwatch.Stop();

            var kinds = ReadAttemptRowKinds(storePath, attemptId).ToArray();
            if (sampling)
            {
                Assert.Contains("sample", kinds);
                Assert.Contains("summary", kinds);
            }
            else
            {
                Assert.Empty(kinds);
            }
            return stopwatch.ElapsedTicks;
        }
    }

    public void Dispose() => _root.Delete(recursive: true);

    private static IDisposable PushQuietHostHealthProbe() => GateHostHealthProbe.PushProbe(() =>
        new(GateLoadSample.Unavailable("test"), GateLoadSample.Unavailable("test")));

    private static async Task LaunchChildAsync(ProcessStartInfo info)
    {
        using var child = HandleListProcessLauncher.Start(info);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await Task.WhenAll(child.WaitForExitAsync(deadline.Token),
                child.StandardOutput.ReadToEndAsync(deadline.Token), child.StandardError.ReadToEndAsync(deadline.Token));
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            child.Kill();
            Assert.Fail("The gate workload child did not exit and close its output pipes.");
        }
        Assert.Equal(0, child.ExitCode);
    }

    private static IEnumerable<string> ReadAttemptRowKinds(string path, string attemptId)
    {
        if (!File.Exists(path))
            yield break;

        foreach (var line in File.ReadLines(path))
        {
            using var parsed = JsonDocument.Parse(line);
            var row = parsed.RootElement;
            var kind = row.GetProperty("kind").GetString()!;
            var idProperty = kind == "summary" ? "gateAttemptId" : "attemptKey";
            if (row.GetProperty(idProperty).GetString() == attemptId)
                yield return kind;
        }
    }

    private static double MedianTicks(long[] durations)
    {
        var sorted = durations.Order().ToArray();
        var middle = sorted.Length / 2;
        return (sorted[middle - 1] + (double)sorted[middle]) / 2;
    }

    private static string FormatMilliseconds(double ticks) =>
        FormattableString.Invariant($"{ticks * 1000 / Stopwatch.Frequency:F3}");

    private sealed class CountingTimeProvider : TimeProvider
    {
        public int TimersCreated { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimersCreated++;
            return TimeProvider.System.CreateTimer(callback, state, dueTime, period);
        }
    }
}
