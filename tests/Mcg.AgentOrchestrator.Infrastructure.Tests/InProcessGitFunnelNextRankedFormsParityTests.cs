using static InProcessGitFunnelCensusShapeParityTests;
using static WorkerDispatchTestsSeededRepositoryFactory;

public sealed class InProcessGitFunnelNextRankedFormsParityTests
{
    private static IReadOnlyList<(string Variant, string Shape)> RankedForms =>
    [
        ("double-force", "worktree-remove-double-force"),
        ("show-ref", "show-ref-list"),
        ("config", "config-get"),
        ("parents", "rev-list-parents-n"),
        ("log", "log-format"),
        ("log-one", "log-operand-format"),
        ("abbrev-head", "rev-parse-abbrev-head"),
        ("remote", "remote-add"),
        ("tree", "ls-tree-recursive"),
        ("log-revision", "log-revision-limited-format"),
        ("stash", "stash-list-empty"),
        ("quiet-head", "symbolic-ref-head-quiet")
    ];

    internal static TheoryData<string, string> RankedCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var (variant, shape) in RankedForms) data.Add(variant, shape);
        return data;
    }

    public static TheoryData<string, string> Forms
    {
        get
        {
            var forms = RankedCases();
            forms.Add("show-ref-empty", "show-ref-list");
            forms.Add("config-email", "config-get");
            forms.Add("log-revision-walk", "log-operand-format");
            forms.Add("quiet-detached", "symbolic-ref-head-quiet");
            forms.Add("abbrev-detached", "rev-parse-abbrev-head");
            return forms;
        }
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public void NewShape_MatchesRealGitOutputAndState(string variant, string shape)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var checkout = Arrange(root, variant);
            var actual = Run(checkout, realOnly: false);
            var actualState = ReadState(checkout.Repository, variant, checkout.Arguments);

            SharedTestSupport.RemoveTempDirectory(root);
            checkout = Arrange(root, variant);
            var expected = Run(checkout, realOnly: true);
            var expectedState = ReadState(checkout.Repository, variant, checkout.Arguments);

            Assert.Equal(new[] { shape }, actual.Served);
            Assert.Empty(actual.Launched);
            Assert.Null(actual.Result.ChildProcessId);
            Assert.Empty(expected.Served);
            Assert.Equal(new[] { checkout.Arguments[0] }, expected.Launched);
            Assert.NotNull(expected.Result.ChildProcessId);
            Assert.Equal(variant is "show-ref-empty" or "quiet-detached" ? 1 : 0, expected.Result.ExitCode);
            Assert.Equal(expected.Result.ExitCode, actual.Result.ExitCode);
            Assert.Equal(expected.Result.StandardOutput, actual.Result.StandardOutput);
            Assert.Equal(expected.Result.StandardError, actual.Result.StandardError);
            Assert.Equal(expectedState, actualState);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void NewShapes_ServedWithoutLaunch()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var forms = RankedForms;
            var checkouts = forms.Select(form => Arrange(Path.Combine(root, form.Variant), form.Variant)).ToArray();

            using var observation = InProcessGitFunnel.Observe();
            foreach (var (repo, arguments) in checkouts)
            {
                var result = InfrastructureTestSupport.RunGitProbe(repo, arguments, IdentityDates);
                Assert.True(result.Succeeded, result.ToString());
                Assert.Null(result.ChildProcessId);
            }
            Assert.Empty(observation.Launched);
            Assert.Equal(forms.Select(form => form.Shape), observation.Served);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    internal static (string Repository, string[] Arguments) Arrange(string root, string variant)
    {
        var repo = Path.Combine(root, "main");
        if (variant == "show-ref-empty")
        {
            Directory.CreateDirectory(repo);
            RunReal(repo, "init", "-b", "main");
            return (repo, ["show-ref"]);
        }

        Seed(repo);
        switch (variant)
        {
            case "double-force":
                var linked = Path.Combine(root, "linked");
                RunReal(repo, "worktree", "add", "--detach", linked, "HEAD");
                return (repo, ["worktree", "remove", "--force", "--force", linked]);
            case "show-ref":
                RunReal(repo, "branch", "ae-first");
                RunReal(repo, "tag", "lightweight");
                return (repo, ["show-ref"]);
            case "config":
                return (repo, ["config", "user.name"]);
            case "config-email":
                return (repo, ["config", "user.email"]);
            case "parents":
                var other = Path.Combine(root, "other");
                RunReal(repo, "worktree", "add", "-b", "topic", other, "HEAD");
                RunReal(other, "commit", "--allow-empty", "-m", "Topic");
                return (other, ["rev-list", "--parents", "-n", "1", "HEAD"]);
            case "log":
            case "log-one":
            case "log-revision":
            case "log-revision-walk":
                if (variant == "log-revision")
                {
                    RunReal(repo, "switch", "-c", "topic");
                    RunReal(repo, "commit", "--allow-empty", "-m", "Topic");
                    RunReal(repo, "switch", "main");
                    RunReal(repo, "merge", "--no-ff", "topic", "-m", "Merge topic", "-m", "First body line\nSecond body line");
                }
                else
                    RunReal(repo, "commit", "--allow-empty", "-m", "Second subject", "-m", "First body line\nSecond body line");
                return (repo, variant switch
                {
                    "log" => ["log", "--format=%s"],
                    "log-one" => ["log", "-1", "--format=%s %an <%ae> %at %ct %%"],
                    "log-revision" => ["log", "main", "-1", "--format=%b"],
                    _ => ["log", "HEAD", "--format=%B"]
                });
            case "abbrev-head":
            case "abbrev-detached":
            case "quiet-head":
            case "quiet-detached":
                if (variant.EndsWith("-detached", StringComparison.Ordinal)) RunReal(repo, "checkout", "--detach", "HEAD");
                return (repo, variant.StartsWith("abbrev", StringComparison.Ordinal)
                    ? ["rev-parse", "--abbrev-ref", "HEAD"] : ["symbolic-ref", "-q", "HEAD"]);
            case "remote":
                return (repo, ["remote", "add", "mirror", Path.Combine(root, "mirror checkout")]);
            case "tree":
                Directory.CreateDirectory(Path.Combine(repo, "nested"));
                File.WriteAllText(Path.Combine(repo, "nested", "child.txt"), "nested\n");
                File.WriteAllText(Path.Combine(repo, "nested.txt"), "sibling\n");
                RunReal(repo, "add", ".");
                RunReal(repo, "commit", "-m", "Nested tree");
                return (repo, ["ls-tree", "-r", "HEAD"]);
            case "stash":
                return (repo, ["stash", "list"]);
            default:
                throw new ArgumentOutOfRangeException(nameof(variant), variant, null);
        }
    }

    private static (GitProbeResult Result, string[] Served, string[] Launched) Run(
        (string Repository, string[] Arguments) checkout, bool realOnly)
    {
        using var observation = InProcessGitFunnel.Observe(realOnly);
        var result = InfrastructureTestSupport.RunGitProbe(checkout.Repository, checkout.Arguments, IdentityDates);
        return (result, observation.Served, observation.Launched);
    }

    private static string[] ReadState(string repo, string variant, string[] arguments)
    {
        var objects = RunReal(repo, "cat-file", "--batch-all-objects", "--batch-check");
        var index = RunReal(repo, "ls-files", "--stage");
        if (variant == "show-ref-empty")
        {
            Assert.Empty(objects);
            Assert.Empty(index);
            return [objects, index, RunReal(repo, "symbolic-ref", "HEAD")];
        }

        var tip = RunReal(repo, "rev-parse", "HEAD");
        var refs = RunReal(repo, "show-ref");
        string followUp;
        switch (variant)
        {
            case "double-force":
                Assert.False(Directory.Exists(arguments[^1]));
                followUp = RunReal(repo, "worktree", "list", "--porcelain");
                Assert.DoesNotContain(arguments[^1].Replace('\\', '/'), followUp, StringComparison.OrdinalIgnoreCase);
                break;
            case "remote":
                followUp = RunReal(repo, "config", "--get", "remote.mirror.url");
                Assert.Equal(arguments[^1] + "\n", followUp);
                Assert.Equal("+refs/heads/*:refs/remotes/mirror/*\n", RunReal(repo, "config", "--get", "remote.mirror.fetch"));
                break;
            case "show-ref":
                followUp = RunReal(repo, "show-ref", "--verify", "refs/tags/lightweight");
                Assert.StartsWith(tip.TrimEnd('\n'), followUp);
                break;
            case "config":
            case "config-email":
                followUp = RunReal(repo, "config", "--local", "--get", arguments[^1]);
                Assert.Equal(variant == "config" ? "Census Tests\n" : "census@example.com\n", followUp);
                break;
            case "tree":
                followUp = RunReal(repo, "cat-file", "-p", "HEAD:nested/child.txt");
                Assert.Equal("nested\n", followUp);
                break;
            case "stash":
                followUp = RunReal(repo, "stash", "list");
                Assert.Empty(followUp);
                break;
            default:
                followUp = RunReal(repo, "cat-file", "-p", "HEAD");
                Assert.StartsWith("tree ", followUp);
                break;
        }
        return [tip, objects, refs, index, followUp];
    }
}
