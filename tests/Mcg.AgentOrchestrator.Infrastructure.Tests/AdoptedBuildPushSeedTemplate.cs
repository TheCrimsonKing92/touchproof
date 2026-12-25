// The process owns the immutable seed. Each fixture owns all three copies.
internal static class AdoptedBuildPushSeedTemplate
{
    private sealed record Seed(string Repository, string Remote, string OtherRemote, string Baseline);

    private static readonly Lazy<Seed> Template = new(CreateTemplate, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static string CopyTo(string repository, string remote, string otherRemote)
    {
        var seed = Template.Value;
        CopyRepository(seed.Repository, repository, ".git/config", remote);
        CopyRepository(seed.Remote, remote, "config", repository);
        CopyRepository(seed.OtherRemote, otherRemote, "config", repository);
        return seed.Baseline;
    }

    private static void CopyRepository(string source, string destination, string configPath, string origin)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)));

        // Git writes one origin URL in each seed config, including the bare clones.
        var config = Path.Combine(destination, configPath);
        var lines = File.ReadAllLines(config);
        var index = Enumerable.Range(0, lines.Length).Single(i => lines[i].TrimStart().StartsWith("url = ", StringComparison.Ordinal));
        var escaped = origin.Replace("\\", "\\\\").Replace("\"", "\\\"");
        lines[index] = $"\turl = \"{escaped}\"";
        File.WriteAllLines(config, lines);
    }

    private static Seed CreateTemplate()
    {
        var root = Directory.CreateTempSubdirectory("adopted-seed-").FullName;
        try
        {
            var repository = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            var remote = Path.Combine(root, "remote.git");
            var otherRemote = Path.Combine(root, "other.git");

            string Git(params string[] args)
            {
                var result = InfrastructureTestSupport.RunGitProbe(repository,
                    ["-c", "core.hooksPath=" + Path.Combine(root, "no-hooks"), .. args]);
                InfrastructureTestSupport.RequireCompleteGitOutput(result);
                if (result.ExitCode != 0)
                    throw new InvalidOperationException($"Adopted build seed git {args[0]} failed: {result.StandardError}");
                return result.StandardOutput.Trim();
            }

            Git("init", "--initial-branch=main", "--template=");
            Git("config", "user.name", "Fixture Author");
            Git("config", "user.email", "fixture@example.test");
            Git("config", "commit.gpgSign", "false");
            File.WriteAllText(Path.Combine(repository, "payload.txt"), "baseline\n");
            Git("add", "--", "payload.txt");
            Git("commit", "-m", "fixture change");
            var baseline = Git("rev-parse", "HEAD");
            Git("clone", "--bare", "--no-hardlinks", repository, remote);
            Git("clone", "--bare", "--no-hardlinks", repository, otherRemote);
            Git("remote", "add", "origin", remote);
            return new Seed(repository, remote, otherRemote, baseline);
        }
        catch
        {
            SharedTestSupport.RemoveTempDirectory(root);
            throw;
        }
    }
}
