using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class EvidenceRetentionOwnerRecordResolutionTests : IDisposable
{
    private readonly DirectoryInfo _goal = Directory.CreateTempSubdirectory("mcg-owner-resolution-");

    [Fact]
    public void SingleRecordedOwnerWinsOverDeclaredAndInferredOwners()
    {
        var path = Path.Combine(_goal.FullName, "legacy.case.trx");
        var recorded = Attempt("recorded");
        var declared = Attempt("declared", path);
        var legacy = Attempt("legacy");
        AcceptanceArtifactOwnerRecord.Publish(new("goal", "RECORDED", _goal.FullName), path);

        Assert.Equal(declared, EvidenceRetentionPolicy.ResolveOwner([declared, legacy, recorded], path).Attempt);
        var owner = EvidenceRetentionPolicy.ResolveOwner([declared, legacy, recorded], path, Scope());
        Assert.Equal(new RetentionPathOwner(recorded, EvidenceOwnershipSource.RecordedAtCreation, false), owner);
    }

    [Fact]
    public void DifferentAttemptsForTheSameArtifactOverrideDeclaredOwnershipWithAmbiguity()
    {
        var path = Path.Combine(_goal.FullName, "legacy.case.trx");
        var first = Attempt("first", path);
        var second = Attempt("second");
        AcceptanceArtifactOwnerRecord.Publish(new("goal", first.AttemptId, _goal.FullName), path);
        var original = Assert.Single(_goal.GetFiles());
        var bytes = File.ReadAllBytes(original.FullName);
        AcceptanceArtifactOwnerRecord.Publish(new("goal", second.AttemptId, _goal.FullName), path);

        Assert.Equal(2, _goal.GetFiles().Length);
        Assert.Equal(bytes, File.ReadAllBytes(original.FullName));
        Assert.Equal(first, EvidenceRetentionPolicy.ResolveOwner([first, second], path).Attempt);
        var owner = EvidenceRetentionPolicy.ResolveOwner([first, second], path, Scope());
        Assert.Equal(new RetentionPathOwner(null, EvidenceOwnershipSource.RecordedAtCreation, true,
            "artifact-owner-record-conflicting"), owner);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompleteAndTruncatedTemporaryRecordsHaveUnrecordedResolution(bool truncated)
    {
        var path = Path.Combine(_goal.FullName, "legacy.case.trx");
        var declared = Attempt("declared", path);
        var legacy = Attempt("legacy");
        var recorded = Attempt("recorded");
        Assert.Throws<IOException>(() => AcceptanceArtifactOwnerRecord.Publish(
            new("goal", recorded.AttemptId, _goal.FullName), path, (temporary, _) =>
            {
                if (truncated)
                    File.WriteAllText(temporary, "{");
                File.Move(temporary, Path.Combine(_goal.FullName, ".artifact-owner-interrupted.tmp"));
                throw new IOException("Interrupted before committing the owner record.");
            }));
        Assert.EndsWith(".tmp", Assert.Single(_goal.GetFiles()).Name);

        AssertParity([declared, legacy, recorded], path, declared, EvidenceOwnershipSource.Declared, false);
        AssertParity([legacy, recorded], path, legacy, EvidenceOwnershipSource.InferredFromName, false);
    }

    [Fact]
    public void UnrecordedPathsMatchDeclaredAndInferredResolution()
    {
        var path = Path.Combine(_goal.FullName, "legacy.case.trx");
        var declared = Attempt("declared", path);
        var secondDeclared = Attempt("second-declared", path);
        var inferred = Attempt("legacy");
        var secondInferred = Attempt("legacy.case");
        var nonmatchingDeclared = Attempt("legacy", Path.Combine(_goal.FullName, "other.trx"));

        AssertParity([declared, inferred], path, declared, EvidenceOwnershipSource.Declared, false);
        AssertParity([declared, secondDeclared, inferred], path, null, EvidenceOwnershipSource.Declared, true);
        AssertParity([inferred], path, inferred, EvidenceOwnershipSource.InferredFromName, false);
        AssertParity([inferred, secondInferred], path, null, EvidenceOwnershipSource.InferredFromName, true);
        AssertParity([nonmatchingDeclared], path, null, EvidenceOwnershipSource.Unresolved, false);
        AssertParity([nonmatchingDeclared, secondInferred], path, secondInferred,
            EvidenceOwnershipSource.InferredFromName, false);
    }

    [Fact]
    public void RecordedAttemptMissingFromTheGoalDoesNotFallBackToDeclaredOwnership()
    {
        var path = Path.Combine(_goal.FullName, "case.trx");
        var declared = Attempt("declared", path);
        AcceptanceArtifactOwnerRecord.Publish(new("goal", "missing-attempt", _goal.FullName), path);

        Assert.Equal(new RetentionPathOwner(null, EvidenceOwnershipSource.RecordedAtCreation, true,
                "artifact-owner-record-identity-mismatch"),
            EvidenceRetentionPolicy.ResolveOwner([declared], path, Scope()));
    }

    private void AssertParity(RetentionAttemptIdentity[] attempts, string path, RetentionAttemptIdentity? expected,
        EvidenceOwnershipSource source, bool ambiguous)
    {
        var legacy = EvidenceRetentionPolicy.ResolveOwner(attempts, path);
        Assert.Equal(new RetentionPathOwner(expected, source, ambiguous), legacy);
        Assert.Equal(legacy, EvidenceRetentionPolicy.ResolveOwner(attempts, path, Scope()));
    }

    private AcceptanceArtifactOwnerRecord.ReadScope Scope() => new(_goal.FullName, "goal");

    private static RetentionAttemptIdentity Attempt(string id, params string[] declared) =>
        new(id, 1, DateTimeOffset.UnixEpoch, Failed: false, Reconciled: true, DeclaredPaths: declared);

    public void Dispose() => _goal.Delete(recursive: true);
}
