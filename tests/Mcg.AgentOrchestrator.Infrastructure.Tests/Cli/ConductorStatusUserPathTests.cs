using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class ConductorStatusUserPathTests
{
    private const string HealthyPath = @"C:\Tools;C:\Bin";
    private const string UnhealthyPath = @"C:\Tools;C:\Bin;C:\Fixture\LocalLow\cbe-p-gone\bin";
    private const string UnavailableReason = "user-path-error:SecurityException";

    [Fact]
    public void Status_UnhealthyReading_PrintsExactUnhealthyLine()
    {
        using var fixture = new Fixture();
        var reader = new FakeUserPathReader(UserPathReading.Available(UnhealthyPath));

        var status = Run(fixture.Workspace, reader, ["conductor", "status"]);

        Assert.Equal("User PATH: unhealthy length=50/8000 entries=3 stale_sandbox_entries=1", UserPathLine(status));
        Assert.Equal(1, reader.Calls);
    }

    [Fact]
    public void Status_HealthyReading_PrintsHealthyLineWithCounts()
    {
        using var fixture = new Fixture();
        var reader = new FakeUserPathReader(UserPathReading.Available(HealthyPath));

        var status = Run(fixture.Workspace, reader, ["conductor", "status"]);

        Assert.Equal("User PATH: healthy length=15/8000 entries=2 stale_sandbox_entries=0", UserPathLine(status));
        Assert.Equal(1, reader.Calls);
    }

    [Fact]
    public void Status_UnavailableReading_PrintsReasonWithoutNumbers()
    {
        using var fixture = new Fixture();
        var reader = new FakeUserPathReader(UserPathReading.Unavailable(UnavailableReason));

        var status = Run(fixture.Workspace, reader, ["conductor", "status"]);

        Assert.Equal("User PATH: unavailable (user-path-error:SecurityException)", UserPathLine(status));
        Assert.Contains("Conductor: stopped", status);
        Assert.Contains("Owner directives:", status);
        Assert.Equal(1, reader.Calls);
    }

    [Fact]
    public void Status_EmptyReading_PrintsHealthyZeros()
    {
        using var fixture = new Fixture();
        var reader = new FakeUserPathReader(UserPathReading.Available(""));

        var status = Run(fixture.Workspace, reader, ["conductor", "status"]);

        Assert.Equal("User PATH: healthy length=0/8000 entries=0 stale_sandbox_entries=0", UserPathLine(status));
        Assert.Equal(1, reader.Calls);
    }

    [Fact]
    public void Status_ClassifierFailure_PrintsUnavailable()
    {
        using var fixture = new Fixture();
        var reader = new FakeUserPathReader(UserPathReading.Available(HealthyPath));
        var classifier = new UserPathSandboxClassifier(new("relative", "relative"), _ => false);

        var status = Run(fixture.Workspace, reader, ["conductor", "status"], classifier);

        Assert.Equal("User PATH: unavailable (user-path-classifier-error:ArgumentException)", UserPathLine(status));
        Assert.Equal(1, reader.Calls);
    }

    [Fact]
    public void StatusJson_UnhealthyReading_ExposesUserPathObject()
    {
        using var fixture = new Fixture();
        var reader = new FakeUserPathReader(UserPathReading.Available(UnhealthyPath));

        using var document = JsonDocument.Parse(Run(fixture.Workspace, reader, ["conductor", "status", "--json"]));
        var userPath = UserPathObject(document);

        Assert.Equal(["available", "healthy", "lengthChars", "thresholdChars", "entryCount", "staleSandboxEntryCount", "reason"],
            userPath.EnumerateObject().Select(property => property.Name));
        Assert.True(userPath.GetProperty("available").GetBoolean());
        Assert.False(userPath.GetProperty("healthy").GetBoolean());
        Assert.Equal(50, userPath.GetProperty("lengthChars").GetInt32());
        Assert.Equal(8000, userPath.GetProperty("thresholdChars").GetInt32());
        Assert.Equal(3, userPath.GetProperty("entryCount").GetInt32());
        Assert.Equal(1, userPath.GetProperty("staleSandboxEntryCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, userPath.GetProperty("reason").ValueKind);
        Assert.Equal(1, reader.Calls);
    }

    [Fact]
    public void StatusJson_UnavailableReading_EmitsNullsNotZeros()
    {
        using var fixture = new Fixture();
        var reader = new FakeUserPathReader(UserPathReading.Unavailable(UnavailableReason));

        using var document = JsonDocument.Parse(Run(fixture.Workspace, reader, ["conductor", "status", "--json"]));
        var userPath = UserPathObject(document);

        Assert.False(userPath.GetProperty("available").GetBoolean());
        foreach (var field in new[] { "healthy", "lengthChars", "thresholdChars", "entryCount", "staleSandboxEntryCount" })
            Assert.Equal(JsonValueKind.Null, userPath.GetProperty(field).ValueKind);
        Assert.Equal(UnavailableReason, userPath.GetProperty("reason").GetString());
        Assert.Equal(1, reader.Calls);
    }

    [Fact]
    public void Status_ReadingChanges_ReadsAgainForJson()
    {
        using var fixture = new Fixture();
        var reader = new FakeUserPathReader(UserPathReading.Available(HealthyPath));
        var status = Run(fixture.Workspace, reader, ["conductor", "status"]);
        Assert.Equal("User PATH: healthy length=15/8000 entries=2 stale_sandbox_entries=0", UserPathLine(status));
        Assert.Equal(1, reader.Calls);

        reader.Reading = UserPathReading.Available(UnhealthyPath);
        using var document = JsonDocument.Parse(Run(fixture.Workspace, reader, ["conductor", "status", "--json"]));

        Assert.False(UserPathObject(document).GetProperty("healthy").GetBoolean());
        Assert.Equal(2, reader.Calls);
    }

    private static string UserPathLine(string status) =>
        Assert.Single(status.Split(Environment.NewLine), line => line.StartsWith("User PATH:", StringComparison.Ordinal));

    private static JsonElement UserPathObject(JsonDocument document) =>
        document.RootElement.GetProperty("payload").GetProperty("userPath");

    private static string Run(OrchestratorWorkspace workspace, IUserPathReader reader, string[] args,
        UserPathSandboxClassifier? classifier = null)
    {
        CliCommandHelp.ThrowIfInvalidFlags(args);
        using var output = new StringWriter();
        using var error = new StringWriter();
        classifier ??= new(new(@"C:\Fixture\Tests", @"C:\Fixture\LocalLow"), _ => false);
        Assert.Equal(0, CliConductorCommand.Run(args, workspace, lockProbe: new StoppedProbe(),
            bootTime: () => DateTimeOffset.UnixEpoch, mainCommit: () => null, output: output, error: error,
            userPathReader: reader, userPathClassifier: classifier));
        Assert.Empty(error.ToString());
        return output.ToString();
    }

    internal sealed class FakeUserPathReader(UserPathReading reading) : IUserPathReader
    {
        internal int Calls { get; private set; }
        internal UserPathReading Reading { get; set; } = reading;

        public UserPathReading Read()
        {
            Calls++;
            return Reading;
        }
    }

    private sealed class StoppedProbe : IConductorLockProbe
    {
        public int? ActiveOwnerPid(OrchestratorWorkspace workspace) => null;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "conductor-user-path-" + Guid.NewGuid().ToString("N"));
        internal OrchestratorWorkspace Workspace { get; }

        internal Fixture()
        {
            Directory.CreateDirectory(_root);
            Workspace = OrchestratorWorkspace.ForDirectory(_root);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
