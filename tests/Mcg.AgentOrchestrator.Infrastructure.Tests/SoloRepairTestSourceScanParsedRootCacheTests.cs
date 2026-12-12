using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis.CSharp;

// The worktree assertion is scoped to the checkout created from this test's repository.
public sealed class SoloRepairTestSourceScanParsedRootCacheTests
{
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
