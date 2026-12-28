// Parallel-safe: each test owns its temporary directory and reader.
using Mcg.AgentOrchestrator.App.OwnerConsole;

public sealed class OwnerConsoleStampedFileCacheTests : IDisposable
{
    private readonly string _directory = SharedTestSupport.CreateTempDirectory();
    private string FilePath => Path.Combine(_directory, "settings.txt");

    [Fact]
    public void Get_ReusesUnchangedStampAndReloadsAfterLengthOrWriteTimeChange()
    {
        File.WriteAllText(FilePath, "short");
        var initialWriteTime = File.GetLastWriteTimeUtc(FilePath);
        var reads = 0;
        var cache = new OwnerConsoleStampedFileCache<string>(FilePath, path =>
        {
            reads++;
            return File.ReadAllText(path);
        });

        Assert.Equal("short", cache.Get());
        Assert.Equal("short", cache.Get());
        Assert.Equal(1, reads);

        File.WriteAllText(FilePath, "longer");
        File.SetLastWriteTimeUtc(FilePath, initialWriteTime);
        Assert.Equal("longer", cache.Get());
        Assert.Equal("longer", cache.Get());
        Assert.Equal(2, reads);

        File.SetLastWriteTimeUtc(FilePath, initialWriteTime.AddMinutes(-1));
        Assert.Equal("longer", cache.Get());
        Assert.Equal("longer", cache.Get());
        Assert.Equal(3, reads);
    }

    [Fact]
    public void Get_CachesMissingStateUntilFileAppears()
    {
        var reads = 0;
        var cache = new OwnerConsoleStampedFileCache<string?>(FilePath, path =>
        {
            reads++;
            return File.Exists(path) ? File.ReadAllText(path) : null;
        });

        Assert.Null(cache.Get());
        Assert.Null(cache.Get());
        Assert.Equal(1, reads);

        File.WriteAllText(FilePath, "created");
        Assert.Equal("created", cache.Get());
        Assert.Equal("created", cache.Get());
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Get_RetriesFailedReadAtTheSameStamp(bool primeCache)
    {
        var reads = 0;
        var failRead = false;
        var failure = new IOException("unreadable settings");
        var cache = new OwnerConsoleStampedFileCache<string>(FilePath, path =>
        {
            reads++;
            if (failRead)
                throw failure;
            return File.ReadAllText(path);
        });

        if (primeCache)
        {
            File.WriteAllText(FilePath, "old");
            Assert.Equal("old", cache.Get());
        }

        File.WriteAllText(FilePath, "changed");
        var priorReads = reads;
        failRead = true;
        Assert.Same(failure, Assert.Throws<IOException>(() => cache.Get()));
        Assert.Same(failure, Assert.Throws<IOException>(() => cache.Get()));
        Assert.Equal(priorReads + 2, reads);

        failRead = false;
        Assert.Equal("changed", cache.Get());
        Assert.Equal("changed", cache.Get());
        Assert.Equal(priorReads + 3, reads);
    }

    [Fact]
    public void Get_ReloadsAfterAWriteInsideTheRead()
    {
        File.WriteAllText(FilePath, "old");
        var reads = 0;
        var cache = new OwnerConsoleStampedFileCache<string>(FilePath, path =>
        {
            var value = File.ReadAllText(path);
            if (++reads == 1)
                File.WriteAllText(path, "changed");
            return value;
        });

        Assert.Equal("old", cache.Get());
        Assert.Equal(1, reads);
        Assert.Equal("changed", cache.Get());
        Assert.Equal("changed", cache.Get());
        Assert.Equal(2, reads);
    }

    [Fact]
    public void Get_ReloadsEqualLengthRewriteWithRestoredTimestamps()
    {
        File.WriteAllText(FilePath, "alpha");
        var creation = File.GetCreationTimeUtc(FilePath);
        var written = File.GetLastWriteTimeUtc(FilePath);
        var reads = 0;
        var cache = new OwnerConsoleStampedFileCache<string>(FilePath, path =>
        {
            reads++;
            return File.ReadAllText(path);
        });

        Assert.Equal("alpha", cache.Get());
        File.WriteAllText(FilePath, "omega");
        File.SetCreationTimeUtc(FilePath, creation);
        File.SetLastWriteTimeUtc(FilePath, written);

        Assert.Equal("omega", cache.Get());
        Assert.Equal(2, reads);
    }

    [Fact]
    public void Get_ReusesHeldValueAboveFingerprintLimitWhenMetadataIsUnchanged()
    {
        var original = new string('a', 16 * 1024 + 1);
        File.WriteAllText(FilePath, original);
        var creation = File.GetCreationTimeUtc(FilePath);
        var written = File.GetLastWriteTimeUtc(FilePath);
        var reads = 0;
        var cache = new OwnerConsoleStampedFileCache<string>(FilePath, path =>
        {
            reads++;
            return File.ReadAllText(path);
        });

        Assert.Equal(original, cache.Get());
        File.WriteAllText(FilePath, new string('b', original.Length));
        File.SetCreationTimeUtc(FilePath, creation);
        File.SetLastWriteTimeUtc(FilePath, written);

        Assert.Equal(original, cache.Get());
        Assert.Equal(1, reads);
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_directory);
}
