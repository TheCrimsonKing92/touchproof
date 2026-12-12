using Mcg.AgentOrchestrator.Core;

public sealed class GitRefStoreReaderTests
{
    private const string Branch = "refs/heads/main";
    private const string LooseId = "1111111111111111111111111111111111111111";
    internal const string PackedId = "2222222222222222222222222222222222222222";

    [Theory]
    [InlineData("loose", true)]
    [InlineData("loose", false)]
    [InlineData("packed-peeled", true)]
    [InlineData("packed-peeled", false)]
    [InlineData("loose-and-packed", true)]
    [InlineData("loose-and-packed", false)]
    [InlineData("ref-lock", true)]
    [InlineData("ref-lock", false)]
    [InlineData("packed-lock", true)]
    [InlineData("packed-lock", false)]
    [InlineData("reftable", true)]
    [InlineData("reftable", false)]
    [InlineData("wrong-length", true)]
    [InlineData("wrong-length", false)]
    [InlineData("duplicate-packed-name", true)]
    [InlineData("duplicate-packed-name", false)]
    public void ResolvesOnlyConclusiveFixtureRefs(string state, bool gitParity)
    {
        using var repository = new Fixture();
        string? expected = null;
        switch (state)
        {
            case "loose":
                repository.Write(Branch, LooseId + "\n");
                expected = LooseId;
                break;
            case "packed-peeled":
                repository.WritePacked($"{PackedId} {Branch}\n{LooseId} refs/tags/v1\n^{PackedId}\n");
                expected = PackedId;
                break;
            case "loose-and-packed":
                repository.Write(Branch, LooseId + "\n");
                repository.WritePackedBranch();
                expected = LooseId;
                break;
            case "ref-lock":
                repository.WritePackedBranch();
                repository.Write(Branch + ".lock", "");
                break;
            case "packed-lock":
                repository.WritePackedBranch();
                repository.Write("packed-refs.lock", "");
                break;
            case "reftable":
                repository.Write(Branch, LooseId + "\n");
                repository.Write("config", "[core]\n repositoryformatversion = 1\n[extensions]\n refStorage = reftable\n");
                break;
            case "wrong-length":
                repository.Write(Branch, new string('1', 64) + "\n");
                break;
            case "duplicate-packed-name":
                repository.WritePacked($"{PackedId} {Branch}\n{LooseId} {Branch}\n", sorted: false);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown fixture state.");
        }

        var policy = gitParity ? GitRefReadPolicy.GitParity : GitRefReadPolicy.LiteralRef;
        var resolved = GitRefStoreReader.TryResolve(repository.GitDirectory, repository.GitDirectory,
            "HEAD", policy, () => true, out var id);
        Assert.Equal(expected is not null, resolved);
        Assert.Equal(expected ?? string.Empty, id);
    }

    internal sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("mcg-refs-");
        internal string Root => root.FullName;
        internal string GitDirectory => Path.Combine(Root, ".git");

        internal Fixture()
        {
            Directory.CreateDirectory(Path.Combine(GitDirectory, "objects"));
            Directory.CreateDirectory(Path.Combine(GitDirectory, "refs", "heads"));
            Write("HEAD", $"ref: {Branch}\n");
            Write("config", "[core]\n repositoryformatversion = 0\n");
        }

        internal void Write(string name, string text) => File.WriteAllText(Path.Combine(GitDirectory, name), text);

        internal void WritePackedBranch() => WritePacked($"{PackedId} {Branch}\n");

        internal void WritePacked(string entries, bool sorted = true) =>
            Write("packed-refs", "# pack-refs with: peeled fully-peeled" + (sorted ? " sorted" : "") + "\n" + entries);

        public void Dispose() => root.Delete(recursive: true);
    }
}
