using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class SshRemoteLaneHandleTestsOwnerRecord
{
    private static RemoteLaneRequest Request => FakeSshRemoteLaneTransport.Request;

    [Xunit.Fact]
    public async Task FetchedResultFilesHaveCommittedOwnerRecords()
    {
        await using var fake = new FakeSshRemoteLaneTransport();
        var goalDirectory = Path.Combine(fake.Root, Request.GoalId);
        var handle = await fake.Submit(Path.Combine(goalDirectory, "result"));
        var staging = Assert.Single(Directory.GetDirectories(goalDirectory));
        await fake.PollOnce(Completed(FakeSshRemoteLaneTransport.RunnerTrxOne, FakeSshRemoteLaneTransport.RunnerTrxTwo));

        var result = Assert.IsType<RemoteLaneResult>(handle.TryGetResult());
        var paths = new[] { Path.Combine(staging, FakeSshRemoteLaneTransport.RunnerTrxOne), Path.Combine(staging, FakeSshRemoteLaneTransport.RunnerTrxTwo) };
        Assert.Equal(paths, result.TestResultPaths);
        var records = CommittedRecords(staging);
        Assert.Equal(paths.Length, records.Length);
        var identities = new List<string?>();
        foreach (var record in records)
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(record));
            Assert.Equal(Request.GoalId, document.RootElement.GetProperty("goalId").GetString());
            Assert.Equal(Request.AttemptId, document.RootElement.GetProperty("attemptId").GetString());
            identities.Add(document.RootElement.GetProperty("artifactIdentity").GetString());
        }
        Assert.Equal(paths.Select(path => Path.GetRelativePath(goalDirectory, path).Replace('\\', '/')),
            identities.Order());
        var scope = new AcceptanceArtifactOwnerRecord.ReadScope(goalDirectory, Request.GoalId);
        Assert.All(paths, path =>
        {
            Assert.True(File.Exists(path));
            Assert.Equal(new AcceptanceArtifactOwnerRecord.ReadResult(Request.AttemptId, null), scope.Read(path));
        });
    }

    [Xunit.Fact]
    public async Task PartialFetchFailureLeavesNoRecordForUnfetchedFile()
    {
        const string stderr = "fixture second fetch failed";
        await using var fake = new FakeSshRemoteLaneTransport { FailFetchName = FakeSshRemoteLaneTransport.RunnerTrxTwo, FetchStderr = stderr };
        var goalDirectory = Path.Combine(fake.Root, Request.GoalId);
        var handle = await fake.Submit(Path.Combine(goalDirectory, "result"));
        var staging = Assert.Single(Directory.GetDirectories(goalDirectory));
        await fake.PollOnce(Completed(FakeSshRemoteLaneTransport.RunnerTrxOne, FakeSshRemoteLaneTransport.RunnerTrxTwo));

        var error = Assert.Throws<RemoteLaneTransportException>(() => handle.TryGetResult());
        Assert.Equal($"result-fetch-failed exit=1 timedOut=False stderr={stderr}", error.Message);
        var first = Path.Combine(staging, FakeSshRemoteLaneTransport.RunnerTrxOne);
        var second = Path.Combine(staging, FakeSshRemoteLaneTransport.RunnerTrxTwo);
        Assert.True(File.Exists(first));
        Assert.False(File.Exists(second));
        Assert.Single(CommittedRecords(staging));
        var scope = new AcceptanceArtifactOwnerRecord.ReadScope(goalDirectory, Request.GoalId);
        Assert.Equal(new AcceptanceArtifactOwnerRecord.ReadResult(Request.AttemptId, null), scope.Read(first));
        Assert.False(scope.HasCommittedRecords(second));
    }

    [Xunit.Fact]
    public async Task RefetchForSameAttemptKeepsRecordBytesAndCount()
    {
        await using var fake = new FakeSshRemoteLaneTransport();
        var goalDirectory = Path.Combine(fake.Root, Request.GoalId);
        var prefix = Path.Combine(goalDirectory, "result");
        var first = await fake.Submit(prefix);
        await fake.PollOnce(Completed(FakeSshRemoteLaneTransport.RunnerTrxOne));
        await first.PollLoop;
        var result = Assert.IsType<RemoteLaneResult>(first.TryGetResult());
        var path = Assert.Single(result.TestResultPaths);
        var staging = Path.GetDirectoryName(path)!;
        var record = Assert.Single(CommittedRecords(staging));
        var original = File.ReadAllBytes(record);
        File.SetLastWriteTimeUtc(record, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var originalWriteTime = File.GetLastWriteTimeUtc(record);

        fake.FetchContents[FakeSshRemoteLaneTransport.RunnerTrxOne] = "refetched payload";
        var second = await fake.Submit(prefix);
        await fake.PollOnce(Completed(FakeSshRemoteLaneTransport.RunnerTrxOne));

        var repeated = Assert.IsType<RemoteLaneResult>(second.TryGetResult());
        Assert.Equal(path, Assert.Single(repeated.TestResultPaths));
        Assert.Equal("refetched payload", File.ReadAllText(path));
        Assert.Equal(record, Assert.Single(CommittedRecords(staging)));
        Assert.Equal(original, File.ReadAllBytes(record));
        Assert.Equal(originalWriteTime, File.GetLastWriteTimeUtc(record));
    }

    [Xunit.Fact]
    public async Task DifferentAttemptRecordIsPreservedAndReadsAsConflicting()
    {
        await using var fake = new FakeSshRemoteLaneTransport();
        var goalDirectory = Path.Combine(fake.Root, Request.GoalId);
        var handle = await fake.Submit(Path.Combine(goalDirectory, "result"));
        var staging = Assert.Single(Directory.GetDirectories(goalDirectory));
        var path = Path.Combine(staging, FakeSshRemoteLaneTransport.RunnerTrxOne);
        AcceptanceArtifactOwnerRecord.Publish(new(Request.GoalId, "other-attempt", goalDirectory), path);
        var record = Assert.Single(CommittedRecords(staging));
        var original = File.ReadAllBytes(record);

        await fake.PollOnce(Completed(FakeSshRemoteLaneTransport.RunnerTrxOne));

        var result = Assert.IsType<RemoteLaneResult>(handle.TryGetResult());
        Assert.Equal(path, Assert.Single(result.TestResultPaths));
        var scope = new AcceptanceArtifactOwnerRecord.ReadScope(goalDirectory, Request.GoalId);
        Assert.Equal(AcceptanceArtifactOwnerRecord.Fault.Conflicting, scope.Read(path).RecordFault);
        Assert.Equal(2, CommittedRecords(staging).Length);
        Assert.Equal(original, File.ReadAllBytes(record));
    }

    [Xunit.Fact]
    public async Task ConflictingRecordAtSamePathSurfacesPublicationFault()
    {
        await using var fake = new FakeSshRemoteLaneTransport();
        var goalDirectory = Path.Combine(fake.Root, Request.GoalId);
        var handle = await fake.Submit(Path.Combine(goalDirectory, "result"));
        var staging = Assert.Single(Directory.GetDirectories(goalDirectory));
        var path = Path.Combine(staging, FakeSshRemoteLaneTransport.RunnerTrxOne);
        AcceptanceArtifactOwnerRecord.Publish(new(Request.GoalId, Request.AttemptId, goalDirectory), path);
        var record = Assert.Single(CommittedRecords(staging));
        var conflicting = "different owner record bytes"u8.ToArray();
        File.WriteAllBytes(record, conflicting);

        await fake.PollOnce(Completed(FakeSshRemoteLaneTransport.RunnerTrxOne));

        var fault = Assert.Throws<IOException>(() => handle.TryGetResult());
        Assert.Equal($"The committed artifact owner record differs from this publication: {record}", fault.Message);
        Assert.True(File.Exists(path));
        Assert.Equal(record, Assert.Single(CommittedRecords(staging)));
        Assert.Equal(conflicting, File.ReadAllBytes(record));
    }

    private static FakeSshRemoteLaneTransport.Poll Completed(params string[] names)
    {
        var status = FakeSshRemoteLaneTransport.Status("completed");
        status["trx"] = names;
        return new(status);
    }

    private static string[] CommittedRecords(string staging) =>
        Directory.GetFiles(staging).Where(AcceptanceArtifactOwnerRecord.IsCommittedPath).ToArray();
}
