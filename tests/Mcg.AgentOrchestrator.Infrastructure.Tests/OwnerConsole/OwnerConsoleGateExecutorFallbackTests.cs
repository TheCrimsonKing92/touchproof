using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class OwnerConsoleGateExecutorFallbackTests : IDisposable
{
    private readonly string _directory = SharedTestSupport.CreateTempDirectory();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Load_NullOrEmptyExecutorPathReturnsEmptyCapacity(string? path)
    {
        var loader = CreateLoader(path);

        Assert.Empty(LoadExecutors(loader));
        Assert.Empty(LoadExecutors(loader));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Load_MatchesDirectExecutorLoadForMissingOrMalformedFile(bool malformed)
    {
        var path = Path.Combine(_directory, "executors.json");
        if (malformed) File.WriteAllText(path, "{");
        var expected = RemoteLaneExecutorConfiguration.LoadExecutors(path)
            .Select(entry => new OwnerConsoleGateExecutorSlots(entry.Id, entry.Slots, entry.AdmissionEnabled)).ToArray();
        Assert.Empty(expected);
        var reads = 0;
        var loader = CreateLoader(path, config =>
        {
            reads++;
            return RemoteLaneExecutorConfiguration.LoadExecutors(config);
        });

        Assert.Equal(expected, LoadExecutors(loader));
        Assert.Equal(expected, LoadExecutors(loader));
        Assert.Equal(1, reads);
    }

    private OwnerConsoleGateProgressLoader CreateLoader(string? config,
        Func<string, IReadOnlyList<RemoteLaneExecutorEntry>>? readExecutors = null)
    {
        var manifest = Path.Combine(_directory, "manifest.json");
        var log = Path.Combine(_directory, "conduct.jsonl");
        File.WriteAllText(manifest, """{"engine":{"infrastructureTestLanes":[]}}""");
        File.WriteAllText(log, string.Empty);
        return new(log, manifest, Path.Combine(_directory, "durations.jsonl"), new OwnerConsoleTestClock(), config,
            readExecutors: readExecutors);
    }

    private static IReadOnlyList<OwnerConsoleGateExecutorSlots> LoadExecutors(OwnerConsoleGateProgressLoader loader)
    {
        var gate = Assert.IsType<OwnerConsoleGateProgress>(loader.Load(new Dictionary<string, string>()));
        return Assert.IsType<OwnerConsoleGateCapacity>(gate.Capacity).Executors;
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_directory);
}
