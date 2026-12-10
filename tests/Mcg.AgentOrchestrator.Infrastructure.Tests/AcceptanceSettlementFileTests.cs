using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its file and observes exceptions only on its reader thread.
// The hook answers only for that file. Other hook writers run in non-parallel collections.
public sealed class AcceptanceSettlementFileTests
{
    private const string SettlementText = "First line: caf\u00e9\r\nLast line: \u6c34";
    private const string JobName = "settlement-test";
    private static readonly SpawnProcessIdentity HolderIdentity = new(222, DateTimeOffset.UnixEpoch, "holder.exe");

    [Fact]
    public async Task ReadAllText_ReturnsFullTextAfterHolderReleases()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var file = new SettlementFile(SettlementText);

        var text = await ReadAfterHolderReleasesAsync(file, () => AcceptanceSettlementFile.ReadAllText(file.FilePath));

        Assert.Equal(SettlementText, text);
    }

    [Fact]
    public async Task ReadAllText_RethrowsFinalSharingViolationWhileHolderRemains()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var file = new SettlementFile(SettlementText);
        using var attribution = new AttributionOverride(file.FilePath, () => new(file.FilePath, [], "test"));

        await ReadUnderExclusiveHolderAsync(file);
    }

    [Fact]
    public async Task ReadAllText_ExhaustedReadReportsEveryHolder()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var file = new SettlementFile(SettlementText);
        using var attribution = new AttributionOverride(file.FilePath, () => new(file.FilePath,
            [new(4242, "fake-scanner", null, false), new(5252, "fake-indexer", null, false)], "test"));

        var thrown = await ReadUnderExclusiveHolderAsync(file);

        Assert.Contains(file.FilePath, thrown.Message);
        Assert.Contains("4242", thrown.Message);
        Assert.Contains("fake-scanner", thrown.Message);
        Assert.Contains("5252", thrown.Message);
        Assert.Contains("fake-indexer", thrown.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAllText_ExhaustedReadReportsUnknownHolder(bool lookupThrows)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var file = new SettlementFile(SettlementText);
        using var attribution = new AttributionOverride(file.FilePath, () => lookupThrows
            ? throw new InvalidOperationException("Injected holder lookup failure")
            : new(file.FilePath, [], "test"));

        var thrown = await ReadUnderExclusiveHolderAsync(file);

        Assert.Contains(file.FilePath, thrown.Message);
        Assert.Contains("holder is unknown", thrown.Message);
    }

    [Fact]
    public async Task ReadAllText_LooksUpHolderOnlyAfterExhaustion()
    {
        using var file = new SettlementFile();
        var lookups = 0;
        using var attribution = new AttributionOverride(file.FilePath, () =>
        {
            Interlocked.Increment(ref lookups);
            return new(file.FilePath, [], "test");
        });

        Assert.Throws<FileNotFoundException>(() => AcceptanceSettlementFile.ReadAllText(file.FilePath));
        Assert.Equal(0, lookups);

        File.WriteAllText(file.FilePath, SettlementText);
        Assert.Equal(SettlementText, AcceptanceSettlementFile.ReadAllText(file.FilePath));
        Assert.Equal(0, lookups);

        if (!OperatingSystem.IsWindows()) return;
        var text = await ReadAfterHolderReleasesAsync(file, () => AcceptanceSettlementFile.ReadAllText(file.FilePath));
        Assert.Equal(SettlementText, text);
        Assert.Equal(0, lookups);

        await ReadUnderExclusiveHolderAsync(file);
        Assert.Equal(1, lookups);
    }

    [Fact]
    public void ReadAllText_DecodesFullUncontendedFile()
    {
        using var file = new SettlementFile();
        File.WriteAllText(file.FilePath, SettlementText, Encoding.Unicode);

        Assert.Equal(SettlementText, AcceptanceSettlementFile.ReadAllText(file.FilePath));
    }

    [Fact]
    public async Task ReadSettlementReceipt_ReturnsMatchingReceiptAfterHolderReleases()
    {
        if (!OperatingSystem.IsWindows()) return;
        var expected = new AcceptanceJobSettlement(JobName, HolderIdentity, true);
        using var file = new SettlementFile(JsonSerializer.Serialize(expected));

        var receipt = await ReadAfterHolderReleasesAsync(file,
            () => DurableAcceptanceJob.ReadSettlementReceipt(file.FilePath, JobName, HolderIdentity));

        Assert.Equal(expected, receipt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    public void ReadSettlementReceipt_ReturnsNullForMissingOrMalformedFile(string? content)
    {
        using var file = new SettlementFile(content);

        Assert.Null(DurableAcceptanceJob.ReadSettlementReceipt(file.FilePath, JobName, HolderIdentity));
    }

    private static async Task<IOException> ReadUnderExclusiveHolderAsync(SettlementFile file)
    {
        using var holder = file.OpenExclusive();
        return await TestHangGuard.WaitAsync(Task.Run(() =>
        {
            var failures = new List<IOException>();
            var thrown = ObserveSharingViolations(
                () => Assert.Throws<IOException>(() => AcceptanceSettlementFile.ReadAllText(file.FilePath)),
                failure =>
                {
                    if (!failures.Contains(failure)) failures.Add(failure);
                });

            // The observer also sees the diagnostic wrapper. Count only the failed opens.
            failures.Remove(thrown);
            Assert.Equal(8, failures.Count);
            Assert.Same(failures[^1], thrown.InnerException);
            Assert.Equal(failures[^1].HResult, thrown.HResult);
            Assert.Equal(32, thrown.HResult & 0xFFFF);
            return thrown;
        }), "settlement reader exhaustion under an exclusive holder");
    }

    private static async Task<T> ReadAfterHolderReleasesAsync<T>(SettlementFile file, Func<T> read)
    {
        using var holder = file.OpenExclusive();
        Task? release = null;
        var result = ObserveSharingViolations(read, _ =>
        {
            if (release is not null) return;

            // Complete the independently scheduled release before the reader can retry.
            release = Task.Factory.StartNew(holder.Dispose, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Task.WaitAny([release], TestHangGuard.Bound);
        });

        Assert.NotNull(release);
        await TestHangGuard.WaitAsync(release, "exclusive settlement holder release");
        return result;
    }

    private static T ObserveSharingViolations<T>(Func<T> read, Action<IOException> observe)
    {
        var readerThread = Environment.CurrentManagedThreadId;
        void OnFirstChanceException(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (Environment.CurrentManagedThreadId == readerThread &&
                args.Exception is IOException failure && (failure.HResult & 0xFFFF) == 32)
            {
                observe(failure);
            }
        }

        AppDomain.CurrentDomain.FirstChanceException += OnFirstChanceException;
        try { return read(); }
        finally { AppDomain.CurrentDomain.FirstChanceException -= OnFirstChanceException; }
    }

    private sealed class AttributionOverride : IDisposable
    {
        private readonly Func<string, string?, BuildLockAttribution?>? previous = LockAttribution.AttributeForTests;

        internal AttributionOverride(string filePath, Func<BuildLockAttribution> lookup)
        {
            LockAttribution.AttributeForTests = (path, ownershipHint) =>
                string.Equals(path, filePath, StringComparison.OrdinalIgnoreCase)
                    ? lookup()
                    : previous?.Invoke(path, ownershipHint);
        }

        public void Dispose() => LockAttribution.AttributeForTests = previous;
    }

    private sealed class SettlementFile : IDisposable
    {
        internal string FilePath { get; } =
            Path.Combine(Path.GetTempPath(), $"acceptance-settlement-{Guid.NewGuid():N}.json");

        internal SettlementFile(string? content = null)
        {
            if (content is not null) File.WriteAllText(FilePath, content);
        }

        internal FileStream OpenExclusive() => new(FilePath, FileMode.Open, FileAccess.Read, FileShare.None);

        public void Dispose() => File.Delete(FilePath);
    }
}
