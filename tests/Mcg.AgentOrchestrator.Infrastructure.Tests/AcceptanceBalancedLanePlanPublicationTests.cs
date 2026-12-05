using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: private artifacts, synthetic layout and an injected event sink; no processes.
public sealed class AcceptanceBalancedLanePlanPublicationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mcg-balanced-plan-");

    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("faulted")]
    [InlineData("cancelled")]
    public void Complete_UnchangedPlan_PreservesSingleSelectionEvent(string outcome)
    {
        var events = new List<AcceptanceGateProgress>();
        var writer = CreateWriter(events);
        var published = writer.Snapshot;
        Assert.Single(events);

        writer.Complete(outcome);

        Assert.Equal(published, writer.Snapshot);
        Assert.Equal(published.FormatEventTarget(), Assert.Single(events).CurrentTarget);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("faulted")]
    [InlineData("cancelled")]
    public void Complete_ObservedCommand_PublishesUpdatedPlan(string outcome)
    {
        var events = new List<AcceptanceGateProgress>();
        var writer = CreateWriter(events);
        var published = Assert.Single(events);
        var initialArtifact = File.ReadAllBytes(published.HeartbeatPath);
        using var initial = JsonDocument.Parse(initialArtifact);
        Assert.Empty(initial.RootElement.GetProperty("balancedLayout").GetProperty("commands").EnumerateArray());
        writer.RecordCommand("infrastructure tests: Balanced 1", 400, responseFile: true);

        writer.Complete(outcome);

        Assert.Equal(2, events.Count);
        var republished = events[1];
        Assert.Equal(published.HeartbeatPath, republished.HeartbeatPath);
        var updatedArtifact = File.ReadAllBytes(republished.HeartbeatPath);
        Assert.Equal(Encoding.UTF8.GetBytes(writer.Snapshot.ToJson()), updatedArtifact);
        var initialDigest = AssertCompactTarget(published, initialArtifact);
        var updatedDigest = AssertCompactTarget(republished, updatedArtifact);
        Assert.NotEqual(initialDigest, updatedDigest);
        using var updated = JsonDocument.Parse(updatedArtifact);
        var command = Assert.Single(updated.RootElement.GetProperty("balancedLayout")
            .GetProperty("commands").EnumerateArray());
        Assert.Equal("Balanced 1", command.GetProperty("lane").GetString());
        Assert.Equal(400, command.GetProperty("commandLineCharacters").GetInt32());
        Assert.True(command.GetProperty("usesResponseFile").GetBoolean());
    }

    private static string AssertCompactTarget(AcceptanceGateProgress progress, byte[] artifact)
    {
        var digest = Convert.ToHexStringLower(SHA256.HashData(artifact));
        Assert.StartsWith("GATE_LANE_PLAN ", progress.CurrentTarget, StringComparison.Ordinal);
        Assert.EndsWith(FormattableString.Invariant($"plan_bytes={artifact.Length} sha256={digest}"),
            progress.CurrentTarget, StringComparison.Ordinal);
        Assert.DoesNotContain("{", progress.CurrentTarget, StringComparison.Ordinal);
        return digest;
    }

    private AcceptanceBalancedLanePlanWriter CreateWriter(List<AcceptanceGateProgress> events)
    {
        var layout = AcceptanceBalancedLanePacker.Pack([new("Tests.A", null)],
            new Dictionary<string, double>(), new());
        return AcceptanceBalancedLanePlanWriter.Publish(new(AcceptanceGateLanePlan.CurrentSchemaVersion,
            "attempt", ["Balanced 1"], []), Path.Combine(_root.FullName, "attempt"), null, events.Add,
            TimeProvider.System, _root.FullName, layout);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
