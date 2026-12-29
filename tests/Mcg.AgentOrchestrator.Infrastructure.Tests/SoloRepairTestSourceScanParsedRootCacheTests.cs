using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis.CSharp;

// The worktree assertion is scoped to the checkout created from this test's repository.
public sealed class SoloRepairTestSourceScanParsedRootCacheTests
{
    private const string Manifest = "config/acceptance-manifest.json";
    private const string Lane = "tests/Sample.Tests";

    private static string CommitRoots(SoloAttributedFailureRouteFixture fixture, params string[] roots)
    {
        var path = Path.Combine(fixture.Repo, Manifest);
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        json["engine"]!["laneTestSourceRoots"] = JsonSerializer.SerializeToNode(roots);
        File.WriteAllText(path, json.ToJsonString());
        fixture.Git("add", Manifest);
        fixture.Git("commit", "-m", "Configure source roots");
        return fixture.Git("rev-parse", "HEAD");
    }

    [Fact]
    public void ReadScanLaunchesOnlyOneObjectReaderAndNoCheckoutCommands()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var revision = CommitRoots(fixture, Lane);
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var launches = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var testName = HostCapacitySlotTimingWriter.CurrentTestName();
        var previous = Volatile.Read(ref GitCli.LaunchObserver);
        void Observe(string command)
        {
            previous?.Invoke(command);
            if (HostCapacitySlotTimingWriter.CurrentTestName() == testName) launches.Enqueue(command);
        }

        Action<string> observer = Observe;
        Assert.Same(previous, Interlocked.CompareExchange(ref GitCli.LaunchObserver, observer, previous));
        try
        {
            var scan = SoloRepairTestIdentityAbsence.ReadScan(workspace, revision);
            Assert.True(scan.Complete, scan.Reason);
            Assert.Equal("cat-file", Assert.Single(launches));
        }
        finally
        {
            Interlocked.CompareExchange(ref GitCli.LaunchObserver, previous, observer);
        }
    }

    [Fact]
    public void ReadScanMatchesCheckoutScanOnConditionalRecordAndPartialFixture()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        File.WriteAllText(Path.Combine(fixture.Repo, ".gitattributes"), "* text=auto eol=lf\n");
        File.WriteAllText(Path.Combine(fixture.Repo, Lane, "First.cs"), """
            namespace Sample.Tests;
            #if HIDDEN
            public class HiddenTests { }
            #else
            public record Marker(int Value);
            #endif
            public partial class SplitTests { [Xunit.Fact] public void First() { } }
            """);
        File.WriteAllText(Path.Combine(fixture.Repo, Lane, "Second.cs"),
            "namespace Sample.Tests; public partial class SplitTests { public void Second() { } }");
        fixture.Git("add", ".gitattributes", Lane);
        var revision = CommitRoots(fixture, Lane);
        var scan = CompareCheckout(SoloRepairWorkflowTests.Workspace(fixture), revision);
        Assert.Contains("HiddenTests", scan.ConditionalClassNames!);
        Assert.Contains("Sample.Tests.Marker", scan.OmittedDeclarations!.Select(group => group.Key));
        var partialSource = Assert.Single(scan.Sources, source => source.FullName == "Sample.Tests.SplitTests");
        Assert.Equal<string>([Lane + "/First.cs", Lane + "/Second.cs"], partialSource.SourcePaths);
    }

    [Fact]
    public void ReadScanMatchesCheckoutScanOnRepositoryHead()
    {
        var repository = VerifiedRepositoryRoot.Find();
        var head = GitCli.Run(repository, "rev-parse", "HEAD");
        Assert.True(head.Succeeded, head.Error);
        using var scratch = new SoloAttributedFailureRouteFixture();
        var workspace = OrchestratorWorkspace.ForProject("solo-scan", repository, dataRootDirectory: scratch.Root);
        CompareCheckout(workspace, head.Output.Trim());
    }

    private static SoloRepairTestSourceScan CompareCheckout(OrchestratorWorkspace workspace, string revision)
    {
        var repository = workspace.ExecutionDirectory;
        var checkout = Path.Combine(OrchestratorTempRoot.GetPurposeDirectory("solo-scan-reference"), Guid.NewGuid().ToString("N"));
        var added = GitCli.Run(repository, "-c", "core.sparseCheckout=false",
            "worktree", "add", "--detach", "--quiet", checkout, revision);
        Assert.True(added.Succeeded, added.Error);
        try
        {
            var expected = SoloRepairTestIdentityAbsence.ReadDirectoryScan(checkout);
            var actual = SoloRepairTestIdentityAbsence.ReadScan(workspace, revision);
            Assert.True(expected.Complete, expected.Reason);
            Assert.True(actual.Complete, actual.Reason);
            Assert.Equal<string>(expected.ScannedRoots, actual.ScannedRoots);
            Assert.NotEmpty(expected.Sources);
            Assert.Equal(expected.Sources.Select(source => source.FullName), actual.Sources.Select(source => source.FullName));
            foreach (var (left, right) in expected.Sources.Zip(actual.Sources))
            {
                Assert.Equal<string>(left.SourcePaths, right.SourcePaths);
                Assert.Equal(left.SourceText, right.SourceText);
            }
            Assert.Equal(expected.OmittedDeclarations!.Select(group => group.Key).Order(StringComparer.Ordinal),
                actual.OmittedDeclarations!.Select(group => group.Key).Order(StringComparer.Ordinal));
            Assert.Equal(expected.ConditionalClassNames!.Order(StringComparer.Ordinal),
                actual.ConditionalClassNames!.Order(StringComparer.Ordinal));
            return actual;
        }
        finally
        {
            var removed = GitCli.Run(repository, "worktree", "remove", "--force", checkout);
            Assert.True(removed.Succeeded, removed.Error);
        }
    }

    [Fact]
    public void ReadScanFailsClosedForMissingRevisionManifestAndRoots()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        Assert.Equal("invalid-revision", Failure(workspace, "not-a-sha"));
        Assert.StartsWith("revision-unresolved", Failure(workspace, new string('f', 40)));
        Assert.Equal("test-source-roots-unavailable", Failure(workspace, CommitRoots(fixture)));
        fixture.Git("rm", Manifest);
        fixture.Git("commit", "-m", "Remove manifest");
        Assert.Equal("manifest-unavailable", Failure(workspace, fixture.Git("rev-parse", "HEAD")));
    }

    [Fact]
    public void ReadScanRejectsSymlinkEntryAndEscapingManifestRoot()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var target = "escape-" + Guid.NewGuid().ToString("N");
        var outside = Path.Combine(OrchestratorTempRoot.GetPurposeDirectory("solo-repair-test-sources"), target);
        var link = Path.Combine(fixture.Repo, "target");
        File.WriteAllText(link, "../../../" + target);
        var blob = fixture.Git("hash-object", "-w", "target");
        fixture.Git("update-index", "--add", "--cacheinfo", "120000", blob, Lane + "/Link.cs");
        Assert.Equal("snapshot-path-escape", Failure(workspace, CommitRoots(fixture, Lane)));
        Assert.False(Path.Exists(outside));
        fixture.Git("update-index", "--force-remove", Lane + "/Link.cs");
        Assert.Equal("snapshot-path-escape", Failure(workspace, CommitRoots(fixture, "../../" + target)));
        Assert.False(Path.Exists(outside));
    }

    private static string Failure(OrchestratorWorkspace workspace, string revision)
    {
        var scan = SoloRepairTestIdentityAbsence.ReadScan(workspace, revision);
        Assert.False(scan.Complete);
        Assert.False(string.IsNullOrWhiteSpace(scan.Reason));
        return scan.Reason!;
    }

    [Fact]
    public void ReadScanLeavesNoPathEntriesUnderCheckoutDirectory()
    {
        const string sourceRoot = "tests/Sample.Tests";
        const string marker = sourceRoot + "/CoverageMarker.cs";
        const string manifestPath = "config/acceptance-manifest.json";
        using var fixture = new SoloAttributedFailureRouteFixture();
        var manifestFile = Path.Combine(fixture.Repo, manifestPath);
        var manifest = JsonNode.Parse(File.ReadAllText(manifestFile))!;
        manifest["engine"]!["laneTestSourceRoots"] = new JsonArray(JsonValue.Create(sourceRoot));
        File.WriteAllText(manifestFile, manifest.ToJsonString());
        File.WriteAllText(Path.Combine(fixture.Repo, marker), "namespace Sample.Tests; internal class CoverageMarker { }");
        fixture.Git("add", manifestPath, marker);
        fixture.Git("commit", "-m", "Declare lane source roots");
        var revision = fixture.Git("rev-parse", "HEAD");
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);

        var scan = SoloRepairTestIdentityAbsence.ReadScan(workspace, revision);

        Assert.True(scan.Complete, scan.Reason);
        Assert.Contains(scan.Sources, source => source.FullName == "Sample.Tests.SoloTests");
        var markerPath = Assert.Single(scan.OmittedDeclarations!["Sample.Tests.CoverageMarker"]).SyntaxTree.FilePath;
        var checkout = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(markerPath)!, "..", ".."));
        Assert.Equal(Path.GetFullPath(Path.Combine(checkout, marker)), markerPath);
        Assert.False(Directory.Exists(checkout));
        Assert.False(FocusedEvidenceParsedRootCache.Shared.HasPathUnder(checkout));
    }

    [Fact]
    public void ContentScopeSharesParseAndRelabelsEachRead()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var first = Path.Combine(directory, "First.cs");
        var second = Path.Combine(directory, "Second.cs");
        var store = new FocusedEvidenceParsedRootCache.Store(8, _ => new MemoryStream("class Marker { }"u8.ToArray()));
        var parses = 0;
        using var scope = FocusedEvidenceParsedRootCache.UseContentKeyedRoot(directory);
        var firstFile = store.Get(first, Parse);
        var secondFile = store.Get(second, Parse);

        Assert.Equal(1, parses);
        Assert.Equal(first, firstFile.Root.SyntaxTree.FilePath);
        Assert.Equal(second, secondFile.Root.SyntaxTree.FilePath);
        Assert.False(store.HasPathUnder(directory));

        Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax Parse(string _, byte[] bytes)
        {
            parses++;
            return CSharpSyntaxTree.ParseText(System.Text.Encoding.UTF8.GetString(bytes)).GetCompilationUnitRoot();
        }
    }
}
