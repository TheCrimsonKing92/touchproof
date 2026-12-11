using System.ComponentModel;
using System.Diagnostics;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class RecursiveDirectoryRemovalTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("recursive-removal-");
    private string Tree => Path.Combine(_fixture.FullName, "tree");
    private string Target => Path.Combine(_fixture.FullName, "target");
    private string TargetFile => Path.Combine(Target, "held.txt");

    [Fact]
    public void Removes_read_only_descendants()
    {
        var child = Directory.CreateDirectory(Path.Combine(Tree, "nested")).FullName;
        var file = Path.Combine(child, "read-only.txt");
        File.WriteAllText(file, "fixture");
        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
        if (OperatingSystem.IsWindows())
            File.SetAttributes(child, File.GetAttributes(child) | FileAttributes.ReadOnly);
        try
        {
            RecursiveDirectoryRemoval.Delete(Tree, out var readOnlyCleared, out _);
            Assert.False(Directory.Exists(Tree));
            Assert.Equal(OperatingSystem.IsWindows() ? 2 : 1, readOnlyCleared);
        }
        finally
        {
            ClearReadOnlyIfPresent(file);
            ClearReadOnlyIfPresent(child);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removes_junction_entry_and_preserves_its_target(bool atRoot)
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("mklink /J requires Windows.");

        var junction = atRoot ? Tree : Path.Combine(Tree, "junction");
        if (!atRoot)
            Directory.CreateDirectory(Tree);
        Directory.CreateDirectory(Target);
        File.WriteAllText(TargetFile, "outside the tree");
        File.SetAttributes(TargetFile, File.GetAttributes(TargetFile) | FileAttributes.ReadOnly);

        try
        {
            await CreateJunction(junction);
            Assert.True(File.GetAttributes(junction).HasFlag(FileAttributes.ReparsePoint));
            RecursiveDirectoryRemoval.Delete(Tree + Path.DirectorySeparatorChar);

            Assert.False(Directory.Exists(junction));
            Assert.False(Directory.Exists(Tree));
            Assert.Equal("outside the tree", File.ReadAllText(TargetFile));
            Assert.True(File.GetAttributes(TargetFile).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            if (Directory.Exists(junction) && File.GetAttributes(junction).HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(junction);
            ClearReadOnlyIfPresent(TargetFile);
        }
    }

    [Fact]
    public void Persistent_sharing_violation_throws_after_the_bounded_retries()
    {
        Directory.CreateDirectory(Tree);
        const int sharingViolation = unchecked((int)0x80070020);
        var original = new IOException("fixture sharing violation", sharingViolation);
        var tries = 0;
        var waits = new List<(int Attempt, TimeSpan Delay)>();

        var thrown = Assert.Throws<IOException>(() => RecursiveDirectoryRemoval.Delete(Tree, out _, out _,
            wait: (attempt, delay) => waits.Add((attempt, delay)), beforeTraversal: () =>
            {
                tries++;
                throw original;
            }));

        Assert.Same(original, thrown);
        Assert.Equal(4, tries);
        Assert.Equal(Enumerable.Range(1, 3).Select(attempt => (attempt, TimeSpan.FromMilliseconds(50))), waits);
        Assert.True(Directory.Exists(Tree));
    }

    [Fact]
    public void Missing_root_throws_directory_not_found()
    {
        Assert.Throws<DirectoryNotFoundException>(() => RecursiveDirectoryRemoval.Delete(Tree));
    }

    private async Task CreateJunction(string junction)
    {
        var start = new ProcessStartInfo("cmd.exe")
        {
            WorkingDirectory = _fixture.FullName, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "/d", "/c", "mklink", "/J", junction, Target }
        };
        Process? child;
        try { child = Process.Start(start); }
        catch (Win32Exception ex)
        {
            Assert.Skip($"mklink /J could not start: {ex.Message}");
            return;
        }
        using (child)
        {
            if (child is null)
            {
                Assert.Skip("mklink /J could not start: no process handle was returned.");
                return;
            }
            var stdout = child.StandardOutput.ReadToEndAsync();
            var stderr = child.StandardError.ReadToEndAsync();
            try
            {
                // Hang guard for the fixture process to finish creating the junction.
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException)
            {
                child.Kill();
                throw;
            }
            if (child.ExitCode != 0)
                Assert.Skip($"mklink /J exited {child.ExitCode}: {(await stdout) + (await stderr)}");
        }
    }

    private static void ClearReadOnlyIfPresent(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
    }

    public void Dispose() => _fixture.Delete(recursive: true);
}
