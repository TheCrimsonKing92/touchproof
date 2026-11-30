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
    public async Task FocusedPreparationRepairsLateFileOutsideBin()
    {
        var environment = CreateEnvironment();
        var labels = new RecordingLabeler();
        using var labelOverride = AcceptanceGateIntegrityNormalizer.PushIntegrityLabelerForTests(labels);
        await using var owner = CreateOwner();
        owner.PrepareBuildArtifactIntegrity(environment.ArtifactsPath);
        var lateFile = WriteOutput(environment.ArtifactsPath, "obj", "late.dll");
        Assert.True(labels.Query(lateFile).Low);

        FocusedEvidenceArtifactPreparation.PrepareForLocalMtpLaunch(
            new Check { IsFocusedEvidenceSelection = true }, environment, owner);

        Assert.True(labels.Query(lateFile).Medium);
        Assert.Single(labels.Relabels, path => path == environment.ArtifactsPath);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private DotnetBuildEnvironment CreateEnvironment()
    {
        var artifacts = Path.Combine(root, "artifacts");
        return new DotnetBuildEnvironment("fixture", root, artifacts, Path.Combine(root, "execution.lock"),
            ["--artifacts-path", artifacts], "fixture-owner");
    }

    private AcceptanceFocusedVerificationOwner CreateOwner() => new(
        new AcceptanceFocusedVerificationIdentity("fixture-focused", "fixture-goal", root,
            "fixture-candidate", Path.Combine(root, "focused"), SlotIndex: null), new AcceptanceGateEngineSettings());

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
        internal string? UnrepairablePath { get; set; }
        internal bool ReportRepairSuccess { get; set; }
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
            var directory = Directory.Exists(path);
            var isMedium = medium.Contains(path);
            return new IntegrityLabelState(directory || File.Exists(path), Low: !isMedium,
                Inheritable: directory, Medium: isMedium);
        }
    }
}
