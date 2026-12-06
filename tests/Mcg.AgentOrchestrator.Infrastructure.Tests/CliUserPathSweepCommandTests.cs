using System.Runtime.CompilerServices;
using System.Text;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class CliUserPathSweepCommandTests : IDisposable
{
    private const string Verb = "user-path-sweep";
    private const string Usage = "Usage: user-path-sweep [--apply]";
    private const string TestsRoot = @"C:\LocalLow\Temp\tests";
    private const string LocalLow = @"C:\LocalLow";
    private const string StaleTests = " \"" + TestsRoot + "\\gone\" ";
    private const string StaleBuild = LocalLow + @"\cbe-p-gone\tools";
    private const string Prior = StaleTests + @";%SDK_HOME%\工具;" + StaleBuild + ";";
    private const string Cleaned = @"%SDK_HOME%\工具;";
    private const UserPathValueKind Kind = UserPathValueKind.ExpandString;

    private readonly string _temp = Directory.CreateTempSubdirectory("user-path-sweep-").FullName;
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();
    private readonly FakeWriter _writer = new();

    private string BackupDirectory => Path.Combine(_temp, "backups");

    [Fact]
    public void Report_StaleEntries_ListsEachAndNeverWrites()
    {
        var reader = new FakeReader(UserPathReading.Available(Prior, Kind));

        var exit = Run([Verb], reader);

        Assert.Equal(0, exit);
        Assert.Equal(new[]
        {
            $"User PATH: length={Prior.Length} entries=3 stale_sandbox_entries=2",
            $"stale {StaleTests}",
            $"stale {StaleBuild}"
        }, _output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Empty(_error.ToString());
        Assert.Equal(1, reader.Reads);
        Assert.Empty(_writer.Writes);
        Assert.False(Directory.Exists(BackupDirectory));
    }

    [Theory]
    [InlineData(Prior, Cleaned, true)]
    [InlineData("", "", false)]
    public void Apply_WritesBackupBeforeCleanedValueAndPrintsLengths(
        string raw, string cleaned, bool expandable)
    {
        var kind = expandable ? UserPathValueKind.ExpandString : UserPathValueKind.String;
        var reader = new FakeReader(UserPathReading.Available(raw, kind));
        _writer.OnWrite = () =>
        {
            var backup = Assert.Single(Directory.GetFiles(BackupDirectory));
            Assert.StartsWith("user-path-backup-20261205T013456789Z-", Path.GetFileName(backup));
            Assert.EndsWith(".txt", backup);
            Assert.Equal(Encoding.UTF8.GetBytes(raw), File.ReadAllBytes(backup));
            Assert.Equal(1, reader.Reads);
            reader.Reading = UserPathReading.Available(cleaned, kind);
        };

        var exit = Run([Verb, "--apply"], reader);

        Assert.Equal(0, exit);
        Assert.Empty(_error.ToString());
        Assert.Equal((cleaned, kind), Assert.Single(_writer.Writes));
        Assert.Equal(2, reader.Reads);
        Assert.Contains($"backup={Assert.Single(Directory.GetFiles(BackupDirectory))}", _output.ToString());
        Assert.Contains($"before_length={raw.Length} after_length={cleaned.Length}", _output.ToString());
    }

    [Fact]
    public void Apply_BackupFails_ReturnsNonzeroWithoutWriting()
    {
        File.WriteAllText(BackupDirectory, "existing file");
        var reader = new FakeReader(UserPathReading.Available(Prior, Kind));

        var exit = Run([Verb, "--apply"], reader);

        Assert.NotEqual(0, exit);
        Assert.Contains("user PATH backup failed", _error.ToString());
        Assert.Equal(1, reader.Reads);
        Assert.Empty(_writer.Writes);
        Assert.Equal("existing file", File.ReadAllText(BackupDirectory));
    }

    [Fact]
    public void Apply_WriterFails_ReturnsNonzeroAndKeepsBackup()
    {
        var reader = new FakeReader(UserPathReading.Available(Prior, Kind));
        _writer.Result = new(false, "injected-write-failure");

        var exit = Run([Verb, "--apply"], reader);

        Assert.NotEqual(0, exit);
        Assert.Contains("user PATH write failed: injected-write-failure", _error.ToString());
        Assert.Equal((Cleaned, Kind), Assert.Single(_writer.Writes));
        Assert.Equal(1, reader.Reads);
        Assert.Equal(Encoding.UTF8.GetBytes(Prior),
            File.ReadAllBytes(Assert.Single(Directory.GetFiles(BackupDirectory))));
    }

    [Fact]
    public void Apply_RereadStillStale_ReturnsNonzero()
    {
        var reader = new FakeReader(UserPathReading.Available(Prior, Kind));

        var exit = Run([Verb, "--apply"], reader);

        Assert.NotEqual(0, exit);
        Assert.Contains("Stale sandbox entries remain", _error.ToString());
        AssertVerificationFailed(reader);
    }

    [Theory]
    [InlineData(@"C:\different\bin", true, null)]
    [InlineData(Cleaned, false, null)]
    [InlineData(null, false, "injected-reread-failure")]
    public void Apply_RereadCannotConfirmWrite_ReturnsNonzero(
        string? reread, bool expandable, string? failure)
    {
        var reader = new FakeReader(UserPathReading.Available(Prior, Kind));
        var rereadResult = reread is null
            ? UserPathReading.Unavailable(failure!)
            : UserPathReading.Available(reread, expandable ? UserPathValueKind.ExpandString : UserPathValueKind.String);
        _writer.OnWrite = () => reader.Reading = rereadResult;

        var exit = Run([Verb, "--apply"], reader);

        Assert.NotEqual(0, exit);
        Assert.Contains(failure ?? "registry value kind differs", _error.ToString());
        AssertVerificationFailed(reader);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Run_ReadUnavailableOrPathMissing_FailsWithoutBackupOrWrite(bool apply, bool missing)
    {
        var reader = new FakeReader(missing
            ? UserPathReading.Available("")
            : UserPathReading.Unavailable("injected-read-failure"));

        var exit = Run(apply ? [Verb, "--apply"] : [Verb], reader);

        Assert.NotEqual(0, exit);
        Assert.Contains(missing ? "user PATH read failed: User PATH is missing."
            : "user PATH read failed: injected-read-failure", _error.ToString());
        Assert.Equal(1, reader.Reads);
        Assert.False(Directory.Exists(BackupDirectory));
        Assert.Empty(_writer.Writes);
    }

    [Theory]
    [InlineData("--bogus", null)]
    [InlineData("extra", null)]
    [InlineData("--apply=false", null)]
    [InlineData("--apply", "--apply")]
    [InlineData("--help", "--bogus")]
    public void Run_InvalidArgument_RejectsWithUsage(string argument, string? extra)
    {
        var reader = new FakeReader(UserPathReading.Available(Prior, Kind));
        IReadOnlyList<string> args = extra is null ? [Verb, argument] : [Verb, argument, extra];

        Assert.False(CliCommandHelp.IsCommandSpecificHelp(args));
        Assert.NotEqual(0, Run(args, reader));
        Assert.Contains(Usage, _error.ToString());
        Assert.Equal(0, reader.Reads);
        Assert.Empty(_writer.Writes);
        Assert.False(Directory.Exists(BackupDirectory));
    }

    [Fact]
    public void Program_DispatchesBeforeWorkspaceStartup_AndCatalogAndHelpListCommand()
    {
        var root = RepositoryRoot();
        var program = File.ReadAllText(Path.Combine(root, "src/Mcg.AgentOrchestrator.App/Program.cs"));
        var dispatch = program.IndexOf("return CliUserPathSweepCommand.Run(args);", StringComparison.Ordinal);
        var workspaceStartup = program.IndexOf("WorkspaceInvocationBinding.Parse(args)", StringComparison.Ordinal);
        Assert.True(dispatch >= 0 && workspaceStartup > dispatch);
        Assert.Contains(Verb, CliArgumentParser.RecognizedCommands);
        Assert.True(CliCommandHelp.IsCommandSpecificHelp([Verb, "--help"]));

        var help = AsyncLocalConsoleRouter.Capture(() => Assert.True(CliCommandHelp.TryPrintStartupHelp([Verb, "--help"])));
        Assert.Contains(Usage, help);
        Assert.Contains("  --apply", help);
        var rootHelp = AsyncLocalConsoleRouter.Capture(() => Assert.True(CliCommandHelp.TryPrintStartupHelp(["--help"])));
        Assert.Contains($"  {Verb} ", rootHelp);
        Assert.Contains($"{Verb} [--apply]", File.ReadAllText(Path.Combine(root, "docs/cli-reference.md")));
    }

    [Fact]
    public void UserPathWriter_SourceCallers_AreLimitedToSweepCommand()
    {
        var root = RepositoryRoot();
        var callers = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Where(path => File.ReadAllText(path).Contains(nameof(WindowsUserPathWriter), StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);
        Assert.Equal(new[]
        {
            "src/Mcg.AgentOrchestrator.App/Cli/CliUserPathSweepCommand.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/WindowsUserPathWriter.cs"
        }, callers);

        var monitor = File.ReadAllText(Path.Combine(root,
            "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorHostHealthMonitor.cs"));
        Assert.DoesNotContain(nameof(IUserPathWriter), monitor);
        Assert.Contains("remedy=report-only; PATH cleanup requires a separate operator action", monitor);
    }

    private int Run(IReadOnlyList<string> args, FakeReader reader) =>
        CliUserPathSweepCommand.Run(args, reader, _writer, () => new(new(TestsRoot, LocalLow), _ => false),
            () => BackupDirectory, new FixedClock(), _output, _error);

    private void AssertVerificationFailed(FakeReader reader)
    {
        Assert.Contains("user PATH verify failed", _error.ToString());
        Assert.Equal(2, reader.Reads);
        Assert.Equal((Cleaned, Kind), Assert.Single(_writer.Writes));
        Assert.Equal(Encoding.UTF8.GetBytes(Prior),
            File.ReadAllBytes(Assert.Single(Directory.GetFiles(BackupDirectory))));
    }

    private static string RepositoryRoot([CallerFilePath] string source = "") =>
        VerifiedRepositoryRoot.Resolve(source, Environment.GetEnvironmentVariable);

    public void Dispose()
    {
        _output.Dispose();
        _error.Dispose();
        Directory.Delete(_temp, recursive: true);
    }

    private sealed class FakeReader(UserPathReading reading) : IUserPathReader
    {
        internal int Reads { get; private set; }
        internal UserPathReading Reading { get; set; } = reading;

        public UserPathReading Read()
        {
            Reads++;
            return Reading;
        }
    }

    private sealed class FakeWriter : IUserPathWriter
    {
        internal Action? OnWrite { get; set; }
        internal UserPathWriteResult Result { get; set; } = new(true, null);
        internal List<(string Value, UserPathValueKind Kind)> Writes { get; } = [];

        public UserPathWriteResult Write(string value, UserPathValueKind kind)
        {
            Writes.Add((value, kind));
            OnWrite?.Invoke();
            return Result;
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 5, 1, 34, 56, 789, TimeSpan.Zero);
    }
}
