using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each test owns a unique temp directory.
public sealed class AcceptanceLaneResultsDirectoryTests
{
    [Theory]
    [InlineData("--results-directory")]
    [InlineData("--RESULTS-DIRECTORY")]
    public void Flag_returns_the_following_directory_unchanged(string flag)
    {
        InTempDirectory(_ =>
        {
            Assert.Equal(@"C:\r", AcceptanceLaneResultsDirectory.FromArguments(
                ["dotnet", "test", flag, @"C:\r", "--logger", "x"]));
            Assert.Equal(" directory ", AcceptanceLaneResultsDirectory.FromArguments([flag, " directory "]));
        });
    }

    [Fact]
    public void Missing_flag_or_value_returns_null()
    {
        InTempDirectory(_ =>
        {
            Assert.Null(AcceptanceLaneResultsDirectory.FromArguments(["dotnet", "test"]));
            Assert.Null(AcceptanceLaneResultsDirectory.FromArguments(["dotnet", "test", "--results-directory"]));
            Assert.Null(AcceptanceLaneResultsDirectory.FromArguments(["--results-directory", ""]));
            Assert.Null(AcceptanceLaneResultsDirectory.FromArguments(["--results-directory", " \t "]));
        });
    }

    [Fact]
    public void Only_the_first_flag_is_used_even_when_its_value_is_blank()
    {
        InTempDirectory(directory =>
        {
            Assert.Equal(directory, AcceptanceLaneResultsDirectory.FromArguments(
                ["--results-directory", directory, "--results-directory", "other"]));
            Assert.Null(AcceptanceLaneResultsDirectory.FromArguments(
                ["--results-directory", " ", "--results-directory", directory]));
        });
    }

    [Fact]
    public void Probe_creation_requires_a_results_directory()
    {
        InTempDirectory(directory =>
        {
            Assert.Null(AcceptanceLaneResultsDirectory.ProbeFor(["dotnet", "test"]));
            Assert.Null(AcceptanceLaneResultsDirectory.ProbeFor(["--results-directory"]));
            Assert.Null(AcceptanceLaneResultsDirectory.ProbeFor(["--results-directory", " "]));
            var probe = Assert.IsType<TrxStreamProgressProbe>(AcceptanceLaneResultsDirectory.ProbeFor(
                ["dotnet", "test", "--results-directory", directory]));
            Assert.Null(probe.Sample());
            var path = Path.Combine(directory, "trx-stream-1.bin");
            File.WriteAllBytes(path, [1]);
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 10, 11, 0, 0, 0, DateTimeKind.Utc));
            Assert.NotNull(probe.Sample());
        });
    }

    [Fact]
    public void CompleteInvocation_retains_a_held_stream_and_publishes_the_trx()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows file deletion sharing rules.");
        InTempDirectory(directory =>
        {
            var canonicalTrx = Path.Combine(directory, "lane.trx");
            var invocationTrx = AcceptanceLaneResultsDirectory.InvocationTrxPath(canonicalTrx);
            var invocationDirectory = Directory.CreateDirectory(Path.GetDirectoryName(invocationTrx)!).FullName;
            File.WriteAllText(invocationTrx, "invocation TRX");
            var heldPath = Path.Combine(invocationDirectory, "trx-stream-held.bin");
            File.WriteAllBytes(heldPath, [1]);
            using var held = File.Open(heldPath, FileMode.Open, FileAccess.Read, FileShare.None);

            var retained = AcceptanceLaneResultsDirectory.CompleteInvocation(invocationTrx, canonicalTrx);

            Assert.Equal("invocation TRX", File.ReadAllText(canonicalTrx));
            Assert.True(File.Exists(heldPath));
            var file = Assert.Single(retained);
            Assert.Equal(heldPath, file.Path);
            Assert.False(string.IsNullOrWhiteSpace(file.Reason));
        });
    }

    [Fact]
    public void CompleteInvocation_removes_all_unheld_streams_and_publishes_the_trx()
    {
        InTempDirectory(directory =>
        {
            var canonicalTrx = Path.Combine(directory, "lane.trx");
            var invocationTrx = AcceptanceLaneResultsDirectory.InvocationTrxPath(canonicalTrx);
            var invocationDirectory = Directory.CreateDirectory(Path.GetDirectoryName(invocationTrx)!).FullName;
            File.WriteAllText(invocationTrx, "invocation TRX");
            File.WriteAllBytes(Path.Combine(invocationDirectory, "trx-stream-1.bin"), [1]);
            File.WriteAllBytes(Path.Combine(invocationDirectory, "trx-stream-2.bin"), [2]);
            File.WriteAllBytes(Path.Combine(invocationDirectory, "trx-stream-3.bin"), [3]);

            var retained = AcceptanceLaneResultsDirectory.CompleteInvocation(invocationTrx, canonicalTrx);

            Assert.Empty(retained);
            Assert.Empty(Directory.EnumerateFiles(invocationDirectory, "trx-stream-*.bin"));
            Assert.Equal("invocation TRX", File.ReadAllText(canonicalTrx));
        });
    }

    [Fact]
    public void CompleteInvocation_removes_a_stream_released_between_retries()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows file deletion sharing rules.");
        InTempDirectory(directory =>
        {
            var canonicalTrx = Path.Combine(directory, "lane.trx");
            var invocationTrx = AcceptanceLaneResultsDirectory.InvocationTrxPath(canonicalTrx);
            var invocationDirectory = Directory.CreateDirectory(Path.GetDirectoryName(invocationTrx)!).FullName;
            File.WriteAllText(invocationTrx, "invocation TRX");
            var releasedPath = Path.Combine(invocationDirectory, "trx-stream-released.bin");
            var heldPath = Path.Combine(invocationDirectory, "trx-stream-held.bin");
            File.WriteAllBytes(releasedPath, [1]);
            File.WriteAllBytes(heldPath, [2]);
            using var released = File.Open(releasedPath, FileMode.Open, FileAccess.Read, FileShare.None);
            using var held = File.Open(heldPath, FileMode.Open, FileAccess.Read, FileShare.None);
            var heldRetryAttempts = new List<int>();

            var retained = AcceptanceLaneResultsDirectory.CompleteInvocation(invocationTrx, canonicalTrx, (path, attempt) =>
            {
                if (path == releasedPath)
                {
                    Assert.Equal(1, attempt);
                    released.Dispose();
                }
                else
                {
                    Assert.Equal(heldPath, path);
                    heldRetryAttempts.Add(attempt);
                }
            });

            Assert.False(File.Exists(releasedPath));
            Assert.True(File.Exists(heldPath));
            Assert.Equal(new[] { 1, 2, 3 }, heldRetryAttempts);
            Assert.Equal(heldPath, Assert.Single(retained).Path);
        });
    }

    private static void InTempDirectory(Action<string> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lane-results-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try { test(directory); }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
