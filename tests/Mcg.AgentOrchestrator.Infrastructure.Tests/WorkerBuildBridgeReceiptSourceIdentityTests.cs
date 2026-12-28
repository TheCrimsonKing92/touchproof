// Parallel-safe: each fact owns a private checkout and receipt.
public sealed class WorkerBuildBridgeReceiptSourceIdentityTests : IDisposable
{
    private readonly string _root = InfrastructureTestSupport.CreateTempDirectory();
    private readonly string _candidate;
    private readonly string _compileRoot;
    private readonly string[] _header;
    private readonly string[] _source;

    public WorkerBuildBridgeReceiptSourceIdentityTests()
    {
        _candidate = Path.Combine(_root, "candidate");
        _compileRoot = Path.Combine(_root, "absent-build");
        _header = ["K", "repositoryRoot", _compileRoot + Path.DirectorySeparatorChar];
        Directory.CreateDirectory(Path.Combine(_candidate, "src"));
        var file = Path.Combine(_candidate, "src", "A.cs");
        File.WriteAllText(file, "class A {}");
        _source = ["S", "source", Path.Combine(_compileRoot, "src", "A.cs"), WorkerBuildBridgeCandidateBindings.Hash(file)];
    }

    [Fact]
    public void MatchingSourceAcceptsRelocatedCheckout()
    {
        Assert.False(Directory.Exists(_compileRoot));
        WorkerBuildBridgeCandidateBindings.RequireReceiptSourcesMatchCandidate([_header, _source], _candidate);
    }

    [Fact]
    public void ChangedSecondSourceRejectsReceipt()
    {
        File.WriteAllText(Path.Combine(_candidate, "B.cs"), "class B {}");
        AssertRejected([_header, _source, ["S", "source", Path.Combine(_compileRoot, "B.cs"), _source[3]]]);
    }

    [Fact]
    public void MissingCandidateFileRejectsReceipt()
    {
        AssertRejected([_header, ["S", "source", Path.Combine(_compileRoot, "missing.cs"), _source[3]]]);
    }

    [Fact]
    public void NoSourceRowsRejectsReceipt() => AssertRejected([_header]);

    [Fact]
    public void ParentEscapeRejectsEvenWhenFileMatches()
    {
        var outside = Path.Combine(_root, "outside.cs");
        File.WriteAllText(outside, "class A {}");
        AssertRejected([_header, ["S", "source", outside, _source[3]]]);
    }

    private void AssertRejected(string[][] receipt)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            WorkerBuildBridgeCandidateBindings.RequireReceiptSourcesMatchCandidate(receipt, _candidate));
        Assert.Equal("Host receipt belongs to another candidate.", error.Message);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
