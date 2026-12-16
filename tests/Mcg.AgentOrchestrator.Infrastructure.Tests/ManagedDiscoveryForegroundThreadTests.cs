[Xunit.Collection("IsolatedProcessSpawningShardB")]
public sealed class ManagedDiscoveryForegroundThreadTests
{
    [Xunit.Fact]
    public void DiscoveryChildrenExitWithOnlyTheJsonListingOnStdout()
    {
        const string shutdownNotice = "Waiting 10 seconds for foreground threads";

        for (var child = 1; child <= 20; child++)
        {
            var result = MtpTestRunnerScriptTests.LaunchManagedDiscovery(
                ["--filter-class", "*MtpManagedFilterDiscoveryTests*"]);

            Assert.False(result.Stdout.Contains(shutdownNotice, StringComparison.Ordinal),
                $"Discovery child {child} wrote the shutdown notice to stdout.");
            Assert.False(result.Stderr.Contains(shutdownNotice, StringComparison.Ordinal),
                $"Discovery child {child} wrote the shutdown notice to stderr.");
            MtpTestRunnerScriptTests.ValidateManagedDiscovery(result, allowEmpty: false);

            // Detect entry into temp-root setup even when the intermittent notice does not appear.
            Assert.DoesNotContain("assembly-temp-redirect selected=", result.Stderr, StringComparison.Ordinal);
        }
    }
}
