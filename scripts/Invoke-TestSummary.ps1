<#
.SYNOPSIS
  Run manifest-declared test projects through their managed Microsoft.Testing.Platform assemblies.

.DESCRIPTION
  Builds the target in Debug by default, launches each MTP assembly through dotnet, streams stdout
  and stderr, and prints compact TRX summaries. The target may be the repository solution or
  a test project declared by config/acceptance-manifest.json. Use -NoBuild only when the
  managed assembly is already current. Use -AllowBreakaway only for tests that explicitly validate
  Windows CREATE_BREAKAWAY_FROM_JOB behavior. Clean-run receipts are removed; failed runs are retained.
  -AcceptanceAttributionReplayInput accepts a bounded isolated-copy input only with the exact
  actual-copy replay filter documented in docs/negative-controls/b7ad094e-attribution-replay.md.
  Its structured result is retained beside passing TRX evidence.
  -TestInput accepts explicit MCG_TEST_INPUT_NAME=value entries after the environment scrub;
  only the supplied names are included in the run summary.

.EXAMPLE
  .\scripts\Invoke-TestSummary.ps1
  .\scripts\Invoke-TestSummary.ps1 -Target .\tests\Mcg.AgentOrchestrator.Infrastructure.Tests\Mcg.AgentOrchestrator.Infrastructure.Tests.csproj
  .\scripts\Invoke-TestSummary.ps1 -Filter "Name~Lifecycle"
  .\scripts\Invoke-TestSummary.ps1 -AllowBreakaway -Filter "Name~ConductorLoopHandoff"
  .\scripts\Invoke-TestSummary.ps1 -Partition GoalWorktree
#>
[CmdletBinding()]
param(
    [string]$Target = '.\Mcg.AgentOrchestrator.sln',
    [string]$Filter = '',
    [string]$FilterFile,
    [string]$Partition = '',
    [switch]$NoBuild,
    [string]$Configuration = 'Debug',
    [string]$ResultsRoot,
    [string]$RunnerPath,
    [string]$DotnetPath = 'dotnet',
    [string]$AcceptanceAttributionReplayInput,
    [string[]]$TestInput = @(),
    [string]$TestSettingsFile,
    [string]$SlotTimingFile,
    [switch]$AllowBreakaway,
    [ValidateRange(1, 86400)][int]$TestHostTimeoutSeconds = 780
)

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'MtpTestRunner.psm1') -Force
$exitCodes = Get-MtpTestExitCodes

function Complete-MtpInvocation {
    param([Parameter(Mandatory = $true)]$Result)

    Write-MtpTerminalSummary -Result $Result
    exit ([int]$Result.ExitCode)
}

function Get-ContainingGitWorktreeRoot {
    param([string]$Path)

    $git = Get-Command git -CommandType Application -ErrorAction SilentlyContinue
    if ($null -eq $git) { return }

    # Windows PowerShell can surface redirected native stderr as an error record.
    $ErrorActionPreference = 'Continue'
    $gitRoot = @(& $git.Source -C $Path rev-parse --show-toplevel 2>$null)
    if ($LASTEXITCODE -ne 0 -or $gitRoot.Count -ne 1 -or [string]::IsNullOrWhiteSpace($gitRoot[0])) { return }

    return [IO.Path]::GetFullPath($gitRoot[0])
}

function Stop-MtpCrossWorktreeTarget {
    param([string]$Reason)

    $diagnostic = "TARGET FAILURE - $Reason (script root '$scriptRepoRoot'; current worktree root '$repoRoot')"
    Write-Host $diagnostic
    Complete-MtpInvocation (New-MtpTerminalResult -Outcome failed -ExitCode $exitCodes.InvalidTarget -ResultsDirectory $null -Diagnostics @($diagnostic))
}

if ($PSBoundParameters.ContainsKey('FilterFile')) {
    try {
        if ($PSBoundParameters.ContainsKey('Filter') -or -not [string]::IsNullOrWhiteSpace($Partition)) {
            throw 'Specify -FilterFile without -Filter or -Partition.'
        }
        $Filter = [IO.File]::ReadAllText($FilterFile)
        if ([string]::IsNullOrWhiteSpace($Filter)) { throw 'Filter file must contain a nonempty filter.' }
    }
    catch {
        $diagnostic = "FILTER FILE FAILURE - $($_.Exception.Message)"
        Write-Host $diagnostic
        Complete-MtpInvocation (New-MtpTerminalResult -Outcome failed -ExitCode $exitCodes.InvalidPartition -ResultsDirectory $null -Diagnostics @($diagnostic))
    }
}

if ($PSBoundParameters.ContainsKey('AcceptanceAttributionReplayInput') -and [string]::IsNullOrWhiteSpace($AcceptanceAttributionReplayInput)) {
    $diagnostic = 'REPLAY INPUT FAILURE - an explicitly requested actual-copy replay requires a nonempty input path.'
    Write-Host $diagnostic
    Complete-MtpInvocation (New-MtpTerminalResult -Outcome failed -ExitCode $exitCodes.Runner -ResultsDirectory $null -Diagnostics @($diagnostic))
}

$scriptRepoRoot = Split-Path -Parent $PSScriptRoot
$repoRoot = $scriptRepoRoot
$crossWorktree = $false
$location = Get-Location
if ($location.Provider.Name -eq 'FileSystem') {
    $currentRoot = Get-ContainingGitWorktreeRoot -Path $location.ProviderPath
    if ($null -ne $currentRoot) {
        # A copied script can live below the same Git root as the current directory.
        $scriptWorktreeRoot = Get-ContainingGitWorktreeRoot -Path $scriptRepoRoot
        if ($null -eq $scriptWorktreeRoot) { $scriptWorktreeRoot = $scriptRepoRoot }
        $pathComparison = if ([IO.Path]::DirectorySeparatorChar -eq '\') {
            [StringComparison]::OrdinalIgnoreCase
        } else {
            [StringComparison]::Ordinal
        }
        $crossWorktree = -not [string]::Equals($currentRoot.TrimEnd('\', '/'), $scriptWorktreeRoot.TrimEnd('\', '/'), $pathComparison)
        if ($crossWorktree) { $repoRoot = $currentRoot }
    }
}

$manifestPath = Join-Path $repoRoot 'config\acceptance-manifest.json'
if ($crossWorktree -and -not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    Stop-MtpCrossWorktreeTarget "Acceptance manifest is missing: $manifestPath"
}

try {
    $manifest = Read-MtpTestManifest -Path $manifestPath
    $partitions = @(Get-MtpLocalPartitions -Manifest $manifest -RepositoryRoot $repoRoot)
}
catch {
    $diagnostic = "MANIFEST FAILURE - $($_.Exception.Message)"
    Write-Host $diagnostic
    Complete-MtpInvocation (New-MtpTerminalResult -Outcome failed -ExitCode $exitCodes.Manifest -ResultsDirectory $null -Diagnostics @($diagnostic))
}

if (-not [string]::IsNullOrWhiteSpace($Partition) -and -not [string]::IsNullOrWhiteSpace($Filter)) {
    $diagnostic = 'FILTER FAILURE - specify either -Partition or -Filter, not both.'
    Write-Host $diagnostic
    Complete-MtpInvocation (New-MtpTerminalResult -Outcome failed -ExitCode $exitCodes.InvalidPartition -ResultsDirectory $null -Diagnostics @($diagnostic))
}

$filters = @($Filter)
$runLabel = 'summary'
if (-not [string]::IsNullOrWhiteSpace($Partition)) {
    $selected = @($partitions | Where-Object {
        $_.Name.Equals($Partition, [System.StringComparison]::OrdinalIgnoreCase)
    })
    if ($selected.Count -ne 1) {
        $valid = @($partitions | ForEach-Object Name) -join ', '
        $diagnostic = "UNKNOWN PARTITION '$Partition'. Valid manifest partitions: $valid"
        Write-Host $diagnostic
        Complete-MtpInvocation (New-MtpTerminalResult -Outcome failed -ExitCode $exitCodes.InvalidPartition -ResultsDirectory $null -Diagnostics @($diagnostic))
    }
    $filters = $selected[0].Filters
    $runLabel = $selected[0].Name
    if (-not $PSBoundParameters.ContainsKey('Target')) {
        $Target = 'tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj'
    }
}

if ($crossWorktree -and -not [IO.Path]::IsPathRooted($Target)) {
    try {
        $targetPath = [IO.Path]::GetFullPath((Join-Path $repoRoot $Target))
        if (-not (Test-Path -LiteralPath $targetPath -PathType Leaf)) {
            throw "Test target does not exist: $targetPath"
        }
    }
    catch {
        Stop-MtpCrossWorktreeTarget $_.Exception.Message
    }
}

$run = Invoke-MtpTestRun `
    -RepositoryRoot $repoRoot `
    -Manifest $manifest `
    -Target $Target `
    -Filters $filters `
    -RunLabel $runLabel `
    -Configuration $Configuration `
    -NoBuild:$NoBuild `
    -ResultsRoot $ResultsRoot `
    -RunnerPath $RunnerPath `
    -DotnetPath $DotnetPath `
    -AcceptanceAttributionReplayInput $AcceptanceAttributionReplayInput `
    -TestInput $TestInput `
    -TestSettingsFile $TestSettingsFile `
    -SlotTimingFile $SlotTimingFile `
    -AllowBreakaway:$AllowBreakaway `
    -TestHostTimeoutSeconds $TestHostTimeoutSeconds
Complete-MtpInvocation $run
