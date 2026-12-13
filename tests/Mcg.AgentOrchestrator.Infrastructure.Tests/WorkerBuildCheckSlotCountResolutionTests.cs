using System.Diagnostics;
using System.Text;
using Mcg.AgentOrchestrator.Infrastructure;

[Collection("IsolatedProcessSpawningRemainderC")]
[Xunit.Trait("Isolation", "ProcessSpawning")]
public sealed class WorkerBuildCheckSlotCountResolutionTests
{
    [Theory]
    [InlineData("Invoke-WorkerBuildCheck.ps1")]
    [InlineData("Invoke-IsolatedDotnet.ps1")]
    public void ScriptResolvesCanonicalSlotCount(string script)
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var scriptDirectory = Path.Combine(root, "scripts");
        var start = new ProcessStartInfo(WorkerShell.Executable)
        {
            WorkingDirectory = scriptDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        const string probe = """
            $ErrorActionPreference = 'Stop'
            $tokens = $null
            $errors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseFile(
                (Join-Path (Get-Location).Path '__SCRIPT__'), [ref]$tokens, [ref]$errors)
            if ($errors.Count -ne 0) { throw "Script parse errors: $errors" }
            $definition = @($ast.FindAll({
                param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                    $node.Name -eq 'Get-BuildConcurrencySlotCount'
            }, $true))
            if ($definition.Count -ne 1) { throw 'Expected one slot-count resolver' }
            $probe = Join-Path ([System.IO.Path]::GetTempPath()) ('mcg-slot-count-' + [Guid]::NewGuid().ToString('N'))
            $sourcePath = 'src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/DotnetBuildEnvironmentManager.cs'
            try {
                $resolver = Join-Path $probe 'scripts/probe.ps1'
                $copy = Join-Path $probe $sourcePath
                [void][IO.Directory]::CreateDirectory((Split-Path -Parent $resolver))
                [void][IO.Directory]::CreateDirectory((Split-Path -Parent $copy))
                Copy-Item -LiteralPath (Join-Path (Split-Path -Parent (Get-Location).Path) $sourcePath) -Destination $copy
                [IO.File]::WriteAllText($resolver, $definition[0].Extent.Text + [Environment]::NewLine + 'Get-BuildConcurrencySlotCount')
                & $resolver
            } finally {
                if ([IO.Directory]::Exists($probe)) { [IO.Directory]::Delete($probe, $true) }
            }
            """;
        var command = Convert.ToBase64String(Encoding.Unicode.GetBytes(probe.Replace("__SCRIPT__", script, StringComparison.Ordinal)));
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", command })
            start.ArgumentList.Add(argument);

        var result = TestChildProcessCapture.Run(start, hangBound: TimeSpan.FromSeconds(30));

        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Assert.Equal("3", result.Stdout.Trim());
        Assert.Equal(DotnetBuildEnvironmentManager.BuildConcurrencySlotCount,
            int.Parse(result.Stdout, System.Globalization.CultureInfo.InvariantCulture));
    }
}
