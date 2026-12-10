using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its file and observes exceptions only on its reader thread.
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
        using var holder = file.OpenExclusive();

        await TestHangGuard.WaitAsync(Task.Run(() =>
        {
            var failures = new List<IOException>();
            var thrown = ObserveSharingViolations(
                () => Assert.Throws<IOException>(() => AcceptanceSettlementFile.ReadAllText(file.FilePath)),
                failure =>
                {
                    // A rethrow can also notify an observer. Count each failed open once.
                    if (!failures.Contains(failure)) failures.Add(failure);
                });

            Assert.Equal(8, failures.Count);
            Assert.Same(failures[^1], thrown);
            Assert.Equal(32, thrown.HResult & 0xFFFF);
        }), "settlement reader exhaustion under an exclusive holder");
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
