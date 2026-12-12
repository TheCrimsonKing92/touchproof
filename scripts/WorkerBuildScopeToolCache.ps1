# Scope-tool outputs are immutable after publication. Only the publishing phase holds
# the per-entry file lock; source hashing and compilation never serialize helpers.
function Get-WorkerBuildScopeToolCacheRoot {
    if (-not [string]::IsNullOrWhiteSpace($env:MCG_WORKER_BUILD_SCOPE_TOOL_CACHE)) {
        $override = $env:MCG_WORKER_BUILD_SCOPE_TOOL_CACHE
        if (-not [IO.Path]::IsPathRooted($override)) { $override = Join-Path (Get-Location).Path $override }
        return [IO.Path]::GetFullPath($override)
    }
    $local = $env:LOCALAPPDATA
    if ([string]::IsNullOrWhiteSpace($local)) { $local = [Environment]::GetFolderPath('LocalApplicationData') }
    if ([string]::IsNullOrWhiteSpace($local)) { throw 'Scope tool cache requires local application data.' }
    return [IO.Path]::GetFullPath((Join-Path $local 'Mcg.AgentOrchestrator\tool-cache\worker-build-scope'))
}

function Invoke-WorkerBuildScopeGit {
    param([string]$Root, [string[]]$Arguments, [string]$InputText = '')
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = 'git'
    $info.WorkingDirectory = $Root
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $utf8 = [Text.UTF8Encoding]::new($false)
    $info.StandardOutputEncoding = $utf8
    $info.StandardErrorEncoding = $utf8
    $savedInputEncoding = $null
    if ($null -ne $info.PSObject.Properties['StandardInputEncoding']) {
        $info.StandardInputEncoding = $utf8
    }
    else {
        # .NET Framework uses Console.InputEncoding to initialize the stdin writer
        # during Start(), which can emit a preamble before any BaseStream write.
        $consoleInputEncoding = [Console]::InputEncoding
        if ($consoleInputEncoding.GetPreamble().Length -gt 0) { $savedInputEncoding = $consoleInputEncoding }
    }
    # Quote using the Windows argv convention, including trailing backslashes.
    $info.Arguments = (@('-c', 'core.fsmonitor=false', '-c', 'gc.auto=0') + $Arguments | ForEach-Object {
        '"' + [regex]::Replace([regex]::Replace($_, '(\\*)"', '$1$1\"'), '(\\+)$', '$1$1') + '"'
    }) -join ' '
    foreach ($name in @('GIT_DIR', 'GIT_WORK_TREE', 'GIT_COMMON_DIR', 'GIT_INDEX_FILE', 'GIT_OBJECT_DIRECTORY', 'GIT_ALTERNATE_OBJECT_DIRECTORIES')) {
        $info.EnvironmentVariables.Remove($name)
    }
    $info.EnvironmentVariables['GIT_OPTIONAL_LOCKS'] = '0'
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $info
    try {
        try {
            if ($null -ne $savedInputEncoding) { [Console]::InputEncoding = $utf8 }
            if (-not $process.Start()) { throw 'Could not start scope tool Git process.' }
        }
        finally {
            if ($null -ne $savedInputEncoding) { [Console]::InputEncoding = $savedInputEncoding }
        }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $inputBytes = $utf8.GetBytes($InputText)
        $process.StandardInput.BaseStream.Write($inputBytes, 0, $inputBytes.Length)
        $process.StandardInput.BaseStream.Close()
        if (-not $process.WaitForExit(60000)) {
            $process.Kill()
            $process.WaitForExit()
            throw 'Scope tool Git process did not exit within the hang guard.'
        }
        $output = $stdout.GetAwaiter().GetResult()
        $errorText = $stderr.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { throw "Scope tool Git command failed: $($Arguments[0]) exit=$($process.ExitCode) $errorText" }
        return $output
    }
    finally { $process.Dispose() }
}

function Get-WorkerBuildScopeToolDigest {
    param([string]$ToolProject, [string]$WorkingDirectory)
    $project = [IO.Path]::GetFullPath($ToolProject)
    $root = (Invoke-WorkerBuildScopeGit -Root ([IO.Path]::GetDirectoryName($project)) -Arguments @('rev-parse', '--show-toplevel')).Trim()
    $root = [IO.Path]::GetFullPath($root).TrimEnd('\', '/')
    $prefix = $root + [IO.Path]::DirectorySeparatorChar
    $projects = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($project)
    while ($pending.Count -gt 0) {
        $current = $pending.Pop()
        if (-not $current.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw "Scope tool project is outside home repository: $current" }
        if (-not $projects.Add($current)) { continue }
        $directory = [IO.Path]::GetDirectoryName($current)
        [void]$paths.Add($(if ($directory -eq $root) { '.' } else { $directory.Substring($prefix.Length).Replace('\', '/') }))
        [xml]$xml = [IO.File]::ReadAllText($current)
        foreach ($reference in $xml.SelectNodes('//*[local-name()="ProjectReference"]')) {
            $include = $reference.GetAttribute('Include')
            if ([string]::IsNullOrWhiteSpace($include) -or $include -match '[$@*?;]') { throw "Unsupported scope tool ProjectReference: $include" }
            $pending.Push([IO.Path]::GetFullPath((Join-Path $directory $include)))
        }
        while ($directory.Length -ge $root.Length) {
            foreach ($leaf in @('Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props', 'Directory.Build.rsp', 'global.json')) {
                $relative = if ($directory -eq $root) { $leaf } else { $directory.Substring($prefix.Length).Replace('\', '/') + '/' + $leaf }
                [void]$paths.Add($relative)
            }
            if ($directory -eq $root) { break }
            $directory = [IO.Path]::GetDirectoryName($directory)
        }
    }
    $specs = @($paths | ForEach-Object { ':(literal)' + $_ })
    $files = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $listing = Invoke-WorkerBuildScopeGit -Root $root -Arguments (@('ls-files', '--stage', '-z', '--') + $specs)
    foreach ($record in $listing.Split([char]0)) {
        if ($record.Length -eq 0) { continue }
        if ($record -notmatch '^(\d+) ([a-f0-9]+) 0\t(.+)$') { throw 'Unmerged or invalid scope tool index entry.' }
        $files[$Matches[3]] = $Matches[1] + "`t" + $Matches[2]
    }
    $status = Invoke-WorkerBuildScopeGit -Root $root -Arguments (@('status', '--porcelain=v2', '-z', '--untracked-files=all', '--') + $specs)
    $records = $status.Split([char]0)
    $changed = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    for ($i = 0; $i -lt $records.Length; $i++) {
        $record = $records[$i]
        if ($record.Length -eq 0) { continue }
        if ($record.StartsWith('? ')) { $changed[$record.Substring(2)] = '100644'; continue }
        if ($record.StartsWith('1 ') -or $record.StartsWith('2 ')) {
            $rename = $record.StartsWith('2 ')
            $parts = $record -split ' ', $(if ($rename) { 10 } else { 9 })
            $path = $parts[$parts.Length - 1]
            if ($parts[5] -eq '000000') { [void]$files.Remove($path) }
            else { $changed[$path] = $parts[5] }
            if ($rename) { $i++ } # original path is a separate NUL-delimited record
        }
        else { throw 'Unsupported scope tool working-tree status.' }
    }
    if ($changed.Count -gt 0) {
        $names = [string[]]@($changed.Keys)
        [Array]::Sort($names, [StringComparer]::Ordinal)
        # Git's stdin-paths accepts C-quoted paths, so whitespace and non-ASCII
        # filenames cannot split the input or depend on the shell code page.
        $inputLines = @($names | ForEach-Object { '"' + $_.Replace('\', '\\').Replace('"', '\"').Replace("`n", '\n').Replace("`r", '\r').Replace("`t", '\t') + '"' })
        $hashes = (Invoke-WorkerBuildScopeGit -Root $root -Arguments @('hash-object', '--stdin-paths') -InputText (($inputLines -join "`n") + "`n")).TrimEnd("`r", "`n") -split '\r?\n'
        if ($hashes.Count -ne $names.Length) { throw 'Scope tool content identity count mismatch.' }
        for ($i = 0; $i -lt $names.Length; $i++) {
            if ($hashes[$i] -notmatch '^[a-f0-9]{40}([a-f0-9]{24})?$') { throw 'Invalid scope tool content identity.' }
            $files[$names[$i]] = $changed[$names[$i]] + "`t" + $hashes[$i]
        }
    }
    Push-Location -LiteralPath $WorkingDirectory
    try {
        $sdk = @(& dotnet --version 2>&1)
        if ($LASTEXITCODE -ne 0 -or $sdk.Count -ne 1 -or [string]::IsNullOrWhiteSpace([string]$sdk[0])) { throw 'Scope tool SDK version unavailable.' }
    }
    finally { Pop-Location }
    $builder = [Text.StringBuilder]::new("wbst-digest-v1`nsdk`t$($sdk[0])`n")
    $ordered = [string[]]@($files.Keys)
    [Array]::Sort($ordered, [StringComparer]::Ordinal)
    foreach ($path in $ordered) {
        # Length-prefix paths to avoid ambiguity even when filenames contain newlines.
        [void]$builder.Append("f`t$($files[$path])`t$($path.Length):$path`n")
    }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($builder.ToString())))).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

function Test-WorkerBuildScopeToolCacheEntry {
    param([string]$Entry, [string]$Digest)
    try {
        $manifest = Get-Content -LiteralPath (Join-Path $Entry 'manifest.json') -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
        $dll = Join-Path $Entry 'WorkerBuildScopeTool.dll'
        return ($manifest.sourceDigest -is [string] -and $manifest.dllSha256 -is [string] -and
            $manifest.sourceDigest -ceq $Digest -and
            $manifest.dllSha256 -cmatch '^[a-f0-9]{64}$' -and
            (Test-Path -LiteralPath (Join-Path $Entry 'WorkerBuildScopeTool.runtimeconfig.json') -PathType Leaf) -and
            (Test-Path -LiteralPath (Join-Path $Entry 'WorkerBuildScopeTool.deps.json') -PathType Leaf) -and
            (Get-FileHash -LiteralPath $dll -Algorithm SHA256 -ErrorAction Stop).Hash.ToLowerInvariant() -ceq $manifest.dllSha256)
    }
    catch { return $false }
}

function Get-WorkerBuildScopeToolCacheLease {
    param([string]$Entry, [string]$Digest)
    try {
        # Readers share the published manifest. Omitting Delete blocks directory
        # retirement on Windows without updating the entry's written time.
        $lease = [IO.File]::Open((Join-Path $Entry 'manifest.json'), 'Open', 'Read', 'Read')
    }
    catch [IO.IOException] { return $null }
    catch [UnauthorizedAccessException] { return $null }

    $valid = $false
    try {
        $valid = Test-WorkerBuildScopeToolCacheEntry -Entry $Entry -Digest $Digest
        if ($valid) { return $lease }
    }
    finally {
        if (-not $valid) { $lease.Dispose() }
    }
}

function Get-WorkerBuildScopeToolDepsProperty {
    param($Object, [string]$Name)
    if ($Object -is [pscustomobject]) {
        $property = $Object.PSObject.Properties[$Name]
        if ($null -ne $property) { return ,$property.Value }
    }
}

function Get-WorkerBuildScopeToolHostRids {
    param($RuntimeGraph, [string]$BootstrapLog)
    foreach ($line in Get-Content -LiteralPath $BootstrapLog -ErrorAction Stop) {
        if ($line -cmatch '^(?<rid>(?<platform>[a-z0-9-]+)-(?<arch>[a-z0-9]+))$') {
            $hostRid = $Matches.rid
            $platform = $Matches.platform
            $architecture = $Matches.arch
            $hostRid
            $fallbacks = Get-WorkerBuildScopeToolDepsProperty $RuntimeGraph $hostRid
            if ($null -ne $fallbacks) {
                $fallbacks
                return
            }
            $platform
            if ($platform -eq 'linux-musl') { "linux-$architecture"; 'linux' }
            if ($platform -ne 'win') { "unix-$architecture"; 'unix' }
            'any'
            return
        }
    }
    throw 'Scope tool host runtime identifier is missing from the bootstrap build output.'
}

function Get-WorkerBuildScopeToolRuntimeClosure {
    param([string]$BuildBin, [string]$BootstrapLog)
    $depsFile = 'WorkerBuildScopeTool.deps.json'
    $deps = Get-Content -LiteralPath (Join-Path $BuildBin $depsFile) -Raw -Encoding UTF8 -ErrorAction Stop |
        ConvertFrom-Json -ErrorAction Stop
    $runtimeTarget = Get-WorkerBuildScopeToolDepsProperty $deps 'runtimeTarget'
    $targetName = Get-WorkerBuildScopeToolDepsProperty $runtimeTarget 'name'
    if ($targetName -isnot [string] -or [string]::IsNullOrWhiteSpace($targetName)) {
        throw 'Scope tool dependency manifest is invalid.'
    }
    $target = Get-WorkerBuildScopeToolDepsProperty (Get-WorkerBuildScopeToolDepsProperty $deps 'targets') $targetName
    $libraries = Get-WorkerBuildScopeToolDepsProperty $deps 'libraries'
    if ($target -isnot [pscustomobject] -or $libraries -isnot [pscustomobject] -or -not @($target.PSObject.Properties).Count) {
        throw 'Scope tool dependency manifest is invalid.'
    }
    $hostRids = @(Get-WorkerBuildScopeToolHostRids (Get-WorkerBuildScopeToolDepsProperty $deps 'runtimes') -BootstrapLog $BootstrapLog)
    $paths = [Collections.Generic.List[string]]::new()
    $paths.AddRange([string[]]@('WorkerBuildScopeTool.dll', 'WorkerBuildScopeTool.runtimeconfig.json', $depsFile))
    $assetTypes = @('runtime', 'native', 'resources')
    foreach ($library in $target.PSObject.Properties) {
        if ($library.Value -isnot [pscustomobject] -or $null -eq $libraries.PSObject.Properties[$library.Name]) {
            throw "Scope tool dependency manifest has an invalid library: $($library.Name)"
        }
        if (Get-WorkerBuildScopeToolDepsProperty $library.Value 'compileOnly') { continue }

        $runtimeTargets = Get-WorkerBuildScopeToolDepsProperty $library.Value 'runtimeTargets'
        $byTypeAndRid = @{}
        if ($null -ne $runtimeTargets) {
            if ($runtimeTargets -isnot [pscustomobject]) { throw 'Scope tool dependency manifest has invalid runtime targets.' }
            foreach ($asset in $runtimeTargets.PSObject.Properties) {
                $type = Get-WorkerBuildScopeToolDepsProperty $asset.Value 'assetType'
                $rid = Get-WorkerBuildScopeToolDepsProperty $asset.Value 'rid'
                if ($type -notin $assetTypes -or $rid -isnot [string] -or [string]::IsNullOrWhiteSpace($rid)) {
                    throw "Scope tool dependency manifest has an invalid runtime target: $($asset.Name)"
                }
                $key = "$type/$rid"
                if (-not $byTypeAndRid.ContainsKey($key)) { $byTypeAndRid[$key] = [Collections.Generic.List[Management.Automation.PSPropertyInfo]]::new() }
                $byTypeAndRid[$key].Add($asset)
            }
        }

        foreach ($type in $assetTypes) {
            # Host policy selects one RID group per asset type and library.
            $assets = $null
            foreach ($rid in $hostRids) {
                $assets = $byTypeAndRid["$type/$rid"]
                if ($null -ne $assets) { break }
            }
            $ridSpecific = $null -ne $assets
            if (-not $ridSpecific) {
                $portable = Get-WorkerBuildScopeToolDepsProperty $library.Value $type
                if ($null -eq $portable) { continue }
                if ($portable -isnot [pscustomobject]) { throw "Scope tool dependency manifest has invalid $type assets." }
                $assets = $portable.PSObject.Properties
            }

            foreach ($asset in $assets) {
                if ([IO.Path]::IsPathRooted($asset.Name) -or $asset.Name -match '(^|[/\\])\.\.([/\\]|$)|:') {
                    throw "Scope tool dependency manifest has an invalid asset path: $($asset.Name)"
                }
                $leaf = [IO.Path]::GetFileName($asset.Name)
                if ($leaf -eq '_._') { continue }
                $localPath = Get-WorkerBuildScopeToolDepsProperty $asset.Value 'localPath'
                if ($localPath) { $paths.Add($localPath) }
                elseif ($ridSpecific) { $paths.Add($asset.Name) }
                elseif ($type -eq 'resources') {
                    $locale = Get-WorkerBuildScopeToolDepsProperty $asset.Value 'locale'
                    if ($locale -isnot [string] -or $locale -notmatch '^[a-z0-9-]+$') {
                        throw "Scope tool dependency manifest has an invalid resource locale: $($asset.Name)"
                    }
                    $paths.Add("$locale/$leaf")
                }
                else { $paths.Add($leaf) }
            }
        }
    }

    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($path in $paths) {
        $relative = $path.Replace('/', [IO.Path]::DirectorySeparatorChar)
        if ([string]::IsNullOrWhiteSpace($relative) -or [IO.Path]::IsPathRooted($relative) -or $relative -match '(^|[/\\])\.\.([/\\]|$)|:') {
            throw "Scope tool dependency manifest has an invalid asset path: $path"
        }
        if ($seen.Add($relative)) {
            if (-not (Test-Path -LiteralPath (Join-Path $BuildBin $relative) -PathType Leaf)) {
                throw "Scope tool runtime closure asset missing: $relative"
            }
            $relative
        }
    }
}

function Resolve-WorkerBuildScopeTool {
    param([string]$ToolProject, [string]$WorkingDirectory, [string]$BuildRoot, [string]$BuildBin, [string]$BootstrapLog)
    $cacheRoot = Get-WorkerBuildScopeToolCacheRoot
    [void][IO.Directory]::CreateDirectory($cacheRoot)
    $elapsed = 0L
    for ($attempt = 0; $attempt -lt 2; $attempt++) {
        $digest = Get-WorkerBuildScopeToolDigest -ToolProject $ToolProject -WorkingDirectory $WorkingDirectory
        $entry = Join-Path $cacheRoot $digest
        $cachedDll = Join-Path $entry 'WorkerBuildScopeTool.dll'
        $line = "scope-tool: cache=hit digest=$($digest.Substring(0, 12))"
        if ($attempt -eq 0) {
            $lease = Get-WorkerBuildScopeToolCacheLease -Entry $entry -Digest $digest
            if ($null -ne $lease) {
                return [pscustomobject]@{ Dll = $cachedDll; Line = $line; Failure = $null; Lease = $lease }
            }
            # An entry retired before acquisition is a cache miss. Re-select
            # after bootstrap, when this process also has a private copy.
        }
        $watch = [Diagnostics.Stopwatch]::StartNew()
        # The SDK reports the RID of the dotnet doing the build, including
        # when PowerShell runs under a different architecture.
        Import-Module (Join-Path $PSScriptRoot 'BuildAnalyzerArguments.psm1') -ErrorAction Stop
        $analyzerArguments = @(Get-BuildAnalyzerArguments)
        $buildExit = & {
            # MSBuild sends diagnostics to stderr when a property is requested.
            # Keep them in the log on Windows PowerShell and use dotnet's exit code.
            $ErrorActionPreference = 'Continue'
            & dotnet build $ToolProject --nologo --configuration Debug --verbosity minimal --artifacts-path $BuildRoot --output $BuildBin -maxcpucount:1 -p:BuildInParallel=false -tl:off -target:Build '-getProperty:NETCoreSdkPortableRuntimeIdentifier' @analyzerArguments *> $BootstrapLog
            $LASTEXITCODE
        }
        $watch.Stop()
        $elapsed += $watch.ElapsedMilliseconds
        $line = "scope-tool: cache=miss digest=$($digest.Substring(0, 12)) build_ms=$elapsed"
        if ($buildExit -ne 0) {
            return [pscustomobject]@{ Dll = $null; Line = $line; Failure = "worker build scope tool bootstrap failed; complete-log: $BootstrapLog"; Lease = $null }
        }
        if ((Get-WorkerBuildScopeToolDigest -ToolProject $ToolProject -WorkingDirectory $WorkingDirectory) -cne $digest) {
            if ($attempt -eq 0) {
                # A fresh attempt cannot inherit stale outputs. Both generations
                # remain under process temp and its existing final cleanup.
                $BuildRoot = Join-Path $BuildRoot 'retry'
                $BuildBin = Join-Path $BuildRoot 'bin'
                continue
            }
            return [pscustomobject]@{ Dll = $null; Line = $line; Failure = 'scope tool sources changed during bootstrap'; Lease = $null }
        }
        $dll = Join-Path $BuildBin 'WorkerBuildScopeTool.dll'
        if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) {
            return [pscustomobject]@{ Dll = $dll; Line = $line; Failure = $null; Lease = $null }
        }
        $token = "$PID-$([Guid]::NewGuid().ToString('N'))"
        $staging = Join-Path $cacheRoot ".stage-$token"
        $retired = Join-Path $cacheRoot ".retired-$token"
        $publishLock = $null
        try {
            [void][IO.Directory]::CreateDirectory($staging)
            foreach ($relative in @(Get-WorkerBuildScopeToolRuntimeClosure -BuildBin $BuildBin -BootstrapLog $BootstrapLog)) {
                $destination = Join-Path $staging $relative
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
                Copy-Item -LiteralPath (Join-Path $BuildBin $relative) -Destination $destination -Force -ErrorAction Stop
            }
            @{ sourceDigest = $digest; dllSha256 = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash.ToLowerInvariant() } |
                ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $staging 'manifest.json') -Encoding UTF8
            if (-not (Test-WorkerBuildScopeToolCacheEntry -Entry $staging -Digest $digest)) { throw 'Scope tool staging output failed validation.' }
            try {
                # Lock files persist; deleting one after release would allow a second
                # publisher to lock a different file identity for the same digest.
                $publishLock = [IO.File]::Open((Join-Path $cacheRoot ".publish-$digest.lock"), 'OpenOrCreate', 'ReadWrite', 'None')
                $winnerLease = Get-WorkerBuildScopeToolCacheLease -Entry $entry -Digest $digest
                if ($null -ne $winnerLease) { $winnerLease.Dispose() }
                else {
                    if (Test-Path -LiteralPath $entry) { [IO.Directory]::Move($entry, $retired) }
                    [IO.Directory]::Move($staging, $entry)
                }
            }
            catch [IO.IOException] { } # Another publisher or publication-only failure: use validated winner or local output.
            catch [UnauthorizedAccessException] { }
        }
        finally {
            if ($null -ne $publishLock) { $publishLock.Dispose() }
            # Both paths are unique children of the explicit cache root, owned here.
            foreach ($temporary in @($staging, $retired)) {
                if (-not [IO.Path]::GetFullPath($temporary).StartsWith($cacheRoot.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
                    throw 'Scope tool cleanup path escaped the cache root.'
                }
                if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Recurse -Force }
            }
        }
        $lease = Get-WorkerBuildScopeToolCacheLease -Entry $entry -Digest $digest
        if ($null -ne $lease) { $dll = $cachedDll }
        return [pscustomobject]@{ Dll = $dll; Line = $line; Failure = $null; Lease = $lease }
    }
}
