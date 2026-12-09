using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each test uses its own folders and an async-local integrity labeler.
public sealed class PreReviewRestoreCustodyTests : IDisposable
{
    private const string Tree = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Origin = "pre-review-evidence";
    private const string SlotOwnerToken = "fixture-owner";
    private static readonly TreeBuildOutputIdentity Identity =
        new(["dotnet", "build", "fixture.csproj"], "Debug", "10.0.103", "fixture-os", "X64");
    private readonly string _root = Directory.CreateTempSubdirectory("pre-review-restore-").FullName;
    private string Artifacts => Path.Combine(_root, "artifacts");
    private string Output => Path.Combine(Artifacts, "bin", "fixture.dll");

    [Fact]
    public async Task OwnLiveMarkerRestoresWithoutCompiling()
    {
        var store = PublishOutputs();
        var custody = CreateLiveCustody("requesting-attempt");
        WriteMarker(custody);
        Assert.Equal(custody.AttemptId, Assert.Throws<AcceptanceAttemptArtifactCustodyException>(() =>
            AcceptanceAttemptArtifactCustody.ThrowIfLiveCustodianBlocksTakeover(Artifacts)).AttemptId);

        var (receipt, compilerRuns) = await BuildAsync(store, custody);

        Assert.Equal(0, compilerRuns);
        Assert.Equal("hit", receipt.Cache);
        Assert.Null(receipt.RefusalReason);
        Assert.Equal("published binary", File.ReadAllText(Output));
        Assert.Equal(custody.AttemptId, Assert.Throws<AcceptanceAttemptArtifactCustodyException>(() =>
            AcceptanceAttemptArtifactCustody.ThrowIfLiveCustodianBlocksTakeover(Artifacts)).AttemptId);
    }

    [Fact]
    public async Task ForeignLiveMarkerRefusesRestoreWithoutChangingArtifacts()
    {
        var store = PublishOutputs();
        var requester = CreateLiveCustody("requesting-attempt");
        WriteMarker(CreateLiveCustody("foreign-attempt"));
        var before = SnapshotArtifacts();

        var (receipt, compilerRuns) = await BuildAsync(store, requester);

        Assert.Equal(1, compilerRuns);
        Assert.Equal("miss", receipt.Cache);
        Assert.Equal("cache-io-failure:AcceptanceAttemptArtifactCustodyException", receipt.RefusalReason);
        Assert.Equal(before, SnapshotArtifacts());
    }

    private async Task<(BuildReceipt Receipt, int CompilerRuns)> BuildAsync(
        TreeBuildOutputStore store, AcceptanceAttemptArtifactCustodyContext requester)
    {
        var options = AcceptanceExecutionRunner.WithFocusedArtifactCustody(
            new AcceptanceRunExecutionOptions(ResultsPrefix: Path.Combine(_root, "focused")), requester);
        var resultsPrefix = options.ResultsPrefix!;
        await using var context = new AcceptanceFocusedVerificationOwner(
            new(options.RunId ?? Path.GetFileName(resultsPrefix), "fixture-goal", _root,
                "fixture-candidate", resultsPrefix, SlotIndex: null, TreeRevision: Tree),
            new AcceptanceGateEngineSettings(), TestContext.Current.CancellationToken, options);
        using var labels = AcceptanceGateIntegrityNormalizer.PushIntegrityLabelerForTests(new FixtureIntegrityLabeler());
        var environment = new DotnetBuildEnvironment("fixture", _root, Artifacts,
            Path.Combine(_root, "execution.lock"), ["--artifacts-path", Artifacts], SlotOwnerToken);
        var phase = new DotnetTestBuildPhase(Identity.BuildArguments, cachePlan: null);
        var receipts = new List<string>();
        var site = BuildReceiptSite.Create(context, _root, "fixture-goal", new DotnetBuildStorageRoot(_root)) with
        {
            Ledger = new BuildReceiptLedger((_, line) => receipts.Add(line)),
            Reuse = new TreeBuildOutputReuse(() => store, (_, _) => Task.FromResult<TreeBuildOutputIdentity?>(Identity),
                prepareStagedTarget: (target, staged) => TreeBuildOutputReuse.PrepareProductionTarget(
                    target, staged, context.ArtifactCustody), cancellationToken: context.CancellationToken)
        };

        var compilerRuns = 0;
        var build = await AcceptanceDotnetBuildPhase.EnsureAsync(phase, Origin, new AcceptanceDotnetBuildPhaseHooks(
            (_, name, _, _) =>
            {
                compilerRuns++;
                var result = new AcceptanceCheckResult(name, true, 0, null, Artifacts, "fixture-compiler");
                return Task.FromResult((result, false));
            }, _ => environment, value => value,
            () => throw new InvalidOperationException("This build has no base cache plan."),
            (_, _) => throw new InvalidOperationException("This build has no base cache identity."), ReceiptSite: site));

        Assert.True(build.Run.Result.Passed);
        Assert.Equal(requester.AttemptId, context.RunId);
        Assert.Same(requester, context.ArtifactCustody);
        Assert.True(BuildReceipt.TryParse(Assert.Single(receipts), out var parsed));
        var receipt = Assert.IsType<BuildReceipt>(parsed);
        Assert.Equal(Origin, receipt.Origin);
        Assert.Equal(BuildReceipt.Digest(Tree), receipt.TreeDigest);
        return (receipt, compilerRuns);
    }

    private TreeBuildOutputStore PublishOutputs()
    {
        var source = Path.Combine(_root, "worker-artifacts");
        Directory.CreateDirectory(Path.Combine(source, "bin"));
        File.WriteAllText(Path.Combine(source, "bin", "fixture.dll"), "published binary");
        var store = new TreeBuildOutputStore(Path.Combine(_root, "store"));
        Assert.True(store.Publish(BuildReceipt.Digest(Tree), Identity, source));

        Directory.CreateDirectory(Path.GetDirectoryName(Output)!);
        File.WriteAllText(Output, "existing binary");
        File.WriteAllText(Path.Combine(Artifacts, DotnetBuildEnvironmentManager.ArtifactsOwnerFileName),
            JsonSerializer.Serialize(new { ownerToken = SlotOwnerToken }));
        return store;
    }

    private AcceptanceAttemptArtifactCustodyContext CreateLiveCustody(string attemptId)
    {
        var metadata = Path.Combine(_root, $"{attemptId}.json");
        File.WriteAllText(metadata, JsonSerializer.Serialize(new { attemptId, outcome = "running" }));
        return new AcceptanceAttemptArtifactCustodyContext(attemptId, metadata, Environment.ProcessId);
    }

    private void WriteMarker(AcceptanceAttemptArtifactCustodyContext custody) =>
        AcceptanceAttemptArtifactCustody.Write(Artifacts, custody.AttemptId, custody.LivenessCheckHint, custody.OwnerProcessId);

    private (string Path, string? Hash)[] SnapshotArtifacts() =>
        Directory.EnumerateFileSystemEntries(Artifacts, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(path => (Path.GetRelativePath(Artifacts, path),
                File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null))
            .ToArray();

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class FixtureIntegrityLabeler : IWorkerIntegrityLabeler
    {
        public IntegrityLabelState Query(string path) => new(Exists: true, Low: false, Inheritable: true, Medium: true);
        public bool SetIntegrity(string path, string level, bool recursive) => true;
    }
}
