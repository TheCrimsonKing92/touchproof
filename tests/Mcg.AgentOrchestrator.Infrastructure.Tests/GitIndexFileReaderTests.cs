using System.Buffers.Binary;
using System.Security.Cryptography;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class GitIndexFileReaderTests : IDisposable
{
    private readonly string root = SharedTestSupport.CreateTempDirectory();

    [Fact]
    public void NestedExecutableAndGitlinkMatchCachedPaths()
    {
        Git("init", "--object-format=sha1");
        Directory.CreateDirectory(Path.Combine(root, "a", "b"));
        File.WriteAllText(Path.Combine(root, "a", "b", "run"), "run");
        File.WriteAllText(Path.Combine(root, "a", "other"), "other");
        Git("add", "-f", "a");
        Git("-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "fixture");
        Git("update-index", "--chmod=+x", "a/b/run");
        Git("update-index", "--add", "--cacheinfo", "160000", Git("rev-parse", "HEAD").Trim(), "module");
        Git("update-index", "--index-version", "2");

        Assert.Null(GitIndexFileReader.ReadIndex(IndexBytes(), out var entries, out _));
        Assert.Equal("100755", entries["a/b/run"].Mode);
        Assert.Equal("160000", entries["module"].Mode);
        Assert.Equal(Git("ls-files", "-z", "--cached").Split('\0', StringSplitOptions.RemoveEmptyEntries),
            entries.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void MalformedIndexesReturnSpecificProblems()
    {
        Git("init", "--object-format=sha1");
        File.WriteAllText(Path.Combine(root, "a"), "first");
        File.WriteAllText(Path.Combine(root, "b"), "second");
        Git("add", "-f", "a", "b");
        Git("update-index", "--index-version", "2");
        var original = IndexBytes();
        Assert.Null(GitIndexFileReader.ReadIndex(original, out _, out _));

        var corrupt = original.ToArray();
        corrupt[^1] ^= 1;
        Assert.Equal("index checksum", GitIndexFileReader.ReadIndex(corrupt, out _, out _));

        // The 12-byte header is followed by two 64-byte entries with one-byte names.
        var body = original[..(12 + 2 * 64)];
        var version = body.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(version.AsSpan(4), 5);
        AssertProblem(version, "index version");
        var staged = body.ToArray();
        staged[12 + 60] |= 0x10;
        AssertProblem(staged, "nonzero index stage");
        AssertProblem(body[..^8], "truncated index entry");
        AssertProblem([.. body[..12], .. body[76..], .. body[12..76]], "unsorted or duplicate index entry");
        AssertProblem([.. body, .. "UNTR"u8, 0, 0, 0, 0], "unmodeled index extension");
    }

    private static void AssertProblem(byte[] body, string expected)
    {
        byte[] bytes = [.. body, .. SHA1.HashData(body)];
        Assert.Equal(expected, GitIndexFileReader.ReadIndex(bytes, out _, out _));
    }

    private byte[] IndexBytes() => File.ReadAllBytes(Path.Combine(root, ".git", "index"));

    private string Git(params string[] args)
    {
        using var realGit = InProcessGitFunnel.Observe(realOnly: true);
        var result = InfrastructureTestSupport.RunGitProbe(root, args);
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput;
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(root);
}
