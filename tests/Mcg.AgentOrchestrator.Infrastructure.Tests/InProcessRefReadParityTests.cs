using System.Text;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: repositories and the Git locale are local to each case.
public sealed class InProcessRefReadParityTests
{
    [Theory]
    [InlineData("loose")]
    [InlineData("packed-only")]
    [InlineData("detached")]
    [InlineData("unborn")]
    public void RefReads_AreHandledWithGitExitCodeAndStreamBytes(string state)
    {
        using var repository = new Repository(state);
        var environment = new Dictionary<string, string> { ["LC_ALL"] = "C" };
        foreach (var arguments in new string[][]
        {
            ["rev-parse", "HEAD"],
            ["rev-parse", "refs/heads/main"],
            ["rev-parse", "main"],
            ["rev-parse", repository.Commit],
            ["rev-parse", "--verify", "HEAD"],
            ["rev-parse", "--verify", "refs/heads/main"],
            ["symbolic-ref", "-q", "HEAD"],
            ["symbolic-ref", "--quiet", "--short", "HEAD"],
            ["rev-parse", "--show-toplevel"]
        })
        {
            var expected = GitCli.RunDirect(repository.Root, null, environment, arguments);
            var expectedExit = (state, arguments) switch
            {
                ("detached", ["symbolic-ref", ..]) => 1,
                ("unborn", ["rev-parse", "HEAD"] or ["rev-parse", "--verify", "HEAD"]) => 128,
                _ => 0
            };
            Assert.True(expected.ProcessStarted);
            Assert.False(expected.DrainTimedOut);
            Assert.Equal(expectedExit, expected.ExitCode);
            Assert.True(GitMetadataLookup.TryAnswerRead(repository.Root, arguments,
                name => GitPathQuery.EnvironmentValue(environment, name), out var actual),
                $"{state}: git {string.Join(' ', arguments)} declined");
            Assert.Equal(expected.ExitCode, actual.ExitCode);
            Assert.Equal(Encoding.UTF8.GetBytes(expected.Output), Encoding.UTF8.GetBytes(actual.Output));
            Assert.Equal(Encoding.UTF8.GetBytes(expected.Error), Encoding.UTF8.GetBytes(actual.Error));
        }
    }

    internal sealed class Repository : IDisposable
    {
        private readonly FixtureRepositoryWriter writer;
        private static readonly FixtureRepositoryWriter.Identity Identity =
            new("Ref read tests", "refs@example.test", DateTimeOffset.UnixEpoch);

        internal string Root => writer.Root;
        internal string Commit { get; }

        internal Repository(string state = "loose")
        {
            writer = new FixtureRepositoryWriter(Directory.CreateTempSubdirectory("ref-read-").FullName);
            writer.Initialize();
            Commit = writer.WriteSnapshot(new Dictionary<string, byte[]> { ["file.txt"] = "original\n"u8.ToArray() },
                [], "original", Identity);
            if (state == "packed-only")
                File.WriteAllText(Path.Combine(writer.GitDirectory, "packed-refs"),
                    $"# pack-refs with: peeled fully-peeled sorted \n{Commit} refs/heads/main\n", Encoding.ASCII);
            else
                writer.WriteRef("refs/heads/main", Commit);

            if (state == "detached") File.WriteAllText(Path.Combine(writer.GitDirectory, "HEAD"), Commit + "\n", Encoding.ASCII);
            if (state == "unborn") writer.WriteHead("unborn");
        }

        internal string ReplaceHead()
        {
            var tree = writer.WriteTree(new Dictionary<string, string> { ["file.txt"] = writer.WriteBlob("replacement\n"u8.ToArray()) });
            var replacement = writer.WriteCommit(tree, [], "replacement", Identity, Identity);
            writer.WriteRef("refs/replace/" + Commit, replacement);
            return tree;
        }

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(Root);
    }
}
