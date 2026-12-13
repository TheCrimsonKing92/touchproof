using Mcg.AgentOrchestrator.Infrastructure;

public sealed class TempArtifactOwnerLedgerTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("artifact-owners-");
    private string Parent => _fixture.FullName;
    private TempArtifactOwnerLedger Ledger => new(Parent);

    [Fact]
    public void CapturePathsAreRecordedForTheCreatingProcessBeforeTheyAreReturned()
    {
        var (stdout, stderr) = AcceptanceCaptureDrain.CreateCaptureFilePaths(Parent);

        var owner = AssertCurrentOwner();
        var records = Ledger.ReadRecords(owner, FailOnDiagnostic).ToArray();
        Assert.Equal(2, records.Length);
        Assert.Contains(records, record => IsOwnedArtifact(record, owner, TempArtifactKind.Capture, stdout));
        Assert.Contains(records, record => IsOwnedArtifact(record, owner, TempArtifactKind.Capture, stderr));
        Assert.Equal(Path.Combine(Parent, "acceptance-capture"), Path.GetDirectoryName(stdout));
        Assert.Equal(Path.Combine(Parent, "acceptance-capture"), Path.GetDirectoryName(stderr));
    }

    [Fact]
    public void DigestHasAnOwnerDuringCreationAndLosesItsRecordAfterCleanup()
    {
        string? observed = null;
        TempArtifactOwner owner = default;
        var computed = WorktreeTreeDigest.TryCompute(Parent, out _, out var reason, out _,
            gitRunner: (_, _, args) => args[0] switch
            {
                "rev-parse" => new(0, Parent, "", false),
                "write-tree" => new(0, new string('a', 40), "", false),
                _ => new(0, "", "", false)
            },
            temporaryRootObserver: path =>
            {
                observed = path;
                Assert.True(Directory.Exists(path));
                owner = AssertCurrentOwner();
                var record = Assert.Single(Ledger.ReadRecords(owner, FailOnDiagnostic));
                Assert.True(IsOwnedArtifact(record, owner, TempArtifactKind.Digest, path));
            },
            orchestratorTempParent: Parent);

        Assert.True(computed, reason);
        Assert.NotNull(observed);
        Assert.False(Directory.Exists(observed));
        Assert.Empty(Ledger.ReadRecords(owner, FailOnDiagnostic));
    }

    [Fact]
    public void SecondCaptureRecordFailureRollsBackTheFirstAndReturnsNoPaths()
    {
        var writes = 0;
        var previous = TempArtifactOwnerLedger.BeforeRecordWrite.Value;
        try
        {
            TempArtifactOwnerLedger.BeforeRecordWrite.Value = _ =>
            {
                if (++writes == 2) throw new IOException("capture record write failed");
            };
            Assert.Throws<IOException>(() => AcceptanceCaptureDrain.CreateCaptureFilePaths(Parent));
        }
        finally { TempArtifactOwnerLedger.BeforeRecordWrite.Value = previous; }

        Assert.Equal(2, writes);
        Assert.Empty(Ledger.ReadRecords(AssertCurrentOwner(), FailOnDiagnostic));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(Parent, "acceptance-capture")));
    }

    [Fact]
    public void DigestRecordFailurePreventsFolderCreationAndGitExecution()
    {
        var attempted = false;
        var observed = false;
        var gitInvoked = false;
        var previous = TempArtifactOwnerLedger.BeforeRecordWrite.Value;
        try
        {
            TempArtifactOwnerLedger.BeforeRecordWrite.Value = _ =>
            {
                attempted = true;
                throw new IOException("digest record write failed");
            };
            Assert.False(WorktreeTreeDigest.TryCompute(Parent, out _, out _, out var failure,
                gitRunner: (_, _, _) =>
                {
                    gitInvoked = true;
                    return new(0, "", "", false);
                },
                temporaryRootObserver: _ => observed = true,
                orchestratorTempParent: Parent));
            Assert.NotNull(failure);
        }
        finally { TempArtifactOwnerLedger.BeforeRecordWrite.Value = previous; }

        Assert.True(attempted);
        Assert.False(observed);
        Assert.False(gitInvoked);
        Assert.Empty(Ledger.ReadOwners(FailOnDiagnostic));
        Assert.False(Directory.Exists(Path.Combine(Parent, "worktree-digest")));
    }

    private TempArtifactOwner AssertCurrentOwner()
    {
        var owner = Assert.Single(Ledger.ReadOwners(FailOnDiagnostic));
        Assert.Equal(Environment.ProcessId, owner.ProcessId);
        Assert.Equal(TerminalBuildRootOwnerIdentity.CurrentProcessStartedAt, owner.StartedAt);
        Assert.Equal(TerminalBuildRootOwnerLiveness.Live,
            TerminalBuildRootOwnerIdentity.Inspect(owner.ProcessId, owner.StartedAt).Liveness);
        return owner;
    }

    private static bool IsOwnedArtifact(TempArtifactOwnerRecord? record, TempArtifactOwner owner,
        TempArtifactKind kind, string path) =>
        record is not null && record.Path == path && record.Owner == owner && record.Kind == kind;

    private static void FailOnDiagnostic(string diagnostic) => Assert.Fail(diagnostic);

    public void Dispose() => _fixture.Delete(recursive: true);
}
