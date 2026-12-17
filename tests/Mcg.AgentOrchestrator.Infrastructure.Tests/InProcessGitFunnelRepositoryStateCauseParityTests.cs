using static InProcessGitFunnelCensusShapeParityTests;

[LiveTreeStructural]
public sealed class InProcessGitFunnelRepositoryStateCauseParityTests
{
    [Theory]
    [InlineData("commit", "commit -m <value>", "commit-message", "nothing-to-commit")]
    [InlineData("worktree", "worktree <value> <value> <value>", "worktree-add", "worktree-branch-checked-out")]
    [InlineData("show", "show <value>", "show-blob", "show-blob-too-large")]
    public void Recorder_NamesRepositoryStateRefusal(string command, string masked, string shape, string cause)
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var repository = Path.Combine(temp, "main");
            Seed(repository);
            if (command == "show")
            {
                File.WriteAllText(Path.Combine(repository, "seed.txt"), new string('x', 8192));
                RunReal(repository, "add", "seed.txt");
                RunReal(repository, "commit", "-m", "Large blob");
            }
            string[] args = command switch
            {
                "commit" => ["commit", "-m", "--all"],
                "worktree" => ["worktree", "add", Path.Combine(temp, "target"), "main"],
                "show" => ["show", "HEAD:seed.txt"],
                _ => throw new ArgumentOutOfRangeException(nameof(command))
            };

            var row = RecordLaunch(temp, repository, args);

            Assert.Equal(new[] { "launched", command, masked, "outside-scope", "repository-state", shape, cause }, row);
            Assert.Contains(row[6], InProcessGitRepositoryStateCauses.Unserved);
        }
        finally { SharedTestSupport.RemoveTempDirectory(temp); }
    }

    [Theory]
    [InlineData("packed-refs")]
    [InlineData("linked-worktree-caller")]
    [InlineData("registered-linked-worktrees")]
    [InlineData("dirty-or-unreadable-working-tree")]
    [InlineData("other")]
    public void Recorder_KeepsCheckoutCause(string cause)
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var repository = Path.Combine(temp, "main");
            var linked = Path.Combine(temp, "linked");
            Seed(repository);
            RunReal(repository, "branch", "topic");
            var caller = repository;
            switch (cause)
            {
                case "packed-refs":
                    File.WriteAllText(Path.Combine(repository, ".git", "packed-refs"), "# pack-refs with: sorted\n");
                    break;
                case "linked-worktree-caller":
                    RunReal(repository, "worktree", "add", "--detach", linked, "HEAD");
                    caller = linked;
                    break;
                case "registered-linked-worktrees":
                    RunReal(repository, "worktree", "add", linked, "topic");
                    break;
                case "dirty-or-unreadable-working-tree":
                    File.WriteAllText(Path.Combine(repository, "seed.txt"), "modified\n");
                    break;
                case "other":
                    AddInfoAttributes(repository);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(cause));
            }

            var row = RecordLaunch(temp, caller, ["checkout", "topic"]);

            Assert.Equal(new[] { "launched", "checkout", "checkout <value>", "outside-scope", "repository-state",
                "checkout-existing", cause }, row);
        }
        finally { SharedTestSupport.RemoveTempDirectory(temp); }
    }

    [Fact]
    public void Recorder_KeepsFirstRefusalAndOmitsCauseForOtherDeclines()
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var repository = Path.Combine(temp, "main");
            Seed(repository);
            RunReal(repository, "remote", "add", "origin", ".");
            AddInfoAttributes(repository);
            var path = Path.Combine(temp, "recorder.tsv");
            using (InProcessGitFunnel.RecordTo(path))
            {
                InfrastructureTestSupport.RunGitProbe(repository, ["show", "HEAD:seed.txt"], IdentityDates);
                InfrastructureTestSupport.RunGitProbe(repository, ["status", "--porcelain"], IdentityDates);
                InfrastructureTestSupport.RunGitProbe(repository, ["show", "HEAD"], IdentityDates);
            }

            var rows = File.ReadAllLines(path).Select(line => line.Split('\t')).ToArray();
            Assert.Collection(rows,
                row => Assert.Equal(new[] { "launched", "show", "show <value>", "outside-scope",
                    "repository-state", "show-blob", "attributes-file" }, row),
                row => Assert.Equal(new[] { "launched", "status", "status --porcelain", "outside-scope",
                    "repository-state", "status-porcelain", "-" }, row),
                row => Assert.Equal(new[] { "launched", "show", "show <value>", "outside-scope",
                    "unsupported-shape", "-", "-" }, row));
        }
        finally { SharedTestSupport.RemoveTempDirectory(temp); }
    }

    [Theory]
    [InlineData("info/attributes", "*.txt -text\n", InProcessGitRepositoryStateCauses.AttributesFile)]
    [InlineData("info/grafts", "# fixture grafts\n", InProcessGitRepositoryStateCauses.Grafts)]
    [InlineData("info/sparse-checkout", "/seed.txt\n", InProcessGitRepositoryStateCauses.SparseCheckout)]
    [InlineData("objects/info/alternates", "", InProcessGitRepositoryStateCauses.ObjectAlternates)]
    [InlineData("hooks/pre-commit", "#!/bin/sh\nexit 0\n", InProcessGitRepositoryStateCauses.HookFiles)]
    public void Recorder_CountsGitFallbackForSharedRepositoryMetadata(string relativePath, string contents, string cause)
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var repository = Path.Combine(temp, "main");
            Seed(repository);
            var metadata = Path.Combine(repository, ".git", relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(metadata)!);
            File.WriteAllText(metadata, contents);

            var row = RecordLaunch(temp, repository, ["show", "HEAD:seed.txt"]);

            Assert.Equal(new[] { "launched", "show", "show <value>", "outside-scope",
                "repository-state", "show-blob", cause }, row);
            Assert.Contains(cause, InProcessGitRepositoryStateCauses.Unserved);
        }
        finally { SharedTestSupport.RemoveTempDirectory(temp); }
    }

    [Theory]
    [InlineData("[core]\n\tautocrlf = true\n", InProcessGitRepositoryStateCauses.UnsupportedConfigSemantics)]
    [InlineData("[user]\n\temail = alternate@example.com\n", InProcessGitRepositoryStateCauses.DuplicateConfigKey)]
    [InlineData("[remote \"origin\"]\n\turl = .\n", InProcessGitRepositoryStateCauses.UnsupportedConfigSection)]
    [InlineData("[commit]\n\tgpgsign\n", InProcessGitRepositoryStateCauses.UnsupportedConfigSyntax)]
    public void Recorder_CountsGitFallbackForUnsupportedConfig(string config, string cause)
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var repository = Path.Combine(temp, "main");
            Seed(repository);
            File.AppendAllText(Path.Combine(repository, ".git", "config"), config);

            var row = RecordLaunch(temp, repository, ["worktree", "list", "--porcelain"]);

            Assert.Equal(new[] { "launched", "worktree", "worktree <value> --porcelain", "outside-scope",
                "repository-state", "worktree-list-porcelain", cause }, row);
            Assert.Contains(cause, InProcessGitRepositoryStateCauses.Unserved);
        }
        finally { SharedTestSupport.RemoveTempDirectory(temp); }
    }

    private static void AddInfoAttributes(string repository)
    {
        var info = Path.Combine(repository, ".git", "info");
        Directory.CreateDirectory(info);
        File.WriteAllText(Path.Combine(info, "attributes"), "*.txt -text\n");
    }

    private static string[] RecordLaunch(string temp, string repository, string[] args)
    {
        var path = Path.Combine(temp, "recorder.tsv");
        using (InProcessGitFunnel.RecordTo(path))
        using (var observation = InProcessGitFunnel.Observe())
        {
            var result = InfrastructureTestSupport.RunGitProbe(repository, args, IdentityDates);
            Assert.NotNull(result.ChildProcessId);
            Assert.Empty(observation.Served);
            var launch = Assert.Single(observation.LaunchRecords);
            Assert.Equal("repository-state", launch.Reason);
        }
        return Assert.Single(File.ReadAllLines(path)).Split('\t');
    }
}
