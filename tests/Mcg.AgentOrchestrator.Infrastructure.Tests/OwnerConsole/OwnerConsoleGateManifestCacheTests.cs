// Parallel-safe: each test owns its temporary directory and reader.
using System.Text.Json;
using Mcg.AgentOrchestrator.App.OwnerConsole;

public sealed class OwnerConsoleGateManifestCacheTests : IDisposable
{
    private readonly string _directory = SharedTestSupport.CreateTempDirectory();

    [Fact]
    public void Load_ParsesManifestOncePerStampAndAppliesUpdatedShardLimit()
    {
        var manifestPath = Path.Combine(_directory, "acceptance-manifest.json");
        var logPath = Path.Combine(_directory, "conduct-events.jsonl");
        File.WriteAllText(logPath, string.Empty);
        var manifestReads = 0;
        var loader = new OwnerConsoleGateProgressLoader(logPath, manifestPath,
            Path.Combine(_directory, "durations.jsonl"), new OwnerConsoleTestClock(),
            coreBudget: 16, readManifest: path =>
            {
                manifestReads++;
                return File.ReadAllText(path);
            });
        var titles = new Dictionary<string, string>();

        WriteManifest(2);
        Assert.Equal(2, loader.Load(titles)?.Capacity?.LocalBudget);
        Assert.Equal(2, loader.Load(titles)?.Capacity?.LocalBudget);
        Assert.Equal(2, loader.Load(titles)?.Capacity?.LocalBudget);
        Assert.Equal(1, manifestReads);

        WriteManifest(12);
        Assert.Equal(12, loader.Load(titles)?.Capacity?.LocalBudget);
        Assert.Equal(12, loader.Load(titles)?.Capacity?.LocalBudget);
        Assert.Equal(2, manifestReads);

        File.Delete(manifestPath);
        Assert.Null(loader.Load(titles));
        Assert.Null(loader.Load(titles));
        Assert.Equal(4, manifestReads);

        WriteManifest(3);
        Assert.Equal(3, loader.Load(titles)?.Capacity?.LocalBudget);
        Assert.Equal(5, manifestReads);

        void WriteManifest(int maxConcurrentShards) => File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            engine = new
            {
                maxConcurrentShards,
                infrastructureTestLanes = new[] { new { name = "A", estimatedSerialSeconds = 60 } }
            }
        }));
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_directory);
}
