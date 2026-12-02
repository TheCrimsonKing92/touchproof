using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

// Parallel-safe: each case owns its filesystem and the labeler override is AsyncLocal.
public sealed class AcceptanceGateLaunchIntegrityTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("gate-launch-il-").FullName;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RestoreInheritsStagingLabelAndLaunchRequiresMedium(bool replace, bool prepareStaged)
    {
        AcceptanceGateIntegrityTestSupport.RequireWindows();
        var labels = new IcaclsIntegrityLabeler();
        Assert.True(labels.SetIntegrity(root, "(OI)(CI)L", recursive: false));
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        WriteOutput(source, "bin", "probe.exe");

        var environment = CreateEnvironment();
        var bin = Directory.CreateDirectory(Path.Combine(environment.ArtifactsPath, "bin")).FullName;
        Assert.True(labels.SetIntegrity(bin, "(OI)(CI)M", recursive: false));
        await using var owner = CreateOwner();
        owner.PrepareBuildArtifactIntegrity(environment.ArtifactsPath);
        Assert.True(labels.Query(bin) is { Medium: true, Inheritable: true, Low: false });
        var executable = Path.Combine(bin, "probe.exe");
        if (replace)
        {
            File.WriteAllText(executable, "old output");
            Assert.True(labels.Query(executable).Medium);
        }

        File.WriteAllText(Path.Combine(environment.ArtifactsPath, DotnetBuildEnvironmentManager.ArtifactsOwnerFileName),
            JsonSerializer.Serialize(new { ownerToken = environment.SlotOwnerToken }));
        const string tree = "wbc1:git-tree:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var identity = new TreeBuildOutputIdentity(["dotnet", "build", "fixture.csproj"],
            "Debug", "10.0.103", "Windows", "X64");
        var store = new TreeBuildOutputStore(Path.Combine(root, "store"));
        var token = TestContext.Current.CancellationToken;
        Assert.True(store.Publish(tree, identity, source, token));

        var restore = store.TryRestore(tree, identity, environment.ArtifactsPath, token,
            prepareStaged ? staged => TreeBuildOutputReuse.PrepareProductionTarget(environment, staged, custody: null) : null);
        Assert.True(restore.Hit, restore.ReceiptReason);
        Assert.True(labels.Query(bin) is { Medium: true, Inheritable: true, Low: false });
        var installed = labels.Query(executable);
        Assert.Equal(!prepareStaged, installed.Low);
        Assert.Equal(prepareStaged, installed.Medium);
        Assert.Equal("fixture output", File.ReadAllText(executable));

        var launches = 0;
        var verifier = WithRunner(owner, () =>
        {
            launches++;
            Assert.True(labels.Query(executable) is { Medium: true, Low: false });
        });
        await RunManagedCheckAsync(verifier, environment);
        Assert.Equal(1, launches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrepairableFileNamesPathAndRefusesLaunch(bool reportRepairSuccess)
    {
        var environment = CreateEnvironment();
        var labels = new RecordingLabeler();
        using var labelOverride = AcceptanceGateIntegrityNormalizer.PushIntegrityLabelerForTests(labels);
        await using var owner = CreateOwner();
        owner.PrepareBuildArtifactIntegrity(environment.ArtifactsPath);
        var executable = WriteOutput(environment.ArtifactsPath, "bin", "unrepairable.exe");
        labels.UnrepairablePath = executable;
        labels.ReportRepairSuccess = reportRepairSuccess;
        var launches = 0;
        var verifier = WithRunner(owner, () => launches++);

        var error = await Assert.ThrowsAsync<AcceptanceGateIntegrityPreparationException>(
            () => RunManagedCheckAsync(verifier, environment));
        Assert.Contains(executable, error.Message);
        Assert.Contains(executable, labels.Relabels);
        Assert.Equal(0, launches);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(2)] // ERROR_FILE_NOT_FOUND
    [InlineData(3)] // ERROR_PATH_NOT_FOUND
    public void VanishedFileBetweenEnumerationAndQueryIsSkipped(int? nativeQueryError)
    {
        var first = WriteOutput(root, "bin", "first.txt");
        var second = WriteOutput(root, "bin", "second.txt");
        string? vanished = null;
        var labels = new RecordingLabeler
        {
            QueryOverride = (path, state) =>
            {
                if (vanished is not null || (path != first && path != second))
                    return state;

                Assert.True(state.Exists);
                File.Delete(path);
                vanished = path;
                return state with { Exists = false, NativeQueryError = nativeQueryError };
            }
        };
        using var labelOverride = AcceptanceGateIntegrityNormalizer.PushIntegrityLabelerForTests(labels);

        AcceptanceGateLaunchIntegrityVerifier.Verify(root, null, null);

        Assert.NotNull(vanished);
        Assert.Contains(vanished, labels.Queries);
        Assert.False(File.Exists(vanished));
        Assert.DoesNotContain(vanished, labels.Relabels);
        var kept = vanished == first ? second : first;
        Assert.Contains(kept, labels.Relabels);
    }

    [Fact]
    public void VanishedDirectoryBeforeEnumerationIsSkipped()
    {
        var inner = WriteOutput(root, "doomed", "inner.txt");
        var doomed = Path.GetDirectoryName(inner)!;
        var labels = new RecordingLabeler
        {
            QueryOverride = (path, state) =>
            {
                if (path == doomed)
                {
                    Assert.True(state is { Exists: true, Medium: true, Inheritable: true, Low: false });
                    Directory.Delete(doomed, recursive: true);
                }

                return state;
            }
        };
        labels.SetIntegrity(doomed, "(OI)(CI)M", recursive: false);
        using var labelOverride = AcceptanceGateIntegrityNormalizer.PushIntegrityLabelerForTests(labels);

        AcceptanceGateLaunchIntegrityVerifier.Verify(root, null, null);

        Assert.Contains(doomed, labels.Queries);
        Assert.False(Directory.Exists(doomed));
        Assert.DoesNotContain(inner, labels.Queries);
    }

    [Fact]
    public void MissingLabelForEntryStillOnDiskNamesPath()
    {
        var file = WriteOutput(root, "bin", "missing-label.txt");
        var labels = new RecordingLabeler
        {
            QueryOverride = (path, state) => path == file ? state with { Exists = false } : state
        };
        using var labelOverride = AcceptanceGateIntegrityNormalizer.PushIntegrityLabelerForTests(labels);

        var error = Assert.Throws<AcceptanceGateIntegrityPreparationException>(
            () => AcceptanceGateLaunchIntegrityVerifier.Verify(root, null, null));

        Assert.Contains(file, error.Message);
        Assert.True(File.Exists(file));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativeQueryErrorForEntryOnDiskNamesPath(bool reportedExists)
    {
        var file = WriteOutput(root, "bin", "query-error.txt");
        var labels = new RecordingLabeler
        {
            QueryOverride = (path, state) => path == file
                ? state with { Exists = reportedExists, NativeQueryError = 5 }
                : state
        };
        using var labelOverride = AcceptanceGateIntegrityNormalizer.PushIntegrityLabelerForTests(labels);

        var error = Assert.Throws<AcceptanceGateIntegrityPreparationException>(
            () => AcceptanceGateLaunchIntegrityVerifier.Verify(root, null, null));

        Assert.Contains(file, error.Message);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task NextManagedLaunchRepairsLateFileWithOneRootPreparation()
    {
        var environment = CreateEnvironment();
        var labels = new RecordingLabeler();
        using var labelOverride = AcceptanceGateIntegrityNormalizer.PushIntegrityLabelerForTests(labels);
        await using var owner = CreateOwner();
        string? lateFile = null;
        var launches = 0;
        var verifier = WithRunner(owner, () =>
        {
            launches++;
            if (lateFile is not null)
                Assert.True(labels.Query(lateFile).Medium);
        });

        await RunManagedCheckAsync(verifier, environment);
        lateFile = WriteOutput(environment.ArtifactsPath, "bin", "late.exe");
        Assert.True(labels.Query(lateFile).Low);
        await RunManagedCheckAsync(verifier, environment);

        Assert.Equal(2, launches);
        Assert.Single(labels.Relabels, path => path == environment.ArtifactsPath);
    }

    [Fact]
    public async Task SharedPreparationRepairsLateFileOutsideBin()
    {
        var environment = CreateEnvironment();
        var labels = new RecordingLabeler();
        using var labelOverride = AcceptanceGateIntegrityNormalizer.PushIntegrityLabelerForTests(labels);
        await using var owner = CreateOwner();
        owner.PrepareBuildArtifactIntegrity(environment.ArtifactsPath);
        var lateFile = WriteOutput(environment.ArtifactsPath, "obj", "late.dll");
        Assert.True(labels.Query(lateFile).Low);

        AcceptanceGateIntegrityNormalizer.PrepareBuildArtifacts(environment, owner);

        Assert.True(labels.Query(lateFile).Medium);
        Assert.Single(labels.Relabels, path => path == environment.ArtifactsPath);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task MtpLaunchRefusesSelectedNestedJunctionAndSkipsUnrelatedJunction(
        bool selectLinkedImage, bool focused)
    {
        AcceptanceGateIntegrityTestSupport.RequireWindows();
        var environment = CreateEnvironment();
        var labels = new RecordingLabeler();
        using var labelOverride = AcceptanceGateIntegrityNormalizer.PushIntegrityLabelerForTests(labels);
        const string project = "fixture.csproj";
        var invocation = new AcceptanceMtpInvocation
        {
            Project = project,
            ExecutablePathTemplate = selectLinkedImage
                ? "bin/linked/debug/fixture{executableExtension}"
                : "bin/local/debug/fixture{executableExtension}",
            Arguments = ["{executable}"]
        };
        await using var owner = CreateOwner(new AcceptanceGateEngineSettings { MtpInvocations = [invocation] });
        owner.PrepareBuildArtifactIntegrity(environment.ArtifactsPath);

        var bin = Directory.CreateDirectory(Path.Combine(environment.ArtifactsPath, "bin"));
        var link = Path.Combine(bin.FullName, "linked");
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
        var outsideImage = WriteOutput(outside, "debug", "fixture.dll");
        var linkedImage = Path.Combine(link, "debug", "fixture.dll");
        if (!selectLinkedImage)
            WriteOutput(bin.FullName, Path.Combine("local", "debug"), "fixture.dll");

        var cancellationToken = TestContext.Current.CancellationToken;
        try
        {
            await CreateJunctionAsync(link, outside, cancellationToken);
            Assert.True(File.Exists(linkedImage));

            var launches = 0;
            var verifier = WithRunner(owner, () =>
            {
                launches++;
                Assert.True(labels.Query(invocation.ResolveManagedAssemblyPath(environment)).Medium);
            });
            var check = new Check { Name = "fixture MTP", Project = project, IsFocusedEvidenceSelection = focused };
            Task<(AcceptanceCheckResult Result, bool Retried)> RunCheckAsync() =>
                verifier.RunManagedMtpExecutableCheckCoreAsync(check, root, null, null, null, environment,
                    "fixture-mtp", cancellationToken);

            if (selectLinkedImage)
            {
                var error = await Assert.ThrowsAsync<AcceptanceGateIntegrityPreparationException>(RunCheckAsync);
                Assert.Contains(link, error.Message);
                Assert.Equal(0, launches);
            }
            else
            {
                await RunCheckAsync();
                Assert.Equal(1, launches);
            }

            Assert.DoesNotContain(labels.Queries, path => path == linkedImage || path == outsideImage);
        }
        finally
        {
            if (new DirectoryInfo(link).LinkTarget is not null)
                Directory.Delete(link);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VstestNoBuild_RefusesSelectedJunctionAndSkipsUnrelatedJunction(bool selectLinkedOutput)
    {
        AcceptanceGateIntegrityTestSupport.RequireWindows();
        var environment = CreateEnvironment();
        var labels = new RecordingLabeler();
        using var labelOverride = AcceptanceGateIntegrityNormalizer.PushIntegrityLabelerForTests(labels);
        await using var owner = CreateOwner();
        owner.PrepareBuildArtifactIntegrity(environment.ArtifactsPath);

        const string assembly = "fixture";
        const string project = assembly + ".csproj";
        var outside = VstestCompleteOutputFixture.Create(Path.Combine(root, "outside"), assembly);
        var projectRoot = Directory.CreateDirectory(Path.Combine(environment.ArtifactsPath, "bin", assembly)).FullName;
        var link = Path.Combine(projectRoot, selectLinkedOutput ? "debug" : "release");
        if (!selectLinkedOutput)
            VstestCompleteOutputFixture.Create(environment.ArtifactsPath, assembly);

        var cancellationToken = TestContext.Current.CancellationToken;
        try
        {
            await CreateJunctionAsync(link, outside, cancellationToken);
            var check = new Check { Name = "fixture VSTest", Project = project };
            string[] arguments = ["dotnet", "test", project, "--no-build", "--configuration", "Debug"];
            var buildResult = new AcceptanceCheckResult("build", true, 0, null, environment.ArtifactsPath);
            Assert.Null(VstestOutputCompletenessProbe.BeforeNoBuildRun(check, arguments, environment, buildResult, false));

            var launches = 0;
            var verifier = WithRunner(owner, () => launches++);
            Task<GoalAcceptanceVerifier.CommandResult> RunCheckAsync() =>
                verifier.RunManagedDotnetCommandAsync(check, arguments, environment, root, null, null,
                    TimeSpan.FromMinutes(1), cancellationToken);

            if (selectLinkedOutput)
            {
                var error = await Assert.ThrowsAsync<AcceptanceGateIntegrityPreparationException>(RunCheckAsync);
                Assert.Contains(link, error.Message);
                Assert.Equal(0, launches);
            }
            else
            {
                await RunCheckAsync();
                Assert.Equal(1, launches);
            }

            Assert.DoesNotContain(labels.Queries, path => Path.GetDirectoryName(path) == link ||
                Path.GetDirectoryName(path) == outside);
        }
        finally
        {
            if (new DirectoryInfo(link).LinkTarget is not null)
                Directory.Delete(link);
        }
    }

    [Theory]
    [InlineData("bin", "fixture/debug", true)]
    [InlineData("bin/fixture/debug", "", true)]
    [InlineData("bin-logs/fixture/debug", "", false)]
    public async Task VstestSolutionNoBuildRefusesJunctionInBinAndSkipsOtherJunctions(
        string linkPath, string outputSubdirectory, bool linkIsInBin)
    {
        AcceptanceGateIntegrityTestSupport.RequireWindows();
        var environment = CreateEnvironment();
        var labels = new RecordingLabeler();
        using var labelOverride = AcceptanceGateIntegrityNormalizer.PushIntegrityLabelerForTests(labels);
        await using var owner = CreateOwner();
        owner.PrepareBuildArtifactIntegrity(environment.ArtifactsPath);

        const string solution = "fixture.slnx";
        File.WriteAllText(Path.Combine(root, solution), "<Solution><Project Path=\"fixture.csproj\" /></Solution>");
        File.WriteAllText(Path.Combine(root, "fixture.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
        var link = Path.GetFullPath(Path.Combine(environment.ArtifactsPath, linkPath));
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var outside = Path.Combine(root, "outside");
        var outsideImage = WriteOutput(outside, outputSubdirectory, "fixture.dll");
        var linkedImage = Path.GetFullPath(Path.Combine(link, outputSubdirectory, "fixture.dll"));
        var localImage = linkIsInBin ? null : Path.Combine(
            VstestCompleteOutputFixture.Create(environment.ArtifactsPath, "fixture"), "fixture.dll");

        var cancellationToken = TestContext.Current.CancellationToken;
        try
        {
            await CreateJunctionAsync(link, outside, cancellationToken);
            Assert.True(File.Exists(linkedImage));

            var check = new Check { Name = "fixture solution VSTest", Project = solution };
            var arguments = AcceptanceCheckCommandBuilder.BuildDotnetTestArguments(check, noBuild: true);
            var launches = 0;
            var verifier = WithRunner(owner, () =>
            {
                launches++;
                if (localImage is not null)
                {
                    Assert.Contains(localImage, labels.Queries);
                    Assert.True(labels.Query(localImage).Medium);
                }
            });
            Task<GoalAcceptanceVerifier.CommandResult> RunCheckAsync() =>
                verifier.RunManagedDotnetCommandAsync(check, arguments, environment, root, null, null,
                    TimeSpan.FromMinutes(1), cancellationToken);

            if (linkIsInBin)
            {
                var error = await Assert.ThrowsAsync<AcceptanceGateIntegrityPreparationException>(RunCheckAsync);
                Assert.Contains(link, error.Message);
                Assert.Equal(0, launches);
            }
            else
            {
                await RunCheckAsync();
                Assert.Equal(1, launches);
            }

            Assert.DoesNotContain(linkedImage, labels.Queries);
            Assert.DoesNotContain(outsideImage, labels.Queries);
        }
        finally
        {
            if (new DirectoryInfo(link).LinkTarget is not null)
                Directory.Delete(link);
        }
    }

    private async Task CreateJunctionAsync(string link, string target, CancellationToken cancellationToken)
    {
        var created = await WorkerProcessRunner.RunBufferedAsync(new(
            $"New-Item -ItemType Junction -Path '{link.Replace("'", "''")}' -Target '{target.Replace("'", "''")}' | Out-Null",
            root, TimeSpan.FromSeconds(30)), cancellationToken);
        Assert.False(created.TimedOut);
        Assert.Equal(0, created.ExitCode);
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private DotnetBuildEnvironment CreateEnvironment()
    {
        var artifacts = Path.Combine(root, "artifacts");
        return new DotnetBuildEnvironment("fixture", root, artifacts, Path.Combine(root, "execution.lock"),
            ["--artifacts-path", artifacts], "fixture-owner");
    }

    private AcceptanceFocusedVerificationOwner CreateOwner(AcceptanceGateEngineSettings? settings = null) => new(
        new AcceptanceFocusedVerificationIdentity("fixture-focused", "fixture-goal", root,
            "fixture-candidate", Path.Combine(root, "focused"), SlotIndex: null), settings ?? new AcceptanceGateEngineSettings());

    private static GoalAcceptanceVerifier WithRunner(AcceptanceFocusedVerificationOwner owner, Action onLaunch) =>
        new(new GoalAcceptanceVerifier((_, _, _) =>
        {
            onLaunch();
            return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, ""));
        }), owner);

    private Task<GoalAcceptanceVerifier.CommandResult> RunManagedCheckAsync(
        GoalAcceptanceVerifier verifier, DotnetBuildEnvironment environment) =>
        verifier.RunManagedDotnetCommandAsync(Check.DefaultDotnetTest, ["dotnet", "test", "fixture.csproj"],
            environment, root, null, null, TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

    private static string WriteOutput(string artifacts, string directory, string name)
    {
        var outputDirectory = Directory.CreateDirectory(Path.Combine(artifacts, directory));
        var file = Path.Combine(outputDirectory.FullName, name);
        File.WriteAllText(file, "fixture output");
        return file;
    }

    private sealed class RecordingLabeler : IWorkerIntegrityLabeler
    {
        internal List<string> Relabels { get; } = [];
        internal List<string> Queries { get; } = [];
        internal string? UnrepairablePath { get; set; }
        internal bool ReportRepairSuccess { get; set; }
        internal Func<string, IntegrityLabelState, IntegrityLabelState>? QueryOverride { get; set; }
        private readonly HashSet<string> medium = new();

        public bool SetIntegrity(string path, string level, bool recursive)
        {
            Relabels.Add(path);
            if (path == UnrepairablePath)
                return ReportRepairSuccess;

            medium.Add(path);
            return true;
        }

        public IntegrityLabelState Query(string path)
        {
            Queries.Add(path);
            var directory = Directory.Exists(path);
            var isMedium = medium.Contains(path);
            var state = new IntegrityLabelState(directory || File.Exists(path), Low: !isMedium,
                Inheritable: directory, Medium: isMedium);
            return QueryOverride?.Invoke(path, state) ?? state;
        }
    }
}
