using System.Runtime.InteropServices;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.TreeBuildOutputNotAttemptedReason;

public sealed class TreeBuildOutputIdentityResolverTests : IDisposable
{
    private const string Tree = "wbc1:git-tree:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Project = "app.csproj";
    private const string Solution = "app.sln";
    private const string ListingHeader = "Project(s)\n----------\n";
    private const string Evaluated = """{"Properties":{"Configuration":"Release","NETCoreSdkVersion":"10.0.100"}}""";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tree-output-identity-{Guid.NewGuid():N}");

    [Fact]
    public async Task ResolveAsync_PreservesAcceptanceVectorAndRelocatesOnlyTargetAndArtifacts()
    {
        var root = Directory.CreateTempSubdirectory("tree-output-identity-");
        try
        {
            var project = Path.Combine(root.FullName, "app.csproj");
            File.WriteAllText(project, "<Project />");
            string[] arguments = ["dotnet", "build", "app.csproj", "--verbosity", "minimal", "-c", "Release",
                "-p:RunAnalyzers=false", "-p:EnforceCodeStyleInBuild=false"];
            var first = await Resolve("worker");
            var second = await Resolve("acceptance");

            Assert.NotNull(first);
            Assert.NotNull(second);
            var expected = new TreeBuildOutputIdentity(
                ["dotnet", "build", Project, "--verbosity", "minimal", "-c", "Release",
                 "-p:RunAnalyzers=false", "-p:EnforceCodeStyleInBuild=false", "--artifacts-path", "<artifacts>",
                 "-maxcpucount:2", "-p:BuildInParallel=false"],
                "Release", "10.0.100", RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString());
            Assert.Equal(expected.BuildArguments, first.BuildArguments);
            Assert.Equal(TreeBuildOutputStore.IdentityKey(expected), TreeBuildOutputStore.IdentityKey(first));
            Assert.Equal(TreeBuildOutputStore.IdentityKey(first), TreeBuildOutputStore.IdentityKey(second));
            Assert.Equal("app.csproj", arguments[2]);

            Task<TreeBuildOutputIdentity?> Resolve(string slot)
            {
                var artifacts = Path.Combine(root.FullName, slot);
                var environment = new DotnetBuildEnvironment(slot, root.FullName, artifacts, Path.Combine(root.FullName, "lock"),
                    ["--artifacts-path", artifacts, "-maxcpucount:2", "-p:BuildInParallel=false"], slot);
                return TreeBuildOutputIdentityResolver.ResolveAsync(arguments, environment, root.FullName, null,
                    CancellationToken.None, (command, _) =>
                    {
                        Assert.Equal(new[] { "msbuild", project, "-p:Configuration=Release", "-p:RunAnalyzers=false",
                            "-p:EnforceCodeStyleInBuild=false", $"-p:ArtifactsPath={artifacts}", "-p:BuildInParallel=false",
                            "-getProperty:Configuration,NETCoreSdkVersion", "-nologo" }, command);
                        return Task.FromResult<string?>(Evaluated);
                    });
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task IdentityKey_IsPortableAndPreservesBuildInputs()
    {
        var first = await Key("producer");
        Assert.Equal(first, await Key("consumer"));
        Assert.NotEqual(first, await Key("consumer", configuration: "Debug"));
        Assert.NotEqual(first, await Key("consumer", sdk: "10.0.200"));
        Assert.NotEqual(first, await Key("consumer", target: "other.csproj"));
        Assert.NotEqual(first, await Key("consumer", input: "false"));

        async Task<string> Key(string folder, string configuration = "Release", string sdk = "10.0.100",
            string target = Project, string input = "true")
        {
            var root = Path.Combine(_root, folder);
            var path = CreateFile(Path.Combine(folder, "src", target));
            var artifacts = Path.Combine(root, "out");
            var environment = new DotnetBuildEnvironment(folder, root, artifacts, Path.Combine(root, "lock"),
                ["--artifacts-path", artifacts], folder);
            var identity = await TreeBuildOutputIdentityResolver.ResolveAsync(
                ["dotnet", "build", path, $"-p:RunAnalyzers={input}"], environment, root, null,
                CancellationToken.None, (_, _) => Task.FromResult<string?>(Evaluated
                    .Replace("Release", configuration, StringComparison.Ordinal)
                    .Replace("10.0.100", sdk, StringComparison.Ordinal)));
            Assert.NotNull(identity);
            Assert.Equal($"src/{target}", identity.BuildArguments[2]);
            return TreeBuildOutputStore.IdentityKey(identity);
        }
    }

    [Fact]
    public async Task OutsideTargetIsRefusedBeforeProbing()
    {
        var target = CreateFile(Project);
        var worktree = Directory.CreateDirectory(Path.Combine(_root, "child")).FullName;
        var phase = CreatePhase(["dotnet", "build", target]);
        var resolution = await TreeBuildOutputIdentityResolver.ResolveDetailedAsync(
            phase.BuildArguments, phase.BuildEnvironment!, worktree, null, CancellationToken.None,
            (_, _) => throw new InvalidOperationException("External target was probed."));
        Assert.Null(resolution.Identity);
        Assert.Equal("not-attempted:identity-target-outside-worktree", resolution.FailureReason);
    }

    [Theory]
    [InlineData(new string[] { "dotnet", "test", Project }, IdentityBuildArgumentsShape)]
    [InlineData(new string[] { "dotnet", "build", "missing.csproj" }, IdentityTargetMissing)]
    [InlineData(new string[] { "dotnet", "build", Project, "--no-restore" }, IdentityEvaluationArguments)]
    [InlineData(new string[] { "dotnet", "build", Project, "--artifacts-path", "other" }, IdentityArtifactsPathSwitch)]
    public async Task Restore_RecordsIdentityFailureBeforeProbing(string[] arguments, string reason)
    {
        CreateFile(Project);
        var phase = CreatePhase(arguments);

        await AssertRestoreRefusalAsync(phase, reason,
            (_, _) => throw new InvalidOperationException("The resolver should refuse before probing."));
    }

    [Theory]
    [InlineData("Project(s)\n", IdentitySolutionListing)]
    [InlineData("Project(s)\ninvalid separator\n" + Project, IdentitySolutionListing)]
    [InlineData(ListingHeader + "app.txt", IdentityProjectFile)]
    [InlineData(ListingHeader + "missing.csproj", IdentityProjectFile)]
    [InlineData(ListingHeader, IdentityNoProjectEvaluated)]
    public async Task Restore_RecordsSolutionInventoryFailure(string listing, string reason)
    {
        CreateFile(Solution);
        CreateFile("app.txt");
        var phase = CreatePhase(["dotnet", "build", Solution]);

        await AssertRestoreRefusalAsync(phase, reason, (command, _) =>
        {
            Assert.Equal("sln", command[0]);
            return CompletedProbe(listing);
        });
    }

    [Theory]
    [InlineData(Solution, "sln", -1, false, true, IdentityProbeCaptureLimited)]
    [InlineData(Solution, "sln", -1, true, false, IdentityProbeTimeout)]
    [InlineData(Project, "msbuild", -1, false, true, IdentityProbeCaptureLimited)]
    [InlineData(Project, "msbuild", -1, true, false, IdentityProbeTimeout)]
    public async Task Restore_RecordsProbeProcessFailure(string target, string probeCommand,
        int exitCode, bool timedOut, bool captureLimited, string reason)
    {
        CreateFile(target);
        var phase = CreatePhase(["dotnet", "build", target]);

        await AssertRestoreRefusalAsync(phase, reason, (command, _) =>
        {
            Assert.Equal(probeCommand, command[0]);
            return Task.FromResult(TreeBuildOutputIdentityResolver.Classify(
                new WorkerProcessRunResult(exitCode, "", "", timedOut, captureLimited)));
        });
    }

    [Fact]
    public async Task Restore_RecordsSolutionListingNonzeroExitDetail()
    {
        var solution = CreateFile(Solution);
        var phase = CreatePhase(["dotnet", "build", Solution]);
        const string stderr = "Cannot list solution projects.";
        const string reason = "not-attempted:identity-probe-nonzero-exit; probe=sln-list; exit=3; stderr=" + stderr;

        await AssertRestoreRefusalAsync(phase, reason, (command, _) =>
        {
            Assert.Equal(new[] { "sln", solution, "list" }, command);
            return Task.FromResult(TreeBuildOutputIdentityResolver.Classify(new(3, "", stderr)));
        });
    }

    [Fact]
    public async Task Restore_RecordsProjectEvaluationNonzeroExitDetail()
    {
        var solution = CreateFile(Solution);
        var relativeProject = Path.Combine("src", Project);
        var project = CreateFile(relativeProject);
        var phase = CreatePhase(["dotnet", "build", Solution]);
        const string stderrStart = "first\r\nsecond\rthird\nfourth; detail: ";
        // The kept prefix ends between CR and LF, so normalizing before truncating would leak suffix text.
        var padding = new string('x', 300 - stderrStart.Length - 1);
        var stderr = stderrStart + padding + "\r\nomitted";
        var expectedStderr = "first second third fourth; detail: " + padding + " ";
        var reason = $"not-attempted:identity-probe-nonzero-exit; probe=msbuild {relativeProject}; exit=1; stderr={expectedStderr}";

        await AssertRestoreRefusalAsync(phase, reason, (command, _) =>
        {
            if (command[0] == "sln")
            {
                Assert.Equal(new[] { "sln", solution, "list" }, command);
                return CompletedProbe(ListingHeader + relativeProject);
            }

            Assert.Equal("msbuild", command[0]);
            Assert.Equal(project, command[1]);
            return Task.FromResult(TreeBuildOutputIdentityResolver.Classify(new(1, "", stderr)));
        });
    }

    [Fact]
    public void Classify_PrefersTimeoutWhenProbeAlsoReportsCaptureLimitAndNonzeroExit()
    {
        var probe = TreeBuildOutputIdentityResolver.Classify(new(-1, "", "", TimedOut: true, CaptureLimited: true));

        Assert.Null(probe.Output);
        Assert.Equal(IdentityProbeTimeout, probe.FailureReason);
    }

    [Theory]
    [InlineData("""{"Properties":{"Configuration":" ","NETCoreSdkVersion":"10.0.100"}}""")]
    [InlineData("""{"Properties":{"Configuration":"Release","NETCoreSdkVersion":""}}""")]
    public async Task Restore_RecordsBlankEvaluatedProperties(string evaluated)
    {
        CreateFile(Project);
        var phase = CreatePhase(["dotnet", "build", Project]);

        await AssertRestoreRefusalAsync(phase, IdentityEvaluatedPropertiesBlank, (_, _) => CompletedProbe(evaluated));
    }

    [Fact]
    public async Task Restore_RecordsConflictingEvaluatedProperties()
    {
        const string secondProject = "second.csproj";
        CreateFile(Solution);
        CreateFile(Project);
        CreateFile(secondProject);
        var phase = CreatePhase(["dotnet", "build", Solution]);

        await AssertRestoreRefusalAsync(phase, IdentityEvaluatedPropertiesConflict, (command, _) => command[0] == "sln"
            ? CompletedProbe(ListingHeader + Project + "\n" + secondProject)
            : CompletedProbe(Path.GetFileName(command[1]) == secondProject
                ? """{"Properties":{"Configuration":"Release","NETCoreSdkVersion":"10.0.200"}}"""
                : Evaluated));
    }

    [Fact]
    public async Task Restore_RecordsOverallProbeDeadline()
    {
        CreateFile(Project);
        var phase = CreatePhase(["dotnet", "build", Project]);

        await AssertRestoreRefusalAsync(phase, IdentityProbeTimeout, (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The injected deadline should already have cancelled the probe.");
        }, deadline: TimeSpan.Zero);
    }

    [Fact]
    public async Task Restore_PropagatesCallerCancellationEvenWhenDeadlineExpires()
    {
        CreateFile(Project);
        var phase = CreatePhase(["dotnet", "build", Project]);
        using var caller = new CancellationTokenSource();
        var site = CreateSite(new TreeBuildOutputStore(Path.Combine(_root, "store")), (_, token) =>
        {
            caller.Cancel();
            return Task.FromCanceled<TreeBuildOutputProbeResult>(token);
        }, deadline: TimeSpan.Zero, cancellationToken: caller.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TreeBuildOutputReuse.TryRestoreAsync(phase, site));
        Assert.Null(phase.TreeOutputRestore);
    }

    [Fact]
    public async Task Restore_ResolvedMatchingIdentityRestoresOutputAndRecordsHit()
    {
        CreateFile(Project);
        var phase = CreatePhase(["dotnet", "build", Project]);
        var identity = new TreeBuildOutputIdentity(["dotnet", "build", Project, "--artifacts-path", "<artifacts>"],
            "Release", "10.0.100", RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString());
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        const string output = "app.dll";
        File.WriteAllText(Path.Combine(source, output), "cached build output");
        var store = new TreeBuildOutputStore(Path.Combine(_root, "store"));
        Assert.True(store.Publish(Tree, identity, source));
        var site = CreateSite(store, (_, _) => CompletedProbe(Evaluated));

        var attempt = await TreeBuildOutputReuse.TryRestoreAsync(phase, site);

        Assert.NotNull(attempt);
        Assert.True(attempt.BuildResult?.Result.Passed);
        Assert.Equal(("hit", (string?)null), BuildReceiptSiteCacheStatus.Resolve(phase));
        Assert.Equal("cached build output", File.ReadAllText(Path.Combine(phase.BuildEnvironment!.ArtifactsPath, output)));
    }

    private async Task AssertRestoreRefusalAsync(DotnetTestBuildPhase phase, string reason,
        Func<string[], CancellationToken, Task<TreeBuildOutputProbeResult>> runProbe, TimeSpan? deadline = null)
    {
        var site = CreateSite(new TreeBuildOutputStore(Path.Combine(_root, "store")), runProbe, deadline);

        Assert.Null(await TreeBuildOutputReuse.TryRestoreAsync(phase, site));
        Assert.Equal(TreeBuildOutputRefusal.NotAttempted, phase.TreeOutputRestore?.Refusal);
        Assert.Equal(reason, phase.TreeOutputRestore?.ReceiptReason);
        Assert.Equal(("miss", reason), BuildReceiptSiteCacheStatus.Resolve(phase));
    }

    private DotnetTestBuildPhase CreatePhase(string[] arguments)
    {
        var artifacts = Path.Combine(_root, "artifacts");
        return new(arguments, null)
        {
            BuildEnvironment = new DotnetBuildEnvironment("lease", _root, artifacts, Path.Combine(_root, "lock"),
                ["--artifacts-path", artifacts], "owner"),
        };
    }

    private BuildReceiptSite CreateSite(TreeBuildOutputStore store,
        Func<string[], CancellationToken, Task<TreeBuildOutputProbeResult>> runProbe, TimeSpan? deadline = null,
        CancellationToken cancellationToken = default) =>
        new(_root, "goal", "gate", Tree, Reuse: new TreeBuildOutputReuse(
            (phase, environment) => TreeBuildOutputIdentityResolver.ResolveDetailedAsync(
                phase.BuildArguments, environment, _root, null, cancellationToken, runProbe, deadline), () => store));

    private static Task<TreeBuildOutputProbeResult> CompletedProbe(string output) =>
        Task.FromResult(TreeBuildOutputIdentityResolver.Classify(new(0, output, "")));

    private string CreateFile(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
