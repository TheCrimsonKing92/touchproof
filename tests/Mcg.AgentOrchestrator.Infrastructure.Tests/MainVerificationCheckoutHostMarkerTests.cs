using Mcg.AgentOrchestrator.Infrastructure;

public sealed class MainVerificationCheckoutHostMarkerTests : IDisposable
{
    private readonly string _fixtureRoot = Path.Combine(Path.GetTempPath(), $"main-verification-marker-{Guid.NewGuid():N}");
    private readonly List<string> _checkouts = [];

    [Fact]
    public void ValidMarker_ResolvesHostAndSharedHistoryStore()
    {
        var host = CreateHost("repository");
        var checkout = CreateCheckout(host, relativeGitPointer: true);
        using var marker = MainVerificationCheckoutHostMarker.Write(
            checkout + Path.DirectorySeparatorChar, host + Path.DirectorySeparatorChar);

        Assert.True(File.Exists(checkout + ".host-root"));
        Assert.Equal(host, MainVerificationCheckoutHostMarker.ReadHostRoot(checkout));
        Assert.Equal(host, AcceptancePartitionVerdictCache.ResolveHostStateRoot(checkout));
        Assert.Equal(AcceptanceClassDurationHistoryStore.ResolveStorePath(host),
            AcceptanceClassDurationHistoryStore.ResolveStorePath(checkout));
    }

    [Fact]
    public void ClassHistory_SurvivesDiscardAndResolvesFromNextCheckout()
    {
        var host = CreateHost("repository");
        var firstCheckout = CreateCheckout(host);
        using (MainVerificationCheckoutHostMarker.Write(firstCheckout, host))
        {
            Assert.Null(AcceptanceClassDurationHistoryStore.RecordAttempt(firstCheckout, "attempt-one",
                [new("attempt-one", "Balanced 1", "Tests.A", 30), new("attempt-one", "Balanced 1", "Tests.B", 20)],
                5, completed: true, passed: true));
            Assert.Null(AcceptanceClassDurationHistoryStore.RecordAttempt(firstCheckout, "attempt-two",
                [new("attempt-two", "Balanced 1", "Tests.A", 50), new("attempt-two", "Balanced 1", "Tests.B", 60)],
                5, completed: true, passed: true));
            Directory.Delete(firstCheckout, recursive: true);
        }

        var secondCheckout = CreateCheckout(host);
        using var marker = MainVerificationCheckoutHostMarker.Write(secondCheckout, host);
        Assert.Equal(40, ReadMedian(host, "Tests.A"));
        Assert.Equal(40, ReadMedian(host, "Tests.B"));
        Assert.Equal(40, ReadMedian(secondCheckout, "Tests.A"));
        Assert.Equal(40, ReadMedian(secondCheckout, "Tests.B"));
        Assert.False(File.Exists(firstCheckout + ".host-root"));
    }

    [Fact]
    public void DisposedMarker_RestoresCheckoutFallback_AndGoalWorktreeResolvesToRepository()
    {
        var host = CreateHost("repository");
        var checkout = CreateCheckout(host);
        using var marker = MainVerificationCheckoutHostMarker.Write(checkout, host);
        Assert.Equal(host, AcceptancePartitionVerdictCache.ResolveHostStateRoot(checkout));

        marker.Dispose();
        marker.Dispose();

        Assert.False(File.Exists(checkout + ".host-root"));
        Assert.Equal(checkout, AcceptancePartitionVerdictCache.ResolveHostStateRoot(checkout));
        var goalCheckout = Path.Combine(host, GoalWorktrees.DirectoryName, "goal");
        Directory.CreateDirectory(goalCheckout);
        Assert.Equal(host, AcceptancePartitionVerdictCache.ResolveHostStateRoot(goalCheckout));
    }

    [Fact]
    public void MarkerForDifferentRepository_IsIgnored()
    {
        var checkout = CreateCheckout(CreateHost("owner"));
        var otherHost = CreateHost("other");
        using var marker = MainVerificationCheckoutHostMarker.Write(checkout, otherHost);

        Assert.Equal(otherHost, MainVerificationCheckoutHostMarker.ReadHostRoot(checkout));
        Assert.Equal(checkout, AcceptancePartitionVerdictCache.ResolveHostStateRoot(checkout));
    }

    [Fact]
    public void MarkerOutsidePurposeDirectory_IsIgnored()
    {
        var host = CreateHost("repository");
        var checkout = CreateCheckout(host, parent: _fixtureRoot);
        using var marker = MainVerificationCheckoutHostMarker.Write(checkout, host);

        Assert.Equal(host, MainVerificationCheckoutHostMarker.ReadHostRoot(checkout));
        Assert.Equal(checkout, AcceptancePartitionVerdictCache.ResolveHostStateRoot(checkout));
    }

    [Fact]
    public void MarkerForHostWithoutOrchestratorDirectory_IsIgnored()
    {
        var host = Path.Combine(_fixtureRoot, "repository");
        var checkout = CreateCheckout(host);
        using var marker = MainVerificationCheckoutHostMarker.Write(checkout, host);

        Assert.Equal(host, MainVerificationCheckoutHostMarker.ReadHostRoot(checkout));
        Assert.Equal(checkout, AcceptancePartitionVerdictCache.ResolveHostStateRoot(checkout));
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative/path\n")]
    [InlineData("{host}\n\n")]
    [InlineData("{host}\n{host}\n")]
    public void InvalidMarkerContents_AreIgnored(string contents)
    {
        var host = CreateHost("repository");
        var checkout = CreateCheckout(host);
        using var marker = MainVerificationCheckoutHostMarker.Write(checkout, host);
        File.WriteAllText(checkout + ".host-root", contents.Replace("{host}", host, StringComparison.Ordinal));

        Assert.Null(MainVerificationCheckoutHostMarker.ReadHostRoot(checkout));
        Assert.Equal(checkout, AcceptancePartitionVerdictCache.ResolveHostStateRoot(checkout));
    }

    [Fact]
    public void ExistingMarker_CannotBeReplacedByASecondWriter()
    {
        var host = CreateHost("repository");
        var checkout = CreateCheckout(host);
        using var marker = MainVerificationCheckoutHostMarker.Write(checkout, host);
        var otherHost = CreateHost("other");

        Assert.ThrowsAny<IOException>(() => MainVerificationCheckoutHostMarker.Write(checkout, otherHost));
        Assert.Equal(host, AcceptancePartitionVerdictCache.ResolveHostStateRoot(checkout));
    }

    private string CreateHost(string name)
    {
        var host = Path.Combine(_fixtureRoot, name);
        Directory.CreateDirectory(Path.Combine(host, ".orchestrator"));
        return host;
    }

    private string CreateCheckout(string host, string? parent = null, bool relativeGitPointer = false)
    {
        var name = Guid.NewGuid().ToString("N");
        var checkout = Path.Combine(parent ?? OrchestratorTempRoot.GetPurposeDirectory("main-full-verification-worktrees"), name);
        _checkouts.Add(checkout);
        Directory.CreateDirectory(checkout);
        var gitDirectory = Path.Combine(host, ".git", "worktrees", name);
        Directory.CreateDirectory(gitDirectory);
        var pointer = relativeGitPointer ? Path.GetRelativePath(checkout, gitDirectory) : gitDirectory;
        File.WriteAllText(Path.Combine(checkout, ".git"), $"gitdir: {pointer}\n");
        return checkout;
    }

    private static double ReadMedian(string path, string className)
    {
        var inputs = AcceptanceClassDurationHistoryStore.ReadModelInputs(path, 5, out var failureReason);
        Assert.Null(failureReason);
        return Assert.Contains(className, inputs).Seconds;
    }

    public void Dispose()
    {
        foreach (var checkout in _checkouts)
        {
            if (Directory.Exists(checkout))
                Directory.Delete(checkout, recursive: true);
        }

        if (Directory.Exists(_fixtureRoot))
            Directory.Delete(_fixtureRoot, recursive: true);
    }
}
