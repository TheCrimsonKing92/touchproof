using System.Text.Json;

public sealed class ShardProbeAlphaTests
{
    [Xunit.Fact]
    public Task SynchronizesWithBetaShard() =>
        ShardProbeSynchronization.SynchronizeAsync(
            nameof(ShardProbeAlphaTests), nameof(ShardProbeBetaTests),
            "MCG_SHARD_SMOKE_ALPHA_SIGNAL",
            "MCG_SHARD_SMOKE_BETA_SIGNAL");
}

public sealed class ShardProbeBetaTests
{
    [Xunit.Fact]
    public Task SynchronizesWithAlphaShard() =>
        ShardProbeSynchronization.SynchronizeAsync(
            nameof(ShardProbeBetaTests), nameof(ShardProbeAlphaTests),
            "MCG_SHARD_SMOKE_BETA_SIGNAL",
            "MCG_SHARD_SMOKE_ALPHA_SIGNAL");
}

public sealed class Utf8DiscoveryProbeTests
{
    [Xunit.Theory]
    [Xunit.InlineData("non-ASCII café 漢字 e\u0301\0delimiter\r\n")]
    public void PreservesParameterizedUnicodeIdentity(string content) =>
        Xunit.Assert.NotEmpty(content);
}

internal static class ShardProbeSynchronization
{
    internal static async Task SynchronizeAsync(string lane, string peerLane, string ownSignalVariable, string peerSignalVariable)
    {
        // The parent opts in beside the staged assembly so the host's working directory is irrelevant.
        var probePathFile = Path.Combine(AppContext.BaseDirectory, "focused-lane-temp-probe-path.txt");
        if (File.Exists(probePathFile))
        {
            var probeDirectory = await File.ReadAllTextAsync(probePathFile);
            Xunit.Assert.True(Path.IsPathFullyQualified(probeDirectory), "Shard probe snapshot directory must be absolute.");
            var snapshotPath = Path.Combine(probeDirectory, lane + ".json");
            var stagingPath = snapshotPath + ".tmp";
            var snapshot = new[] { "TEMP", "TMP", "TMPDIR" }
                .ToDictionary(name => name, name => Environment.GetEnvironmentVariable(name));
            await File.WriteAllTextAsync(stagingPath, JsonSerializer.Serialize(snapshot));
            File.Move(stagingPath, snapshotPath);
            await WaitForSignalAsync(Path.Combine(probeDirectory, peerLane + ".json"));
            return;
        }

        var ownSignalPath = Environment.GetEnvironmentVariable(ownSignalVariable);
        if (string.IsNullOrWhiteSpace(ownSignalPath))
        {
            return;
        }

        var peerSignalPath = Environment.GetEnvironmentVariable(peerSignalVariable);
        Xunit.Assert.False(string.IsNullOrWhiteSpace(peerSignalPath));

        File.WriteAllText(ownSignalPath, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await WaitForSignalAsync(peerSignalPath!);
    }

    private static async Task WaitForSignalAsync(string signalPath)
    {
        if (File.Exists(signalPath))
        {
            return;
        }

        var directory = Path.GetDirectoryName(signalPath)
            ?? throw new InvalidOperationException($"Signal path has no directory: '{signalPath}'.");
        using var watcher = new FileSystemWatcher(directory, Path.GetFileName(signalPath))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite
        };
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnSignal(object sender, FileSystemEventArgs args) => observed.TrySetResult();
        watcher.Created += OnSignal;
        watcher.Changed += OnSignal;
        watcher.Renamed += OnSignal;
        try
        {
            watcher.EnableRaisingEvents = true;
            if (!File.Exists(signalPath))
            {
                await observed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }
        catch (TimeoutException)
        {
            Xunit.Assert.True(File.Exists(signalPath), $"Peer shard did not signal '{signalPath}'.");
        }
        finally
        {
            watcher.Created -= OnSignal;
            watcher.Changed -= OnSignal;
            watcher.Renamed -= OnSignal;
        }
    }
}
