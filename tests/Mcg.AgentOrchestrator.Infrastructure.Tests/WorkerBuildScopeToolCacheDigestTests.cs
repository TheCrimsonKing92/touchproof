using System.Text.Json;
using System.Text.RegularExpressions;

[Xunit.Collection("IsolatedProcessSpawningRemainderC")]
[Xunit.Trait("Isolation", "ProcessSpawning")]
public sealed class WorkerBuildScopeToolCacheDigestTests
{
    private readonly Xunit.ITestOutputHelper _output;
    public WorkerBuildScopeToolCacheDigestTests(Xunit.ITestOutputHelper output) => _output = output;
    public static bool IsWindows => OperatingSystem.IsWindows();

    private sealed record Mutation(string Relative, string Operation, bool Invalidates = true);

    private static readonly Mutation[] Cases =
    [
        new("scripts/WorkerBuildScopeTool/Program.cs", "edit"),
        new("scripts/WorkerBuildScopeTool/new source ü.cs", "add"),
        new("scripts/WorkerBuildScopeTool/Program.cs", "delete"),
        new("scripts/WorkerBuildScopeTool/Program.cs", "rename"),
        new("scripts/WorkerBuildScopeTool/WorkerBuildScopeTool.csproj", "edit"),
        new("src/Mcg.AgentOrchestrator.Execution/Mcg.AgentOrchestrator.Execution.csproj", "edit"),
        new("src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj", "edit"),
        new("src/Mcg.AgentOrchestrator.Infrastructure.Providers/Mcg.AgentOrchestrator.Infrastructure.Providers.csproj", "edit"),
        new("src/Mcg.AgentOrchestrator.Execution/Logic.cs", "add"),
        new("src/Mcg.AgentOrchestrator.Core/Logic.cs", "add"),
        new("src/Mcg.AgentOrchestrator.Infrastructure.Providers/Logic.cs", "add"),
        new("Directory.Build.props", "edit"),
        new("Directory.Build.targets", "edit"),
        new("Directory.Build.rsp", "edit"),
        new("Directory.Packages.props", "add"),
        new("global.json", "edit"),
        new("scripts/Directory.Build.props", "add"),
        new("outside-closure.txt", "add", false),
        new("scripts/WorkerBuildScopeTool/bin/ignored.txt", "add", false)
    ];

    [Xunit.Fact(Skip = "Requires Windows PowerShell 5.1.", SkipUnless = nameof(IsWindows))]
    public void UntrackedScopeInput_WithUtf8ConsolePreamble_UsesSameDigest()
    {
        using var fixture = new WorkerBuildScopeToolCacheFixture();
        File.WriteAllText(Path.Combine(fixture.Home, "scripts", "WorkerBuildScopeTool", "new source ü.cs"), "// Include this untracked input.");
        var driver = Path.Combine(fixture.Parent, "digest.ps1");
        File.WriteAllText(driver, """
            Set-StrictMode -Version Latest
            $ErrorActionPreference = 'Stop'
            . $env:CACHE_STUB
            . (Join-Path $env:CACHE_HOME 'scripts/WorkerBuildScopeToolCache.ps1')
            $project = Join-Path $env:CACHE_HOME 'scripts/WorkerBuildScopeTool/WorkerBuildScopeTool.csproj'
            [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
            Get-WorkerBuildScopeToolDigest -ToolProject $project -WorkingDirectory $env:CACHE_HOME
            [Console]::InputEncoding = [Text.UTF8Encoding]::new($true)
            if ([Console]::InputEncoding.GetPreamble().Length -eq 0) { throw 'The UTF-8 preamble was not enabled.' }
            Get-WorkerBuildScopeToolDigest -ToolProject $project -WorkingDirectory $env:CACHE_HOME
            if ([Console]::InputEncoding.GetPreamble().Length -eq 0) { throw 'Git launch did not restore the console encoding.' }
            """);
        var start = fixture.CacheShell(fixture.Home, "stub", Path.Combine(fixture.Parent, "vectors.txt"), "-File", driver);
        start.FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

        var result = WorkerBuildScopeToolCacheFixture.Run(start);

        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        var digests = result.Stdout.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, digests.Length);
        Assert.Matches("^[a-f0-9]{64}$", digests[0]);
        Assert.Equal(digests[0], digests[1]);
    }

    [Xunit.Fact]
    public void SourceInputMutations_ClosureAndAncestorBoundary_InvalidatesOnlyInputs()
    {
        using var fixture = new WorkerBuildScopeToolCacheFixture();
        var cases = Path.Combine(fixture.Parent, "cases.json");
        File.WriteAllText(cases, JsonSerializer.Serialize(Cases));
        var driver = Path.Combine(fixture.Parent, "resolve.ps1");
        // One owned process exercises every mutation against the same baseline.
        // Restore between cases, then resolve the restored control once at the end:
        // nineteen identical cache hits would only repeat native Git startup work.
        // Only the external dotnet command is stubbed; digest and cache decisions
        // use the real script, git index and working tree for every case.
        File.WriteAllText(driver, """
            Set-StrictMode -Version Latest
            $ErrorActionPreference = 'Stop'
            . $env:CACHE_STUB
            . (Join-Path $env:CACHE_HOME 'scripts/WorkerBuildScopeToolCache.ps1')
            $project = Join-Path $env:CACHE_HOME 'scripts/WorkerBuildScopeTool/WorkerBuildScopeTool.csproj'
            function Resolve-Fixture {
                param([switch]$ReadManifest)
                $resolved = Resolve-WorkerBuildScopeTool -ToolProject $project -WorkingDirectory $env:CACHE_HOME -BuildRoot (Join-Path $env:CACHE_PARENT 'build') -BuildBin (Join-Path $env:CACHE_PARENT 'build/bin') -BootstrapLog (Join-Path $env:CACHE_PARENT 'bootstrap.txt')
                try {
                    $manifest = if ($ReadManifest -and -not $resolved.Failure) {
                        Get-Content -LiteralPath (Join-Path (Split-Path -Parent $resolved.Dll) 'manifest.json') -Raw | ConvertFrom-Json
                    }
                    return [pscustomobject]@{ Line = $resolved.Line; Failure = $resolved.Failure; Manifest = $manifest }
                }
                finally { if ($null -ne $resolved.Lease) { $resolved.Lease.Dispose() } }
            }
            function Build-Count {
                if (-not [IO.File]::Exists($env:CACHE_VECTOR_LOG)) { return 0 }
                return @([IO.File]::ReadAllLines($env:CACHE_VECTOR_LOG)).Count
            }
            $baseline = Resolve-Fixture -ReadManifest
            if ($baseline.Failure) { throw $baseline.Failure }
            $baselineBuilds = Build-Count
            $manifest = $baseline.Manifest
            [IO.File]::Delete($env:CACHE_VECTOR_LOG)
            $control = Resolve-Fixture
            $controlBuilds = Build-Count
            $results = @(
                foreach ($case in (Get-Content -LiteralPath $env:CACHE_CASES -Raw | ConvertFrom-Json)) {
                    [IO.File]::Delete($env:CACHE_VECTOR_LOG)
                    $target = Join-Path $env:CACHE_HOME $case.Relative
                    $previous = if ([IO.File]::Exists($target)) { [IO.File]::ReadAllBytes($target) } else { $null }
                    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
                    switch ($case.Operation) {
                        'edit' {
                            if ($null -eq $previous) { throw "Missing mutation input: $target" }
                            $suffix = if ($case.Relative -match '\.(csproj|props|targets)$') { "`n<!-- cache digest mutation -->`n" }
                                elseif ($case.Relative -eq 'global.json') { "`n " } else { "`n// cache digest mutation`n" }
                            [IO.File]::AppendAllText($target, $suffix)
                        }
                        'add' { [IO.File]::WriteAllText($target, 'new cache digest input') }
                        'delete' { [IO.File]::Delete($target) }
                        'rename' { $null = Invoke-WorkerBuildScopeGit -Root $env:CACHE_HOME -Arguments @('mv', '--', $case.Relative, ($case.Relative + '.renamed')) }
                        default { throw "Unknown mutation: $($case.Operation)" }
                    }
                    $env:CACHE_BUILD_MODE = 'fail'
                    $mutated = Resolve-Fixture
                    $builds = Build-Count
                    $entryCount = @([IO.Directory]::GetDirectories($env:MCG_WORKER_BUILD_SCOPE_TOOL_CACHE)).Count
                    if ($case.Operation -eq 'rename') {
                        $null = Invoke-WorkerBuildScopeGit -Root $env:CACHE_HOME -Arguments @('mv', '--', ($case.Relative + '.renamed'), $case.Relative)
                    }
                    elseif ($null -eq $previous) { [IO.File]::Delete($target) }
                    else { [IO.File]::WriteAllBytes($target, [byte[]]$previous) }
                    [pscustomobject]@{
                        Relative = $case.Relative; Operation = $case.Operation
                        Line = $mutated.Line; Failure = $mutated.Failure; Builds = $builds; EntryCount = $entryCount
                    }
                }
            )
            [IO.File]::Delete($env:CACHE_VECTOR_LOG)
            $restored = Resolve-Fixture
            [pscustomobject]@{
                Digest = $manifest.sourceDigest; BaselineLine = $baseline.Line; BaselineBuilds = $baselineBuilds
                ControlLine = $control.Line; ControlFailure = $control.Failure; ControlBuilds = $controlBuilds; Cases = $results
                RestoredLine = $restored.Line; RestoredFailure = $restored.Failure; RestoredBuilds = (Build-Count)
            } | ConvertTo-Json -Depth 6 -Compress
            exit 0
            """);
        var start = fixture.CacheShell(fixture.Home, "stub", Path.Combine(fixture.Parent, "vectors.txt"), "-File", driver);
        start.Environment["CACHE_PARENT"] = fixture.Parent;
        start.Environment["CACHE_CASES"] = cases;
        var result = WorkerBuildScopeToolCacheFixture.Run(start);
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        using var document = JsonDocument.Parse(result.Stdout);
        var root = document.RootElement;
        var digest = root.GetProperty("Digest").GetString()!;
        Assert.Matches("^[a-f0-9]{64}$", digest);
        var hit = "scope-tool: cache=hit digest=" + digest[..12];
        Assert.Matches(@"^scope-tool: cache=miss digest=[a-f0-9]{12} build_ms=\d+$", root.GetProperty("BaselineLine").GetString()!);
        Assert.Equal(1, root.GetProperty("BaselineBuilds").GetInt32());
        Assert.Equal(hit, root.GetProperty("ControlLine").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("ControlFailure").ValueKind);
        Assert.Equal(0, root.GetProperty("ControlBuilds").GetInt32());
        var rows = root.GetProperty("Cases").EnumerateArray().ToArray();
        Assert.Equal(Cases.Length, rows.Length);
        for (var index = 0; index < Cases.Length; index++)
        {
            var mutation = Cases[index];
            var row = rows[index];
            _output.WriteLine(row.GetRawText());
            Assert.Equal(mutation.Relative, row.GetProperty("Relative").GetString());
            Assert.Equal(mutation.Operation, row.GetProperty("Operation").GetString());
            var line = row.GetProperty("Line").GetString()!;
            if (mutation.Invalidates)
            {
                Assert.Matches(@"^scope-tool: cache=miss digest=[a-f0-9]{12} build_ms=\d+$", line);
                Assert.NotEqual(digest[..12], Regex.Match(line, @"digest=([a-f0-9]{12})").Groups[1].Value);
                Assert.Contains("worker build scope tool bootstrap failed", row.GetProperty("Failure").GetString()!);
                Assert.Equal(1, row.GetProperty("Builds").GetInt32());
            }
            else
            {
                Assert.Equal(hit, line);
                Assert.Equal(JsonValueKind.Null, row.GetProperty("Failure").ValueKind);
                Assert.Equal(0, row.GetProperty("Builds").GetInt32());
            }
            Assert.Equal(1, row.GetProperty("EntryCount").GetInt32()); // failed builds publish nothing
        }
        Assert.Equal(hit, root.GetProperty("RestoredLine").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("RestoredFailure").ValueKind);
        Assert.Equal(0, root.GetProperty("RestoredBuilds").GetInt32());
        WorkerBuildScopeToolCacheFixture.ValidEntry(Assert.Single(Directory.GetDirectories(fixture.Cache)));
    }
}
