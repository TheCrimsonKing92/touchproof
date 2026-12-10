using Mcg.AgentOrchestrator.Core;
using Xunit;

public sealed class AtomicFileTests
{
    private const string RequiresWindows = "Requires Windows rename sharing rules.";
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact(Skip = RequiresWindows, SkipUnless = nameof(IsWindows))]
    public void Rename_retries_while_target_is_held_with_FileShare_Read_and_succeeds_after_release()
    {
        var root = Directory.CreateTempSubdirectory();
        var path = Path.Combine(root.FullName, "target");
        try
        {
            File.WriteAllText(path, "old");
            using var hold = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var writes = 0;
            var retries = new List<int>();

            AtomicFile.Write(path, stream =>
            {
                writes++;
                stream.Write("new"u8);
            }, flushToDisk: false, validateTemporary: null, retryObserver: attempt =>
            {
                retries.Add(attempt);
                Assert.Equal("old", File.ReadAllText(path));
                hold.Dispose();
            });

            Assert.Equal([1], retries);
            Assert.Equal(1, writes);
            Assert.Equal("new", File.ReadAllText(path));
            Assert.Empty(root.GetFiles("*.tmp"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact(Skip = RequiresWindows, SkipUnless = nameof(IsWindows))]
    public void Rename_held_past_the_retry_budget_throws_keeps_old_content_and_leaves_no_temp()
    {
        var root = Directory.CreateTempSubdirectory();
        var path = Path.Combine(root.FullName, "target");
        try
        {
            File.WriteAllText(path, "old");
            using var hold = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var retries = new List<int>();

            var error = Assert.Throws<IOException>(() => AtomicFile.Write(path, stream => stream.Write("new"u8),
                flushToDisk: false, validateTemporary: null, retryObserver: retries.Add));

            Assert.Contains(error.HResult & 0xFFFF, new[] { 5, 32 });
            Assert.Equal(Enumerable.Range(1, AtomicFile.MaxRenameAttempts - 1), retries);
            Assert.Equal(AtomicFile.MaxTotalRetryWaitMilliseconds,
                retries.Count * AtomicFile.RenameRetryDelayMilliseconds);
            Assert.InRange(AtomicFile.MaxTotalRetryWaitMilliseconds, 1, 2000);
            Assert.Equal("old", File.ReadAllText(path));
            Assert.Empty(root.GetFiles("*.tmp"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
