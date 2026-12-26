using System.Text.Json.Nodes;

internal sealed class RecordingTimeProvider : TimeProvider
{
    private long _currentTicks;
    private DateTimeOffset _utcNow = new(2026, 7, 21, 0, 0, 0, TimeSpan.Zero);

    public List<TimeSpan> Delays { get; } = [];

    public Action<TimeSpan>? DelayRequested { get; set; }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _currentTicks;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            return;
        }

        _currentTicks += delay.Ticks;
        _utcNow += delay;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime != Timeout.InfiniteTimeSpan)
        {
            Advance(dueTime);
            Delays.Add(dueTime);
            DelayRequested?.Invoke(dueTime);
        }

        callback(state);
        return CompletedTimer.Instance;
    }

    private sealed class CompletedTimer : ITimer
    {
        public static readonly CompletedTimer Instance = new();

        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}


internal static class AcceptanceManifestTestDefaults
{
    public static string WithEngine(
        string manifest,
        [System.Runtime.CompilerServices.CallerFilePath] string sourceFilePath = "")
    {
        var candidate = JsonNode.Parse(manifest)?.AsObject()
            ?? throw new InvalidOperationException("Expected acceptance manifest JSON object.");
        if (candidate.ContainsKey("engine"))
        {
            return candidate.ToJsonString();
        }

        var hasVerifiedRoot = VerifiedRepositoryRoot.TryGetVerifiedRoot(out var verifiedRoot);
        var directory = hasVerifiedRoot
            ? new DirectoryInfo(verifiedRoot)
            : new DirectoryInfo(Path.GetDirectoryName(sourceFilePath) ?? AppContext.BaseDirectory);
        while (!hasVerifiedRoot && directory is not null &&
            !File.Exists(Path.Combine(directory.FullName, "config", "acceptance-manifest.json")))
        {
            directory = directory.Parent;
        }

        var trackedManifest = directory is not null
            ? Path.Combine(directory.FullName, "config", "acceptance-manifest.json")
            : throw new DirectoryNotFoundException(
                $"Could not locate tracked acceptance manifest from source path '{sourceFilePath}'.");
        var tracked = JsonNode.Parse(File.ReadAllText(trackedManifest))?.AsObject()
            ?? throw new InvalidOperationException("Expected tracked acceptance manifest JSON object.");
        var engine = tracked["engine"]?.DeepClone()?.AsObject()
            ?? throw new InvalidOperationException("Tracked acceptance manifest has no engine settings.");
        // Most fixtures exercise a single broad test runner, often without scanner sources.
        engine.Remove("balancedLanePool");
        engine["infrastructureTestLanes"] = new JsonArray(new JsonObject { ["name"] = "Remainder", ["filter"] = "Category!=HostIntegration" });
        engine["enforceStructuralCoverage"] = false;
        engine["timeouts"] = new JsonObject();
        candidate["engine"] = engine;
        return candidate.ToJsonString();
    }
}
