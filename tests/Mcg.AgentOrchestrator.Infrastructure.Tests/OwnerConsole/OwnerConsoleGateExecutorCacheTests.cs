using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class OwnerConsoleGateExecutorCacheTests : IDisposable
{
    private readonly string _directory = SharedTestSupport.CreateTempDirectory();

    [Fact]
    public void Load_ReusesExecutorParseUntilFileStampChanges()
    {
        var manifest = Path.Combine(_directory, "manifest.json");
        var log = Path.Combine(_directory, "conduct.jsonl");
        var config = Path.Combine(_directory, "executors.json");
        File.WriteAllText(manifest, """{"engine":{"infrastructureTestLanes":[]}}""");
        File.WriteAllText(log, string.Empty);
        File.WriteAllText(config, """{"executors":[{"id":"remote","slots":2}],"lanes":["*"]}""");

        var reads = 0;
        var loader = new OwnerConsoleGateProgressLoader(log, manifest,
            Path.Combine(_directory, "durations.jsonl"), new OwnerConsoleTestClock(), config,
            readExecutors: path =>
            {
                reads++;
                return RemoteLaneExecutorConfiguration.LoadExecutors(path);
            });
        var titles = new Dictionary<string, string>();

        var initial = new OwnerConsoleGateExecutorSlots("remote", 2, true);
        Assert.Equal(initial, LoadExecutor());
        Assert.Equal(initial, LoadExecutor());
        Assert.Equal(initial, LoadExecutor());
        Assert.Equal(1, reads);

        // The length changes even if both writes receive the same filesystem timestamp.
        File.WriteAllText(config, """{"executors":[{"id":"remote","slots":12,"enabled":false}],"lanes":["*"]}""");
        Assert.Equal(new OwnerConsoleGateExecutorSlots("remote", 12, false), LoadExecutor());
        Assert.Equal(2, reads);

        OwnerConsoleGateExecutorSlots LoadExecutor()
        {
            var gate = Assert.IsType<OwnerConsoleGateProgress>(loader.Load(titles));
            return Assert.Single(Assert.IsType<OwnerConsoleGateCapacity>(gate.Capacity).Executors);
        }
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_directory);
}
