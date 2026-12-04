using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class GateHostSamplerWallTimeComparisonTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mcg-gate-sampler-");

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

    public void Dispose() => _root.Delete(recursive: true);

    private static IDisposable PushQuietHostHealthProbe() => GateHostHealthProbe.PushProbe(() =>
        new(GateLoadSample.Unavailable("test"), GateLoadSample.Unavailable("test")));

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
