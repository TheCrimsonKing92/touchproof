using System.Text.Json;
using Xunit;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class AcceptanceArtifactOwnerRecordTests : IDisposable
{
    private readonly DirectoryInfo _goal = Directory.CreateTempSubdirectory("mcg-owner-record-");

    [Fact]
    public void RepublishingEquivalentArtifactKeepsOriginalOwnerRecord()
    {
        var owner = new AcceptanceArtifactOwnerRecord.Owner("goal", "attempt", _goal.FullName);
        var run = _goal.CreateSubdirectory("run").FullName;
        var artifact = Path.Combine(run, "case.trx");
        AcceptanceArtifactOwnerRecord.Publish(owner, artifact);

        var recordPath = Assert.Single(Directory.GetFiles(run));
        Assert.True(AcceptanceArtifactOwnerRecord.IsCommittedPath(recordPath));
        var bytes = File.ReadAllBytes(recordPath);
        using var contents = JsonDocument.Parse(bytes);
        Assert.Equal("goal", contents.RootElement.GetProperty("goalId").GetString());
        Assert.Equal("attempt", contents.RootElement.GetProperty("attemptId").GetString());
        Assert.Equal("run/case.trx", contents.RootElement.GetProperty("artifactIdentity").GetString());
        File.SetLastWriteTimeUtc(recordPath, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var lastWrite = File.GetLastWriteTimeUtc(recordPath);

        AcceptanceArtifactOwnerRecord.Publish(owner, artifact);
        AcceptanceArtifactOwnerRecord.Publish(owner with { AttemptId = "ATTEMPT" }, Path.Combine(run, ".", "CASE.TRX"));

        Assert.Equal(recordPath, Assert.Single(Directory.GetFiles(run)));
        Assert.Equal(bytes, File.ReadAllBytes(recordPath));
        Assert.Equal(lastWrite, File.GetLastWriteTimeUtc(recordPath));
        var recorded = new AcceptanceArtifactOwnerRecord.ReadScope(_goal.FullName, "GOAL")
            .Read(Path.Combine(run, "CASE.TRX"));
        Assert.Equal("attempt", recorded.AttemptId);
        Assert.Null(recorded.RecordFault);
    }

    [Fact]
    public void ConcurrentIdenticalCommitKeepsTheWinningFile()
    {
        var owner = new AcceptanceArtifactOwnerRecord.Owner("goal", "attempt", _goal.FullName);
        var artifact = Path.Combine(_goal.FullName, "case.trx");
        var winningWriteTime = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        AcceptanceArtifactOwnerRecord.Publish(owner, artifact, (temporary, destination) =>
        {
            AcceptanceArtifactOwnerRecord.Publish(owner, artifact);
            File.SetLastWriteTimeUtc(destination, winningWriteTime);
            File.Move(temporary, destination, overwrite: false);
        });

        var recordPath = Assert.Single(_goal.GetFiles()).FullName;
        Assert.Equal(winningWriteTime, File.GetLastWriteTimeUtc(recordPath));
        var recorded = new AcceptanceArtifactOwnerRecord.ReadScope(_goal.FullName, "goal").Read(artifact);
        Assert.Equal(new AcceptanceArtifactOwnerRecord.ReadResult("attempt", null), recorded);
    }

    [Fact]
    public void InterruptedCommitLeavesNoReadableRecord()
    {
        var owner = new AcceptanceArtifactOwnerRecord.Owner("goal", "attempt", _goal.FullName);
        var artifact = Path.Combine(_goal.FullName, "case.trx");
        var interruptedPath = Path.Combine(_goal.FullName, ".artifact-owner-interrupted.tmp");
        var injected = new IOException("Interrupted before committing the owner record.");

        Assert.Same(injected, Assert.Throws<IOException>(() =>
            AcceptanceArtifactOwnerRecord.Publish(owner, artifact, (temporary, _) =>
            {
                Assert.EndsWith(".tmp", temporary);
                Assert.Equal(_goal.FullName, Path.GetDirectoryName(temporary));
                File.Move(temporary, interruptedPath);
                throw injected;
            })));

        Assert.Equal(interruptedPath, Assert.Single(_goal.GetFiles()).FullName);
        using var contents = JsonDocument.Parse(File.ReadAllBytes(interruptedPath));
        Assert.Equal("attempt", contents.RootElement.GetProperty("attemptId").GetString());
        var reader = new AcceptanceArtifactOwnerRecord.ReadScope(_goal.FullName, "goal");
        Assert.False(reader.HasCommittedRecords(artifact));
        Assert.Equal(new AcceptanceArtifactOwnerRecord.ReadResult(null, null), reader.Read(artifact));
    }

    public void Dispose() => _goal.Delete(recursive: true);
}
