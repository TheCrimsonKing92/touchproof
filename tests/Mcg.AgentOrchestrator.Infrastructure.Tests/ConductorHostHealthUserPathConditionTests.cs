using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: unique temporary state and event files, injected observations and a fixed clock.
public sealed class ConductorHostHealthUserPathConditionTests
{
    private const string TestsRoot = @"C:\fixture\Local\Temp\Low\mcg-tests";
    private const string LocalLow = @"C:\fixture\LocalLow";
    private const string BuildRoot = LocalLow + @"\cbe-p-7";
    private const string MissingTools = TestsRoot + @"\missing";
    private const string ExistingTools = TestsRoot + @"\existing";
    private const string SystemTools = @"C:\Windows\System32";
    private const string LegacyState = """{"isDegraded":false,"pending":null,"repositoryLowWritable":true}""";
    private const string ActiveState = """{"isDegraded":false,"pending":null,"userPathUnhealthy":true}""";
    private const string Remedy = "threshold_chars=8000 remedy=report-only; PATH cleanup requires a separate operator action";

    [Fact]
    public void StaleEntriesActivateOnceAndCleanPathRecoversOnce()
    {
        using var fixture = new Fixture(ExistingDirectory);
        var stale = $"{MissingTools};{BuildRoot};{SystemTools}";
        fixture.Reader.Reading = UserPathReading.Available(stale);
        fixture.Evaluate();
        Assert.True(fixture.ReadState().GetProperty("userPathUnhealthy").GetBoolean());
        var activation = Assert.Single(fixture.Events());
        Assert.Equal("host-health", activation.GetProperty("eventKind").GetString());
        Assert.Equal(fixture.Clock.GetUtcNow(), activation.GetProperty("timestamp").GetDateTimeOffset());
        Assert.Equal($"HOST_HEALTH_USER_PATH_UNHEALTHY length_chars={stale.Length} entries=3 stale_sandbox_entries=2 {Remedy}",
            Detail(activation));
        fixture.Evaluate();
        Assert.Single(fixture.Events());

        var clean = $"{ExistingTools};{SystemTools}";
        fixture.Reader.Reading = UserPathReading.Available(clean);
        fixture.Evaluate();
        Assert.False(fixture.ReadState().GetProperty("userPathUnhealthy").GetBoolean());
        fixture.Evaluate();
        Assert.Collection(fixture.Events(),
            first => Assert.Equal(Detail(activation), Detail(first)),
            recovery => Assert.Equal(
                $"HOST_HEALTH_USER_PATH_HEALTHY length_chars={clean.Length} entries=2 stale_sandbox_entries=0 {Remedy}",
                Detail(recovery)));
        Assert.Equal(4, fixture.Reader.Calls);
    }

    [Theory]
    [InlineData(8000, false)]
    [InlineData(8001, true)]
    public void OnlyLengthAboveThresholdActivates(int length, bool active)
    {
        using var fixture = new Fixture(ExistingDirectory);
        File.WriteAllText(fixture.State, LegacyState);
        fixture.Reader.Reading = UserPathReading.Available(new string(' ', length - 1) + ";");

        fixture.Evaluate();

        Assert.Equal(1, fixture.Reader.Calls);
        var events = fixture.Events();
        if (active)
        {
            Assert.Equal($"HOST_HEALTH_USER_PATH_UNHEALTHY length_chars={length} entries=0 stale_sandbox_entries=0 {Remedy}",
                Detail(Assert.Single(events)));
            Assert.True(fixture.ReadState().GetProperty("userPathUnhealthy").GetBoolean());
        }
        else
        {
            Assert.Empty(events);
            Assert.Equal(LegacyState, File.ReadAllText(fixture.State));
        }
    }

    [Fact]
    public void CountsOnlyMissingSandboxDirectoriesWithWindowsPathBoundaries()
    {
        var probed = new List<string>();
        using var fixture = new Fixture(path =>
        {
            probed.Add(path);
            return ExistingDirectory(path);
        });
        var buildTools = BuildRoot + @"\tools";
        string[] entries =
        [
            TestsRoot,
            MissingTools,
            "  \"c:/fixture/LOCAL/temp/LOW/mcg-tests/other/../missing/\"  ",
            ExistingTools,
            BuildRoot,
            buildTools,
            @"\\?\C:\fixture\LocalLow\cbe-p-7\tools",
            SystemTools,
            TestsRoot + @"-old\tools",
            TestsRoot + @"\..\ordinary",
            LocalLow + @"-old\cbe-p-7\tools",
            LocalLow + @"\xcbe-p-7\tools",
            LocalLow + @"\other\cbe-p-7\tools",
            @"fixture\LocalLow\cbe-p-7",
            @"C:fixture\LocalLow\cbe-p-7",
            @"\fixture\LocalLow\cbe-p-7",
            @"%LOCALAPPDATA%\Temp\Low\mcg-tests\missing",
            TestsRoot + @"\bad*name"
        ];
        var raw = " ;;" + string.Join(';', entries) + ";; ";
        fixture.Reader.Reading = UserPathReading.Available(raw);

        fixture.Evaluate();

        Assert.Equal(new[] { TestsRoot, MissingTools, MissingTools, ExistingTools, BuildRoot, buildTools, buildTools },
            probed, StringComparer.OrdinalIgnoreCase);
        Assert.Equal($"HOST_HEALTH_USER_PATH_UNHEALTHY length_chars={raw.Length} entries={entries.Length} stale_sandbox_entries=6 {Remedy}",
            Detail(Assert.Single(fixture.Events())));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnavailableReadingKeepsStateBytes(bool active)
    {
        using var fixture = new Fixture(ExistingDirectory);
        File.WriteAllText(fixture.State, active ? ActiveState : LegacyState);
        var before = File.ReadAllBytes(fixture.State);
        fixture.Reader.Reading = UserPathReading.Unavailable("injected-error");

        fixture.Evaluate();

        Assert.Equal(1, fixture.Reader.Calls);
        Assert.Empty(fixture.Events());
        Assert.Equal(before, File.ReadAllBytes(fixture.State));
    }

    [Fact]
    public void MissingReaderKeepsActiveStateBytes()
    {
        using var fixture = new Fixture(ExistingDirectory);
        fixture.Reader.Reading = UserPathReading.Available(MissingTools);
        fixture.Evaluate();
        Assert.True(fixture.ReadState().GetProperty("userPathUnhealthy").GetBoolean());
        var before = File.ReadAllBytes(fixture.State);
        fixture.Reader.Reading = UserPathReading.Available(SystemTools);
        fixture.Signals = new(fixture.Signals.ForegroundLock, fixture.Clock);

        fixture.Evaluate();

        Assert.Equal(1, fixture.Reader.Calls);
        Assert.Single(fixture.Events());
        Assert.Equal(before, File.ReadAllBytes(fixture.State));
    }

    [Fact]
    public void ExistenceFailureKeepsStateBytes()
    {
        var probes = 0;
        using var fixture = new Fixture(_ =>
        {
            probes++;
            throw new IOException("injected directory probe failure");
        });
        File.WriteAllText(fixture.State, ActiveState);
        var before = File.ReadAllBytes(fixture.State);
        fixture.Reader.Reading = UserPathReading.Available(MissingTools);

        fixture.Evaluate();

        Assert.Equal(1, probes);
        Assert.Empty(fixture.Events());
        Assert.Equal(before, File.ReadAllBytes(fixture.State));
    }

    [Fact]
    public void LegacyStateStartsInactiveAndAcceptsActivation()
    {
        using var fixture = new Fixture(ExistingDirectory);
        File.WriteAllText(fixture.State, LegacyState);
        var before = File.ReadAllBytes(fixture.State);
        fixture.Reader.Reading = UserPathReading.Available(SystemTools);
        fixture.Evaluate();
        Assert.Empty(fixture.Events());
        Assert.Equal(before, File.ReadAllBytes(fixture.State));

        fixture.Reader.Reading = UserPathReading.Available(MissingTools);
        fixture.Evaluate();

        Assert.StartsWith("HOST_HEALTH_USER_PATH_UNHEALTHY ", Detail(Assert.Single(fixture.Events())));
        var state = fixture.ReadState();
        Assert.True(state.GetProperty("userPathUnhealthy").GetBoolean());
        Assert.True(state.GetProperty("repositoryLowWritable").GetBoolean());
    }

    [Fact]
    public void RepositoryTransitionMustPublishBeforeUserPathIsRead()
    {
        using var fixture = new Fixture(ExistingDirectory);
        fixture.Reader.Reading = UserPathReading.Available(MissingTools);
        fixture.Signals = fixture.Signals with { RepositoryIntegrity = new FakeRepositoryProbe() };
        fixture.Evaluate(new ConductEventLogWriter(fixture.Log, utcNow: fixture.Clock.GetUtcNow,
            beforeRequiredEventDrain: () => throw new IOException("injected event write failure")));
        Assert.Empty(fixture.Events());
        Assert.Equal(0, fixture.Reader.Calls);
        Assert.Equal("repository-integrity",
            fixture.ReadState().GetProperty("pending").GetProperty("condition").GetString());

        fixture.Evaluate();

        Assert.Equal(1, fixture.Reader.Calls);
        Assert.Collection(fixture.Events(),
            repository => Assert.StartsWith("HOST_HEALTH_REPOSITORY_LOW_WRITABLE ", Detail(repository)),
            userPath => Assert.StartsWith("HOST_HEALTH_USER_PATH_UNHEALTHY ", Detail(userPath)));
    }

    private static bool ExistingDirectory(string path) => path.Equals(ExistingTools, StringComparison.OrdinalIgnoreCase);

    private static string Detail(JsonElement record) => record.GetProperty("detail").GetString()!;

    private sealed class FakeUserPathReader : IUserPathReader
    {
        internal UserPathReading Reading { get; set; } = UserPathReading.Unavailable("not-configured");
        internal int Calls { get; private set; }

        public UserPathReading Read()
        {
            Calls++;
            return Reading;
        }
    }

    private sealed class FakeForegroundReader : IForegroundLockReader
    {
        public ForegroundLockReading Read() => ForegroundLockReading.Unavailable("not-configured");
    }

    private sealed class FakeRepositoryProbe : IRepositoryIntegrityProbe
    {
        public RepositoryIntegrityReading Read() => RepositoryIntegrityReading.Available(["."]);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddDays(123);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "host-health-user-path", Guid.NewGuid().ToString("N"));
        internal string State => Path.Combine(_root, ConductorHostHealthMonitor.StateFileName);
        internal string Log => Path.Combine(_root, "events.log");
        internal FakeUserPathReader Reader { get; } = new();
        internal FixedClock Clock { get; } = new();
        internal ConductorHostHealthSignals Signals { get; set; }

        internal Fixture(Func<string, bool> directoryExists)
        {
            Directory.CreateDirectory(_root);
            Signals = new(new FakeForegroundReader(), Clock, UserPath: Reader,
                UserPathClassifier: new UserPathSandboxClassifier(new(TestsRoot, LocalLow), directoryExists));
        }

        internal void Evaluate(ConductEventLogWriter? writer = null) =>
            new ConductorHostHealthMonitor(Path.Combine(_root, "host-health.jsonl"), State,
                writer ?? new ConductEventLogWriter(Log, utcNow: Clock.GetUtcNow), signals: Signals).Evaluate();

        internal JsonElement ReadState() => ReadJson(File.ReadAllText(State));

        internal JsonElement[] Events() => File.Exists(Log) ? File.ReadAllLines(Log).Select(ReadJson).ToArray() : [];

        private static JsonElement ReadJson(string json)
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
