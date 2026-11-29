using System.Diagnostics;
using System.Text;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection("IsolatedProcessSpawning")]
public sealed class WorkerBuildOutputPublishHostTests
{
    private const string Project = WorkerBuildRequestFixture.Project;
    private const string Sdk = "10.0.100";

    [Fact]
    public async Task WorkerHost_DefaultFactoryUsesTheBoundBudgetAndStampsTheReceipt()
    {
        using var fixture = new WorkerBuildRequestFixture(seedRepository: SeedManifest);
        var reference = fixture.Reference with { TreeOutputStoreMaxBytes = 0 };
        var run = await BuildAsync(fixture, [Project], reference: reference);

        Assert.Equal(WorkerBuildOutcome.Success, run.Response.Outcome);
        Assert.Equal(WorkerBuildOutputPublication.Published, run.Receipt.RefusalReason);
        Assert.Equal(0L, run.Receipt.TreeOutputStoreMaxBytes);
        Assert.Single(Directory.GetFiles(TreeBuildOutputStore.StoreDirectory(fixture.Storage.RootPath),
            "Feature.dll", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task SuccessfulWorkerBuild_RestoresThroughAcceptanceWithPublishedFileCount()
    {
        using var fixture = new WorkerBuildRequestFixture(seedRepository: SeedManifest);
        var run = await BuildAsync(fixture, [Project], seedStaleOutputs: true);
        Assert.Equal(WorkerBuildOutcome.Success, run.Response.Outcome);
        Assert.Equal(0, run.Response.CompilerExitCode);
        Assert.Equal(WorkerBuildOutputPublication.Published, run.Receipt.RefusalReason);

        var (phase, site) = Acceptance(fixture, run.Receipt.TreeDigest, "Debug", Sdk);
        var hooks = new AcceptanceDotnetBuildPhaseHooks(
            (_, _, _, _) => throw new InvalidOperationException("Worker snapshot did not replace the acceptance build."),
            _ => phase.BuildEnvironment!, value => value,
            () => throw new InvalidOperationException("A restore hit must not access the base build cache."),
            (_, _) => throw new InvalidOperationException("A restore hit must not evaluate base build identity."),
            ReceiptSite: site);
        var result = await AcceptanceDotnetBuildPhase.EnsureAsync(phase, "pre-review-evidence", hooks);

        Assert.True(result.Run.Result.Passed);
        Assert.Equal(new TreeBuildOutputRestore(null, 2), phase.TreeOutputRestore);
        Assert.Equal("worker binary", File.ReadAllText(Path.Combine(phase.BuildEnvironment!.ArtifactsPath, "bin", "Feature.dll")));
        Assert.Equal("worker symbols", File.ReadAllText(Path.Combine(phase.BuildEnvironment.ArtifactsPath, "bin", "Feature.pdb")));
    }

    [Theory]
    [InlineData("configuration", (int)TreeBuildOutputRefusal.IdentityDiffers)]
    [InlineData("sdk", (int)TreeBuildOutputRefusal.IdentityDiffers)]
    [InlineData("tree", (int)TreeBuildOutputRefusal.NotFound)]
    public async Task WorkerSnapshot_RefusesDifferentAcceptanceInputs(string variation, int expected)
    {
        using var fixture = new WorkerBuildRequestFixture(seedRepository: SeedManifest);
        var run = await BuildAsync(fixture, [Project]);
        Assert.Equal(WorkerBuildOutputPublication.Published, run.Receipt.RefusalReason);
        var digest = variation == "tree" ? BuildReceipt.Digest(new string('f', 40)) : run.Receipt.TreeDigest;
        var (phase, site) = Acceptance(fixture, digest, variation == "configuration" ? "Release" : "Debug",
            variation == "sdk" ? "10.0.101" : Sdk);

        var attempt = await TreeBuildOutputReuse.TryRestoreAsync(phase, site);

        Assert.NotNull(attempt);
        Assert.Null(attempt.BuildResult);
        Assert.Equal(new TreeBuildOutputRestore((TreeBuildOutputRefusal)expected), phase.TreeOutputRestore);
        Assert.False(Directory.Exists(phase.BuildEnvironment!.ArtifactsPath));
    }

    [Theory]
    [InlineData("compiler-exit", WorkerBuildOutcome.CompilerFailure, 1, WorkerBuildOutputPublication.SkippedCompilerFailed)]
    [InlineData("changed-tree", WorkerBuildOutcome.Success, 0, WorkerBuildOutputPublication.SkippedCandidateChanged)]
    [InlineData("missing-sdk", WorkerBuildOutcome.Success, 0, WorkerBuildOutputPublication.SkippedIdentityIncomplete)]
    [InlineData("worker-sdk", WorkerBuildOutcome.Success, 0, WorkerBuildOutputPublication.SkippedIdentityIncomplete)]
    [InlineData("extra-property", WorkerBuildOutcome.Success, 0, WorkerBuildOutputPublication.SkippedIdentityIncomplete)]
    [InlineData("extra-project", WorkerBuildOutcome.Success, 0, WorkerBuildOutputPublication.SkippedTargetCountNotOne)]
    [InlineData("unmatched-check", WorkerBuildOutcome.Success, 0, WorkerBuildOutputPublication.SkippedNoMatchingAcceptanceCheck)]
    [InlineData("solution-target", WorkerBuildOutcome.Success, 0, WorkerBuildOutputPublication.SkippedAcceptanceTargetDiffers)]
    [InlineData("cancelled", WorkerBuildOutcome.Success, 0, WorkerBuildOutputPublication.PublishFailed)]
    [InlineData("store-error", WorkerBuildOutcome.Success, 0, WorkerBuildOutputPublication.PublishFailed)]
    public async Task IneligibleOrFailedPublication_PreservesCompilerOutcome(string scenario, WorkerBuildOutcome outcome,
        int compilerExit, string publication)
    {
        using var fixture = new WorkerBuildRequestFixture(extraProject: scenario == "extra-project", seedRepository: root =>
        {
            SeedManifest(root);
            if (scenario == "solution-target") File.WriteAllText(Path.Combine(root, "fixture.sln"), "");
            if (scenario == "extra-property")
                File.WriteAllText(Path.Combine(root, "config", "acceptance-manifest.json"),
                    $$"""{"checks":[{"type":"dotnet-test","project":"{{Project}}","arguments":["--configuration","Debug","-p:DefineConstants=ACCEPTANCE_ONLY"]}]}""");
            else if (scenario == "unmatched-check")
                File.WriteAllText(Path.Combine(root, "config", "acceptance-manifest.json"),
                    $$"""{"checks":[{"type":"dotnet-test","project":"{{WorkerBuildRequestFixture.OtherProject}}","arguments":["--configuration","Debug"]}]}""");
        });
        var projects = scenario == "extra-project" ? new[] { Project, WorkerBuildRequestFixture.OtherProject } : [Project];
        var probes = 0;
        var run = await BuildAsync(fixture, projects, compilerExit, (command, _) =>
        {
            probes++;
            if (probes == 2 && scenario == "changed-tree")
                File.AppendAllText(Path.Combine(fixture.RepositoryRoot, WorkerBuildRequestFixture.Source), "\n// changed during identity probe");
            if (probes == 2 && scenario == "cancelled") fixture.Lifetime.Cancel();
            return Probe(command, scenario == "missing-sdk" ? "" : probes == 2 && scenario == "worker-sdk" ? "10.0.101" : Sdk);
        }, scenario == "store-error" ? _ => throw new IOException("fixture store unavailable") : null);

        Assert.Equal(outcome, run.Response.Outcome);
        Assert.Equal(compilerExit, run.Response.CompilerExitCode);
        Assert.Equal(outcome == WorkerBuildOutcome.Success
            ? "Host observed all scoped compiler/build exits successfully."
            : "Host observed compiler/build exit failure.", run.Response.Diagnostic);
        Assert.Equal(publication, run.Receipt.RefusalReason);
        Assert.Equal(projects.Length, run.LaunchCount);
        var (phase, site) = Acceptance(fixture, run.Receipt.TreeDigest, "Debug", Sdk);
        await TreeBuildOutputReuse.TryRestoreAsync(phase, site);
        Assert.Equal(new TreeBuildOutputRestore(TreeBuildOutputRefusal.NotFound), phase.TreeOutputRestore);
        Assert.False(Directory.Exists(StoreRoot(fixture)));
    }

    private static async Task<(WorkerBuildResponse Response, BuildReceipt Receipt, int LaunchCount)> BuildAsync(
        WorkerBuildRequestFixture fixture, string[] projects, int compilerExit = 0,
        Func<string[], CancellationToken, Task<string?>>? probe = null, Func<string, TreeBuildOutputStore?>? resolveStore = null,
        bool seedStaleOutputs = false, WorkerBuildHostReference? reference = null)
    {
        var rows = new List<string>();
        var launches = 0;
        var host = new WorkerBuildRequestHost(reference ?? fixture.Reference, fixture.Time,
            observe: invocation =>
            {
                if (!seedStaleOutputs || invocation.Phase != WorkerBuildPhase.BuildSlotAcquired) return;
                var bin = Path.Combine(DotnetBuildEnvironmentManager.GoalArtifactsPath(fixture.GoalId, fixture.Storage), "bin");
                Directory.CreateDirectory(bin);
                File.WriteAllText(Path.Combine(bin, "Stale.dll"), "from a previous build");
            }, storageRoot: fixture.Storage,
            launchOverride: (_, compiler) =>
            {
                launches++;
                return FakeCompiler(compiler, compilerExit);
            },
            buildLedger: new BuildReceiptLedger((_, line) => rows.Add(line)),
            resolveOutputStore: reference is null ? resolveStore ?? (_ => new TreeBuildOutputStore(StoreRoot(fixture))) : null,
            runOutputIdentityProbe: probe ?? ((command, _) => Probe(command, Sdk)));
        using var current = Process.GetCurrentProcess();
        var response = await host.ExecuteAsync(new WorkerBuildRequest(1, "publish-test", projects, "Debug"),
            WorkerBuildRequestChannel.ReadIdentity(current), fixture.Lifetime.Token);
        Assert.True(BuildReceipt.TryParse(Assert.Single(rows), out var receipt));
        var invocation = Assert.Single(fixture.Operations.Load(fixture.GoalId.Value)
            .GetTask(fixture.GoalId, fixture.TaskId).WorkerBuildInvocations);
        Assert.Equal(invocation.TreeDigest, receipt!.TreeDigest);
        Assert.Equal("worker-check", receipt.Origin);
        Assert.Equal("none", receipt.Cache);
        return (response, receipt, launches);
    }

    private static ProcessStartInfo FakeCompiler(ProcessStartInfo compiler, int exit)
    {
        var artifacts = compiler.ArgumentList[compiler.ArgumentList.IndexOf("--artifacts-path") + 1];
        var start = new ProcessStartInfo(WorkerShell.Executable)
        {
            WorkingDirectory = compiler.WorkingDirectory, UseShellExecute = false, CreateNoWindow = true
        };
        start.Environment.Clear();
        foreach (var (name, value) in compiler.Environment) start.Environment[name] = value;
        var bin = Path.Combine(artifacts, "bin").Replace("'", "''");
        var command = $$"""
            $ErrorActionPreference = 'Stop'
            $bin = '{{bin}}'
            $null = [IO.Directory]::CreateDirectory($bin)
            [IO.File]::WriteAllText([IO.Path]::Combine($bin, 'Feature.dll'), 'worker binary')
            [IO.File]::WriteAllText([IO.Path]::Combine($bin, 'Feature.pdb'), 'worker symbols')
            exit {{exit}}
            """;
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) }) start.ArgumentList.Add(arg);
        return start;
    }

    private static (DotnetTestBuildPhase Phase, BuildReceiptSite Site) Acceptance(
        WorkerBuildRequestFixture fixture, string digest, string configuration, string sdk)
    {
        var phase = AcceptanceDotnetBuildPhase.WithoutAnalyzers(AcceptanceDotnetBuildPhase.Create(
            fixture.RepositoryRoot, [new() { Type = "dotnet-test", Project = Project,
                Arguments = ["--configuration", configuration, "--verbosity", "minimal"] }],
            changedFiles: null, PolicyShardPlan.NotApplicable("focused evidence"), _ => null));
        phase.BuildEnvironment = DotnetBuildEnvironmentManager.CreateAttempt(fixture.GoalId, "acceptance-restore",
            storageRoot: fixture.Storage, repositoryRoot: fixture.RepositoryRoot)
            .DeriveArtifactsPath(Path.Combine(fixture.Root, "acceptance-artifacts"));
        var reuse = new TreeBuildOutputReuse(new TreeBuildOutputStore(StoreRoot(fixture)), (build, environment) =>
            TreeBuildOutputIdentityResolver.ResolveAsync(build.BuildArguments, environment, fixture.RepositoryRoot,
                null, CancellationToken.None, (command, _) => Probe(command, sdk)));
        return (phase, new(fixture.RepositoryRoot, fixture.GoalId.Value, "pre-review-evidence", digest,
            new BuildReceiptLedger((_, _) => { }), reuse));
    }

    private static Task<string?> Probe(string[] command, string sdk)
    {
        if (command is ["sln", _, "list"])
            return Task.FromResult<string?>($"Project(s)\n----------\n{Project}");

        var configuration = Assert.Single(command, argument => argument.StartsWith("-p:Configuration=", StringComparison.Ordinal));
        return Task.FromResult<string?>($$$"""
            {"Properties":{"Configuration":"{{{configuration["-p:Configuration=".Length..]}}}","NETCoreSdkVersion":"{{{sdk}}}"}}
            """);
    }

    private static void SeedManifest(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "config"));
        File.WriteAllText(Path.Combine(root, "config", "acceptance-manifest.json"),
            $$"""
            {"checks":[{"type":"dotnet-test","project":"{{Project}}","arguments":["--configuration","Debug","--verbosity","minimal"]}]}
            """);
    }

    private static string StoreRoot(WorkerBuildRequestFixture fixture) => Path.Combine(fixture.Root, "tree-build-output");
}
