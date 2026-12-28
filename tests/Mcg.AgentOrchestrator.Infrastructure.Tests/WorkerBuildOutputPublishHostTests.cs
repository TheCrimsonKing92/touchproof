using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection("IsolatedProcessSpawningShardF")]
public sealed class WorkerBuildOutputPublishHostTests
{
    private const string Project = WorkerBuildRequestFixture.Project;
    private const string Sdk = "10.0.100";
    private const string Solution = "fixture.sln";

    [Fact]
    public async Task WorkerHost_DefaultFactoryUsesTheBoundBudgetAndStampsTheReceipt()
    {
        using var fixture = new WorkerBuildRequestFixture(seedRepository: SeedManifest);
        var reference = fixture.Reference with { TreeOutputStoreMaxBytes = 0 };
        var run = await BuildAsync(fixture, [Project], reference: reference);

        Assert.Equal(WorkerBuildOutcome.Success, run.Response.Outcome);
        Assert.Equal("published restore=not-found", run.Receipt.RefusalReason);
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
        Assert.Equal("published restore=not-found", run.Receipt.RefusalReason);

        var (phase, site) = Acceptance(fixture, run.Receipt.TreeDigest, "Debug", Sdk);
        var result = await AcceptanceDotnetBuildPhase.EnsureAsync(phase, "pre-review-evidence", RestoreOnlyHooks(phase, site));

        Assert.True(result.Run.Result.Passed);
        Assert.Equal(new TreeBuildOutputRestore(null, 2), phase.TreeOutputRestore);
        Assert.Equal("worker binary", File.ReadAllText(Path.Combine(phase.BuildEnvironment!.ArtifactsPath, "bin", "Feature.dll")));
        Assert.Equal("worker symbols", File.ReadAllText(Path.Combine(phase.BuildEnvironment.ArtifactsPath, "bin", "Feature.pdb")));
    }

    [Fact]
    public async Task SuccessfulSingleTargetWorkerBuild_RepeatRestoresWithoutStartingCompiler()
    {
        using var fixture = new WorkerBuildRequestFixture(seedRepository: SeedManifest);
        var first = await BuildAsync(fixture, [Project]);
        Assert.Equal(1, first.LaunchCount);
        Assert.Equal("published restore=not-found", first.Receipt.RefusalReason);

        var repeat = await BuildAsync(fixture, [Project], requestKey: "repeat");

        Assert.Equal(WorkerBuildOutcome.Success, repeat.Response.Outcome);
        Assert.Null(repeat.Response.CompilerExitCode);
        Assert.Equal(0, repeat.LaunchCount);
        Assert.Equal("hit", repeat.Receipt.Cache);
        Assert.Equal(WorkerBuildOutputPublication.SkippedAlreadyStored, repeat.Receipt.RefusalReason);
    }

    [Fact]
    public async Task SuccessfulSolutionTargetBuild_PublishesAndRestoresThroughAcceptance()
    {
        using var fixture = new WorkerBuildRequestFixture(seedRepository: root => SeedSolution(root));
        ProcessStartInfo? solutionBuild = null;
        var run = await BuildAsync(fixture, [Project], onSolutionBuild: info => solutionBuild = info);

        Assert.Equal(WorkerBuildOutcome.Success, run.Response.Outcome);
        Assert.Equal(0, run.Response.CompilerExitCode);
        Assert.Equal("published restore=not-found", run.Receipt.RefusalReason);
        Assert.Equal(2, run.LaunchCount);
        Assert.NotNull(solutionBuild);

        var (phase, site) = Acceptance(fixture, run.Receipt.TreeDigest, "Debug", Sdk);
        var artifacts = Path.Combine(DotnetBuildEnvironmentManager.GoalArtifactsPath(fixture.GoalId, fixture.Storage),
            "tmp", run.Response.InvocationId, "out");
        Assert.Equal(Solution, phase.BuildArguments[2]);
        Assert.Equal(AcceptanceCheckCommandBuilder.WithBuildEnvironmentArguments(phase.BuildArguments,
            phase.BuildEnvironment!.DeriveArtifactsPath(artifacts)).Skip(1), solutionBuild.ArgumentList);

        var result = await AcceptanceDotnetBuildPhase.EnsureAsync(phase, "pre-review-evidence", RestoreOnlyHooks(phase, site));

        Assert.True(result.Run.Result.Passed);
        Assert.Equal(new TreeBuildOutputRestore(null, 2), phase.TreeOutputRestore);
        Assert.Equal("solution binary", File.ReadAllText(Path.Combine(phase.BuildEnvironment!.ArtifactsPath, "bin", "Feature.dll")));
        Assert.Equal("solution symbols", File.ReadAllText(Path.Combine(phase.BuildEnvironment.ArtifactsPath, "bin", "Feature.pdb")));
    }

    [Fact]
    public async Task ExplicitSolutionCheck_SelectsItsTargetEvenWhenARootSolutionExists()
    {
        const string explicitSolution = "checks/selected.sln";
        using var fixture = new WorkerBuildRequestFixture(extraProject: true, seedRepository: root =>
        {
            SeedSolution(root, WorkerBuildRequestFixture.OtherProject);
            WriteSolution(root, explicitSolution, "../" + Project);
            File.WriteAllText(Path.Combine(root, "config", "acceptance-manifest.json"), $$"""
                {"checks":[{"type":"dotnet-test","project":"{{Project}}","arguments":["--configuration","Debug"]},
                           {"type":"dotnet-test","project":"{{explicitSolution}}","arguments":["--configuration","Debug"]}]}
                """);
        });
        string? builtTarget = null;
        var run = await BuildAsync(fixture, [Project], probe: (command, _) => Probe(command, Sdk,
            command is ["sln", var solution, "list"] && Path.GetFileName(solution) == Solution
                ? WorkerBuildRequestFixture.OtherProject : "../" + Project),
            onSolutionBuild: info => builtTarget = info.ArgumentList[1]);

        Assert.Equal("published restore=not-found", run.Receipt.RefusalReason);
        Assert.Equal(2, run.LaunchCount);
        Assert.Equal(explicitSolution, builtTarget);
    }

    [Theory]
    [InlineData("configuration", (int)TreeBuildOutputRefusal.IdentityDiffers)]
    [InlineData("sdk", (int)TreeBuildOutputRefusal.IdentityDiffers)]
    [InlineData("tree", (int)TreeBuildOutputRefusal.NotFound)]
    public async Task WorkerSnapshot_RefusesDifferentAcceptanceInputs(string variation, int expected)
    {
        using var fixture = new WorkerBuildRequestFixture(seedRepository: SeedManifest);
        var run = await BuildAsync(fixture, [Project]);
        Assert.Equal("published restore=not-found", run.Receipt.RefusalReason);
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
    [InlineData("unmatched-check", WorkerBuildOutcome.Success, 0, WorkerBuildOutputPublication.SkippedNoMatchingAcceptanceCheck)]
    [InlineData("solution-excludes-project", WorkerBuildOutcome.Success, 0, WorkerBuildOutputPublication.SkippedAcceptanceTargetDiffers)]
    [InlineData("cancelled", WorkerBuildOutcome.Success, 0, WorkerBuildOutputPublication.PublishFailed)]
    [InlineData("store-error", WorkerBuildOutcome.Success, 0, WorkerBuildOutputPublication.PublishFailed)]
    public async Task IneligibleOrFailedPublication_PreservesCompilerOutcome(string scenario, WorkerBuildOutcome outcome,
        int compilerExit, string publication)
    {
        using var fixture = new WorkerBuildRequestFixture(extraProject: scenario == "solution-excludes-project", seedRepository: root =>
        {
            SeedManifest(root);
            if (scenario == "solution-excludes-project")
            {
                WriteSolution(root, Solution, WorkerBuildRequestFixture.OtherProject);
                File.WriteAllText(Path.Combine(root, "config", "acceptance-manifest.json"),
                    $$"""{"checks":[{"type":"dotnet-test","project":"{{Solution}}","arguments":["--configuration","Debug"]}]}""");
            }
            else if (scenario == "extra-property")
                File.WriteAllText(Path.Combine(root, "config", "acceptance-manifest.json"),
                    $$"""{"checks":[{"type":"dotnet-test","project":"{{Project}}","arguments":["--configuration","Debug","-p:DefineConstants=ACCEPTANCE_ONLY"]}]}""");
            else if (scenario == "unmatched-check")
                File.WriteAllText(Path.Combine(root, "config", "acceptance-manifest.json"),
                    $$"""{"checks":[{"type":"dotnet-test","project":"{{WorkerBuildRequestFixture.OtherProject}}","arguments":["--configuration","Debug"]}]}""");
        });
        var probes = 0;
        var run = await BuildAsync(fixture, [Project], compilerExit, (command, _) =>
        {
            probes++;
            return Probe(command, scenario == "missing-sdk" ? "" : probes == 2 && scenario == "worker-sdk" ? "10.0.101" : Sdk,
                scenario == "solution-excludes-project" ? WorkerBuildRequestFixture.OtherProject : Project);
        }, scenario == "store-error" ? _ => throw new IOException("fixture store unavailable") : null,
            onCompleted: () =>
            {
                if (scenario == "changed-tree")
                    File.AppendAllText(Path.Combine(fixture.RepositoryRoot, WorkerBuildRequestFixture.Source), "\n// changed before publication");
                if (scenario == "cancelled") fixture.Lifetime.Cancel();
            });

        Assert.Equal(outcome, run.Response.Outcome);
        Assert.Equal(compilerExit, run.Response.CompilerExitCode);
        Assert.Equal(outcome == WorkerBuildOutcome.Success
            ? "Host observed all scoped compiler/build exits successfully."
            : "Host observed compiler/build exit failure." + Environment.NewLine +
              $"worker build logs: stdout={Path.Combine(fixture.InvocationLogDirectory(run.Response.InvocationId), "0.out.log")}; " +
              $"stderr={Path.Combine(fixture.InvocationLogDirectory(run.Response.InvocationId), "0.err.log")}", run.Response.Diagnostic);
        var restoreReason = scenario switch
        {
            "compiler-exit" or "changed-tree" or "cancelled" => "not-found",
            "missing-sdk" or "worker-sdk" => "identity-incomplete",
            "store-error" => "cache-io-failure:IOException",
            _ => null,
        };
        Assert.Equal(restoreReason is null ? "none" : "miss", run.Receipt.Cache);
        Assert.Equal(restoreReason is null ? publication : $"{publication} restore={restoreReason}", run.Receipt.RefusalReason);
        Assert.Equal(1, run.LaunchCount);
        var (phase, site) = Acceptance(fixture, run.Receipt.TreeDigest, "Debug", Sdk);
        await TreeBuildOutputReuse.TryRestoreAsync(phase, site);
        Assert.Equal(new TreeBuildOutputRestore(TreeBuildOutputRefusal.NotFound), phase.TreeOutputRestore);
        Assert.False(Directory.Exists(StoreRoot(fixture)));
    }

    [Theory]
    [InlineData("fails")]
    [InlineData("cancelled")]
    public async Task SolutionTargetBuildFailure_PreservesWorkerOutcome(string scenario)
    {
        using var fixture = new WorkerBuildRequestFixture(seedRepository: root => SeedSolution(root));
        var run = await BuildAsync(fixture, [Project], solutionExit: scenario == "fails" ? 1 : 0,
            onSolutionBuild: _ =>
            {
                if (scenario == "cancelled") fixture.Lifetime.Cancel();
            });

        Assert.Equal(2, run.LaunchCount);
        Assert.Equal(WorkerBuildOutcome.Success, run.Response.Outcome);
        Assert.Equal(0, run.Response.CompilerExitCode);
        Assert.Equal("Host observed all scoped compiler/build exits successfully.", run.Response.Diagnostic);
        Assert.Equal("publish-failed restore=not-found", run.Receipt.RefusalReason);
        var invocation = Assert.Single(fixture.Operations.Load(fixture.GoalId.Value)
            .GetTask(fixture.GoalId, fixture.TaskId).WorkerBuildInvocations);
        Assert.True(invocation.CustodyReleased);
        var (phase, site) = Acceptance(fixture, run.Receipt.TreeDigest, "Debug", Sdk);
        await TreeBuildOutputReuse.TryRestoreAsync(phase, site);
        Assert.Equal(new TreeBuildOutputRestore(TreeBuildOutputRefusal.NotFound), phase.TreeOutputRestore);
        Assert.False(Directory.Exists(StoreRoot(fixture)));
    }

    private static async Task<(WorkerBuildResponse Response, BuildReceipt Receipt, int LaunchCount)> BuildAsync(
        WorkerBuildRequestFixture fixture, string[] projects, int compilerExit = 0,
        Func<string[], CancellationToken, Task<string?>>? probe = null, Func<string, TreeBuildOutputStore?>? resolveStore = null,
        bool seedStaleOutputs = false, WorkerBuildHostReference? reference = null,
        Action<ProcessStartInfo>? onSolutionBuild = null, int solutionExit = 0, Action? onCompleted = null,
        string requestKey = "publish-test")
    {
        var rows = new List<string>();
        var launches = 0;
        var host = new WorkerBuildRequestHost((reference ?? fixture.Reference) with { DeferWorkerSolutionPublication = false }, fixture.Time,
            observe: invocation =>
            {
                if (invocation.Observations.Last().Phase == WorkerBuildPhase.Completed && !invocation.CustodyReleased &&
                    invocation.StructuralCheck is null) onCompleted?.Invoke();
                if (!seedStaleOutputs || invocation.Phase != WorkerBuildPhase.BuildSlotAcquired) return;
                var bin = Path.Combine(DotnetBuildEnvironmentManager.GoalArtifactsPath(fixture.GoalId, fixture.Storage), "bin");
                Directory.CreateDirectory(bin);
                File.WriteAllText(Path.Combine(bin, "Stale.dll"), "from a previous build");
            }, storageRoot: fixture.Storage,
            launchOverride: (target, compiler) =>
            {
                launches++;
                if (Path.GetExtension(target) == ".sln")
                {
                    onSolutionBuild?.Invoke(compiler);
                    return FakeCompiler(compiler, solutionExit, "solution");
                }
                return FakeCompiler(compiler, compilerExit);
            },
            buildLedger: new BuildReceiptLedger((_, line) => rows.Add(line)),
            resolveOutputStore: reference is null ? resolveStore ?? (_ => new TreeBuildOutputStore(StoreRoot(fixture))) : null,
            runOutputIdentityProbe: probe ?? ((command, _) => Probe(command, Sdk)));
        using var current = Process.GetCurrentProcess();
        var response = await host.ExecuteAsync(new WorkerBuildRequest(1, requestKey, projects, "Debug"),
            WorkerBuildRequestChannel.ReadIdentity(current), fixture.Lifetime.Token);
        fixture.ApplyJournals();
        Assert.True(BuildReceipt.TryParse(Assert.Single(rows), out var receipt));
        var invocation = Assert.Single(fixture.Operations.Load(fixture.GoalId.Value)
            .GetTask(fixture.GoalId, fixture.TaskId).WorkerBuildInvocations, item => item.Id == response.InvocationId);
        Assert.Equal(invocation.TreeDigest, receipt!.TreeDigest);
        Assert.Equal("worker-check", receipt.Origin);
        return (response, receipt, launches);
    }

    private static ProcessStartInfo FakeCompiler(ProcessStartInfo compiler, int exit, string output = "worker")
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
            [IO.File]::WriteAllText([IO.Path]::Combine($bin, 'Feature.dll'), '{{output}} binary')
            [IO.File]::WriteAllText([IO.Path]::Combine($bin, 'Feature.pdb'), '{{output}} symbols')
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

    private static AcceptanceDotnetBuildPhaseHooks RestoreOnlyHooks(DotnetTestBuildPhase phase, BuildReceiptSite site) => new(
        (_, _, _, _) => throw new InvalidOperationException("Worker snapshot did not replace the acceptance build."),
        _ => phase.BuildEnvironment!, value => value,
        () => throw new InvalidOperationException("A restore hit must not access the base build cache."),
        (_, _) => throw new InvalidOperationException("A restore hit must not evaluate base build identity."),
        ReceiptSite: site);

    private static Task<string?> Probe(string[] command, string sdk, string solutionProject = Project)
    {
        if (command is ["sln", _, "list"])
            return Task.FromResult<string?>($"Project(s)\n----------\n{solutionProject.Replace('/', '\\')}");

        var configuration = Assert.Single(command, argument => argument.StartsWith("-p:Configuration=", StringComparison.Ordinal));
        const string artifactsProperty = "-p:ArtifactsPath=";
        var artifacts = command.FirstOrDefault(argument => argument.StartsWith(artifactsProperty, StringComparison.Ordinal));
        return Task.FromResult<string?>(JsonSerializer.Serialize(new
        {
            Properties = new
            {
                Configuration = configuration["-p:Configuration=".Length..],
                NETCoreSdkVersion = sdk,
                TargetPath = artifacts is null ? null : Path.Combine(artifacts[artifactsProperty.Length..], "bin", "Feature.dll")
            }
        }));
    }

    private static void SeedSolution(string root, string project = Project)
    {
        SeedManifest(root);
        WriteSolution(root, Solution, project);
    }

    private static void WriteSolution(string root, string solution, string project)
    {
        var path = Path.Combine(root, solution);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $$$"""
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "{{{Path.GetFileNameWithoutExtension(project)}}}", "{{{project.Replace('/', '\\')}}}", "{A8AD9F9A-0379-4E30-A6CD-81DE3651191D}"
            EndProject
            Global
            EndGlobal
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
