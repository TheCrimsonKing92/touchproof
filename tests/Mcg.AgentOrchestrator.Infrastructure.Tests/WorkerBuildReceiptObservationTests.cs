using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class WorkerBuildReceiptObservationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("worker-build-receipt-");

    [Theory]
    [InlineData(WorkerBuildOutputPublication.Published)]
    [InlineData(WorkerBuildOutputPublication.SkippedCompilerFailed)]
    [InlineData(WorkerBuildOutputPublication.SkippedCandidateChanged)]
    [InlineData(WorkerBuildOutputPublication.SkippedIdentityIncomplete)]
    [InlineData(WorkerBuildOutputPublication.SkippedTargetCountNotOne)]
    [InlineData(WorkerBuildOutputPublication.SkippedNoMatchingAcceptanceCheck)]
    [InlineData(WorkerBuildOutputPublication.SkippedAcceptanceTargetDiffers)]
    [InlineData(WorkerBuildOutputPublication.PublishFailed)]
    public void Record_RoundTripsPublicationInRefusalReason(string publication)
    {
        var at = DateTimeOffset.UnixEpoch;
        var process = new WorkerBuildProcess(1, at, "dotnet");
        var digest = BuildReceipt.Digest(new string('c', 40));
        var invocation = new WorkerBuildInvocation("invocation", "request", "goal", "task", at, "dispatch",
            _root.FullName, digest, "scope", ["project.csproj"], "Debug", at.AddMinutes(1), process, process,
            "admission", 1, 1, [new(WorkerBuildPhase.CompilerStarted, at), new(WorkerBuildPhase.Completed, at.AddSeconds(1))]);
        var rows = new List<string>();
        var observation = new WorkerBuildReceiptObservation(new BuildReceiptLedger((_, line) => rows.Add(line)));

        observation.Record(invocation, publication);

        var row = Assert.Single(rows);
        Assert.Contains($"\"refusal_reason\":\"{publication}\"", row, StringComparison.Ordinal);
        Assert.True(BuildReceipt.TryParse(row, out var receipt));
        Assert.Equal("worker-check", receipt!.Origin);
        Assert.Equal("none", receipt.Cache);
        Assert.Equal(publication, receipt.RefusalReason);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
