using Mcg.AgentOrchestrator.Infrastructure;

public sealed class RemoteLaneManifestFallbackDeadlineTests
{
    [Theory]
    [InlineData(0, 0, 400, 800)]
    [InlineData(2, 2, 400, 800)]
    [InlineData(2, 2, 100, 300)]
    [InlineData(2, 2, 2000, 2400)]
    public void SparseHistory_UsesManifestEstimate(int localSamples, int remoteSamples, double manifest, int seconds)
    {
        var inputs = new RemoteLaneOfferInputs("lane", 1000, localSamples, manifest, 700, remoteSamples, 1000);
        var decision = new RemoteLaneOfferDecision(true, "fits", 1000, 700, inputs);
        Assert.Equal(TimeSpan.FromSeconds(seconds), RemoteLaneDeadline.Resolve(decision, TimeSpan.FromMinutes(40)));
    }

    [Theory]
    [InlineData(3, 2, 2000)]
    [InlineData(2, 3, 1400)]
    [InlineData(3, 3, 1400)]
    public void EitherLocationCanSupplyQualifiedHistory(int localSamples, int remoteSamples, int seconds)
    {
        var inputs = new RemoteLaneOfferInputs("lane", 1000, localSamples, 400, 700, remoteSamples, 1000);
        var decision = new RemoteLaneOfferDecision(true, "fits", 1000, 700, inputs);
        Assert.Equal(TimeSpan.FromSeconds(seconds), RemoteLaneDeadline.Resolve(decision, TimeSpan.FromMinutes(40)));
    }
}
