param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$Output = "",
    [switch]$SelfContained
)

$ErrorActionPreference = "Stop"

$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Resolve-Path (Join-Path $scriptRoot "..")
$project = Join-Path $repoRoot "src\Mcg.AgentOrchestrator.App\Mcg.AgentOrchestrator.App.csproj"

if ([string]::IsNullOrWhiteSpace($Output)) {
    $Output = Join-Path $repoRoot "artifacts\mcg-agent-orchestrator-$Runtime"
}

$selfContainedValue = if ($SelfContained.IsPresent) { "true" } else { "false" }

Import-Module (Join-Path $PSScriptRoot 'BuildAnalyzerArguments.psm1')
$analyzerArguments = @(Get-BuildAnalyzerArguments)
dotnet publish $project `
    -c $Configuration `
    -r $Runtime `
    --self-contained $selfContainedValue `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $Output @analyzerArguments

$exe = Join-Path $Output "Mcg.AgentOrchestrator.App.exe"
Write-Host ""
Write-Host "Published: $exe"
Write-Host "Run: `"$exe`" doctor"
