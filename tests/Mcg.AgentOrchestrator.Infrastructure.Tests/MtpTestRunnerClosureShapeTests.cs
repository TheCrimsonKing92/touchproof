using System.Diagnostics;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using static MtpTestRunnerScriptTests;

[Xunit.Collection(IsolatedProcessSpawningShardCollections.ShardB)]
public sealed class MtpTestRunnerClosureShapeTests : IDisposable
{
    private const string AnalyzerTests = "Mcg.TestAnalyzers.Tests";
    private const string Analyzer = "Mcg.TestAnalyzers";
    private const string OrchestratorTests = "Mcg.AgentOrchestrator.Fixture.Tests";
    private const string Orchestrator = "Mcg.AgentOrchestrator.Fixture";
    private const string Package = "Mcg.AgentOrchestrator.ClosurePackage";
    private const string BuildVersion = "1.2.3";
    private const string OtherVersion = "4.5.6";

    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "mtp-closure-shape-" + Guid.NewGuid().ToString("N"))).FullName;

    [Xunit.Fact]
    public void ClosureValidation_UsesManifestProjectLibrariesAndManagedAssembly()
    {
        var analyzers = CreateDirectory("analyzers");
        WriteAssembly(analyzers, AnalyzerTests, BuildVersion);
        WriteAssembly(analyzers, Analyzer, BuildVersion);
        WriteManifest(analyzers, AnalyzerTests, (AnalyzerTests, "project"), (Analyzer, "project"));

        var orchestrator = CreateDirectory("orchestrator");
        WriteAssembly(orchestrator, OrchestratorTests, BuildVersion);
        WriteAssembly(orchestrator, Orchestrator, BuildVersion);
        WriteAssembly(orchestrator, Package, OtherVersion);
        WriteManifest(orchestrator, OrchestratorTests,
            (OrchestratorTests, "project"), (Orchestrator, "project"), (Package, "package"));

        var missingDependency = CreateDirectory("missing-project");
        WriteAssembly(missingDependency, AnalyzerTests, BuildVersion);
        WriteManifest(missingDependency, AnalyzerTests, (AnalyzerTests, "project"), (Analyzer, "project"));

        var missingAssembly = CreateDirectory("missing-assembly");
        WriteManifest(missingAssembly, AnalyzerTests, (AnalyzerTests, "project"));

        var missingManifest = CreateDirectory("missing-manifest");
        WriteAssembly(missingManifest, AnalyzerTests, BuildVersion);

        var mismatchedVersions = CreateDirectory("mismatched-versions");
        WriteAssembly(mismatchedVersions, AnalyzerTests, BuildVersion);
        WriteAssembly(mismatchedVersions, Analyzer, OtherVersion);
        WriteManifest(mismatchedVersions, AnalyzerTests, (Analyzer, "project"));

        var cases = new[]
        {
            new ClosureCase(analyzers, AnalyzerTests, null),
            new ClosureCase(orchestrator, OrchestratorTests, null),
            new ClosureCase(missingDependency, AnalyzerTests,
                $"MTP closure dependency manifest requires missing repository assembly '{Analyzer}.dll': {missingDependency}"),
            new ClosureCase(missingAssembly, AnalyzerTests,
                $"MTP closure is missing managed test assembly '{AnalyzerTests}.dll': {missingAssembly}"),
            new ClosureCase(missingManifest, AnalyzerTests,
                $"MTP closure is missing dependency manifest '{AnalyzerTests}.deps.json': {missingManifest}"),
            new ClosureCase(mismatchedVersions, AnalyzerTests,
                $"MTP closure repository assemblies do not share one ProductVersion: path='{mismatchedVersions}' versions='{BuildVersion},{OtherVersion}'.")
        };

        var root = RepositoryRoot();
        var module = Quote(Path.Combine(root, "scripts", "MtpTestRunner.psm1"));
        var input = Quote(JsonSerializer.Serialize(cases.Select(test => new { test.Path, test.AssemblyName })));
        var command = $$"""
            $ErrorActionPreference = 'Stop'
            Import-Module '{{module}}' -Force
            $module = Get-Module MtpTestRunner
            $cases = ConvertFrom-Json -InputObject '{{input}}'
            $results = @(foreach ($case in $cases) {
                $message = $null
                try {
                    & $module {
                        param($path, $leaf)
                        Assert-MtpClosureShape -Path $path -ManagedAssemblyLeaf $leaf
                    } $case.Path ($case.AssemblyName + '.dll')
                }
                catch {
                    $message = $_.Exception.Message
                }
                [ordered]@{ path = $case.Path; message = $message }
            })
            ConvertTo-Json -InputObject $results -Compress
            """;
        var result = RunPowerShellCommand(root, command);
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        using var document = JsonDocument.Parse(result.Stdout);
        var byPath = document.RootElement.EnumerateArray().ToDictionary(
            item => item.GetProperty("path").GetString()!, item => item.GetProperty("message").GetString());
        Assert.Equal(cases.Length, byPath.Count);
        foreach (var test in cases)
        {
            Assert.Equal(test.ExpectedMessage, byPath[test.Path]);
        }
    }

    private string CreateDirectory(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static string Quote(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static void WriteManifest(string directory, string managedAssembly, params (string Name, string Type)[] libraries)
    {
        var entries = libraries.ToDictionary(library => $"{library.Name}/1.0.0", library => new { type = library.Type });
        File.WriteAllText(Path.Combine(directory, managedAssembly + ".deps.json"), JsonSerializer.Serialize(new { libraries = entries }));
    }

    private static void WriteAssembly(string directory, string name, string productVersion)
    {
        var source = $"[assembly: System.Reflection.AssemblyInformationalVersion(\"{productVersion}\")]";
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var resources = compilation.CreateDefaultWin32Resources(
            versionResource: true, noManifest: true, manifestContents: null, iconInIcoFormat: null);
        var path = Path.Combine(directory, name + ".dll");
        using (var stream = File.Create(path))
        {
            var emitted = compilation.Emit(stream, win32Resources: resources);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        }

        Assert.Equal(productVersion, FileVersionInfo.GetVersionInfo(path).ProductVersion);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed record ClosureCase(string Path, string AssemblyName, string? ExpectedMessage);
}
