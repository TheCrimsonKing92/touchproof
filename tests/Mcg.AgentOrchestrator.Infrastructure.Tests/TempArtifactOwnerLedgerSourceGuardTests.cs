using System.Text.RegularExpressions;

public sealed class TempArtifactOwnerLedgerSourceGuardTests
{
    private static readonly Regex CaptureFileName = new(@"mcg-acc-[^;]*?(?:\.(?:out|err)\b|\\\.\(out\|err\))",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    [Fact]
    public void OnlyLedgerAndJanitorReferenceOwnedArtifactNames()
    {
        var root = VerifiedRepositoryRoot.Find();
        var snapshot = RepositorySourceSnapshotCache.Get(root);
        var unexpected = OrchestratorTempRootSourceGuardTests.SourceFiles(root)
            .Where(path => Path.GetExtension(path) == ".cs")
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => path is not ("src/Mcg.AgentOrchestrator.Execution/Processes/TempArtifactOwnerLedger.cs" or
                "src/Mcg.AgentOrchestrator.Execution/Processes/TempRootJanitor.LeakedArtifacts.cs"))
            .Where(path => ReferencesOwnedArtifact(snapshot.GetText(path)))
            .ToArray();

        Assert.True(unexpected.Length == 0,
            "Use the ledger-backed creation operations for temp artifacts: " + string.Join(", ", unexpected));
    }

    [Theory]
    [InlineData("""Path.Combine(parent, "acceptance-capture")""", true)]
    [InlineData("""Path.Combine(parent, "worktree-digest")""", true)]
    [InlineData("""$"mcg-acc-{Guid.NewGuid():N}.out" """, true)]
    [InlineData("""$"mcg-acc-{Guid.NewGuid():N}-out"; """, false)]
    [InlineData("""$"mcg-acc-{Guid.NewGuid():N}-err"; """, false)]
    [InlineData("""$"mcg-worktree-digest-{Guid.NewGuid():N}" """, true)]
    public void GuardDistinguishesCaptureFilesFromPipes(string source, bool expected) =>
        Assert.Equal(expected, ReferencesOwnedArtifact(source));

    private static bool ReferencesOwnedArtifact(string source) =>
        source.Contains("\"acceptance-capture\"", StringComparison.Ordinal) ||
        source.Contains("\"worktree-digest\"", StringComparison.Ordinal) ||
        source.Contains("mcg-worktree-digest-", StringComparison.Ordinal) ||
        CaptureFileName.IsMatch(source);
}
