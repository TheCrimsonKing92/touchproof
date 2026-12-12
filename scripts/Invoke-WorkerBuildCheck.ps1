param(
    [Parameter(Mandatory = $true, Position = 0, ValueFromRemainingArguments = $true)]
    [string[]]$Projects,

    [string]$Configuration = "Debug",

    # Explicit operator bridge for worktrees dispatched before pinned scope metadata existed.
    [string]$InitializeScopeIntegrationBranch,

    [ValidateRange(1, 2147483)][int]$QueueSeconds = 720
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
if (Test-Path -LiteralPath (Join-Path (Get-Location).Path '.orchestrator-context\worker-build-channel.json') -PathType Leaf) {
    & (Join-Path $PSScriptRoot 'Request-HostWorkerBuild.ps1') -Projects $Projects -Configuration $Configuration
    exit $LASTEXITCODE
}
Import-Module (Join-Path $PSScriptRoot "WorkerBuildReceipt.psm1") -Force
Import-Module (Join-Path $PSScriptRoot "BuildAnalyzerArguments.psm1")
$buildReceiptModuleLoaded = $false
try {
    Import-Module (Join-Path $PSScriptRoot "BuildReceiptLedger.psm1") -Force -ErrorAction Stop
    $buildReceiptModuleLoaded = $true
}
catch {
    try { [Console]::Error.WriteLine('warning: build receipt ledger unavailable: module could not be loaded') }
    catch { }
}
. (Join-Path $PSScriptRoot 'WorkerBuildScopeToolCache.ps1')

function ConvertTo-SafePathSegment {
    param([string]$Value)
    $safe = ($Value.Trim().ToLowerInvariant().ToCharArray() | ForEach-Object {
        if ([char]::IsLetterOrDigit($_)) { $_ } else { '-' }
    }) -join ''
    $safe = $safe.Trim('-')
    if ([string]::IsNullOrWhiteSpace($safe)) {
        return "manual"
    }

    return $safe
}

function Get-BuildConcurrencySlotCount {
    $sourcePath = Join-Path $PSScriptRoot "..\src\Mcg.AgentOrchestrator.Infrastructure\Workspaces\DotnetBuildEnvironmentManager.cs"
    $source = Get-Content -LiteralPath $sourcePath -Raw
    $match = [regex]::Match($source, 'public const int BuildConcurrencySlotCount = (?<count>\d+);')
    if (-not $match.Success) {
        throw "Could not resolve BuildConcurrencySlotCount from $sourcePath"
    }

    return [int]$match.Groups["count"].Value
}

function Get-BuildSlotName {
    param(
        [string]$Value,
        [int]$SlotCount
    )
    if ([string]::IsNullOrWhiteSpace($Value)) {
        return "build-0"
    }

    [int]$hash = 0
    foreach ($ch in $Value.ToLowerInvariant().ToCharArray()) {
        $hash = ($hash + [int][char]$ch) % $SlotCount
    }

    return "build-$hash"
}

function Get-HostTempBase {
    $repositoryRoot = (Get-Location).Path
    $candidate = [System.IO.Path]::GetTempPath()
    if ($candidate.StartsWith($repositoryRoot, [System.StringComparison]::OrdinalIgnoreCase) -and
        -not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        $localTemp = Join-Path $env:LOCALAPPDATA "Temp"
        try {
            $probe = Join-Path $localTemp "mcg-dotnet-probe-$PID"
            New-Item -ItemType Directory -Force -Path $probe | Out-Null
            Remove-Item -LiteralPath $probe -Force -Recurse
            return $localTemp
        }
        catch {
            return $candidate
        }
    }

    return $candidate
}

function Get-BuildMaxCpuCount {
    $configured = $env:MCG_BUILD_MAXCPUCOUNT
    $value = 0
    if ([int]::TryParse($configured, [ref]$value) -and $value -gt 0) {
        return $value
    }

    return 1
}

function Test-ContainsOrdinalIgnoreCase {
    param(
        [string]$Value,
        [string]$Pattern
    )

    return $Value.IndexOf($Pattern, [System.StringComparison]::OrdinalIgnoreCase) -ge 0
}

function ConvertTo-OutputLines {
    param([object[]]$Output)

    return [string[]]@($Output | ForEach-Object { [string]$_ })
}

function Get-DiagnosticLines {
    param(
        [string[]]$Lines,
        [string]$Kind
    )

    $pattern = ": $Kind "
    return [string[]]@($Lines | Where-Object { Test-ContainsOrdinalIgnoreCase -Value $_ -Pattern $pattern })
}

function Get-DisplayPath {
    param(
        [string]$Root,
        [string]$Path
    )

    $normalizedRoot = $Root.TrimEnd([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar)
    if ($Path.StartsWith($normalizedRoot + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
        return $Path.Substring($normalizedRoot.Length + 1)
    }

    return $Path
}

function Get-GoalPrefix {
    $repositoryRoot = (Get-Location).Path
    $worktreeMarker = "$([System.IO.Path]::DirectorySeparatorChar).orchestrator-worktrees$([System.IO.Path]::DirectorySeparatorChar)"
    $worktreeIndex = $repositoryRoot.IndexOf($worktreeMarker, [System.StringComparison]::OrdinalIgnoreCase)
    if ($worktreeIndex -ge 0) {
        $prefixStart = $worktreeIndex + $worktreeMarker.Length
        $remaining = $repositoryRoot.Substring($prefixStart)
        $separatorIndex = $remaining.IndexOf([System.IO.Path]::DirectorySeparatorChar)
        if ($separatorIndex -ge 0) {
            $remaining = $remaining.Substring(0, $separatorIndex)
        }

        if (-not [string]::IsNullOrWhiteSpace($remaining)) {
            return $remaining
        }
    }

    $branch = (& git rev-parse --abbrev-ref HEAD 2>$null)
    if ($LASTEXITCODE -eq 0) {
        $branch = $branch.Trim()
        if ($branch.StartsWith("goal/", [System.StringComparison]::OrdinalIgnoreCase)) {
            return $branch.Substring("goal/".Length)
        }
    }

    return "manual"
}

function Clear-ArtifactsDirectory {
    param([string]$Path)
    if (Test-Path -LiteralPath $Path) {
        Remove-Item -LiteralPath $Path -Recurse -Force
    }

    New-Item -ItemType Directory -Force -Path $Path | Out-Null
}

function Test-OwnerMarkerMatches {
    param(
        [string]$Path,
        [string]$OwnerToken
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        return $false
    }

    try {
        $marker = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
        return [string]::Equals([string]$marker.ownerToken, $OwnerToken, [System.StringComparison]::Ordinal)
    }
    catch {
        return $false
    }
}

function Test-CustodyMarkerIsLive {
    param([object]$Marker)

    if ($null -eq $Marker -or [string]::IsNullOrWhiteSpace([string]$Marker.attemptId)) {
        return $false
    }

    $hintPath = [string]$Marker.livenessCheckHint
    if (-not [string]::IsNullOrWhiteSpace($hintPath) -and
        (Test-Path -LiteralPath $hintPath -PathType Leaf)) {
        try {
            $attempt = Get-Content -LiteralPath $hintPath -Raw | ConvertFrom-Json
            if (-not [string]::Equals(
                    [string]$attempt.attemptId,
                    [string]$Marker.attemptId,
                    [System.StringComparison]::Ordinal)) {
                return $false
            }

            $numericOutcome = 0
            $outcomeText = [string]$attempt.outcome
            $isRunning = [string]::Equals(
                $outcomeText,
                "Running",
                [System.StringComparison]::OrdinalIgnoreCase) -or
                ([int]::TryParse($outcomeText, [ref]$numericOutcome) -and $numericOutcome -eq 0)
            if (-not $isRunning) {
                return $false
            }

            $ownerProcessId = [int]$attempt.ownerProcessId
            if (-not [string]::Equals(
                    [string]$Marker.machineName,
                    [Environment]::MachineName,
                    [System.StringComparison]::OrdinalIgnoreCase)) {
                $lastHeartbeatAt = [DateTimeOffset]::MinValue
                return [DateTimeOffset]::TryParse([string]$attempt.lastHeartbeatAt, [ref]$lastHeartbeatAt) -and
                    ([DateTimeOffset]::UtcNow - $lastHeartbeatAt) -le [TimeSpan]::FromMinutes(2)
            }

            $owner = Get-Process -Id $ownerProcessId -ErrorAction SilentlyContinue
            if ($null -eq $owner) {
                return $false
            }

            $acquiredAt = [DateTimeOffset]::MinValue
            return -not [DateTimeOffset]::TryParse([string]$Marker.acquiredAt, [ref]$acquiredAt) -or
                $owner.StartTime.ToUniversalTime() -le $acquiredAt.UtcDateTime.AddSeconds(1)
        }
        catch {
            # Protect a live owner while its atomic lifecycle record is briefly unavailable.
        }
    }

    try {
        $acquiredAt = [DateTimeOffset]::MinValue
        $hasAcquiredAt = [DateTimeOffset]::TryParse([string]$Marker.acquiredAt, [ref]$acquiredAt)
        if (-not [string]::Equals(
                [string]$Marker.machineName,
                [Environment]::MachineName,
                [System.StringComparison]::OrdinalIgnoreCase)) {
            return $hasAcquiredAt -and
                ([DateTimeOffset]::UtcNow - $acquiredAt) -le [TimeSpan]::FromHours(6)
        }

        $owner = Get-Process -Id ([int]$Marker.ownerProcessId) -ErrorAction SilentlyContinue
        if ($null -eq $owner) {
            return $false
        }

        return -not $hasAcquiredAt -or
            $owner.StartTime.ToUniversalTime() -le $acquiredAt.UtcDateTime.AddSeconds(1)
    }
    catch {
        return $false
    }
}

function Assert-CustodyAllowsTakeover {
    param([string]$ArtifactsPath)

    $custodyPath = Join-Path $ArtifactsPath ".mcg-artifacts-custody.json"
    if (-not (Test-Path -LiteralPath $custodyPath -PathType Leaf)) {
        return
    }

    try {
        $marker = Get-Content -LiteralPath $custodyPath -Raw | ConvertFrom-Json
    }
    catch {
        return
    }

    if (-not [string]::IsNullOrWhiteSpace($env:MCG_ACCEPTANCE_GATE_ATTEMPT_ID) -and
        [string]::Equals(
            [string]$marker.attemptId,
            $env:MCG_ACCEPTANCE_GATE_ATTEMPT_ID,
            [System.StringComparison]::Ordinal)) {
        return
    }

    if (Test-CustodyMarkerIsLive -Marker $marker) {
        throw (
            "Artifact slot takeover refused because acceptance attempt '$([string]$marker.attemptId)' " +
            "has live custody of '$ArtifactsPath'. Wait for the acceptance attempt to reach a terminal state before retrying.")
    }
}

function Initialize-ArtifactsDirectory {
    param(
        [string]$Path,
        [string]$OwnerToken,
        [bool]$ForceClean
    )

    $ownerPath = Join-Path $Path ".mcg-artifacts-owner.json"
    $hasEntries = (Test-Path -LiteralPath $Path) -and $null -ne (Get-ChildItem -LiteralPath $Path -Force -ErrorAction SilentlyContinue | Select-Object -First 1)
    if ($ForceClean -or ($hasEntries -and -not (Test-OwnerMarkerMatches -Path $ownerPath -OwnerToken $OwnerToken))) {
        Assert-CustodyAllowsTakeover -ArtifactsPath $Path
        Clear-ArtifactsDirectory -Path $Path
    }
    else {
        New-Item -ItemType Directory -Force -Path $Path | Out-Null
    }

    $marker = [ordered]@{
        version = 1
        ownerToken = $OwnerToken
        ownerProcessId = $PID
        machineName = $env:COMPUTERNAME
        lastAcquiredAt = (Get-Date).ToUniversalTime().ToString("o")
    }
    ($marker | ConvertTo-Json -Depth 3) | Set-Content -LiteralPath $ownerPath
}

$repositoryRoot = (Get-Location).Path
$missingProjects = @()
$projectPaths = @(foreach ($project in $Projects) {
    $candidate = if ([System.IO.Path]::IsPathRooted($project)) {
        $project
    }
    else {
        Join-Path $repositoryRoot $project
    }

    if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
        $missingProjects += $project
        continue
    }

    (Resolve-Path -LiteralPath $candidate).Path
})

if ($missingProjects.Count -gt 0) {
    Write-Output "FAIL build: missing project(s) (Invoke-WorkerBuildCheck)"
    foreach ($project in $missingProjects) {
        Write-Output "error: project not found: $project"
    }
    exit 1
}

$safeGoalPrefix = ConvertTo-SafePathSegment -Value (Get-GoalPrefix)
$isolatedRoot = Get-IsolatedRootBase
$buildConcurrencySlotCount = Get-BuildConcurrencySlotCount
$buildSlotName = Get-BuildSlotName -Value $safeGoalPrefix -SlotCount $buildConcurrencySlotCount
$hashedBuildSlotIndex = [int]$buildSlotName.Substring("build-".Length)
$leaseId = "goal-$safeGoalPrefix"
$runRoot = Get-WorkerBuildRunRoot -Root $repositoryRoot
$leaseRoot = Join-Path $runRoot "lease"
$artifactsPath = Join-Path $runRoot "artifacts"
$canonicalArtifactsPath = $artifactsPath
$executionLockPath = Join-Path $isolatedRoot "build-slots\$buildSlotName.lock"
$hashedExecutionLockPath = $executionLockPath
New-Item -ItemType Directory -Force -Path $leaseRoot | Out-Null

$metadata = [ordered]@{
    version = 1
    goalPrefix = $safeGoalPrefix
    leaseId = $leaseId
    rootPath = $runRoot
    artifactsPath = $artifactsPath
    ownerProcessId = $PID
    machineName = $env:COMPUTERNAME
    lastUsedAt = (Get-Date).ToUniversalTime().ToString("o")
    lastAttemptName = "worker-build-check"
    staleLockCleared = $false
}
$leasePath = Join-Path $leaseRoot "lease.json"
$existingLeaseText = $null
try { $existingLeaseText = [System.IO.File]::ReadAllText($leasePath) }
catch [System.IO.FileNotFoundException] { }
catch [System.IO.DirectoryNotFoundException] { }

$existingLease = $null
$skipLeaseWrite = $false
$identityProperties = [System.Collections.Generic.List[string]]::new()
try {
    if ($null -ne $existingLeaseText) {
        try { $existingLease = [System.Text.Json.JsonDocument]::Parse($existingLeaseText) }
        catch [System.Text.Json.JsonException] { }
    }
    if ($null -ne $existingLease -and $existingLease.RootElement.ValueKind -eq [System.Text.Json.JsonValueKind]::Object) {
        $ownerProperty = [System.Text.Json.JsonElement]::new()
        $ownerId = 0
        if ($existingLease.RootElement.TryGetProperty("ownerProcessId", [ref]$ownerProperty) -and
            $ownerProperty.ValueKind -eq [System.Text.Json.JsonValueKind]::Number -and
            $ownerProperty.TryGetInt32([ref]$ownerId) -and $ownerId -gt 0 -and $ownerId -ne $PID) {
            $ownerProcess = $null
            try {
                $ownerProcess = [System.Diagnostics.Process]::GetProcessById($ownerId)
                $skipLeaseWrite = -not $ownerProcess.HasExited
            }
            catch [System.ArgumentException] { }
            catch {
                # An indeterminate liveness query cannot authorize replacing a foreign owner.
                $skipLeaseWrite = $true
            }
            finally {
                if ($null -ne $ownerProcess) { $ownerProcess.Dispose() }
            }
        }
        foreach ($name in @("goalId", "repositoryRoot")) {
            $property = [System.Text.Json.JsonElement]::new()
            if ($existingLease.RootElement.TryGetProperty($name, [ref]$property)) {
                # Carry raw JSON so nulls, nested values and date-like strings keep their values.
                $identityProperties.Add(('"{0}": {1}' -f $name, $property.GetRawText()))
            }
        }
    }

    if (-not $skipLeaseWrite) {
        # src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/DotnetBuildEnvironmentManager.cs supplies goalId and repositoryRoot.
        $metadataJson = $metadata | ConvertTo-Json -Depth 3
        if ($identityProperties.Count -gt 0) {
            $metadataJson = $metadataJson.TrimEnd().TrimEnd('}') + ",`n" + ($identityProperties -join ",`n") + "`n}"
        }
        $metadataJson | Set-Content -LiteralPath $leasePath
    }
}
finally {
    if ($null -ne $existingLease) { $existingLease.Dispose() }
}

$processTempPath = Join-Path (Join-Path (Get-HostTempBase) "pt\$leaseId") "$PID"
New-Item -ItemType Directory -Force -Path (Join-Path (Get-HostTempBase) "pt") | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path (Get-HostTempBase) "pt\$leaseId") | Out-Null
New-Item -ItemType Directory -Force -Path $processTempPath | Out-Null

$env:MCG_ORCHESTRATOR_REPOSITORY_ROOT = $repositoryRoot
$env:TEMP = $processTempPath
$env:TMP = $processTempPath
Remove-Item Env:MCG_WORKER_SANDBOX -ErrorAction SilentlyContinue
Remove-Item Env:MCG_WORKER_ACCOUNT -ErrorAction SilentlyContinue
Remove-Item Env:MCG_WORKER_CREDENTIAL_TARGET -ErrorAction SilentlyContinue

$lockStream = $null
$lockHeld = $false
$failureRecords = [System.Collections.Generic.List[object]]::new()
$exitCode = 0
$apparatusFailure = $null
$warningCount = 0
$capturedCharacterCount = 0
$runStopwatch = [System.Diagnostics.Stopwatch]::StartNew()
$runLogRoot = $null
$receiptPath = Join-Path $artifactsPath "worker-build-receipt.json"
$treeDigest = $null
$scope = $null
$scopeToolLease = $null
$projectResults = [System.Collections.Generic.List[object]]::new()
$buildReceiptMeter = $null
$receiptWarning = $null
$runId = "{0}-{1}-{2}" -f (Get-Date).ToUniversalTime().ToString("yyyyMMddTHHmmssfffZ"), $PID, ([Guid]::NewGuid().ToString("N").Substring(0, 8))
$holderLabel = "worker-build-check:goal-${safeGoalPrefix}:run-$runId"
$waitStartedAt = [DateTimeOffset]::UtcNow
$acquiredAt = $null
$headCommit = $null
$lockWaitTimedOut = $false
try {
    $lockDirectory = Split-Path -Parent $executionLockPath
    New-Item -ItemType Directory -Force -Path $lockDirectory | Out-Null
    $queueStopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    while (-not $lockHeld) {
        for ($offset = 0; $offset -lt $buildConcurrencySlotCount; $offset++) {
            $buildSlotIndex = ($hashedBuildSlotIndex + $offset) % $buildConcurrencySlotCount
            $buildSlotName = "build-$buildSlotIndex"
            $executionLockPath = Join-Path $isolatedRoot "build-slots\$buildSlotName.lock"
            $lockStream = [System.IO.File]::Open($executionLockPath, [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::ReadWrite)
            try {
                $lockStream.Lock(0, 1)
                $lockHeld = $true
            }
            catch [System.IO.IOException] {
                $lockStream.Dispose()
                $lockStream = $null
            }

            if ($lockHeld) { break }
        }

        if (-not $lockHeld) {
            if ($queueStopwatch.Elapsed.TotalSeconds -ge $QueueSeconds) {
                $queueStopwatch.Stop()
                $lockWaitTimedOut = $true
                throw "Build slot queue deadline reached."
            }

            Start-Sleep -Milliseconds 100
        }
    }

    $acquiredAt = [DateTimeOffset]::UtcNow
    if ($buildSlotIndex -ne $hashedBuildSlotIndex) {
        $artifactsPath = Join-Path $runRoot "artifacts-$buildSlotName"
    }
    try {
        $holder = [ordered]@{
            version = 1
            leaseId = $leaseId
            slotOwnerToken = $leaseId
            holderLabel = $holderLabel
            artifactsPath = $artifactsPath
            ownerProcessId = $PID
            machineName = [Environment]::MachineName
            acquiredAt = (Get-Date).ToUniversalTime().ToString("o")
        }
        [System.IO.File]::WriteAllText("$executionLockPath.owner.json", ($holder | ConvertTo-Json -Depth 3), [System.Text.UTF8Encoding]::new($false))
    }
    catch { } # Holder attribution is diagnostic; the OS lock remains authoritative.

    Initialize-ArtifactsDirectory -Path $artifactsPath -OwnerToken $leaseId -ForceClean $false
    Remove-Item -LiteralPath $receiptPath -Force -ErrorAction SilentlyContinue

    $isolatedArguments = @(
        "--artifacts-path",
        $artifactsPath,
        "-maxcpucount:$(Get-BuildMaxCpuCount)",
        "-p:BuildInParallel=false",
        "-clp:ErrorsOnly",
        "-tl:off"
    ) + @(Get-BuildAnalyzerArguments)

    $treeDigest = Get-WorktreeTreeDigest -Root $repositoryRoot -TemporaryRoot $processTempPath
    $headCommit = Get-WorktreeHeadCommit -Root $repositoryRoot
    $scopeMetadataPath = Join-Path $repositoryRoot ".orchestrator-context\worker-build-scope.json"
    $initialScopeMetadataDigest = if (Test-Path -LiteralPath $scopeMetadataPath -PathType Leaf) {
        (Get-FileHash -LiteralPath $scopeMetadataPath -Algorithm SHA256).Hash.ToLowerInvariant()
    } else { "none" }

    $runLogRoot = Join-Path $artifactsPath "worker-build-logs\$runId"
    New-Item -ItemType Directory -Force -Path $runLogRoot | Out-Null

    # Bootstrap under this invocation's custody. Tool compilation provides no project coverage credit.
    # Keep transient dependency outputs off deeply nested goal/fixture artifact paths on Windows;
    # the durable bootstrap log stays with this invocation's project logs.
    $scopeToolProject = Join-Path $PSScriptRoot "WorkerBuildScopeTool\WorkerBuildScopeTool.csproj"
    $scopeToolRoot = Join-Path $processTempPath "scope-tool"
    $scopeToolBin = Join-Path $scopeToolRoot "bin"
    $scopeToolLog = Join-Path $runLogRoot "scope-bootstrap.txt"
    $scopeTool = Resolve-WorkerBuildScopeTool -ToolProject $scopeToolProject -WorkingDirectory $repositoryRoot -BuildRoot $scopeToolRoot -BuildBin $scopeToolBin -BootstrapLog $scopeToolLog
    $scopeToolLease = $scopeTool.Lease
    Write-Output $scopeTool.Line
    if ($scopeTool.Failure) { throw $scopeTool.Failure }
    $scopeToolDll = $scopeTool.Dll
    if (-not (Test-Path -LiteralPath $scopeToolDll -PathType Leaf)) { throw "worker build scope tool output missing: $scopeToolDll" }
    $scopeResultPath = Join-Path $processTempPath "scope.json"
    $scopeArguments = @($repositoryRoot, $scopeResultPath)
    if (-not [string]::IsNullOrWhiteSpace($InitializeScopeIntegrationBranch)) {
        $scopeArguments += @("--initialize-legacy-goal", $InitializeScopeIntegrationBranch)
    }
    $scopeArguments += $Projects
    $scopeOutput = @(& dotnet $scopeToolDll @scopeArguments 2>&1)
    if ($LASTEXITCODE -ne 0) { throw "worker build scope discovery failed: $($scopeOutput -join ' ')" }
    $scope = Get-Content -LiteralPath $scopeResultPath -Raw | ConvertFrom-Json
    if ($scope.MetadataDigest -ne $initialScopeMetadataDigest -and
        -not ($initialScopeMetadataDigest -eq "none" -and -not [string]::IsNullOrWhiteSpace($InitializeScopeIntegrationBranch))) {
        throw "worker build scope metadata changed during bootstrap"
    }
    $projectPaths = @($scope.Projects | ForEach-Object { Join-Path $repositoryRoot $_ })
    Write-Output "build-scope: requested=$($scope.RequestedProjects -join ',') required=$($scope.RequiredProjects -join ',') projects=$($scope.Projects -join ',')"

    $plan = Get-WorkerBuildInvocationPlan -Root $repositoryRoot -Projects $projectPaths -Configuration $Configuration -ArtifactsPath $artifactsPath -TraversalDirectory $processTempPath
    Write-Output "build-plan: mode=$($plan.Mode) projects=$($projectPaths.Count) separate-evaluations=$($plan.SeparateEvaluations) traversal-evaluations=$($plan.TraversalEvaluations)"
    $traversalLines = @()
    $traversalResults = @{}
    if ($plan.Mode -eq 'traversal') {
        $traversalLogPath = Join-Path $runLogRoot 'traversal-output.txt'
        $buildArguments = $plan.Invocations[0]
        $fileLoggerArguments = @('-fl', "-flp:LogFile=$traversalLogPath;Verbosity=normal;Encoding=UTF-8;Append=false")
        if ($buildReceiptModuleLoaded) { $buildReceiptMeter = Start-BuildReceiptMeter }
        $traversalOutput = @(& dotnet @buildArguments @fileLoggerArguments 2>&1)
        $traversalExitCode = $LASTEXITCODE
        try {
            if (-not (Test-Path -LiteralPath $traversalLogPath -PathType Leaf)) { throw 'Traversal detailed output is missing.' }
            $traversalLines = [string[]]@(Get-Content -LiteralPath $traversalLogPath)
            if (-not (Test-Path -LiteralPath $plan.ResultsPath -PathType Leaf)) { throw 'Traversal results file is missing.' }
            foreach ($line in [System.IO.File]::ReadAllLines($plan.ResultsPath)) {
                if ($line -notmatch '^(\d+)\|(True|False)$') { throw "Invalid traversal result: $line" }
                $order = [int]$Matches[1]
                if ($order -lt 1 -or $order -gt $projectPaths.Count -or $traversalResults.ContainsKey($order)) { throw "Unexpected traversal result order: $order" }
                $traversalResults[$order] = if ($Matches[2] -eq 'True') { 0 } else { 1 }
            }
            if ($traversalResults.Count -ne $projectPaths.Count) { throw 'Traversal project results are incomplete.' }
            if ($traversalExitCode -ne 0 -and @($traversalResults.Values | Where-Object { $_ -ne 0 }).Count -eq 0) {
                throw "Traversal exited $traversalExitCode despite successful project results."
            }
        }
        catch {
            $failureRecords.Add([pscustomobject]@{ Project = 'traversal'; LogPath = $traversalLogPath; Lines = (ConvertTo-OutputLines -Output $traversalOutput) })
            throw
        }
    }

    for ($projectIndex = 0; $projectIndex -lt $projectPaths.Count; $projectIndex++) {
        $projectPath = $projectPaths[$projectIndex]
        $relativeProject = Get-DisplayPath -Root $repositoryRoot -Path $projectPath
        $safeProjectName = ConvertTo-SafePathSegment -Value ([System.IO.Path]::GetFileNameWithoutExtension($projectPath))
        $logPath = Join-Path $runLogRoot ("{0:D2}-{1}.log" -f ($projectIndex + 1), $safeProjectName)
        $fileLoggerArguments = @(
            "-fl",
            "-flp:LogFile=$logPath;Verbosity=normal;Encoding=UTF-8;Append=false"
        )
        if ($plan.Mode -eq 'direct') {
            if ($buildReceiptModuleLoaded -and $null -eq $buildReceiptMeter) { $buildReceiptMeter = Start-BuildReceiptMeter }
            $output = @(& dotnet build $projectPath --nologo --configuration $Configuration --verbosity minimal @isolatedArguments @fileLoggerArguments 2>&1)
            $projectExitCode = $LASTEXITCODE
        }
        else {
            $order = '{0:D2}' -f ($projectIndex + 1)
            $begin = @()
            $end = @()
            for ($lineIndex = 0; $lineIndex -lt $traversalLines.Count; $lineIndex++) {
                if ($traversalLines[$lineIndex] -match "WorkerBuildProjectBegin:$order\s*$") { $begin += $lineIndex }
                if ($traversalLines[$lineIndex] -match "WorkerBuildProjectEnd:$order\s*$") { $end += $lineIndex }
            }
            if ($begin.Count -ne 1 -or $end.Count -ne 1 -or $end[0] -le $begin[0]) {
                throw "Traversal diagnostic segment missing or duplicated for $relativeProject."
            }
            $output = @($traversalLines[($begin[0])..($end[0])])
            [System.IO.File]::WriteAllLines($logPath, [string[]]$output, [System.Text.UTF8Encoding]::new($false))
            $projectExitCode = $traversalResults[$projectIndex + 1]
        }
        $projectResults.Add([pscustomobject]@{ project = $relativeProject; exitCode = $projectExitCode; logPath = $logPath })
        $outputLines = ConvertTo-OutputLines -Output $output
        if ($projectExitCode -ne 0) {
            $exitCode = 1
            $failureRecords.Add([pscustomobject]@{
                Project = $relativeProject
                LogPath = $logPath
                Lines = $outputLines
            })
        }

        try {
            if (-not (Test-Path -LiteralPath $logPath -PathType Leaf)) {
                throw "MSBuild did not create the detailed file logger output."
            }

            $detailedOutputLines = [string[]]@(Get-Content -LiteralPath $logPath)
            $warningCount += @(Get-DiagnosticLines -Lines $detailedOutputLines -Kind "warning").Count
            $capturedCharacterCount += [System.IO.File]::ReadAllText($logPath).Length
        }
        catch {
            if ($projectExitCode -eq 0) {
                $failureRecords.Add([pscustomobject]@{
                    Project = $relativeProject
                    LogPath = $logPath
                    Lines = $outputLines
                })
            }
            $exitCode = 1
            $apparatusFailure = "could not retain detailed build log '$logPath': $($_.Exception.Message)"
            break
        }
    }
}
catch {
    $exitCode = 1
    if (-not $lockWaitTimedOut) { $apparatusFailure = $_.Exception.Message }
}
finally {
    try {
        if ($null -ne $buildReceiptMeter) { Stop-BuildReceiptMeter -Meter $buildReceiptMeter }
        # Publish the actual output identity while slot custody still protects this build.
        if ($lockHeld) {
            $receiptWarning = $null
            if ([string]::IsNullOrWhiteSpace($treeDigest)) {
                $exitCode = 1
                $apparatusFailure = "tree digest could not be computed"
                $receiptWarning = "warning: worker build receipt unavailable: tree digest could not be computed"
            }
            else {
                try {
                    $finalDigest = Get-WorktreeTreeDigest -Root $repositoryRoot -TemporaryRoot $processTempPath
                    if ($finalDigest -ne $treeDigest) {
                        $exitCode = 1
                        $apparatusFailure = "worktree identity changed during worker build"
                    }
                    if ($null -eq $scope) {
                        $exitCode = 1
                        if ([string]::IsNullOrWhiteSpace($apparatusFailure)) {
                            $apparatusFailure = "worker build scope was not resolved"
                        }
                    }
                    else {
                        # Re-read immutable inputs and scope; metadata is internal and outside the source tree digest.
                        $finalScopePath = Join-Path $processTempPath "final-scope.json"
                        $scopeOutput = @(& dotnet $scopeToolDll $repositoryRoot $finalScopePath @Projects 2>&1)
                        if ($LASTEXITCODE -ne 0) { throw "final worker build scope discovery failed: $($scopeOutput -join ' ')" }
                        $finalScope = Get-Content -LiteralPath $finalScopePath -Raw | ConvertFrom-Json
                        if ($finalScope.Identity -ne $scope.Identity) {
                            $exitCode = 1
                            $apparatusFailure = "worker build scope identity changed during build"
                        }
                        if ($projectResults.Count -ne $projectPaths.Count) {
                            $exitCode = 1
                            $apparatusFailure = "worker build project execution evidence incomplete"
                        }
                    }
                    $receipt = [ordered]@{
                        schemaVersion = 1
                        treeDigest = $treeDigest
                        finalTreeDigest = $finalDigest
                        digestAlgorithm = "wbc1:git-tree"
                        buildOutcome = if ($exitCode -eq 0) { "success" } else { "failure" }
                        generatedAtUtc = (Get-Date).ToUniversalTime().ToString("o")
                        worktreeRoot = $repositoryRoot
                        configuration = $Configuration
                        artifactsPath = [System.IO.Path]::GetFullPath($artifactsPath)
                        buildProperties = [ordered]@{ UseArtifactsOutput = "true"; ArtifactsPath = [System.IO.Path]::GetFullPath($artifactsPath); BuildInParallel = "false" }
                        projects = @($projectPaths | ForEach-Object { Get-DisplayPath -Root $repositoryRoot -Path $_ })
                        scopeIdentity = if ($null -ne $scope) { $scope.Identity } else { "unresolved" }
                        scopeMetadataDigest = if ($null -ne $scope) { $scope.MetadataDigest } else { "unresolved" }
                        scopeStableDigest = if ($null -ne $scope) { $scope.StableMetadataDigest } else { "unresolved" }
                        projectResults = @($projectResults.ToArray())
                    }
                    New-Item -ItemType Directory -Force -Path $canonicalArtifactsPath | Out-Null
                    $temporaryReceipt = Join-Path $canonicalArtifactsPath ("worker-build-receipt-$PID.tmp")
                    [System.IO.File]::WriteAllText($temporaryReceipt, ($receipt | ConvertTo-Json -Depth 5), [System.Text.UTF8Encoding]::new($false))
                    Move-Item -LiteralPath $temporaryReceipt -Destination $receiptPath -Force
                }
                catch {
                    $exitCode = 1
                    $apparatusFailure = "could not publish worker build receipt: $($_.Exception.Message)"
                    $receiptWarning = "warning: worker build receipt unavailable: could not write receipt"
                }
            }
        }
    }
    finally {
        if ($null -ne $scopeToolLease) { $scopeToolLease.Dispose() }
    }
    if ($lockHeld -and $null -ne $buildReceiptMeter) {
        Write-BuildReceipt -Root $repositoryRoot -GoalPrefix $safeGoalPrefix -Tree $treeDigest -Projects @($projectPaths | ForEach-Object { Get-DisplayPath -Root $repositoryRoot -Path $_ }) -Meter $buildReceiptMeter
    }
    if ($lockHeld -or $lockWaitTimedOut) {
        try {
            $releasedAt = [DateTimeOffset]::UtcNow
            $waitUntil = if ($lockHeld) { $acquiredAt } else { $releasedAt }
            $waitMs = [Math]::Max(0, [Math]::Floor(($waitUntil - $waitStartedAt).TotalMilliseconds)).ToString('0', [Globalization.CultureInfo]::InvariantCulture)
            $holdReason = "holder=$holderLabel waitMs=$waitMs"
            if ($lockHeld) {
                $heldMs = [Math]::Max(0, [Math]::Floor(($releasedAt - $acquiredAt).TotalMilliseconds)).ToString('0', [Globalization.CultureInfo]::InvariantCulture)
                $recordTree = if ([string]::IsNullOrWhiteSpace($treeDigest)) { 'unresolved' } else { $treeDigest }
                $recordHead = if ([string]::IsNullOrWhiteSpace($headCommit)) { 'unresolved' } else { $headCommit }
                $outcome = if ($exitCode -eq 0) { 'success' } else { 'failure' }
                $holdReason = "holder=$holderLabel acquiredAt=$($acquiredAt.UtcDateTime.ToString('o')) heldMs=$heldMs waitMs=$waitMs tree=$recordTree head=$recordHead configuration=$Configuration outcome=$outcome"
            }
            $holdEntry = [ordered]@{
                version = 1
                recordedAt = $releasedAt.UtcDateTime.ToString('o')
                event = if ($lockHeld) { 'LEASE_HELD' } else { 'LEASE_WAIT_TIMEOUT' }
                processId = $PID
                slot = if ($lockHeld) { $buildSlotName } else { 'none' }
                leaseId = $leaseId
                reclaimedProcessId = $null
                decision = if ($lockHeld) { 'released' } else { 'timed-out' }
                triggerPath = if ($lockHeld -and $null -ne $runLogRoot) { $runLogRoot } else { '' }
                reason = $holdReason
            }
            $pendingPath = Join-Path (Split-Path -Parent $executionLockPath) ("build-slot-holds.jsonl.pending-$([Guid]::NewGuid().ToString('N')).jsonl")
            $pendingTemporaryPath = "$pendingPath.tmp"
            [System.IO.File]::WriteAllText($pendingTemporaryPath, (($holdEntry | ConvertTo-Json -Compress) + [Environment]::NewLine), [System.Text.UTF8Encoding]::new($false))
            Move-Item -LiteralPath $pendingTemporaryPath -Destination $pendingPath
        }
        catch { } # Attribution never changes the build result or slot release.
    }
    if ($lockHeld -and $null -ne $lockStream) {
        try {
            $holderPath = "$executionLockPath.owner.json"
            $holder = Get-Content -LiteralPath $holderPath -Raw | ConvertFrom-Json
            if ($holder.ownerProcessId -eq $PID) {
                Remove-Item -LiteralPath $holderPath -Force
            }
        }
        catch { } # Do not let diagnostic cleanup prevent releasing the slot.
        $lockStream.Unlock(0, 1)
        $lockStream.Dispose()
    }

    Remove-Item -LiteralPath $processTempPath -Force -Recurse -ErrorAction SilentlyContinue
}

$runStopwatch.Stop()
if ($null -ne $receiptWarning) { Write-Output $receiptWarning }
$logSummary = if ([string]::IsNullOrWhiteSpace($runLogRoot)) { "unavailable" } else { $runLogRoot }
if ($lockWaitTimedOut) {
    Write-Output "worker-build-check: outcome=CapacityBeforeStart; queue_seconds=$QueueSeconds; waited_ms=$($queueStopwatch.ElapsedMilliseconds); build-slot capacity: no compiler ran because every host build slot stayed busy for the whole queue wait; this is not a code verdict."
}
elseif ($exitCode -eq 0) {
    Write-Output "PASS build: 0 errors (Invoke-WorkerBuildCheck) projects=$($projectPaths.Count) warnings=$warningCount captured_chars=$capturedCharacterCount elapsed_ms=$($runStopwatch.ElapsedMilliseconds) logs=$logSummary"
}
else {
    $errorLines = [string[]]@($failureRecords | ForEach-Object { Get-DiagnosticLines -Lines $_.Lines -Kind "error" })
    $errorCount = @($errorLines).Count
    if ($errorCount -eq 0) {
        $errorCount = 1
    }

    Write-Output "FAIL build: $errorCount error(s) (Invoke-WorkerBuildCheck) projects=$($projectPaths.Count) warnings=$warningCount captured_chars=$capturedCharacterCount elapsed_ms=$($runStopwatch.ElapsedMilliseconds) logs=$logSummary"
    if (-not [string]::IsNullOrWhiteSpace($apparatusFailure)) {
        Write-Output "error: build-check apparatus failure: $apparatusFailure"
    }

    $remainingContextLines = 4
    foreach ($record in $failureRecords) {
        Write-Output "project: $($record.Project)"
        Write-Output "complete-log: $($record.LogPath)"
        foreach ($line in (Get-DiagnosticLines -Lines $record.Lines -Kind "error")) {
            Write-Output $line
        }

        if ($remainingContextLines -gt 0) {
            $contextLines = [string[]]@($record.Lines | Where-Object {
                -not [string]::IsNullOrWhiteSpace($_) -and
                -not (Test-ContainsOrdinalIgnoreCase -Value $_ -Pattern ": error ")
            } | Select-Object -Last $remainingContextLines)
            foreach ($line in $contextLines) {
                Write-Output "context: $line"
            }
            $remainingContextLines -= $contextLines.Count
        }
    }
}

exit $exitCode
