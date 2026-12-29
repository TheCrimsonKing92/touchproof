using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection("IsolatedProcessSpawningShardD")]
public sealed class WorkerBuildTreeOutputReuseTests(WorkerBuildTreeOutputReuseTests.SharedPublishedBuildFixture shared)
    : IClassFixture<WorkerBuildTreeOutputReuseTests.SharedPublishedBuildFixture>
{
    private const string Project = WorkerBuildRequestFixture.Project;
    private const string OtherProject = WorkerBuildRequestFixture.OtherProject;
    private const string Solution = "fixture.sln";

    public sealed class SharedPublishedBuildFixture : IAsyncLifetime
    {
        internal const string RequestKey = "publish";
        internal WorkerBuildRequestFixture Fixture { get; private set; } = null!;
        internal BuildReceipt Receipt { get; private set; } = null!;
        internal IReadOnlyList<string> Launches { get; private set; } = [];

        public async ValueTask InitializeAsync()
        {
            Fixture = CreateFixture();
            var run = await RunWorkerBuildAsync(Fixture, RequestKey, deferPublication: false);
            Assert.True(run.Response.Outcome == WorkerBuildOutcome.Success, run.Response.Diagnostic);
            Receipt = run.Receipt;
            Launches = run.Launches;
            AssertPublication();
        }

        internal void AssertPublication()
        {
            Assert.Equal(3, Launches.Count);
            Assert.Contains(Project, Launches);
            Assert.Contains(OtherProject, Launches);
            Assert.Equal(Solution, Path.GetFileName(Launches[^1]));
            Assert.Equal("miss", Receipt.Cache);
            Assert.Equal("published restore=not-found", Receipt.RefusalReason);
        }

        public ValueTask DisposeAsync()
        {
            Fixture?.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task TwoTargetWorkerBuild_DeferredPublicationLaunchesOnlyRequestedProjects()
    {
        using var fixture = CreateFixture();
        var run = await RunWorkerBuildAsync(fixture, "deferred", deferPublication: true);

        Assert.True(run.Response.Outcome == WorkerBuildOutcome.Success, run.Response.Diagnostic);
        Assert.Equal(0, run.Response.CompilerExitCode);
        Assert.Equal("Host observed all scoped compiler/build exits successfully.", run.Response.Diagnostic);
        Assert.Equal(2, run.Launches.Count);
        Assert.Contains(Project, run.Launches);
        Assert.Contains(OtherProject, run.Launches);
        Assert.Equal("miss", run.Receipt.Cache);
        Assert.Equal("deferred-to-consumer restore=not-found", run.Receipt.RefusalReason);

        var invocation = Assert.Single(fixture.ReadJournaledInvocations(), item => item.Id == run.Response.InvocationId);
        Assert.Equal(2, invocation.Observations.Count(item => item.Phase == WorkerBuildPhase.CompilerStarted));
        var bin = Path.Combine(DotnetBuildEnvironmentManager.GoalArtifactsPath(fixture.GoalId, fixture.Storage), "bin");
        Assert.NotEmpty(Directory.EnumerateFiles(bin, "Feature.dll", SearchOption.AllDirectories));
        Assert.NotEmpty(Directory.EnumerateFiles(bin, "Other.dll", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(TreeBuildOutputStore.StoreDirectory(fixture.Storage.RootPath)));
    }

    [Fact]
    public void TwoTargetWorkerBuild_PublicationNotDeferredBuildsSolutionLastAndPublishes()
    {
        shared.AssertPublication();

        var (manifest, _) = ReadManifest(shared.Fixture);
        Assert.Contains(manifest.Keys, path => Path.GetFileName(path) == "Feature.dll");
        Assert.Contains(manifest.Keys, path => Path.GetFileName(path) == "Other.dll");
    }

    [Fact]
    public void MinimalProjectDefinition_KeepsSdkFrameworkAndDefaultOutputLayout()
    {
        var fixture = shared.Fixture;
        var root = fixture.RepositoryRoot;
        var forbiddenElements = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "OutputPath", "OutDir", "BaseOutputPath", "IntermediateOutputPath", "BaseIntermediateOutputPath",
            "ArtifactsPath", "UseArtifactsOutput", "ArtifactsPivots", "ArtifactsProjectName",
            "AppendTargetFrameworkToOutputPath", "AppendRuntimeIdentifierToOutputPath",
            "TargetFrameworks", "RuntimeIdentifier", "RuntimeIdentifiers", "UseSharedCompilation", "CscToolPath",
            "CscToolExe", "DisableImplicitFrameworkReferences", "EnableDefaultCompileItems", "Target", "Import"
        };

        foreach (var project in new[] { Project, OtherProject })
        {
            var definition = ReadDefinition(project, WorkerBuildMinimalProjectDefinition.ProjectText);
            Assert.Equal("Microsoft.NET.Sdk", (string?)definition.Attribute("Sdk"));
            Assert.Equal("net10.0", Assert.Single(definition.Descendants("TargetFramework")).Value);
        }

        var properties = ReadDefinition("Directory.Build.props", WorkerBuildMinimalProjectDefinition.RepositoryPropertiesText);
        Assert.Equal("$(MSBuildThisFileDirectory)NuGet.Config", Assert.Single(properties.Descendants("RestoreConfigFile")).Value);

        var invocation = Assert.Single(fixture.ReadJournaledInvocations(),
            item => item.RequestKey == SharedPublishedBuildFixture.RequestKey);
        // The journal covers the two requested projects. Shared initialization checks the solution launch.
        Assert.Equal(2, invocation.Observations.Count(item => item.Phase == WorkerBuildPhase.CompilerStarted));
        Assert.NotEmpty(invocation.Children ?? []);
        fixture.AssertCompilerImages(invocation);

        var (manifest, _) = ReadManifest(fixture);
        Assert.Contains(Path.Combine("bin", "Feature", "debug", "Feature.dll"), manifest.Keys);
        Assert.Contains(Path.Combine("bin", "Other", "debug", "Other.dll"), manifest.Keys);

        XElement ReadDefinition(string relativePath, string expected)
        {
            var text = File.ReadAllText(Path.Combine(root, relativePath));
            Assert.Equal(expected, text);
            var definition = XElement.Parse(text);
            Assert.Equal("Project", definition.Name.LocalName);
            Assert.Null(definition.Attribute("InitialTargets"));
            Assert.Null(definition.Attribute("DefaultTargets"));
            Assert.DoesNotContain(definition.Descendants(), element => forbiddenElements.Contains(element.Name.LocalName));
            return definition;
        }
    }

    [Fact]
    public async Task TwoTargetWorkerBuild_ProjectFailureMatchesAcrossDeferralSetting()
    {
        using var legacyFixture = CreateFixture(compilerFailure: true);
        using var deferredFixture = CreateFixture(compilerFailure: true);
        var legacy = await RunWorkerBuildAsync(legacyFixture, "failure", deferPublication: false);
        var deferred = await RunWorkerBuildAsync(deferredFixture, "failure", deferPublication: true);

        Assert.Equal(WorkerBuildOutcome.CompilerFailure, legacy.Response.Outcome);
        Assert.Equal(1, legacy.Response.CompilerExitCode);
        Assert.Equal(Expected(legacyFixture, legacy.Response), legacy.Response.Diagnostic);
        Assert.Equal(Project, Assert.Single(legacy.Launches));
        Assert.Equal("skipped-compiler-failed restore=not-found", legacy.Receipt.RefusalReason);
        Assert.Equal(legacy.Response.Outcome, deferred.Response.Outcome);
        Assert.Equal(legacy.Response.CompilerExitCode, deferred.Response.CompilerExitCode);
        Assert.Equal(Expected(deferredFixture, deferred.Response), deferred.Response.Diagnostic);
        Assert.Equal(legacy.Response.Diagnostic.Replace(legacyFixture.Root, "<root>").Split(Environment.NewLine).SkipLast(1),
            deferred.Response.Diagnostic.Replace(deferredFixture.Root, "<root>").Split(Environment.NewLine).SkipLast(1));
        Assert.Equal(Project, Assert.Single(deferred.Launches));
        Assert.Equal(legacy.Receipt.RefusalReason, deferred.Receipt.RefusalReason);

        static string Expected(WorkerBuildRequestFixture fixture, WorkerBuildResponse response)
        {
            var directory = fixture.InvocationLogDirectory(response.InvocationId);
            var stdout = Path.Combine(directory, "0.out.log");
            var stderr = Path.Combine(directory, "0.err.log");
            var errors = WorkerBuildLogErrorReader.Read([stdout, stderr]);
            Assert.NotNull(errors);
            return "Host observed compiler/build exit failure." + Environment.NewLine +
                errors.Format(10) + Environment.NewLine + $"worker build logs: stdout={stdout}; stderr={stderr}";
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CacheHit_RestoresWithoutCompilerUnderEitherDeferralSetting(bool deferPublication)
    {
        var fixture = shared.Fixture;
        var published = shared.Receipt;
        var (_, outputs) = ReadManifest(fixture);

        var key = deferPublication ? "restore-deferred" : "restore-published";
        var run = await RunWorkerBuildAsync(fixture, key, deferPublication);

        Assert.True(run.Response.Outcome == WorkerBuildOutcome.Success, run.Response.Diagnostic);
        Assert.Empty(run.Launches);
        Assert.Equal("hit", run.Receipt.Cache);
        Assert.Equal("skipped-already-stored", run.Receipt.RefusalReason);
        Assert.Equal(0d, run.Receipt.CpuMs);
        var invocation = Assert.Single(fixture.ReadJournaledInvocations(), item => item.Id == run.Response.InvocationId);
        Assert.DoesNotContain(invocation.Observations, item => item.Phase == WorkerBuildPhase.CompilerStarted);
        Assert.Equal(new WorkerBuildRestoredEntry(published.TreeDigest, Path.GetFileName(Path.GetDirectoryName(outputs))!),
            invocation.TryGetRestoredEntry());
    }

    [Fact]
    public void Enrollment_CarriesDeferralSettingFromConductorPolicy()
    {
        using var fixture = new WorkerBuildRequestFixture(managedHost: true, compilerMode: WorkerBuildRequestFixture.CompilerMode.Real);
        Assert.True(fixture.Reference.DeferWorkerSolutionPublication);
        var workspace = OrchestratorWorkspace.ForProject("fixture", fixture.RepositoryRoot, dataRootDirectory: fixture.Root)
            with { SqliteStatePath = fixture.StatePath };
        Directory.CreateDirectory(workspace.OrchestratorDirectory);
        var policyPath = Path.Combine(workspace.OrchestratorDirectory, "conductor-policy.json");
        const string setting = "deferWorkerSolutionPublication";
        var policy = ConductorAutonomyPolicy.Conservative;
        var omitted = JsonNode.Parse(policy.ToJson())!.AsObject();
        omitted.Remove(setting);
        File.WriteAllText(policyPath, omitted.ToJsonString());
        var operations = WorkerBuildInvocationOperations.ForWorkspace(
            workspace, OrchestratorHome.ForInstallRoot(AppContext.BaseDirectory), fixture.Storage);

        Assert.True(operations.Prepare(fixture.Kernel, fixture.GoalId, fixture.TaskId).DeferWorkerSolutionPublication);
        File.WriteAllText(policyPath, (policy with { DeferWorkerSolutionPublication = false }).ToJson());
        var disabled = operations.Prepare(fixture.Kernel, fixture.GoalId, fixture.TaskId);
        Assert.False(disabled.DeferWorkerSolutionPublication);

        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var reference = JsonSerializer.SerializeToNode(disabled, jsonOptions)!.AsObject();
        Assert.False(reference.Deserialize<WorkerBuildHostReference>(jsonOptions)!.DeferWorkerSolutionPublication);
        Assert.True(reference.Remove(setting));
        Assert.True(reference.Deserialize<WorkerBuildHostReference>(jsonOptions)!.DeferWorkerSolutionPublication);
    }

    [Fact]
    public async Task TwoTargetWorkerBuild_PreReviewRestoresManifestBytesWithoutLaunchingBuild()
    {
        var fixture = shared.Fixture;
        var worker = shared.Receipt;
        var (manifest, outputs) = ReadManifest(fixture);
        Assert.Contains(manifest.Keys, path => Path.GetFileName(path) == "Feature.dll");
        Assert.Contains(manifest.Keys, path => Path.GetFileName(path) == "Other.dll");

        var preReview = await BuildForPreReviewAsync(fixture, worker.TreeDigest, "Debug", "hit", expectHit: true);

        Assert.Equal("hit", preReview.Receipt.Cache);
        Assert.Equal("pre-review-evidence", preReview.Receipt.Origin);
        Assert.Equal(worker.TreeDigest, preReview.Receipt.TreeDigest);
        Assert.Equal(0, preReview.Launches);
        var ownerMarker = Path.Combine(preReview.Artifacts, DotnetBuildEnvironmentManager.ArtifactsOwnerFileName);
        Assert.True(File.Exists(ownerMarker));
        var restored = Directory.GetFiles(preReview.Artifacts, "*", SearchOption.AllDirectories)
            .Where(path => !string.Equals(path, ownerMarker, StringComparison.Ordinal))
            .ToDictionary(path => Path.GetRelativePath(preReview.Artifacts, path), HashFile, StringComparer.Ordinal);
        Assert.Equal(manifest.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            restored.OrderBy(pair => pair.Key, StringComparer.Ordinal));

        var repeat = await BuildWithWorkerAsync(fixture, "repeat", expectedLaunches: 0);
        Assert.Equal("hit", repeat.Cache);
        Assert.Equal(0d, repeat.CpuMs);
        Assert.Equal(WorkerBuildOutputPublication.SkippedAlreadyStored, repeat.RefusalReason);
        var invocation = Assert.Single(fixture.ReadJournaledInvocations(), item => item.RequestKey == "repeat");
        invocation.RequireValid();
        Assert.Equal(WorkerBuildOutcome.Success, invocation.Outcome);
        Assert.Empty(invocation.Children ?? []);
        Assert.Null(invocation.CompilerExitCode);
        Assert.DoesNotContain(invocation.Observations, item => item.Phase == WorkerBuildPhase.CompilerStarted);
        Assert.Equal(new WorkerBuildRestoredEntry(worker.TreeDigest, Path.GetFileName(Path.GetDirectoryName(outputs))!),
            invocation.TryGetRestoredEntry());
        var applied = Assert.Single(fixture.Operations.Load(fixture.GoalId.Value).GetTask(fixture.GoalId, fixture.TaskId)
            .WorkerBuildInvocations, item => item.Id == invocation.Id);
        Assert.True(WorkerBuildInvocationJournal.SameValue(invocation, applied));
    }

    [Theory]
    [InlineData(true, "Debug", "not-found")]
    [InlineData(false, "Release", "identity-differs")]
    public async Task PreReview_DifferentTreeOrConfigurationMissesAndBuilds(bool changeTree, string configuration, string reason)
    {
        using var fixture = CreateFixture();
        var worker = await BuildWithWorkerAsync(fixture, "publish");
        if (changeTree)
            File.AppendAllText(Path.Combine(fixture.RepositoryRoot, WorkerBuildRequestFixture.Source), "\npublic sealed class NewCandidate { }");
        var digest = ReadTree(fixture);
        Assert.Equal(changeTree, worker.TreeDigest != digest);

        var preReview = await BuildForPreReviewAsync(fixture, digest, configuration, "mismatch");

        Assert.Equal("miss", preReview.Receipt.Cache);
        Assert.Equal(reason, preReview.Receipt.RefusalReason);
        Assert.Equal(1, preReview.Launches);
        var repeat = await BuildWithWorkerAsync(fixture, "repeat", expectedLaunches: 0);
        Assert.Equal(digest, repeat.TreeDigest);
        Assert.Equal("hit", repeat.Cache);
    }

    [Fact]
    public async Task PreReview_StaleRequestedTreeMissesEvenWhenItHasAnEntry()
    {
        using var fixture = CreateFixture();
        var worker = await BuildWithWorkerAsync(fixture, "publish");
        File.AppendAllText(Path.Combine(fixture.RepositoryRoot, WorkerBuildRequestFixture.Source),
            "\npublic sealed class NewCandidate { }");
        Assert.NotEqual(worker.TreeDigest, ReadTree(fixture));

        var preReview = await BuildForPreReviewAsync(fixture, worker.TreeDigest, "Debug", "stale");

        Assert.Equal("miss", preReview.Receipt.Cache);
        Assert.Equal("not-attempted:live-tree-mismatch", preReview.Receipt.RefusalReason);
        Assert.Equal(1, preReview.Launches);
    }

    [Fact]
    public async Task PreReview_CorruptSnapshotMissesAndBuildsWithEmptyArtifacts()
    {
        using var fixture = CreateFixture();
        var worker = await BuildWithWorkerAsync(fixture, "publish");
        var (manifest, outputs) = ReadManifest(fixture);
        var assembly = manifest.Keys.First(path => Path.GetFileName(path) == "Other.dll");
        var damaged = Path.Combine(outputs, assembly);
        File.AppendAllText(damaged, "corrupted output");
        var corruptedHash = HashFile(damaged);
        Assert.NotEqual(manifest[assembly], corruptedHash);

        var preReview = await BuildForPreReviewAsync(fixture, worker.TreeDigest, "Debug", "corrupt");

        Assert.Equal("miss", preReview.Receipt.Cache);
        Assert.Equal("hash-mismatch", preReview.Receipt.RefusalReason);
        Assert.Equal(1, preReview.Launches);
        Assert.NotEqual(corruptedHash, HashFile(Path.Combine(preReview.Artifacts, assembly)));
        var repeat = await BuildWithWorkerAsync(fixture, "repeat-after-repair", expectedLaunches: 0);
        Assert.Equal("hit", repeat.Cache);
    }

    [Theory]
    [InlineData(false, "not-found")]
    [InlineData(true, "hash-mismatch")]
    public async Task Worker_ChangedTreeOrCorruptSnapshotMissesAndCompiles(bool corrupt, string reason)
    {
        using var fixture = CreateFixture();
        var worker = await BuildWithWorkerAsync(fixture, "publish");
        if (corrupt)
        {
            var (manifest, outputs) = ReadManifest(fixture);
            var assembly = manifest.Keys.First(path => Path.GetFileName(path) == "Other.dll");
            File.AppendAllText(Path.Combine(outputs, assembly), "corrupted output");
        }
        else
            File.AppendAllText(Path.Combine(fixture.RepositoryRoot, WorkerBuildRequestFixture.Source),
                "\npublic sealed class NewCandidate { }");

        var repeat = await BuildWithWorkerAsync(fixture, "repeat", expectedMiss: reason);

        Assert.Equal(corrupt, worker.TreeDigest == repeat.TreeDigest);
        var compiled = Assert.Single(fixture.ReadJournaledInvocations(), item => item.RequestKey == "repeat");
        Assert.Equal(2, compiled.Observations.Count(item => item.Phase == WorkerBuildPhase.CompilerStarted));
        Assert.Null(compiled.TryGetRestoredEntry());
    }

    [Fact]
    public async Task Worker_SolutionSnapshotWithoutOneWorkerTargetMissesAndCompiles()
    {
        using var fixture = CreateFixture(includeOtherInDebugBuild: false);
        var initial = await BuildWithWorkerAsync(fixture, "incomplete-publication",
            expectedPublication: WorkerBuildOutputPublication.SkippedAcceptanceTargetDiffers);
        Assert.False(Directory.Exists(TreeBuildOutputStore.StoreDirectory(fixture.Storage.RootPath)));
        var preReview = await BuildForPreReviewAsync(fixture, ReadTree(fixture), "Debug", "publish");
        Assert.Equal(1, preReview.Launches);
        Assert.Equal(initial.TreeDigest, preReview.Receipt.TreeDigest);
        var (files, _) = ReadManifest(fixture);
        Assert.DoesNotContain(files.Keys, path => Path.GetFileName(path) == "Other.dll");

        var worker = await BuildWithWorkerAsync(fixture, "incomplete", expectedLaunches: 2);

        Assert.Equal("miss", worker.Cache);
        Assert.Equal("skipped-acceptance-target-differs restore=not-attempted:target-outputs-missing", worker.RefusalReason);
        var invocation = Assert.Single(fixture.ReadJournaledInvocations(), item => item.RequestKey == "incomplete");
        Assert.Equal(2, invocation.Observations.Count(item => item.Phase == WorkerBuildPhase.CompilerStarted));
        Assert.Null(invocation.TryGetRestoredEntry());
    }

    [Fact]
    public void RequireValid_AcceptsRestoredSuccessWithoutCompilerEvidence()
    {
        var invocation = CreateSuccessfulRecord();
        var entry = new WorkerBuildRestoredEntry(invocation.TreeDigest, new string('a', 64));
        var restored = WithRestoredObservation(invocation, entry);

        restored.RequireValid();
        Assert.Equal(entry, restored.TryGetRestoredEntry());
        Assert.Throws<InvalidOperationException>(() => (restored with { Children = [invocation.Host] }).RequireValid());
        Assert.Throws<InvalidOperationException>(() => (restored with { CompilerExitCode = 0 }).RequireValid());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("missing-key")]
    [InlineData("missing-tree")]
    [InlineData("different-tree")]
    public void RequireValid_RejectsRestoredSuccessWithoutMatchingEntry(string invalid)
    {
        var invocation = CreateSuccessfulRecord();
        var entry = new WorkerBuildRestoredEntry(invocation.TreeDigest, new string('a', 64));
        var restored = WithRestoredObservation(invocation, invalid switch
        {
            "missing" => null,
            "missing-key" => entry with { IdentityKey = "" },
            "missing-tree" => entry with { TreeDigest = "" },
            "different-tree" => entry with { TreeDigest = BuildReceipt.Digest(new string('b', 40)) },
            _ => throw new ArgumentOutOfRangeException(nameof(invalid))
        });

        Assert.Throws<InvalidOperationException>(restored.RequireValid);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void RequireValid_StillRejectsInvalidCompiledSuccess(bool hasChild, int exitCode)
    {
        var invocation = CreateSuccessfulRecord();
        var at = invocation.DispatchAt;
        var compiled = invocation with
        {
            Children = hasChild ? [invocation.Host] : [],
            CompilerExitCode = exitCode,
            Observations = hasChild
                ? [new(WorkerBuildPhase.CompilerStarted, at), new(WorkerBuildPhase.Completed, at)]
                : [new(WorkerBuildPhase.Completed, at)]
        };

        Assert.Throws<InvalidOperationException>(compiled.RequireValid);
    }

    private static WorkerBuildInvocation CreateSuccessfulRecord()
    {
        var at = DateTimeOffset.UnixEpoch;
        var process = new WorkerBuildProcess(1, at, "dotnet");
        return new("invocation", "request", "goal", "task", at, "dispatch", @"C:\fixture", BuildReceipt.Digest(new string('c', 40)),
            "scope", [Project], "Debug", at.AddMinutes(1), process, process, "admission", 1, 1,
            [new(WorkerBuildPhase.BuildSlotAcquired, at), new(WorkerBuildPhase.Completed, at)], Outcome: WorkerBuildOutcome.Success);
    }

    private static WorkerBuildInvocation WithRestoredObservation(WorkerBuildInvocation invocation, WorkerBuildRestoredEntry? entry) =>
        invocation with
        {
            Observations = [invocation.Observations[0], new(WorkerBuildPhase.OutputsRestored, invocation.DispatchAt, entry),
                invocation.Observations[^1]]
        };

    private static WorkerBuildRequestFixture CreateFixture(bool includeOtherInDebugBuild = true, bool compilerFailure = false) => new(
        extraProject: true, compilerFailure: compilerFailure, compilerMode: WorkerBuildRequestFixture.CompilerMode.Real, seedRepository: root =>
    {
        WorkerBuildMinimalProjectDefinition.Write(root);
        const string featureId = "{A8AD9F9A-0379-4E30-A6CD-81DE3651191D}";
        const string otherId = "{B8AD9F9A-0379-4E30-A6CD-81DE3651191D}";
        var otherDebugBuild = includeOtherInDebugBuild ? $"{otherId}.Debug|Any CPU.Build.0 = Debug|Any CPU" : "";
        File.WriteAllText(Path.Combine(root, Solution), $$"""
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Feature", "{{Project}}", "{{featureId}}"
            EndProject
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Other", "{{OtherProject}}", "{{otherId}}"
            EndProject
            Global
                GlobalSection(SolutionConfigurationPlatforms) = preSolution
                    Debug|Any CPU = Debug|Any CPU
                    Release|Any CPU = Release|Any CPU
                EndGlobalSection
                GlobalSection(ProjectConfigurationPlatforms) = postSolution
                    {{featureId}}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
                    {{featureId}}.Debug|Any CPU.Build.0 = Debug|Any CPU
                    {{featureId}}.Release|Any CPU.ActiveCfg = Release|Any CPU
                    {{featureId}}.Release|Any CPU.Build.0 = Release|Any CPU
                    {{otherId}}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
                    {{otherDebugBuild}}
                    {{otherId}}.Release|Any CPU.ActiveCfg = Release|Any CPU
                    {{otherId}}.Release|Any CPU.Build.0 = Release|Any CPU
                EndGlobalSection
            EndGlobal
            """);
        Directory.CreateDirectory(Path.Combine(root, "config"));
        File.WriteAllText(Path.Combine(root, "config", "acceptance-manifest.json"), $$"""
            {"checks":[{"type":"dotnet-test","project":"{{Solution}}","arguments":["--configuration","Debug"]}]}
            """);
    });

    private static async Task<BuildReceipt> BuildWithWorkerAsync(WorkerBuildRequestFixture fixture, string key,
        int expectedLaunches = 3, string expectedMiss = "not-found", string expectedPublication = WorkerBuildOutputPublication.Published)
    {
        var (response, receipt, launches) = await RunWorkerBuildAsync(fixture, key, deferPublication: false);
        Assert.True(response.Outcome == WorkerBuildOutcome.Success, response.Diagnostic);
        Assert.Equal(expectedLaunches, launches.Count);
        if (expectedLaunches != 0)
        {
            Assert.Contains(Project, launches);
            Assert.Contains(OtherProject, launches);
        }
        if (expectedLaunches == 3)
        {
            Assert.Equal(Solution, Path.GetFileName(launches[^1]));
            Assert.Equal("miss", receipt.Cache);
            Assert.Equal($"{expectedPublication} restore={expectedMiss}", receipt.RefusalReason);
        }
        return receipt;
    }

    private static async Task<(WorkerBuildResponse Response, BuildReceipt Receipt, IReadOnlyList<string> Launches)> RunWorkerBuildAsync(
        WorkerBuildRequestFixture fixture, string key, bool deferPublication)
    {
        var rows = new List<string>();
        var launches = new List<string>();
        var host = new WorkerBuildRequestHost(fixture.Reference with { DeferWorkerSolutionPublication = deferPublication }, fixture.Time,
            storageRoot: fixture.Storage, buildLedger: new BuildReceiptLedger((_, line) => rows.Add(line)),
            launchOverride: (target, start) => { launches.Add(target); return start; });
        using var process = Process.GetCurrentProcess();
        var response = await host.ExecuteAsync(new WorkerBuildRequest(1, key, [Project, OtherProject], "Debug"),
            WorkerBuildRequestChannel.ReadIdentity(process), fixture.Lifetime.Token);
        fixture.ApplyJournals();

        Assert.True(BuildReceipt.TryParse(Assert.Single(rows), out var receipt));
        return (response, receipt!, launches);
    }

    private static async Task<(BuildReceipt Receipt, int Launches, string Artifacts)> BuildForPreReviewAsync(
        WorkerBuildRequestFixture fixture, string digest, string configuration, string name, bool expectHit = false)
    {
        var root = fixture.RepositoryRoot;
        var phase = AcceptanceDotnetBuildPhase.WithoutAnalyzers(AcceptanceDotnetBuildPhase.Create(root,
            [new GoalAcceptanceVerifier.AcceptanceManifestCheck { Type = "dotnet-test", Project = Solution,
                Arguments = ["--configuration", configuration] }],
            changedFiles: null, PolicyShardPlan.NotApplicable("focused evidence"), _ => null));
        var artifacts = Path.Combine(fixture.Root, name);
        var environment = DotnetBuildEnvironmentManager.CreateAttempt(fixture.GoalId, name,
            storageRoot: fixture.Storage, repositoryRoot: root).DeriveArtifactsPath(artifacts);
        var rows = new List<string>();
        var launches = 0;
        var treeSha = digest[(WorktreeTreeDigest.Algorithm.Length + 1)..];
        await using var context = new AcceptanceFocusedVerificationOwner(
            new AcceptanceFocusedVerificationIdentity(name, fixture.GoalId.Value, root, "fixture-candidate",
                Path.Combine(fixture.Root, name + "-results"), SlotIndex: null, TreeRevision: treeSha),
            new AcceptanceGateEngineSettings(), fixture.Lifetime.Token);
        var site = BuildReceiptSite.Create(context, root, fixture.GoalId.Value, fixture.Storage) with
        {
            Ledger = new BuildReceiptLedger((_, line) => rows.Add(line))
        };
        var hooks = new AcceptanceDotnetBuildPhaseHooks(async (arguments, _, _, _) =>
        {
            launches++;
            Assert.False(expectHit, "Pre-review launched a build after an expected restore hit.");
            Assert.False(Directory.Exists(artifacts) && Directory.EnumerateFileSystemEntries(artifacts).Any(),
                "The fallback build received files from a refused snapshot.");
            var start = WorkerBuildRequestHost.BuildStartInfo(root, Solution, configuration, environment.Arguments, fixture.Root);
            start.ArgumentList.Clear();
            foreach (var argument in AcceptanceCheckCommandBuilder.WithBuildEnvironmentArguments(arguments, environment).Skip(1))
                start.ArgumentList.Add(argument);
            var stdout = Path.Combine(fixture.Root, name + ".out.log");
            var stderr = Path.Combine(fixture.Root, name + ".err.log");
            using var child = OwnedProcessGroup.StartSuspendedContainedWithFileCapture(start, stdout, stderr);
            child.Resume();
            await child.WaitForOwnedExitAsync(fixture.Lifetime.Token).WaitAsync(TimeSpan.FromMinutes(4));
            var exit = child.TryReadOwnedExitCode();
            Assert.True(exit == 0, File.ReadAllText(stdout) + Environment.NewLine + File.ReadAllText(stderr));
            return (new AcceptanceCheckResult("build", true, 0, null, artifacts), false);
        }, _ => environment, value => value, () => throw new InvalidOperationException("Unexpected base cache access."),
            (_, _) => throw new InvalidOperationException("Unexpected base cache identity probe."), ReceiptSite: site);

        var result = await AcceptanceDotnetBuildPhase.EnsureAsync(phase, "pre-review-evidence", hooks);

        Assert.True(result.Run.Result.Passed);
        Assert.True(BuildReceipt.TryParse(Assert.Single(rows), out var receipt));
        return (receipt!, launches, artifacts);
    }

    private static string ReadTree(WorkerBuildRequestFixture fixture)
    {
        Assert.True(WorktreeTreeDigest.TryCompute(fixture.RepositoryRoot, out var digest, out var reason), reason);
        return digest;
    }

    private static (Dictionary<string, string> Files, string Outputs) ReadManifest(WorkerBuildRequestFixture fixture)
    {
        var store = TreeBuildOutputStore.StoreDirectory(fixture.Storage.RootPath);
        var manifest = Assert.Single(Directory.GetFiles(store, "manifest.json", SearchOption.AllDirectories));
        using var json = JsonDocument.Parse(File.ReadAllText(manifest));
        var files = json.RootElement.GetProperty("files").Deserialize<Dictionary<string, string>>()!;
        return (files, Path.Combine(Path.GetDirectoryName(manifest)!, "outputs"));
    }

    private static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
