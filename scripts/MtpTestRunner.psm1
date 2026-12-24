Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'WorkerBuildReceipt.psm1') -Force

$script:ExitCodes = [pscustomobject]@{
    Manifest = 20
    InvalidPartition = 21
    ResultsDirectory = 22
    Build = 23
    MissingRunnerArtifact = 24
    InvalidTarget = 25
    Runner = 26
    ZeroTests = 27
    Cleanup = 28
    Timeout = 29
    StartupHook = 30
}

$script:MtpGracefulExitSeconds = 15
$script:MtpExitConfirmationSeconds = 10
$script:MtpOutputDrainSeconds = 10
$script:MtpClosureMarkerName = '.mcg-mtp-closure.json'
$script:MtpClosureSchemaVersion = 1
$script:MtpBuildReceiptName = '.mcg-build-receipt.txt'
$script:MtpBuildReceiptSchemaVersion = 2
$script:MtpClosureSnapshotAttempts = 3
$script:MtpStartupHookSchemaVersion = 2
$script:MtpStartupHookCompilerKind = 'windows-powershell-framework-codedom'
$script:MtpStartupHookAssemblyName = 'Mcg.AgentOrchestrator.FaultDialogStartupHook.dll'
$script:MtpStartupHookMarkerName = '.mcg-startup-hook.json'
$script:MtpStartupHookSource = @'
using System;
using System.Runtime.InteropServices;

public static class StartupHook
{
    private const uint FailCriticalErrors = 0x0001;
    private const uint NoGpFaultErrorBox = 0x0002;
    private const uint NoOpenFileErrorBox = 0x8000;
    private const uint WerFaultReportingNoUi = 0x0020;

    public static void Initialize()
    {
        uint mode = GetErrorMode();
        SetErrorMode((mode | FailCriticalErrors | NoOpenFileErrorBox) & ~NoGpFaultErrorBox);
        uint werFlags;
        if (WerGetFlags(GetCurrentProcess(), out werFlags) == 0)
        {
            WerSetFlags(werFlags | WerFaultReportingNoUi);
        }
        else
        {
            WerSetFlags(WerFaultReportingNoUi);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetErrorMode();

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    [DllImport("kernel32.dll")]
    private static extern int WerSetFlags(uint flags);

    [DllImport("kernel32.dll")]
    private static extern int WerGetFlags(IntPtr process, out uint flags);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
}
'@

if ($null -eq ('McgMtpProcessOutputCapture' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

public sealed class McgMtpProcessOutputCapture : IDisposable
{
    private readonly object gate = new object();
    private readonly StreamWriter writer;
    private readonly List<string> lines = new List<string>();
    private readonly ManualResetEvent streamsClosed = new ManualResetEvent(false);
    private int openStreams = 2;

    public McgMtpProcessOutputCapture(string path)
    {
        writer = new StreamWriter(path, false) { AutoFlush = true };
    }

    public void Attach(Process process)
    {
        process.OutputDataReceived += Receive;
        process.ErrorDataReceived += Receive;
    }

    public void Detach(Process process)
    {
        process.OutputDataReceived -= Receive;
        process.ErrorDataReceived -= Receive;
    }

    private void Receive(object sender, DataReceivedEventArgs eventArgs)
    {
        if (eventArgs.Data == null)
        {
            if (Interlocked.Decrement(ref openStreams) == 0)
            {
                streamsClosed.Set();
            }
            return;
        }

        lock (gate)
        {
            lines.Add(eventArgs.Data);
            writer.WriteLine(eventArgs.Data);
            Console.Out.WriteLine(eventArgs.Data);
        }
    }

    public bool WaitForCompletion(int milliseconds)
    {
        return streamsClosed.WaitOne(milliseconds);
    }

    public string[] Snapshot()
    {
        lock (gate)
        {
            return lines.ToArray();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            writer.Dispose();
        }
        streamsClosed.Dispose();
    }
}

public sealed class McgMtpOwnedJob : IDisposable
{
    private const uint JobObjectLimitBreakawayOk = 0x00000800;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private IntPtr handle;

    public McgMtpOwnedJob(bool allowBreakaway)
    {
        handle = CreateJobObject(IntPtr.Zero, null);
        if (handle == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObject failed.");
        }

        var limits = new JobObjectExtendedLimitInformation();
        limits.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose |
            (allowBreakaway ? JobObjectLimitBreakawayOk : 0);
        int length = Marshal.SizeOf(typeof(JobObjectExtendedLimitInformation));
        IntPtr buffer = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(limits, buffer, false);
            if (!SetInformationJobObject(handle, 9, buffer, (uint)length))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetInformationJobObject failed.");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Assign(Process process)
    {
        if (!AssignProcessToJobObject(handle, process.Handle))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                "AssignProcessToJobObject failed for PID " + process.Id + ".");
        }
    }

    public bool TerminateAndWait(int milliseconds)
    {
        if (handle == IntPtr.Zero)
        {
            return true;
        }
        if (!TerminateJobObject(handle, 28))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "TerminateJobObject failed.");
        }
        return WaitForEmpty(milliseconds);
    }

    public bool WaitForEmpty(int milliseconds)
    {
        var stopwatch = Stopwatch.StartNew();
        do
        {
            if (ActiveProcessCount() == 0)
            {
                return true;
            }
            Thread.Sleep(25);
        }
        while (stopwatch.ElapsedMilliseconds < milliseconds);

        return ActiveProcessCount() == 0;
    }

    public bool IsEmpty
    {
        get { return handle == IntPtr.Zero || ActiveProcessCount() == 0; }
    }

    private uint ActiveProcessCount()
    {
        var accounting = new JobObjectBasicAccountingInformation();
        int length = Marshal.SizeOf(typeof(JobObjectBasicAccountingInformation));
        IntPtr buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (!QueryInformationJobObject(handle, 1, buffer, (uint)length, IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "QueryInformationJobObject failed.");
            }
            accounting = (JobObjectBasicAccountingInformation)Marshal.PtrToStructure(
                buffer, typeof(JobObjectBasicAccountingInformation));
            return accounting.ActiveProcesses;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Dispose()
    {
        if (handle != IntPtr.Zero)
        {
            CloseHandle(handle);
            handle = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicAccountingInformation
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr securityAttributes, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr job, int informationClass, IntPtr information, uint informationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(
        IntPtr job, int informationClass, IntPtr information, uint informationLength, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(IntPtr job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
'@
}

# Keep this type in its own guard. PowerShell modules can be re-imported after the output-capture
# type above is already loaded, and coupling the guards would leave this newer helper undefined.
if ($null -eq ('McgMtpSuppressedProcessStart' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

public static class McgMtpSuppressedProcessStart
{
    public const uint FailCriticalErrors = 0x0001;
    public const uint NoGpFaultErrorBox = 0x0002;
    public const uint NoOpenFileErrorBox = 0x8000;
    public const uint SuppressedFlags = FailCriticalErrors | NoGpFaultErrorBox | NoOpenFileErrorBox;

    private static readonly object Gate = new object();

    public static bool Start(Process process)
    {
        if (process == null)
        {
            throw new ArgumentNullException("process");
        }

        if (Environment.OSVersion.Platform != PlatformID.Win32NT)
        {
            return process.Start();
        }

        lock (Gate)
        {
            uint original = GetErrorMode();
            SetErrorMode(original | SuppressedFlags);
            try
            {
                // Windows child processes inherit the parent's process error mode unless created
                // with CREATE_DEFAULT_ERROR_MODE. System.Diagnostics.Process does not request it.
                return process.Start();
            }
            finally
            {
                SetErrorMode(original);
            }
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetErrorMode();

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);
}
'@
}

function Test-MtpWindows {
    return [System.Environment]::OSVersion.Platform -eq [System.PlatformID]::Win32NT
}

function Get-MtpTestExitCodes {
    return $script:ExitCodes
}

function Read-MtpTestManifest {
    param([Parameter(Mandatory = $true)][string]$Path)

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Acceptance manifest is missing: $Path"
    }

    try {
        $manifest = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    }
    catch {
        throw "Acceptance manifest is unreadable: $Path. $($_.Exception.Message)"
    }

    if ($null -eq $manifest.engine -or
        $null -eq $manifest.engine.infrastructureTestLanes -or
        $null -eq $manifest.engine.mtpInvocations) {
        throw "Acceptance manifest is missing engine.infrastructureTestLanes or engine.mtpInvocations: $Path"
    }

    return $manifest
}

function Get-MtpLocalPartitions {
    param(
        [Parameter(Mandatory = $true)]$Manifest,
        [string]$RepositoryRoot = (Split-Path -Parent $PSScriptRoot),
        # Listing needs lane declarations only. Filters remain unresolved and must not be run.
        [switch]$MetadataOnly
    )

    if ($null -eq $Manifest.engine.localTestPartitions) {
        throw 'Acceptance manifest is missing engine.localTestPartitions.'
    }

    $declaredLanes = @($Manifest.engine.infrastructureTestLanes)
    $collectionMembers = [System.Collections.Generic.Dictionary[string,System.Collections.Generic.HashSet[string]]]::new([StringComparer]::Ordinal)
    foreach ($lane in $declaredLanes) {
        $filterProperty = $lane.PSObject.Properties['filter']
        if ($null -ne $filterProperty -and -not [string]::IsNullOrWhiteSpace([string]$filterProperty.Value)) { continue }
        $ownersProperty = $lane.PSObject.Properties['ownedCollections']
        if ($null -eq $ownersProperty -or @($ownersProperty.Value).Count -eq 0) {
            throw "Acceptance lane '$($lane.name)' requires a filter or ownedCollections."
        }
        foreach ($collection in @($ownersProperty.Value)) {
            if (-not $collectionMembers.ContainsKey([string]$collection)) {
                $collectionMembers[[string]$collection] = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            }
        }
    }
    if (-not $MetadataOnly -and $collectionMembers.Count -gt 0) {
        $rootsProperty = $Manifest.engine.PSObject.Properties['laneTestSourceRoots']
        if ($null -eq $rootsProperty -or @($rootsProperty.Value).Count -eq 0) {
            $ownerNames = ($declaredLanes | Where-Object {
                $null -eq $_.PSObject.Properties['filter'] -or [string]::IsNullOrWhiteSpace([string]$_.filter)
            } | ForEach-Object { [string]$_.name }) -join ', '
            throw "Acceptance collection-owned lanes '$ownerNames' require laneTestSourceRoots."
        }
        # Mask comments and string bodies before reading declarations. Keep literal collection
        # attributes, but never mistake C# fixture source inside a string for a live class.
        $maskPattern = '\[(?:Xunit\.)?Collection(?:Attribute)?\(\s*"[^"\r\n]+"\s*\)\]|//[^\r\n]*|/\*[\s\S]*?\*/|(?<quotes>"{3,})[\s\S]*?\k<quotes>|@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|''(?:\\.|[^''\\])*'''
        $directories = [System.Collections.Generic.Stack[string]]::new()
        foreach ($sourceRoot in @($rootsProperty.Value)) { $directories.Push((Join-Path $RepositoryRoot $sourceRoot)) }
        $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        while ($directories.Count -gt 0) {
            $directory = $directories.Pop()
            if (-not $seen.Add([System.IO.Path]::GetFullPath($directory))) { continue }
            if (-not (Test-Path -LiteralPath $directory -PathType Container)) {
                throw "Acceptance collection source root is missing: $directory"
            }
            foreach ($child in Get-ChildItem -LiteralPath $directory -Directory) {
                if ($child.Name -notin @('bin', 'obj', '.scratch', '.orchestrator-prototype', 'TestResults', 'playwright-report')) {
                    $directories.Push($child.FullName)
                }
            }
            foreach ($file in Get-ChildItem -LiteralPath $directory -File -Filter '*.cs') {
                $source = [System.IO.File]::ReadAllText($file.FullName)
                # The scanner recognises literal collection names only. Files without any
                # quoted owned name cannot contribute a member and need no masking.
                $hasOwnedCollection = $false
                foreach ($collectionName in $collectionMembers.Keys) {
                    if ($source.Contains('"' + $collectionName + '"')) {
                        $hasOwnedCollection = $true
                        break
                    }
                }
                if (-not $hasOwnedCollection) { continue }
                $source = [regex]::Replace($source, $maskPattern, {
                    param($match)
                    if ($match.Value.StartsWith('[')) { return $match.Value }
                    return [regex]::Replace($match.Value, '[^\r\n]', ' ')
                })
                $namespaces = [regex]::Matches($source, '(?m)^\s*namespace\s+([\w.]+)\s*[;{]')
                $declarations = [regex]::Matches($source, '(?m)(?<attributes>(?:\s*\[[^\]]*\])+\s*)(?:(?:public|internal|sealed|abstract|partial|static)\s+)*class\s+(?<name>\w+)')
                foreach ($declaration in $declarations) {
                    $collection = [regex]::Match($declaration.Groups['attributes'].Value, '\[(?:Xunit\.)?Collection(?:Attribute)?\(\s*"([^"]+)"\s*\)\]')
                    if (-not $collection.Success -or -not $collectionMembers.ContainsKey($collection.Groups[1].Value)) { continue }
                    if ($namespaces.Count -gt 1) { throw "Collection member has ambiguous namespaces: $($file.FullName)" }
                    $name = $declaration.Groups['name'].Value
                    if ($namespaces.Count -eq 1) { $name = $namespaces[0].Groups[1].Value + '.' + $name }
                    [void]$collectionMembers[$collection.Groups[1].Value].Add($name)
                }
            }
        }
    }
    $lanes = @(foreach ($lane in $declaredLanes) {
        if ($MetadataOnly) { $lane; continue }
        $copy = $lane.PSObject.Copy()
        $filterProperty = $copy.PSObject.Properties['filter']
        if ($null -eq $filterProperty -or [string]::IsNullOrWhiteSpace([string]$filterProperty.Value)) {
            $members = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach ($collection in @($lane.ownedCollections)) { $members.UnionWith($collectionMembers[[string]$collection]) }
            if ($members.Count -eq 0) { throw "Acceptance lane '$($lane.name)' has no scanned collection members." }
            $names = [string[]]@($members)
            [Array]::Sort($names, [StringComparer]::Ordinal)
            $filter = ($names | ForEach-Object { 'FullyQualifiedName=' + $_ }) -join '|'
            $copy | Add-Member -NotePropertyName filter -NotePropertyValue $filter -Force
        }
        $copy
    })
    $partitions = foreach ($partition in @($Manifest.engine.localTestPartitions)) {
        if ([string]::IsNullOrWhiteSpace([string]$partition.name) -or $null -eq $partition.laneNames) {
            throw 'Every local test partition requires a non-empty name and laneNames.'
        }

        $resolvedLanes = foreach ($laneName in @($partition.laneNames)) {
            $matches = @($lanes | Where-Object {
                ([string]$_.name).Equals([string]$laneName, [System.StringComparison]::OrdinalIgnoreCase)
            })
            if ($matches.Count -ne 1) {
                throw "Local test partition '$($partition.name)' references missing or duplicate lane '$laneName'."
            }
            $matches[0]
        }
        $additionalFilters = if ($null -ne $partition.PSObject.Properties['additionalFilters']) {
            @($partition.additionalFilters | ForEach-Object { [string]$_ })
        }
        else {
            @()
        }
        foreach ($filter in $additionalFilters) {
            foreach ($trait in [regex]::Matches($filter, '(?:^|[&|(])\s*Isolation\s*!?=\s*(?<value>[^\s&|()]+)')) {
                $value = $trait.Groups['value'].Value
                if ($value -cnotin $Manifest.engine.balancedLanePool.isolationConstraints.name) {
                    throw "Local test partition '$($partition.name)' references unconfigured isolation constraint '$value'."
                }
            }
        }

        [pscustomobject]@{
            Name = [string]$partition.name
            Description = [string]$partition.description
            Lanes = @($resolvedLanes)
            AdditionalFilters = @($additionalFilters)
            Filters = if ($MetadataOnly) { $null } else {
                @(
                    @($resolvedLanes | ForEach-Object { [string]$_.filter })
                    $additionalFilters
                ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
            }
        }
    }

    $duplicate = @($partitions | Group-Object -Property Name | Where-Object Count -gt 1)
    if ($duplicate.Count -gt 0) {
        throw "Acceptance manifest local test partition '$($duplicate[0].Name)' is duplicated."
    }

    return @($partitions)
}

function New-MtpFilterDiagnostic {
    param(
        [Parameter(Mandatory = $true)][string]$Filter,
        [Parameter(Mandatory = $true)][string]$Detail
    )

    return "MTP test filter '$Filter' is unsupported: $Detail Supported syntax: FullyQualifiedName~Class, FullyQualifiedName!~Class, FullyQualifiedName=Class, FullyQualifiedName!=Class, Name~Method, Name!~Method, Category!=Trait, Isolation=Constraint, and Isolation!=Constraint; use '|' only for positive alternatives of one predicate kind and '&' between representable clauses. Parentheses may group expressions. See docs/operator-runbook.md#managed-test-filter-syntax."
}

function Get-MtpFilterTokens {
    param([Parameter(Mandatory = $true)][string]$Filter)

    $tokens = [System.Collections.Generic.List[object]]::new()
    $index = 0
    while ($index -lt $Filter.Length) {
        if ([char]::IsWhiteSpace($Filter[$index])) {
            $index++
            continue
        }

        $character = $Filter[$index]
        if ($character -in @('(', ')', '&', '|')) {
            $tokens.Add([pscustomobject]@{
                    TokenType = [string]$character
                    Text = [string]$character
                    Position = $index
                })
            $index++
            continue
        }

        $start = $index
        while ($index -lt $Filter.Length -and $Filter[$index] -notin @('(', ')', '&', '|')) {
            $index++
        }
        $text = $Filter.Substring($start, $index - $start).Trim()
        if ($text.Length -eq 0) {
            throw (New-MtpFilterDiagnostic -Filter $Filter -Detail "an empty predicate occurs at position $start.")
        }

        $fullyQualifiedName = [regex]::Match(
            $text,
            '^FullyQualifiedName\s*(?<op>!~|~|!=|=)\s*(?<value>[A-Za-z_][A-Za-z0-9_.+]*)$',
            [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
        if ($fullyQualifiedName.Success) {
            $tokens.Add([pscustomobject]@{
                    TokenType = 'Predicate'
                    Kind = 'Class'
                    IsPositive = $fullyQualifiedName.Groups['op'].Value -in @('~', '=')
                    IsExact = $fullyQualifiedName.Groups['op'].Value -in @('=', '!=')
                    Value = $fullyQualifiedName.Groups['value'].Value
                    Text = $text
                    Position = $start
                })
            continue
        }

        $methodName = [regex]::Match(
            $text,
            '^Name\s*(?<op>!~|~)\s*(?<value>[^\s&|()]+)$',
            [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
        if ($methodName.Success) {
            $tokens.Add([pscustomobject]@{
                    TokenType = 'Predicate'
                    Kind = 'Method'
                    IsPositive = $methodName.Groups['op'].Value -eq '~'
                    Value = $methodName.Groups['value'].Value
                    Text = $text
                    Position = $start
                })
            continue
        }

        if ($text -match '^DisplayName\s*(!~|~)') {
            throw (New-MtpFilterDiagnostic -Filter $Filter -Detail "token '$text' uses DisplayName text, but this runner filters method symbols; use Name~Method or FullyQualifiedName~Class.")
        }

        $categoryExclusion = [regex]::Match(
            $text,
            '^Category\s*!=\s*(?<value>[A-Za-z_][A-Za-z0-9_.-]*)$',
            [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
        if ($categoryExclusion.Success) {
            $tokens.Add([pscustomobject]@{
                    TokenType = 'Predicate'
                    Kind = 'Category'
                    IsPositive = $false
                    Value = $categoryExclusion.Groups['value'].Value
                    Text = $text
                    Position = $start
                })
            continue
        }

        $isolation = [regex]::Match($text, '^Isolation\s*(?<op>!=|=)\s*(?<value>[^\s&|()]+)$')
        if ($isolation.Success) {
            $tokens.Add([pscustomobject]@{
                    TokenType = 'Predicate'
                    Kind = 'Isolation'
                    IsPositive = $isolation.Groups['op'].Value -eq '='
                    Value = $isolation.Groups['value'].Value
                    Text = $text
                    Position = $start
                })
            continue
        }

        throw (New-MtpFilterDiagnostic -Filter $Filter -Detail "token '$text' at position $start is not a supported predicate.")
    }

    if ($tokens.Count -eq 0) {
        throw (New-MtpFilterDiagnostic -Filter $Filter -Detail 'the expression is empty.')
    }
    return $tokens.ToArray()
}

$script:MtpXunitAttributeName = '(?:(?:global::)?Xunit\s*\.\s*)?(?:Fact|Theory)'
$script:MtpTypeDeclaration = '\b(?:class|record(?:\s+(?:class|struct))?|struct)\s+(?<type>\w+)'

function Get-MtpTestSourceIndex {
    param([Parameter(Mandatory = $true)][string]$ProjectDirectory)

    $trivia = [regex]@'
//[^\r\n]*|/\*[\s\S]*?\*/|(?<raw>"{3,})[\s\S]*?\k<raw>|@"(?:""|[^"])*"|"(?:\\.|[^"\\\r\n])*"|'(?:\\.|[^'\\\r\n])*'
'@
    $typeName = [regex]$script:MtpTypeDeclaration
    $testAttributeBase = [regex]"\bclass\s+(?<name>\w+)\s*:\s*${script:MtpXunitAttributeName}Attribute(?=\s*[,({])"
    $testAttributeNames = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    [void]$testAttributeNames.Add("${script:MtpXunitAttributeName}(?:Attribute)?")
    $sourcesByType = @{}
    $directories = [System.Collections.Generic.Stack[string]]::new()
    $directories.Push($ProjectDirectory)
    while ($directories.Count -gt 0) {
        $directory = $directories.Pop()
        foreach ($child in Get-ChildItem -LiteralPath $directory -Directory -ErrorAction Stop) {
            if ($child.Name -notin @('bin', 'obj', '.scratch', '.orchestrator-prototype', 'TestResults', 'playwright-report') -and
                ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0 -and
                -not (Get-ChildItem -LiteralPath $child.FullName -Filter '*.csproj' -File -ErrorAction Stop)) {
                $directories.Push($child.FullName)
            }
        }

        foreach ($file in Get-ChildItem -LiteralPath $directory -Filter '*.cs' -File -ErrorAction Stop) {
            $source = [IO.File]::ReadAllText($file.FullName)
            if (-not $source.Contains('[') -and -not $testAttributeBase.IsMatch($source)) { continue }
            $source = $trivia.Replace($source, ' ')
            foreach ($match in $testAttributeBase.Matches($source)) {
                $name = $match.Groups['name'].Value
                if ($name.Length -gt 9 -and $name.EndsWith('Attribute', [StringComparison]::Ordinal)) {
                    $name = $name.Substring(0, $name.Length - 9) + '(?:Attribute)?'
                }
                [void]$testAttributeNames.Add("(?:global\s*::\s*)?$name")
            }

            if (-not $source.Contains('[')) { continue }
            $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($match in $typeName.Matches($source)) {
                $name = $match.Groups['type'].Value
                if (-not $seen.Add($name)) { continue }
                if (-not $sourcesByType.ContainsKey($name)) {
                    $sourcesByType[$name] = [System.Collections.Generic.List[string]]::new()
                }
                $sourcesByType[$name].Add($source)
            }
        }
    }
    $testAttribute = [regex]('(?:\[|,)\s*(?:method\s*:\s*)?(?:' + ($testAttributeNames -join '|') + ')\s*(?=[,\]])')
    return @{ SourcesByType = $sourcesByType; TestAttribute = $testAttribute }
}

function Get-MtpDeclaringTestClasses {
    param([string[]]$Sources, [string]$MethodName, [regex]$TestAttribute)

    # Remove balanced argument lists before looking for attribute separators.
    $attributeArguments = [regex]'\((?>[^()]+|\((?<paren>)|\)(?<-paren>))*(?(paren)(?!))\)'
    # Track declaration scopes so a method on a sibling or nested class does not confirm the pair.
    $declaration = [regex](@'
(?x)
  \bnamespace\s+(?<namespace>\w+(?:\s*\.\s*\w+)*)\s*(?<namespaceEnd>[;{{])
| {0}\s*(?<generic><[^{{}};]+>)?[^{{}};]*\{{
| (?<attributes>(?:\[(?>[^\[\]]+|\[(?<bracket>)|\](?<-bracket>))*(?(bracket)(?!))\]\s*)+)
  (?:(?!class\b|record\b|struct\b|interface\b|enum\b)[\w.<>,?\[\]:]+\s+)+(?<method>(?i:{1}))\s*\(
| (?<open>\{{) | (?<close>\}})
'@ -f $script:MtpTypeDeclaration, [regex]::Escape($MethodName))

    foreach ($source in $Sources) {
        if ($source.IndexOf($MethodName, [StringComparison]::OrdinalIgnoreCase) -lt 0) { continue }
        $scopes = [System.Collections.Generic.Stack[object]]::new()
        $scopes.Push(@{ Kind = 'Namespace'; Name = '' })
        foreach ($match in $declaration.Matches($source)) {
            $scope = $scopes.Peek()
            if ($match.Groups['close'].Success) {
                if ($scopes.Count -gt 1) { [void]$scopes.Pop() }
            }
            elseif ($match.Groups['namespace'].Success -and $scope.Kind -eq 'Namespace') {
                $name = $match.Groups['namespace'].Value -replace '\s', ''
                if ($scope.Name) { $name = "$($scope.Name).$name" }
                if ($match.Groups['namespaceEnd'].Value -eq ';') { $scope.Name = $name }
                else { $scopes.Push(@{ Kind = 'Namespace'; Name = $name }) }
            }
            elseif ($match.Groups['type'].Success -and -not $match.Groups['generic'].Success -and
                $scope.Kind -in @('Namespace', 'Type')) {
                $name = $match.Groups['type'].Value
                if ($scope.Kind -eq 'Type') { $name = "$($scope.Name)+$name" }
                elseif ($scope.Name) { $name = "$($scope.Name).$name" }
                $scopes.Push(@{ Kind = 'Type'; Name = $name })
            }
            elseif ($match.Groups['method'].Success -and $scope.Kind -eq 'Type' -and
                $TestAttribute.IsMatch($attributeArguments.Replace($match.Groups['attributes'].Value, ' '))) {
                $scope.Name
            }
            elseif ($match.Groups['open'].Success -or $match.Groups['type'].Success) {
                $scopes.Push(@{ Kind = 'Block'; Name = '' })
            }
        }
    }
}

function Resolve-MtpClassMethodSelector {
    param([pscustomobject]$Token, [hashtable]$TestSource)

    $separator = $Token.Value.LastIndexOf('.')
    if ($separator -lt 0) { return }
    $className = $Token.Value.Substring(0, $separator)
    $methodName = $Token.Value.Substring($separator + 1)
    if ($null -eq $TestSource.Index) {
        $TestSource.Index = Get-MtpTestSourceIndex -ProjectDirectory $TestSource.Directory
    }
    $typeName = $className.Substring($className.LastIndexOfAny([char[]]'.+') + 1)
    $sources = $TestSource.Index.SourcesByType[$typeName]
    if ($null -eq $sources) { return }

    $matches = @(Get-MtpDeclaringTestClasses -Sources $sources -MethodName $methodName -TestAttribute $TestSource.Index.TestAttribute | Where-Object {
        $_ -eq $className -or (-not $Token.IsExact -and
            $_.EndsWith(".$className", [StringComparison]::OrdinalIgnoreCase))
    } | Select-Object -Unique)
    if ($matches.Count -eq 1) {
        return [pscustomobject]@{ ClassName = $matches[0]; MethodName = $methodName }
    }
}

function Read-MtpFilterAtom {
    param([Parameter(Mandatory = $true)][pscustomobject]$State)

    if ($State.Index -ge $State.Tokens.Count) {
        throw (New-MtpFilterDiagnostic -Filter $State.Filter -Detail 'an operand is missing at the end of the expression.')
    }

    $token = $State.Tokens[$State.Index]
    if ($token.TokenType -eq 'Predicate') {
        $State.Index++
        return [pscustomobject]@{
            NodeType = 'Predicate'
            Kind = $token.Kind
            IsPositive = $token.IsPositive
            IsExact = $token.Kind -eq 'Class' -and $token.IsExact
            Value = $token.Value
            Text = $token.Text
        }
    }

    if ($token.TokenType -eq '(') {
        $openPosition = $token.Position
        $State.Index++
        $node = Read-MtpFilterOrExpression -State $State
        if ($State.Index -ge $State.Tokens.Count -or $State.Tokens[$State.Index].TokenType -ne ')') {
            throw (New-MtpFilterDiagnostic -Filter $State.Filter -Detail "the '(' at position $openPosition is not closed.")
        }
        $State.Index++
        return $node
    }

    throw (New-MtpFilterDiagnostic -Filter $State.Filter -Detail "operator '$($token.Text)' at position $($token.Position) has no left operand.")
}

function Read-MtpFilterAndExpression {
    param([Parameter(Mandatory = $true)][pscustomobject]$State)

    $left = Read-MtpFilterAtom -State $State
    while ($State.Index -lt $State.Tokens.Count -and $State.Tokens[$State.Index].TokenType -eq '&') {
        $State.Index++
        $right = Read-MtpFilterAtom -State $State
        $left = [pscustomobject]@{ NodeType = 'And'; Left = $left; Right = $right }
    }
    return $left
}

function Read-MtpFilterOrExpression {
    param([Parameter(Mandatory = $true)][pscustomobject]$State)

    $left = Read-MtpFilterAndExpression -State $State
    while ($State.Index -lt $State.Tokens.Count -and $State.Tokens[$State.Index].TokenType -eq '|') {
        $State.Index++
        $right = Read-MtpFilterAndExpression -State $State
        $left = [pscustomobject]@{ NodeType = 'Or'; Left = $left; Right = $right }
    }
    return $left
}

function Get-MtpFilterOperands {
    param(
        [Parameter(Mandatory = $true)][pscustomobject]$Node,
        [Parameter(Mandatory = $true)][ValidateSet('And', 'Or')][string]$Operator
    )

    # Generated class lists can contain thousands of predicates. Flatten without
    # consuming a PowerShell call frame per class, preserving left-to-right order.
    $pending = [System.Collections.Generic.Stack[object]]::new()
    $pending.Push($Node)
    while ($pending.Count -gt 0) {
        $current = $pending.Pop()
        if ($current.NodeType -eq $Operator) {
            $pending.Push($current.Right)
            $pending.Push($current.Left)
        }
        else { $current }
    }
}

function Add-MtpPredicateArguments {
    param(
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][System.Collections.Generic.List[string]]$Arguments,
        [Parameter(Mandatory = $true)][pscustomobject]$Predicate
    )

    if ($Predicate.Kind -eq 'ClassMethod') {
        $Arguments.Add('--filter-class')
        $Arguments.Add($Predicate.Value.ClassName)
        $Arguments.Add('--filter-method')
        # xUnit matches the fully qualified method name. The exact class fixes its prefix.
        $Arguments.Add("*.$($Predicate.Value.MethodName)")
        return
    }
    if ($Predicate.Kind -eq 'Class') {
        $Arguments.Add($(if ($Predicate.IsPositive) { '--filter-class' } else { '--filter-not-class' }))
        $Arguments.Add($(if ($Predicate.IsExact) { $Predicate.Value } else { "*$($Predicate.Value)*" }))
        return
    }
    if ($Predicate.Kind -eq 'Method') {
        $Arguments.Add($(if ($Predicate.IsPositive) { '--filter-method' } else { '--filter-not-method' }))
        $Arguments.Add("*$($Predicate.Value)*")
        return
    }
    $Arguments.Add($(if ($Predicate.IsPositive) { '--filter-trait' } else { '--filter-not-trait' }))
    $Arguments.Add("$($Predicate.Kind)=$($Predicate.Value)")
}

function Convert-MtpOrClause {
    param(
        [Parameter(Mandatory = $true)][pscustomobject]$Node,
        [Parameter(Mandatory = $true)][string]$Filter
    )

    $positives = [System.Collections.Generic.List[object]]::new()
    $hoistedExclusions = [System.Collections.Generic.List[object]]::new()
    foreach ($alternative in @(Get-MtpFilterOperands -Node $Node -Operator Or)) {
        if ($alternative.NodeType -eq 'Predicate' -and $alternative.IsPositive) {
            if ($alternative.Kind -eq 'ClassMethod') {
                throw (New-MtpFilterDiagnostic -Filter $Filter -Detail "the '|' operator cannot combine Class.Method selectors; for alternatives within one class use FullyQualifiedName=Class&(Name~A|Name~B).")
            }
            $positives.Add($alternative)
            continue
        }

        if ($alternative.NodeType -eq 'And') {
            $parts = @(Get-MtpFilterOperands -Node $alternative -Operator And)
            $included = @($parts | Where-Object { $_.NodeType -eq 'Predicate' -and $_.IsPositive })
            $excluded = @($parts | Where-Object { $_.NodeType -eq 'Predicate' -and -not $_.IsPositive })
            if ($included.Count -eq 1 -and $included[0].Kind -eq 'Class' -and
                $excluded.Count -eq $parts.Count - 1 -and
                @($excluded | Where-Object { $_.Kind -ne 'Class' }).Count -eq 0 -and
                @($excluded | Where-Object { $_.Value.IndexOf($included[0].Value, [System.StringComparison]::OrdinalIgnoreCase) -lt 0 }).Count -eq 0) {
                $positives.Add($included[0])
                foreach ($exclusion in $excluded) {
                    $hoistedExclusions.Add([pscustomobject]@{
                            Predicate = $exclusion
                            Owner = $included[0]
                        })
                }
                continue
            }
        }

        throw (New-MtpFilterDiagnostic -Filter $Filter -Detail "the '|' alternative '$($alternative.NodeType)' cannot be represented by one managed-runner invocation; each alternative must be one positive predicate, or one positive class predicate combined only with class exclusions that narrow that class.")
    }

    $kinds = @($positives | Select-Object -ExpandProperty Kind -Unique)
    if ($kinds.Count -ne 1) {
        $operands = @($positives | ForEach-Object { $_.Text }) -join "' and '"
        throw (New-MtpFilterDiagnostic -Filter $Filter -Detail "the '|' operator joins different predicate kinds ('$operands'); a single invocation can OR only class alternatives or only method alternatives.")
    }

    foreach ($hoisted in $hoistedExclusions) {
        foreach ($positive in $positives) {
            if ([object]::ReferenceEquals($positive, $hoisted.Owner)) {
                continue
            }

            $exclusionValue = $hoisted.Predicate.Value
            $positiveValue = $positive.Value
            $exclusionMatchesPositive =
                $exclusionValue.IndexOf($positiveValue, [System.StringComparison]::OrdinalIgnoreCase) -ge 0 -or
                $positiveValue.IndexOf($exclusionValue, [System.StringComparison]::OrdinalIgnoreCase) -ge 0
            if ($exclusionMatchesPositive) {
                throw (New-MtpFilterDiagnostic -Filter $Filter -Detail "the alternative-local exclusion '$($hoisted.Predicate.Text)' would become global and also match positive alternative '$($positive.Text)', silently narrowing the requested union.")
            }
        }
    }

    return [pscustomobject]@{
        Kind = $kinds[0]
        Positives = $positives.ToArray()
        HoistedExclusions = @($hoistedExclusions | ForEach-Object { $_.Predicate })
    }
}

function ConvertTo-MtpFilterArguments {
    # Filter grammar and symbol/display-name guidance: docs/operator-runbook.md#managed-test-filter-syntax.
    param(
        [Parameter(Mandatory = $true)][string]$Filter,
        [hashtable]$TestSource
    )

    $tokens = @(Get-MtpFilterTokens -Filter $Filter)
    if ($null -ne $TestSource) {
        foreach ($token in $tokens) {
            if ($token.TokenType -ne 'Predicate' -or $token.Kind -ne 'Class' -or -not $token.IsPositive) { continue }
            $selector = Resolve-MtpClassMethodSelector -Token $token -TestSource $TestSource
            if ($null -ne $selector) {
                $token.Kind = 'ClassMethod'
                $token.Value = $selector
            }
        }
    }
    $state = [pscustomobject]@{ Filter = $Filter; Tokens = $tokens; Index = 0 }
    $root = Read-MtpFilterOrExpression -State $state
    if ($state.Index -ne $tokens.Count) {
        $token = $tokens[$state.Index]
        throw (New-MtpFilterDiagnostic -Filter $Filter -Detail "unexpected token '$($token.Text)' occurs at position $($token.Position).")
    }

    $arguments = [System.Collections.Generic.List[string]]::new()
    $positiveKinds = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($clause in @(Get-MtpFilterOperands -Node $root -Operator And)) {
        if ($clause.NodeType -eq 'Predicate') {
            if ($clause.IsPositive) {
                $kinds = if ($clause.Kind -eq 'ClassMethod') { 'Class', 'Method' } else { $clause.Kind }
                foreach ($kind in $kinds) {
                    if (-not $positiveKinds.Add($kind)) {
                        throw (New-MtpFilterDiagnostic -Filter $Filter -Detail "'&' joins two positive $($kind.ToLowerInvariant()) predicates, but repeated positive arguments of one kind are ORed by the managed runner.")
                    }
                }
            }
            Add-MtpPredicateArguments -Arguments $arguments -Predicate $clause
            continue
        }

        if ($clause.NodeType -eq 'Or') {
            $group = Convert-MtpOrClause -Node $clause -Filter $Filter
            if (-not $positiveKinds.Add($group.Kind)) {
                throw (New-MtpFilterDiagnostic -Filter $Filter -Detail "'&' joins two positive $($group.Kind.ToLowerInvariant()) clauses, but repeated positive arguments of one kind are ORed by the managed runner.")
            }
            foreach ($positive in $group.Positives) {
                Add-MtpPredicateArguments -Arguments $arguments -Predicate $positive
            }
            foreach ($exclusion in $group.HoistedExclusions) {
                Add-MtpPredicateArguments -Arguments $arguments -Predicate $exclusion
            }
            continue
        }

        throw (New-MtpFilterDiagnostic -Filter $Filter -Detail "the expression contains a nested '$($clause.NodeType)' clause that cannot be represented by one managed-runner invocation.")
    }

    return $arguments.ToArray()
}

function Get-MtpBoundedFileName {
    param(
        [Parameter(Mandatory = $true)][string]$Stem,
        [string]$Suffix = '.trx',
        [ValidateRange(32, 200)][int]$MaximumLength = 200
    )

    $sanitized = [regex]::Replace($Stem.Trim(), '[^A-Za-z0-9_.-]+', '-').Trim('-', '.')
    if ([string]::IsNullOrWhiteSpace($sanitized)) {
        $sanitized = 'tests'
    }

    if ($sanitized.Length + $Suffix.Length -le $MaximumLength) {
        return $sanitized + $Suffix
    }

    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($sanitized.Trim())
        $hashBytes = $sha.ComputeHash($bytes)
        $hash = ([System.BitConverter]::ToString($hashBytes) -replace '-', '').Substring(0, 16).ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }

    $keep = $MaximumLength - $Suffix.Length - $hash.Length - 1
    if ($keep -le 0) {
        return $hash + $Suffix
    }
    return $sanitized.Substring(0, $keep).TrimEnd('-', '.') + '-' + $hash + $Suffix
}

function Get-DefaultMtpResultsRoot {
    $localAppData = $env:LOCALAPPDATA
    if ([string]::IsNullOrWhiteSpace($localAppData)) {
        $localAppData = [System.Environment]::GetFolderPath([System.Environment+SpecialFolder]::LocalApplicationData)
    }
    if ([string]::IsNullOrWhiteSpace($localAppData)) {
        throw 'LOCALAPPDATA is unavailable; specify -ResultsRoot under a Low-integrity-writable directory.'
    }
    return Join-Path $localAppData 'Temp\Low\mcg-tests'
}

function Test-MtpLowIntegrityLabel {
    param([string]$Path)

    $PSNativeCommandUseErrorActionPreference = $false
    $permissions = & icacls.exe $Path
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) { throw "icacls.exe exited with code $exitCode." }
    return [bool]($permissions -match '(?:^|\s)Mandatory Label\\Low Mandatory Level:')
}

function Invoke-MtpIcacls {
    $PSNativeCommandUseErrorActionPreference = $false
    & icacls.exe @args | Out-Null
    return $LASTEXITCODE
}

function Set-MtpLowIntegrityLabel {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [scriptblock]$LabelReader = { param($directory) Test-MtpLowIntegrityLabel -Path $directory },
        [scriptblock]$IcaclsRunner = { Invoke-MtpIcacls @args }
    )

    if (-not (Test-MtpWindows)) { return }

    $Path = [System.IO.Path]::GetFullPath($Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Container -ErrorAction Stop)) {
        [void][System.IO.Directory]::CreateDirectory($Path)
    }

    try { $isLow = & $LabelReader $Path }
    catch { throw "Could not read the integrity label for '$Path'. $($_.Exception.Message)" }
    if ($isLow) { return }

    try { $exitCode = & $IcaclsRunner $Path '/setintegritylevel' '(OI)(CI)low' }
    catch { throw "Could not set Low integrity on '$Path'. $($_.Exception.Message)" }
    if ($exitCode -ne 0) { throw "Could not set Low integrity on '$Path'. icacls.exe exited with code $exitCode." }
}

function Write-MtpRunOwnershipSidecar {
    param(
        [Parameter(Mandatory = $true)][string]$ResultsDirectory,
        [Parameter(Mandatory = $true)][string]$RunLabel,
        # Set-MtpHermeticEnvironment strips MCG_ACCEPTANCE_GATE_ATTEMPT_ID from the process, so any
        # caller running after it must pass the attempt id captured before the strip. Without it the
        # sidecar records 'unowned' and the evidence never enters the attributed retention lane.
        [string]$AttemptId
    )

    $receiptPath = Join-Path $ResultsDirectory '.mtp-run-ownership.json'
    $temporaryPath = $receiptPath + ".tmp-$([Guid]::NewGuid().ToString('N'))"
    try {
        $attemptId = $AttemptId
        if ([string]::IsNullOrWhiteSpace($attemptId)) {
            $attemptId = [System.Environment]::GetEnvironmentVariable('MCG_ACCEPTANCE_GATE_ATTEMPT_ID')
        }
        if ([string]::IsNullOrWhiteSpace($attemptId)) {
            $attemptId = 'unowned'
        }
        $receipt = [ordered]@{
            schemaVersion = 1
            attemptId = $attemptId
            machineName = [System.Environment]::MachineName
            ownerProcessId = $PID
            ownerProcessStartedAt = (Get-Process -Id $PID -ErrorAction Stop).StartTime.ToUniversalTime().ToString('o')
            createdAt = [DateTimeOffset]::UtcNow.ToString('o')
            runLabel = $RunLabel
        }
        [System.IO.File]::WriteAllText($temporaryPath, ($receipt | ConvertTo-Json -Compress))
        Move-Item -LiteralPath $temporaryPath -Destination $receiptPath -ErrorAction Stop
        return $true
    }
    catch {
        Remove-Item -LiteralPath $temporaryPath -Force -ErrorAction SilentlyContinue
        return $false
    }
}

function Remove-MtpUnownedDirectory {
    param([Parameter(Mandatory = $true)][string]$Path)

    # A directory under the MTP results root with no ownership sidecar is RetainedUndecidable to every
    # retention sweep forever, so a caller that reports 'nothing was left behind' must know whether the
    # removal actually happened. Never swallow this one: return the operator-facing text on failure.
    try {
        Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction Stop
        return $null
    }
    catch {
        return "The unowned directory '$Path' could also not be removed, so retention sweeps will report it undecidable until it is deleted by hand: $($_.Exception.Message)"
    }
}

function Initialize-MtpResultsDirectory {
    param(
        [string]$ResultsRoot,
        [Parameter(Mandatory = $true)][string]$RunLabel
    )

    if ([string]::IsNullOrWhiteSpace($ResultsRoot)) {
        $ResultsRoot = Get-DefaultMtpResultsRoot
    }

    $resolvedRoot = [System.IO.Path]::GetFullPath($ResultsRoot)
    if (Test-MtpWindows) {
        $canonicalLowRoot = [System.IO.Path]::GetFullPath((Get-DefaultMtpResultsRoot)).TrimEnd('\', '/')
        $lowPrefix = $canonicalLowRoot + [System.IO.Path]::DirectorySeparatorChar
        if (-not $resolvedRoot.Equals($canonicalLowRoot, [System.StringComparison]::OrdinalIgnoreCase) -and
            -not $resolvedRoot.StartsWith($lowPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Results directory '$resolvedRoot' is not under the Low-integrity-writable root '$canonicalLowRoot'. Use -ResultsRoot beneath that root; an ordinary Medium-integrity directory is not writable by the MTP test process."
        }
        Set-MtpLowIntegrityLabel -Path ([System.IO.Path]::GetDirectoryName($canonicalLowRoot))
    }

    try {
        New-Item -ItemType Directory -Force -Path $resolvedRoot | Out-Null
        $probe = Join-Path $resolvedRoot ".write-probe-$PID-$([Guid]::NewGuid().ToString('N'))"
        [System.IO.File]::WriteAllText($probe, 'probe')
        Remove-Item -LiteralPath $probe -Force
    }
    catch {
        throw "Results directory '$resolvedRoot' is not writable. MTP requires a Low-integrity-writable results root. $($_.Exception.Message)"
    }

    $safeLabel = Get-MtpBoundedFileName -Stem $RunLabel -Suffix '' -MaximumLength 40
    $runDirectory = Join-Path $resolvedRoot "$safeLabel-$([DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfff'))-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
    try {
        New-Item -ItemType Directory -Path $runDirectory -ErrorAction Stop | Out-Null
    }
    catch {
        throw "Could not create invocation results directory '$runDirectory'. MTP requires a Low-integrity-writable results root. $($_.Exception.Message)"
    }
    if ((240 - $runDirectory.Length - 1) -lt 48) {
        Remove-Item -LiteralPath $runDirectory -Recurse -Force -ErrorAction Stop
        throw "Results root '$resolvedRoot' is too long for bounded MTP TRX paths. Choose a shorter directory beneath the Low-integrity-writable root."
    }
    if (-not (Write-MtpRunOwnershipSidecar -ResultsDirectory $runDirectory -RunLabel $RunLabel)) {
        # An unowned run directory is undecidable to every retention sweep forever. Fail before the
        # run populates it rather than leaving an orphan the sweep can neither attribute nor reclaim.
        $orphanWarning = Remove-MtpUnownedDirectory -Path $runDirectory
        $removalOutcome = if ($null -eq $orphanWarning) { 'No unowned run directory was left behind.' } else { $orphanWarning }
        throw "Could not write the retention ownership sidecar for invocation results directory '$runDirectory'. Without it the directory is undecidable to retention sweeps, so no run was started. $removalOutcome"
    }
    return $runDirectory
}

function Assert-MtpTestInputEnvironment {
    param([string[]]$TestInput = @())

    $environment = [ordered]@{}
    foreach ($inputEntry in $TestInput) {
        $entry = [string]$inputEntry
        $separator = $entry.IndexOf('=')
        $name = if ($separator -lt 0) { $entry } else { $entry.Substring(0, $separator) }
        if ($name -cnotmatch '^MCG_TEST_INPUT_[A-Z0-9_]+\z') {
            throw "Test input name '$name' must match ^MCG_TEST_INPUT_[A-Z0-9_]+$."
        }
        if ($separator -lt 0 -or $separator -eq $entry.Length - 1) {
            throw "Test input name '$name' requires a non-empty value after '='."
        }
        if ($environment.Contains($name)) {
            throw "Test input name '$name' was supplied more than once."
        }
        $environment.Add($name, $entry.Substring($separator + 1))
    }
    return ,$environment
}

function Assert-MtpDeclaredTestSettings {
    param([System.Collections.IDictionary]$TestSettings)

    foreach ($entry in $TestSettings.GetEnumerator()) {
        $name = [string]$entry.Key
        if ($name -cnotmatch '\AMCG_TEST_[A-Z0-9_]+\z' -or
            $name.StartsWith('MCG_TEST_INPUT_', [StringComparison]::Ordinal) -or
            $name -cin @('MCG_TEST_SLOT_TIMING_FILE', 'MCG_TEST_BUILD_OUTPUT_ROOT', 'MCG_TEST_ONLY_ACCEPTANCE_LEGACY_START_THEN_ATTACH')) {
            throw "Declared test setting name '$name' is invalid or reserved."
        }
        if ($entry.Value -isnot [string] -or $entry.Value.Length -eq 0 -or $entry.Value.IndexOfAny([char[]]@([char]0, [char]13, [char]10)) -ge 0) {
            throw "Declared test setting value for '$name' must be a non-empty string without NUL, CR or LF."
        }
    }
}

function Read-MtpDeclaredTestSettingsFile {
    param([string]$Path)

    $settings = [System.Collections.Generic.SortedDictionary[string,string]]::new([StringComparer]::Ordinal)
    if (-not [string]::IsNullOrEmpty($Path)) {
        $json = [IO.File]::ReadAllText($Path)
        # Use the shell's JSON parser on both Windows PowerShell and pwsh. Newer pwsh versions
        # need DateKind=String to keep date-shaped setting values literal.
        $jsonArguments = @{ InputObject = $json; ErrorAction = 'Stop' }
        if ((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')) { $jsonArguments.DateKind = 'String' }
        $document = ConvertFrom-Json @jsonArguments
        if (-not $json.TrimStart().StartsWith('{', [StringComparison]::Ordinal) -or
            $document -isnot [System.Management.Automation.PSCustomObject]) { throw 'Declared test settings must be an object.' }
        foreach ($property in $document.PSObject.Properties) {
            if ($property.Value -isnot [string]) { throw "Declared test setting value for '$($property.Name)' must be a string." }
        }
        # ConvertFrom-Json collapses duplicate keys. Walk the complete JSON string tokens to
        # recover every key (including escaped spellings) before accepting the parsed map.
        foreach ($token in [regex]::Matches($json, '"(?:[^"\\]|\\.)*"')) {
            if ($json.Substring($token.Index + $token.Length) -notmatch '^\s*:') { continue }
            $name = (ConvertFrom-Json -InputObject ('{"name":' + $token.Value + '}') -ErrorAction Stop).name
            if ($settings.ContainsKey($name)) { throw "Declared test setting name '$name' is duplicated." }
            $settings.Add($name, $document.PSObject.Properties[$name].Value)
        }
    }
    Assert-MtpDeclaredTestSettings -TestSettings $settings
    return ,$settings
}

function Set-MtpHermeticEnvironment {
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)][string]$WritableRoot,
        [System.Collections.IDictionary]$TestInputEnvironment = @{},
        [System.Collections.IDictionary]$TestSettings = @{}
    )

    foreach ($name in $TestInputEnvironment.Keys) {
        if ([string]$name -cnotmatch '^MCG_TEST_INPUT_[A-Z0-9_]+\z') {
            throw "Test input name '$name' must match ^MCG_TEST_INPUT_[A-Z0-9_]+$."
        }
    }

    Assert-MtpDeclaredTestSettings -TestSettings $TestSettings
    $nugetPackages = $env:NUGET_PACKAGES
    $userProfile = [System.Environment]::GetFolderPath([System.Environment+SpecialFolder]::UserProfile)
    $allowedNames = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($name in @('PATH', 'PATHEXT', 'SystemRoot', 'WINDIR', 'COMSPEC', 'ProgramFiles', 'ProgramFiles(x86)', 'ProgramW6432', 'LOCALAPPDATA', 'TEMP', 'TMP', 'TMPDIR', 'PSExecutionPolicyPreference')) {
        [void]$allowedNames.Add($name)
    }
    if (Test-MtpWindows) {
        [void]$allowedNames.Add('SystemDrive')
        if ([string]::IsNullOrWhiteSpace($env:SystemDrive)) {
            # Windows components expand this path when writing caches.
            $env:SystemDrive = [IO.Path]::GetPathRoot([Environment]::SystemDirectory).TrimEnd('\')
        }
    }
    foreach ($item in @(Get-ChildItem Env:)) {
        if (-not $allowedNames.Contains($item.Name) -and
            -not $item.Name.StartsWith('DOTNET_', [System.StringComparison]::OrdinalIgnoreCase) -and
            -not $item.Name.StartsWith('NUGET_', [System.StringComparison]::OrdinalIgnoreCase)) {
            # PowerShell $null binds to an empty string; typed null removes the key on modern .NET.
            [System.Environment]::SetEnvironmentVariable($item.Name, [System.Management.Automation.Language.NullString]::Value, [System.EnvironmentVariableTarget]::Process)
        }
    }

    $profileRoot = Join-Path $WritableRoot 'profile'
    $appData = Join-Path $profileRoot 'AppData\Roaming'
    $nugetHttpCache = Join-Path $WritableRoot 'nuget-http-cache'
    $nugetPluginsCache = Join-Path $WritableRoot 'nuget-plugins-cache'
    New-Item -ItemType Directory -Force -Path $profileRoot, $appData, $nugetHttpCache, $nugetPluginsCache | Out-Null
    if ([string]::IsNullOrWhiteSpace($nugetPackages)) {
        $packageProfile = if ([string]::IsNullOrWhiteSpace($userProfile)) { $profileRoot } else { $userProfile }
        $nugetPackages = Join-Path $packageProfile '.nuget\packages'
    }

    $env:HOME = $profileRoot
    $env:USERPROFILE = $userProfile
    $env:DOTNET_CLI_HOME = $profileRoot
    # DOTNET_CLI_HOME is unique per run, so the SDK treats every run as a first use and PERSISTS
    # "$DOTNET_CLI_HOME\.dotnet\tools" into HKCU\Environment\Path - one dead entry per run, forever.
    # Twelve had accumulated before anyone noticed. DOTNET_SKIP_FIRST_TIME_EXPERIENCE does NOT prevent
    # this (measured: it still wrote the entry); the SDK dropped that variable years ago. Only
    # DOTNET_ADD_GLOBAL_TOOLS_TO_PATH suppresses the PATH write.
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    $env:DOTNET_NOLOGO = '1'
    $env:NUGET_PACKAGES = $nugetPackages
    $env:NUGET_HTTP_CACHE_PATH = $nugetHttpCache
    $env:NUGET_PLUGINS_CACHE_PATH = $nugetPluginsCache
    $env:APPDATA = $appData
    $env:MCG_ORCHESTRATOR_REPOSITORY_ROOT = [System.IO.Path]::GetFullPath($RepositoryRoot)
    foreach ($entry in $TestInputEnvironment.GetEnumerator()) {
        [System.Environment]::SetEnvironmentVariable([string]$entry.Key, [string]$entry.Value, [System.EnvironmentVariableTarget]::Process)
    }
    foreach ($entry in $TestSettings.GetEnumerator()) {
        [System.Environment]::SetEnvironmentVariable([string]$entry.Key, [string]$entry.Value, [System.EnvironmentVariableTarget]::Process)
    }
}

function Get-MtpEnvironmentSnapshot {
    $snapshot = [System.Collections.Generic.Dictionary[string, string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($item in @(Get-ChildItem Env:)) {
        $snapshot[$item.Name] = [string]$item.Value
    }
    return ,$snapshot
}

function Restore-MtpEnvironment {
    param([Parameter(Mandatory = $true)]$Snapshot)

    foreach ($item in @(Get-ChildItem Env:)) {
        if (-not $Snapshot.ContainsKey($item.Name)) {
            [System.Environment]::SetEnvironmentVariable($item.Name, [System.Management.Automation.Language.NullString]::Value, [System.EnvironmentVariableTarget]::Process)
        }
    }
    foreach ($entry in $Snapshot.GetEnumerator()) {
        [System.Environment]::SetEnvironmentVariable($entry.Key, $entry.Value, [System.EnvironmentVariableTarget]::Process)
    }
}

function Get-MtpTargetProjects {
    param(
        [Parameter(Mandatory = $true)]$Manifest,
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)][string]$Target
    )

    $targetPath = if ([System.IO.Path]::IsPathRooted($Target)) {
        [System.IO.Path]::GetFullPath($Target)
    }
    else {
        [System.IO.Path]::GetFullPath((Join-Path $RepositoryRoot $Target))
    }
    if (-not (Test-Path -LiteralPath $targetPath -PathType Leaf)) {
        throw "Test target does not exist: $targetPath"
    }

    $invocations = @($Manifest.engine.mtpInvocations)
    if ([System.IO.Path]::GetExtension($targetPath).Equals('.sln', [System.StringComparison]::OrdinalIgnoreCase)) {
        $solutionText = Get-Content -LiteralPath $targetPath -Raw
        $selected = @($invocations | Where-Object {
            $project = ([string]$_.project).Replace('/', '\')
            $solutionText.IndexOf($project, [System.StringComparison]::OrdinalIgnoreCase) -ge 0
        })
        if ($selected.Count -eq 0) {
            throw "Solution target contains no manifest-declared MTP test projects: $targetPath"
        }
        return $selected
    }

    $repositoryPrefix = [System.IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    if (-not $targetPath.StartsWith($repositoryPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Test project target must be inside the repository: $targetPath"
    }
    $relativeTarget = $targetPath.Substring($repositoryPrefix.Length).Replace('\', '/')
    $selected = @($invocations | Where-Object {
        ([string]$_.project).Replace('\', '/').TrimStart('/').Equals(
            $relativeTarget.TrimStart('/'),
            [System.StringComparison]::OrdinalIgnoreCase)
    })
    if ($selected.Count -ne 1) {
        throw "Acceptance manifest has no unique direct-MTP invocation for target '$relativeTarget'."
    }
    return $selected
}

function Get-MtpProjectName {
    param([Parameter(Mandatory = $true)]$Invocation)

    return [System.IO.Path]::GetFileNameWithoutExtension([string]$Invocation.project)
}

function Get-MtpProjectToken {
    param([Parameter(Mandatory = $true)]$Invocation)

    $projectName = Get-MtpProjectName -Invocation $Invocation
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($projectName))
        return ([System.BitConverter]::ToString($bytes) -replace '-', '').Substring(0, 12)
    }
    finally {
        $sha.Dispose()
    }
}

function Get-MtpClosureDirectory {
    param(
        [Parameter(Mandatory = $true)][string]$RunDirectory,
        [Parameter(Mandatory = $true)]$Invocation
    )

    return Join-Path (Join-Path $RunDirectory '.c') (Get-MtpProjectToken -Invocation $Invocation)
}

function Get-MtpClosureManagedAssemblyPath {
    param(
        [Parameter(Mandatory = $true)][string]$RunDirectory,
        [Parameter(Mandatory = $true)]$Invocation
    )

    $projectName = Get-MtpProjectName -Invocation $Invocation
    return Join-Path (Get-MtpClosureDirectory -RunDirectory $RunDirectory -Invocation $Invocation) "$projectName.dll"
}

function Get-MtpClosureSnapshot {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [switch]$ExcludeMarker
    )

    $root = [System.IO.Path]::GetFullPath($Path)
    if (-not $root.EndsWith([System.IO.Path]::DirectorySeparatorChar.ToString(), [System.StringComparison]::Ordinal)) {
        $root += [System.IO.Path]::DirectorySeparatorChar
    }
    $payload = [System.Text.StringBuilder]::new()
    $fileCount = 0
    foreach ($file in (Get-ChildItem -LiteralPath $Path -Force -Recurse -File | Sort-Object FullName)) {
        if ($ExcludeMarker -and $file.Name.Equals($script:MtpClosureMarkerName, [System.StringComparison]::Ordinal)) {
            continue
        }
        if (-not $file.FullName.StartsWith($root, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "MTP closure file escaped its root: $($file.FullName)"
        }
        $relative = $file.FullName.Substring($root.Length).Replace('\', '/')
        $sha = [System.Security.Cryptography.SHA256]::Create()
        $stream = $null
        try {
            $stream = [System.IO.File]::Open($file.FullName, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
            $fileHash = [System.BitConverter]::ToString($sha.ComputeHash($stream)) -replace '-', ''
        }
        finally {
            if ($null -ne $stream) {
                $stream.Dispose()
            }
            $sha.Dispose()
        }
        [void]$payload.Append($relative)
        [void]$payload.Append(':')
        [void]$payload.Append($fileHash)
        [void]$payload.Append("`n")
        $fileCount++
    }

    $payloadSha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $digestBytes = $payloadSha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($payload.ToString()))
        $digest = [System.BitConverter]::ToString($digestBytes) -replace '-', ''
    }
    finally {
        $payloadSha.Dispose()
    }
    return [pscustomobject]@{ Digest = $digest; FileCount = $fileCount }
}

function Assert-MtpClosureShape {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$ManagedAssemblyLeaf
    )

    $managedAssembly = Join-Path $Path $ManagedAssemblyLeaf
    if (-not (Test-Path -LiteralPath $managedAssembly -PathType Leaf)) {
        throw "MTP closure is missing managed test assembly '$ManagedAssemblyLeaf': $Path"
    }

    $depsLeaf = [System.IO.Path]::ChangeExtension($ManagedAssemblyLeaf, '.deps.json')
    $depsPath = Join-Path $Path $depsLeaf
    if (-not (Test-Path -LiteralPath $depsPath -PathType Leaf)) {
        throw "MTP closure is missing dependency manifest '$depsLeaf': $Path"
    }
    $deps = Get-Content -LiteralPath $depsPath -Raw | ConvertFrom-Json
    $repositoryLeaves = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    [void]$repositoryLeaves.Add($ManagedAssemblyLeaf)
    foreach ($library in @($deps.libraries.PSObject.Properties)) {
        if ($library.Value.type -ne 'project') {
            continue
        }
        $assemblyName = ([string]$library.Name -split '/', 2)[0]
        [void]$repositoryLeaves.Add("$assemblyName.dll")
    }

    if ($repositoryLeaves.Count -eq 0) {
        throw "MTP closure contains no repository assemblies: $Path"
    }
    $repositoryAssemblies = foreach ($dependencyLeaf in $repositoryLeaves) {
        $dependencyPath = Join-Path $Path $dependencyLeaf
        if (-not (Test-Path -LiteralPath $dependencyPath -PathType Leaf)) {
            throw "MTP closure dependency manifest requires missing repository assembly '$dependencyLeaf': $Path"
        }
        Get-Item -LiteralPath $dependencyPath -Force
    }

    $productVersions = [System.Collections.Generic.List[string]]::new()
    foreach ($assembly in $repositoryAssemblies) {
        $productVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($assembly.FullName).ProductVersion
        if ([string]::IsNullOrWhiteSpace([string]$productVersion)) {
            throw "MTP closure repository assembly has no ProductVersion and is not trusted: $($assembly.FullName)"
        }
        $productVersions.Add([string]$productVersion)
    }
    $productVersions = @($productVersions | Sort-Object -Unique)
    if ($productVersions.Count -ne 1) {
        throw "MTP closure repository assemblies do not share one ProductVersion: path='$Path' versions='$($productVersions -join ',')'."
    }
}

function Complete-MtpClosurePublication {
    param(
        [Parameter(Mandatory = $true)][string]$StagingDirectory,
        [Parameter(Mandatory = $true)][string]$PublishedDirectory,
        [Parameter(Mandatory = $true)][string]$ManagedAssemblyLeaf,
        [Parameter(Mandatory = $true)][string]$ProjectName
    )

    Assert-MtpClosureShape -Path $StagingDirectory -ManagedAssemblyLeaf $ManagedAssemblyLeaf
    $snapshot = Get-MtpClosureSnapshot -Path $StagingDirectory
    $marker = [ordered]@{
        schemaVersion = $script:MtpClosureSchemaVersion
        project = $ProjectName
        digest = $snapshot.Digest
        fileCount = $snapshot.FileCount
        sealedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
    }
    [System.IO.File]::WriteAllText(
        (Join-Path $StagingDirectory $script:MtpClosureMarkerName),
        ($marker | ConvertTo-Json -Compress),
        [System.Text.Encoding]::UTF8)
    [System.IO.Directory]::Move($StagingDirectory, $PublishedDirectory)
    Assert-MtpSealedClosure -Path $PublishedDirectory -ManagedAssemblyLeaf $ManagedAssemblyLeaf -ExpectedProject $ProjectName
}

function Assert-MtpSealedClosure {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$ManagedAssemblyLeaf,
        [Parameter(Mandatory = $true)][string]$ExpectedProject
    )

    Assert-MtpClosureShape -Path $Path -ManagedAssemblyLeaf $ManagedAssemblyLeaf
    $markerPath = Join-Path $Path $script:MtpClosureMarkerName
    if (-not (Test-Path -LiteralPath $markerPath -PathType Leaf)) {
        throw "MTP closure has no completion marker and will not be executed: $Path"
    }
    $marker = Get-Content -LiteralPath $markerPath -Raw | ConvertFrom-Json
    if ([int]$marker.schemaVersion -ne $script:MtpClosureSchemaVersion -or
        -not ([string]$marker.project).Equals($ExpectedProject, [System.StringComparison]::Ordinal)) {
        throw "MTP closure completion marker is incompatible: $markerPath"
    }
    $snapshot = Get-MtpClosureSnapshot -Path $Path -ExcludeMarker
    if (-not ([string]$marker.digest).Equals($snapshot.Digest, [System.StringComparison]::Ordinal) -or
        [int]$marker.fileCount -ne $snapshot.FileCount) {
        throw "MTP closure completion marker does not match its recursive payload: $Path"
    }
    $receipt = Read-MtpBuildReceipt -Path (Get-MtpBuildReceiptPath -Directory $Path)
    $assemblyPath = Join-Path $Path $ManagedAssemblyLeaf
    $pdbPath = [System.IO.Path]::ChangeExtension($assemblyPath, '.pdb')
    foreach ($pair in @(@($assemblyPath, 'assemblySha256'), @($pdbPath, 'pdbSha256'))) {
        if (-not (Test-Path -LiteralPath $pair[0] -PathType Leaf)) {
            throw "MTP closure receipt-bound file is missing: $($pair[0])"
        }
        $actual = Get-MtpSha256File -Path $pair[0]
        if (-not $actual.Equals([string]$receipt.Headers[$pair[1]], [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "MTP closure receipt $($pair[1]) mismatch: recorded='$($receipt.Headers[$pair[1]])' actual='$actual' path='$($pair[0])'"
        }
    }
}

function Copy-MtpStableNoBuildClosure {
    param(
        [Parameter(Mandatory = $true)][string]$SourceDirectory,
        [Parameter(Mandatory = $true)][string]$PublishedDirectory,
        [Parameter(Mandatory = $true)][string]$ManagedAssemblyLeaf,
        [Parameter(Mandatory = $true)][string]$ProjectName,
        $BuildSelection,
        [string]$RepositoryRoot,
        [string]$RunDirectory
    )

    $sourceManagedAssembly = Join-Path $SourceDirectory $ManagedAssemblyLeaf
    if (-not (Test-Path -LiteralPath $sourceManagedAssembly -PathType Leaf)) {
        throw "No-build source managed assembly is missing: $sourceManagedAssembly"
    }
    $parent = Split-Path -Parent $PublishedDirectory
    [void](New-Item -ItemType Directory -Force -Path $parent)
    $lastFailure = $null
    for ($attempt = 1; $attempt -le $script:MtpClosureSnapshotAttempts; $attempt++) {
        $staging = Join-Path $parent ".s-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
        try {
            if ($null -ne $BuildSelection -and $null -ne $BuildSelection.WorkerProvenance) {
                Assert-WorkerBuildPathNotRedirected -Path $SourceDirectory -Recurse
                Assert-WorkerBuildPathNotRedirected -Path $BuildSelection.WorkerProvenance.Path
                Assert-MtpWorkerScopeIdentity -Provenance $BuildSelection.WorkerProvenance
            }
            $before = Get-MtpClosureSnapshot -Path $SourceDirectory
            if ($null -ne $BuildSelection) {
                if ($before.Digest -cne $BuildSelection.SnapshotDigest) {
                    throw 'Selected no-build closure changed before copying.'
                }
                if ($null -ne $BuildSelection.WorkerProvenance -and
                    (Get-MtpSha256File -Path $BuildSelection.WorkerProvenance.Path) -cne $BuildSelection.WorkerProvenance.Sha256) {
                    throw 'Selected worker build receipt changed before copying.'
                }
            }
            [void](New-Item -ItemType Directory -Path $staging -ErrorAction Stop)
            Get-ChildItem -LiteralPath $SourceDirectory -Force | Copy-Item -Destination $staging -Recurse -Force -ErrorAction Stop
            $staged = Get-MtpClosureSnapshot -Path $staging
            $after = Get-MtpClosureSnapshot -Path $SourceDirectory
            if (-not $before.Digest.Equals($staged.Digest, [System.StringComparison]::Ordinal) -or
                -not $before.Digest.Equals($after.Digest, [System.StringComparison]::Ordinal) -or
                $before.FileCount -ne $staged.FileCount -or
                $before.FileCount -ne $after.FileCount) {
                $lastFailure = "source output changed while snapshotting attempt $attempt of $script:MtpClosureSnapshotAttempts"
                continue
            }
            if ($null -ne $BuildSelection -and $null -ne $BuildSelection.WorkerProvenance) {
                $provenance = $BuildSelection.WorkerProvenance
                Assert-WorkerBuildPathNotRedirected -Path $SourceDirectory -Recurse
                Assert-WorkerBuildPathNotRedirected -Path $provenance.Path
                Assert-MtpWorkerScopeIdentity -Provenance $provenance
                if ((Get-WorktreeTreeDigest -Root $RepositoryRoot -TemporaryRoot $RunDirectory) -cne $provenance.TreeDigest -or
                    (Get-MtpSha256File -Path $provenance.Path) -cne $provenance.Sha256) {
                    throw 'Selected worker build identity changed while copying.'
                }
            }
            Complete-MtpClosurePublication -StagingDirectory $staging -PublishedDirectory $PublishedDirectory -ManagedAssemblyLeaf $ManagedAssemblyLeaf -ProjectName $ProjectName
            $staging = $null
            return
        }
        catch {
            $lastFailure = $_.Exception.Message
            if ($attempt -eq $script:MtpClosureSnapshotAttempts) {
                throw
            }
        }
        finally {
            if ($null -ne $staging -and (Test-Path -LiteralPath $staging)) {
                Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }
    throw "Could not create a stable sealed MTP closure for '$ProjectName'. $lastFailure"
}

function Get-MtpBuildReceiptPath {
    param([Parameter(Mandatory = $true)][string]$Directory)

    return Join-Path $Directory $script:MtpBuildReceiptName
}

function Read-MtpBuildReceipt {
    param([Parameter(Mandatory = $true)][string]$Path)

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "build receipt is missing: $Path"
    }
    $headers = @{}
    $sources = [System.Collections.Generic.List[object]]::new()
    $closureFiles = [System.Collections.Generic.List[object]]::new()
    try {
        foreach ($line in @(Get-Content -LiteralPath $Path -ErrorAction Stop)) {
            $parts = @([string]$line -split "`t", 4)
            if ($parts.Count -eq 3 -and $parts[0] -eq 'K' -and -not [string]::IsNullOrWhiteSpace($parts[1]) -and -not $headers.ContainsKey($parts[1])) {
                $headers[$parts[1]] = $parts[2]
                continue
            }
            if ($parts.Count -eq 2 -and $parts[0] -eq 'K' -and $parts[1] -eq 'runtimeIdentifier' -and -not $headers.ContainsKey($parts[1])) {
                $headers[$parts[1]] = ''
                continue
            }
            if ($parts.Count -eq 4 -and $parts[0] -eq 'S' -and $parts[1] -eq 'source' -and -not [string]::IsNullOrWhiteSpace($parts[2])) {
                $sources.Add([pscustomobject]@{ Path = $parts[2]; Sha256 = $parts[3] })
                continue
            }
            if ($parts.Count -eq 4 -and $parts[0] -eq 'F' -and $parts[1] -eq 'closure' -and -not [string]::IsNullOrWhiteSpace($parts[2])) {
                $closureFiles.Add([pscustomobject]@{ Path = $parts[2]; Sha256 = $parts[3] })
                continue
            }
            throw "receipt line is malformed: '$line'"
        }
    }
    catch {
        throw "build receipt is unreadable at '$Path': $($_.Exception.Message)"
    }
    foreach ($required in @('schemaVersion', 'project', 'configuration', 'targetFramework', 'runtimeIdentifier', 'repositoryRoot', 'outputDirectory', 'assemblyLeaf', 'assemblySha256', 'pdbSha256')) {
        if (-not $headers.ContainsKey($required) -or ($required -ne 'runtimeIdentifier' -and [string]::IsNullOrWhiteSpace([string]$headers[$required]))) {
            throw "build receipt is missing required key '$required': $Path"
        }
    }
    if ([string]$headers['schemaVersion'] -ne [string]$script:MtpBuildReceiptSchemaVersion) {
        throw "build receipt has unsupported schemaVersion '$($headers['schemaVersion'])': $Path"
    }
    if ($closureFiles.Count -eq 0) {
        throw "build receipt contains no closure files: $Path"
    }
    return [pscustomobject]@{ Path = $Path; Headers = $headers; Sources = $sources.ToArray(); ClosureFiles = $closureFiles.ToArray() }
}

function Assert-MtpBuildReceipt {
    param(
        [Parameter(Mandatory = $true)][string]$Directory,
        [Parameter(Mandatory = $true)][string]$ManagedAssemblyLeaf,
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)][string]$ProjectPath,
        [Parameter(Mandatory = $true)][string]$Configuration,
        [Parameter(Mandatory = $true)][string]$TargetFramework,
        [Parameter(Mandatory = $true)][AllowEmptyString()][string]$RuntimeIdentifier,
        [string[]]$ExpectedSourcePaths = @(),
        [string]$RepairCommand
    )

    if ([string]::IsNullOrWhiteSpace($RepairCommand)) {
        $RepairCommand = "& `"$RepositoryRoot/scripts/Invoke-WorkerBuildCheck.ps1`" `"$ProjectPath`" -Configuration `"$Configuration`""
    }
    $receiptPath = Get-MtpBuildReceiptPath -Directory $Directory
    try {
        $receipt = Read-MtpBuildReceipt -Path $receiptPath
        $expected = @{
            project = [System.IO.Path]::GetFullPath($ProjectPath)
            configuration = $Configuration
            targetFramework = $TargetFramework
            runtimeIdentifier = $RuntimeIdentifier
            repositoryRoot = [System.IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
            outputDirectory = [System.IO.Path]::GetFullPath($Directory).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
            assemblyLeaf = $ManagedAssemblyLeaf
        }
        foreach ($key in $expected.Keys) {
            if (-not ([string]$receipt.Headers[$key]).Equals([string]$expected[$key], [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "receipt key '$key' does not match: recorded='$($receipt.Headers[$key])' expected='$($expected[$key])'"
            }
        }
        $assemblyPath = Join-Path $Directory $ManagedAssemblyLeaf
        $pdbPath = [System.IO.Path]::ChangeExtension($assemblyPath, '.pdb')
        foreach ($pair in @(@($assemblyPath, 'assemblySha256'), @($pdbPath, 'pdbSha256'))) {
            if (-not (Test-Path -LiteralPath $pair[0] -PathType Leaf)) {
                throw "receipt-bound file is missing: $($pair[0])"
            }
            $actual = Get-MtpSha256File -Path $pair[0]
            if (-not $actual.Equals([string]$receipt.Headers[$pair[1]], [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "receipt $($pair[1]) mismatch: recorded='$($receipt.Headers[$pair[1]])' actual='$actual' path='$($pair[0])'"
            }
        }
        foreach ($source in @($receipt.Sources)) {
            if (-not (Test-Path -LiteralPath $source.Path -PathType Leaf)) {
                throw "receipt source is missing or unverifiable: $($source.Path)"
            }
            $actual = Get-MtpSha256File -Path $source.Path
            if (-not $actual.Equals([string]$source.Sha256, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "receipt source checksum mismatch: path='$($source.Path)' recorded='$($source.Sha256)' actual='$actual'"
            }
        }
        $expectedDirectoryPrefix = [System.IO.Path]::GetFullPath($Directory).TrimEnd([char]'\', [char]'/') + [System.IO.Path]::DirectorySeparatorChar
        $recordedClosurePaths = [System.Collections.Generic.List[string]]::new()
        foreach ($closureFile in @($receipt.ClosureFiles)) {
            $closurePath = [System.IO.Path]::GetFullPath([string]$closureFile.Path)
            if (-not $closurePath.StartsWith($expectedDirectoryPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "receipt closure file escapes its output directory: path='$closurePath' directory='$Directory'"
            }
            if (-not (Test-Path -LiteralPath $closurePath -PathType Leaf)) {
                throw "receipt closure file is missing: $closurePath"
            }
            $actual = Get-MtpSha256File -Path $closurePath
            if (-not $actual.Equals([string]$closureFile.Sha256, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "receipt closure file checksum mismatch: path='$closurePath' recorded='$($closureFile.Sha256)' actual='$actual'"
            }
            $recordedClosurePaths.Add($closurePath)
        }
        $currentClosurePaths = @(Get-ChildItem -LiteralPath $Directory -Force -Recurse -File |
            Where-Object { -not $_.Name.Equals($script:MtpBuildReceiptName, [System.StringComparison]::OrdinalIgnoreCase) -and -not $_.Name.Equals("$script:MtpBuildReceiptName.tmp", [System.StringComparison]::OrdinalIgnoreCase) } |
            ForEach-Object { [System.IO.Path]::GetFullPath($_.FullName) } |
            Sort-Object -Unique)
        $recordedClosurePaths = @($recordedClosurePaths | Sort-Object -Unique)
        $missingClosureFiles = @($recordedClosurePaths | Where-Object { $_ -notin $currentClosurePaths })
        $unexpectedClosureFiles = @($currentClosurePaths | Where-Object { $_ -notin $recordedClosurePaths })
        if ($missingClosureFiles.Count -gt 0 -or $unexpectedClosureFiles.Count -gt 0) {
            throw "receipt closure file set does not match output: missing='$($missingClosureFiles -join ';')' unexpected='$($unexpectedClosureFiles -join ';')'"
        }
        if ($ExpectedSourcePaths.Count -gt 0) {
            $recordedSources = @($receipt.Sources | ForEach-Object { [System.IO.Path]::GetFullPath([string]$_.Path) } | Sort-Object -Unique)
            $expectedSources = @($ExpectedSourcePaths | ForEach-Object { [System.IO.Path]::GetFullPath([string]$_) } | Sort-Object -Unique)
            $missing = @($expectedSources | Where-Object { $_ -notin $recordedSources })
            $unexpected = @($recordedSources | Where-Object { $_ -notin $expectedSources })
            if ($missing.Count -gt 0 -or $unexpected.Count -gt 0) {
                throw "receipt source set does not match evaluated Compile items: missing='$($missing -join ';')' unexpected='$($unexpected -join ';')'"
            }
        }
        return $receipt
    }
    catch {
        throw "No-build build receipt verification failed for '$Directory': $($_.Exception.Message). Repair: $RepairCommand"
    }
}

function Get-MtpSha256Text {
    param([Parameter(Mandatory = $true)][string]$Text)

    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($Text))
        return [System.BitConverter]::ToString($bytes) -replace '-', ''
    }
    finally {
        $sha.Dispose()
    }
}

function Get-MtpSha256File {
    param([Parameter(Mandatory = $true)][string]$Path)

    $sha = [System.Security.Cryptography.SHA256]::Create()
    $stream = $null
    try {
        $stream = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
        $bytes = $sha.ComputeHash($stream)
        return [System.BitConverter]::ToString($bytes) -replace '-', ''
    }
    finally {
        if ($null -ne $stream) {
            $stream.Dispose()
        }
        $sha.Dispose()
    }
}

function ConvertTo-MtpStartupHookCacheFileSystemPath {
    param([Parameter(Mandatory = $true)][string]$Path)

    # Keep the cache's public identity ordinary. Windows PowerShell 5.1's
    # provider and ordinary System.IO paths cannot address a completed cache
    # once its assembly path reaches MAX_PATH, so only cache I/O uses this
    # normalized extended form.
    if (-not (Test-MtpWindows)) {
        return $Path
    }

    $pathToNormalize = $Path
    if ($pathToNormalize.StartsWith('\\?\UNC\', [System.StringComparison]::OrdinalIgnoreCase)) {
        $pathToNormalize = '\\' + $pathToNormalize.Substring(8)
    }
    elseif ($pathToNormalize.StartsWith('\\?\', [System.StringComparison]::OrdinalIgnoreCase)) {
        $pathToNormalize = $pathToNormalize.Substring(4)
    }
    if ($pathToNormalize -notmatch '^(?:[a-zA-Z]:\\|\\\\(?![.?]\\)[^\\]+\\[^\\]+(?:\\|$))') {
        throw "Fault-dialog startup-hook cache path must be a fully qualified drive or UNC path: $Path"
    }
    $fullPath = [System.IO.Path]::GetFullPath($pathToNormalize)
    if ($fullPath.StartsWith('\\', [System.StringComparison]::Ordinal)) {
        return '\\?\UNC\' + $fullPath.Substring(2)
    }
    if (-not ($fullPath -match '^[a-zA-Z]:\\')) {
        throw "Fault-dialog startup-hook cache path did not resolve to a fully qualified drive or UNC path: $Path"
    }
    return '\\?\' + $fullPath
}

function Assert-MtpFaultDialogStartupHook {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$ExpectedSourceDigest
    )

    $assemblyPath = Join-Path $Path $script:MtpStartupHookAssemblyName
    $markerPath = Join-Path $Path $script:MtpStartupHookMarkerName
    $assemblyFileSystemPath = ConvertTo-MtpStartupHookCacheFileSystemPath -Path $assemblyPath
    $markerFileSystemPath = ConvertTo-MtpStartupHookCacheFileSystemPath -Path $markerPath
    if (-not [System.IO.File]::Exists($assemblyFileSystemPath) -or
        -not [System.IO.File]::Exists($markerFileSystemPath)) {
        throw "Fault-dialog startup-hook cache is incomplete: $Path"
    }
    try {
        $marker = [System.IO.File]::ReadAllText($markerFileSystemPath) | ConvertFrom-Json -ErrorAction Stop
    }
    catch {
        throw "Fault-dialog startup-hook marker is invalid at '$markerPath': $($_.Exception.Message)"
    }
    if ([int]$marker.schemaVersion -ne $script:MtpStartupHookSchemaVersion -or
        $null -eq $marker.PSObject.Properties['compilerKind'] -or
        -not $script:MtpStartupHookCompilerKind.Equals([string]$marker.compilerKind, [System.StringComparison]::Ordinal) -or
        -not ([string]$marker.sourceDigest).Equals($ExpectedSourceDigest, [System.StringComparison]::Ordinal)) {
        throw "Fault-dialog startup-hook marker does not match the current source: $markerPath"
    }
    $assemblyDigest = Get-MtpSha256File -Path $assemblyFileSystemPath
    if (-not $assemblyDigest.Equals([string]$marker.assemblyDigest, [System.StringComparison]::Ordinal)) {
        throw "Fault-dialog startup-hook assembly digest does not match its marker: $assemblyPath"
    }
    return $assemblyPath
}

function Assert-MtpStartupHookAssemblyReferences {
    param([Parameter(Mandatory = $true)][string]$Path)

    try {
        if ($PSVersionTable.PSVersion.Major -le 5) {
            $assembly = [System.Reflection.Assembly]::ReflectionOnlyLoad([IO.File]::ReadAllBytes($Path))
            $references = $assembly.GetReferencedAssemblies()
        }
        else {
            $stream = [IO.File]::OpenRead($Path)
            try {
                $reader = [System.Reflection.PortableExecutable.PEReader]::new($stream, [System.Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
                try {
                    $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader(
                        $reader, [System.Reflection.Metadata.MetadataReaderOptions]::None, $null)
                    if (-not $metadata.IsAssembly) {
                        throw 'The PE metadata does not describe an assembly.'
                    }
                    $references = foreach ($handle in $metadata.AssemblyReferences) {
                        $metadata.GetAssemblyReference($handle).GetAssemblyName()
                    }
                }
                finally { $reader.Dispose() }
            }
            finally { $stream.Dispose() }
        }
    }
    catch {
        throw "Startup-hook assembly references could not be read at '$Path': $($_.Exception.Message)"
    }

    $hasMscorlib = $false
    foreach ($reference in $references) {
        if ($reference.Name -eq 'System.Runtime') {
            throw "Startup-hook assembly contains incompatible reference '$($reference.FullName)'."
        }
        if ($reference.Name -eq 'mscorlib') {
            $hasMscorlib = $true
        }
    }
    if (-not $hasMscorlib) {
        throw 'Startup-hook assembly is missing the required mscorlib reference.'
    }
}

function Invoke-MtpStartupHookCodeDom {
    param([string]$Source, [string]$AssemblyPath)

    $parameters = New-Object System.CodeDom.Compiler.CompilerParameters
    $parameters.GenerateExecutable = $false
    $parameters.GenerateInMemory = $false
    $parameters.OutputAssembly = $AssemblyPath
    $compilerDirectory = [IO.Path]::GetDirectoryName($AssemblyPath)
    $parameters.TempFiles = New-Object System.CodeDom.Compiler.TempFileCollection($compilerDirectory, $false)
    [void]$parameters.ReferencedAssemblies.Add('System.dll')
    $provider = New-Object Microsoft.CSharp.CSharpCodeProvider
    try {
        $result = $provider.CompileAssemblyFromSource($parameters, [string[]]@($Source))
        if ($result.Errors.HasErrors) {
            $messages = @($result.Errors | Where-Object { -not $_.IsWarning } | ForEach-Object { $_.ToString() })
            throw "Startup-hook compilation failed: $($messages -join [Environment]::NewLine)"
        }
    }
    finally { $provider.Dispose() }
}

function Invoke-MtpStartupHookWindowsPowerShell {
    param([string]$Source, [string]$AssemblyPath)

    $windowsDirectory = [Environment]::GetFolderPath([Environment+SpecialFolder]::Windows)
    $compiler = Join-Path $windowsDirectory 'System32\WindowsPowerShell\v1.0\powershell.exe'
    if (-not [IO.File]::Exists($compiler)) {
        throw "Startup-hook compilation requires Windows PowerShell 5.1 at '$compiler'."
    }

    $compilerDirectory = [IO.Path]::GetDirectoryName($AssemblyPath)
    $sourcePath = Join-Path $compilerDirectory 'startup-hook.cs'
    $bootstrapPath = Join-Path $compilerDirectory 'compile.ps1'
    [IO.File]::WriteAllText($sourcePath, $Source, [Text.Encoding]::UTF8)
    [IO.File]::WriteAllText($bootstrapPath, @'
param([string]$ModulePath, [string]$SourcePath, [string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop' -or
    $PSVersionTable.PSVersion.Major -ne 5 -or $PSVersionTable.PSVersion.Minor -ne 1) {
    throw "Expected Windows PowerShell 5.1, got $($PSVersionTable.PSVersion)."
}
$module = Import-Module -Name $ModulePath -PassThru
& $module {
    param($SourcePath, $AssemblyPath)
    Invoke-MtpStartupHookCodeDom -Source ([IO.File]::ReadAllText($SourcePath)) -AssemblyPath $AssemblyPath
} $SourcePath $AssemblyPath
'@, [Text.Encoding]::UTF8)

    $modulePath = Join-Path $PSScriptRoot 'MtpTestRunner.psm1'
    $startInfo = New-MtpProcessStartInfo -Executable $compiler -Arguments @(
        $compiler, '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File',
        $bootstrapPath, $modulePath, $sourcePath, $AssemblyPath)
    $startInfo.WorkingDirectory = $compilerDirectory
    # Windows components expand these paths even when the calling environment was scrubbed.
    $startInfo.EnvironmentVariables['SystemDrive'] = [IO.Path]::GetPathRoot($windowsDirectory).TrimEnd('\')
    $startInfo.EnvironmentVariables['SystemRoot'] = $windowsDirectory
    $startInfo.EnvironmentVariables['WINDIR'] = $windowsDirectory
    $startInfo.EnvironmentVariables['TEMP'] = $compilerDirectory
    $startInfo.EnvironmentVariables['TMP'] = $compilerDirectory
    $startInfo.RedirectStandardInput = $true
    $process = [System.Diagnostics.Process]::new()
    try {
        $process.StartInfo = $startInfo
        if (-not $process.Start()) {
            throw 'No compiler process was started.'
        }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $process.StandardInput.Close()
        $process.WaitForExit()
        $diagnostics = ($stderr.GetAwaiter().GetResult() + [Environment]::NewLine + $stdout.GetAwaiter().GetResult()).Trim()
        if ($process.ExitCode -ne 0) {
            throw "Compiler exited with code $($process.ExitCode). $diagnostics"
        }
        if (-not [IO.File]::Exists($AssemblyPath)) {
            throw "Compiler did not produce '$AssemblyPath'. $diagnostics"
        }
    }
    catch {
        throw "Startup-hook compilation with Windows PowerShell 5.1 at '$compiler' failed: $($_.Exception.Message)"
    }
    finally { $process.Dispose() }
}

function Write-MtpFaultDialogStartupHookAssembly {
    param([Parameter(Mandatory = $true)][string]$Destination)

    if (-not (Test-MtpWindows)) {
        Add-Type -TypeDefinition $script:MtpStartupHookSource -OutputAssembly $Destination -OutputType Library -ErrorAction Stop
        return
    }

    # Compiler frontends need an ordinary output path. Desktop PowerShell
    # also needs bounded intermediate paths. Neither changes cache identity.
    $localRoot = [Environment]::GetEnvironmentVariable('LOCALAPPDATA')
    if ([string]::IsNullOrWhiteSpace($localRoot)) {
        $localRoot = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
    }
    if ([string]::IsNullOrWhiteSpace($localRoot)) {
        throw 'Startup-hook compilation requires a writable per-user LocalApplicationData directory.'
    }
    $compilerDirectory = [IO.Path]::GetFullPath((Join-Path $localRoot (Join-Path 'Temp/mcg-mtp-compile' ([Guid]::NewGuid().ToString('N')))))
    $compilerAssembly = Join-Path $compilerDirectory $script:MtpStartupHookAssemblyName
    if ($compilerAssembly.Length -gt 240) {
        throw "Startup-hook compilation path exceeds the 240-character compiler budget: $compilerAssembly"
    }
    try {
        try {
            [void][IO.Directory]::CreateDirectory($compilerDirectory)
        }
        catch {
            throw [IO.IOException]::new("Startup-hook compilation directory is unavailable or unwritable at '$compilerDirectory': $($_.Exception.Message)", $_.Exception)
        }
        if ($PSVersionTable.PSVersion.Major -gt 5) {
            Invoke-MtpStartupHookWindowsPowerShell -Source $script:MtpStartupHookSource -AssemblyPath $compilerAssembly
        }
        else {
            Invoke-MtpStartupHookCodeDom -Source $script:MtpStartupHookSource -AssemblyPath $compilerAssembly
        }
        [IO.File]::Copy($compilerAssembly, $Destination, $false)
    }
    finally {
        try {
            if ([IO.Directory]::Exists($compilerDirectory)) {
                [IO.Directory]::Delete($compilerDirectory, $true)
            }
        }
        catch {
            # Disposable intermediates cannot invalidate a copied assembly or mask compilation failure.
            [Console]::Error.WriteLine("Startup-hook compiler cleanup failed at '{0}': {1}", $compilerDirectory, $_.Exception.Message)
        }
    }
}

function Resolve-MtpFaultDialogStartupHook {
    if (-not (Test-MtpWindows)) {
        return $null
    }

    $sourceDigest = Get-MtpSha256Text -Text $script:MtpStartupHookSource
    $cacheParent = Join-Path ([System.IO.Path]::GetTempPath()) "mcg-mtp-startup-hook\v$($script:MtpStartupHookSchemaVersion)"
    $publishedDirectory = Join-Path $cacheParent $sourceDigest
    $cacheParentFileSystemPath = ConvertTo-MtpStartupHookCacheFileSystemPath -Path $cacheParent
    $publishedFileSystemPath = ConvertTo-MtpStartupHookCacheFileSystemPath -Path $publishedDirectory
    if ([System.IO.Directory]::Exists($publishedFileSystemPath)) {
        return Assert-MtpFaultDialogStartupHook -Path $publishedDirectory -ExpectedSourceDigest $sourceDigest
    }

    [System.IO.Directory]::CreateDirectory($cacheParentFileSystemPath) | Out-Null
    $stagingDirectory = Join-Path $cacheParent ".staging-$PID-$([Guid]::NewGuid().ToString('N'))"
    try {
        $stagingFileSystemPath = ConvertTo-MtpStartupHookCacheFileSystemPath -Path $stagingDirectory
        [System.IO.Directory]::CreateDirectory($stagingFileSystemPath) | Out-Null
        $stagingAssembly = Join-Path $stagingDirectory $script:MtpStartupHookAssemblyName
        $stagingAssemblyFileSystemPath = ConvertTo-MtpStartupHookCacheFileSystemPath -Path $stagingAssembly

        Write-MtpFaultDialogStartupHookAssembly -Destination $stagingAssemblyFileSystemPath
        Assert-MtpStartupHookAssemblyReferences -Path $stagingAssemblyFileSystemPath
        $assemblyDigest = Get-MtpSha256File -Path $stagingAssemblyFileSystemPath
        $marker = [ordered]@{
            schemaVersion = $script:MtpStartupHookSchemaVersion
            compilerKind = $script:MtpStartupHookCompilerKind
            sourceDigest = $sourceDigest
            assemblyDigest = $assemblyDigest
        }
        [System.IO.File]::WriteAllText(
            (ConvertTo-MtpStartupHookCacheFileSystemPath -Path (Join-Path $stagingDirectory $script:MtpStartupHookMarkerName)),
            ($marker | ConvertTo-Json -Compress),
            [System.Text.Encoding]::UTF8)

        try {
            [System.IO.Directory]::Move($stagingFileSystemPath, $publishedFileSystemPath)
            $stagingDirectory = $null
        }
        catch [System.IO.IOException] {
            if (-not [System.IO.Directory]::Exists($publishedFileSystemPath)) {
                throw
            }
        }
        return Assert-MtpFaultDialogStartupHook -Path $publishedDirectory -ExpectedSourceDigest $sourceDigest
    }
    finally {
        if ($null -ne $stagingDirectory) {
            try {
                $stagingFileSystemPath = ConvertTo-MtpStartupHookCacheFileSystemPath -Path $stagingDirectory
                if ([System.IO.Directory]::Exists($stagingFileSystemPath)) {
                    [System.IO.Directory]::Delete($stagingFileSystemPath, $true)
                }
            }
            catch {
                # Preserve the compiler error or the validated winning publication.
                [Console]::Error.WriteLine("Startup-hook staging cleanup failed at '{0}': {1}", $stagingDirectory, $_.Exception.Message)
            }
        }
    }
}

function Invoke-MtpBuildProcess {
    param(
        [Parameter(Mandatory = $true)][string]$Executable,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [Parameter(Mandatory = $true)][string]$OutputLog,
        [Parameter(Mandatory = $true)][string]$WorkingDirectory,
        [string]$StartupHookPath
    )

    $process = [System.Diagnostics.Process]::new()
    $capture = $null
    $started = $false
    $processId = $null
    $startTimeUtc = $null
    $exitCode = $null
    $startFailureMessage = $null
    $monitoringFailureMessage = $null
    $cleanupConfirmed = $true
    $drainConfirmed = $false
    try {
        $startInfo = New-MtpProcessStartInfo -Executable $Executable -Arguments $Arguments -StartupHookPath $StartupHookPath
        $startInfo.WorkingDirectory = $WorkingDirectory
        $process.StartInfo = $startInfo
        $capture = [McgMtpProcessOutputCapture]::new($OutputLog)
        $capture.Attach($process)

        try {
            $started = [McgMtpSuppressedProcessStart]::Start($process)
            if (-not $started) {
                $startFailureMessage = 'Process.Start returned false.'
            }
        }
        catch {
            $startFailureMessage = $_.Exception.Message
        }

        if ($started) {
            try {
                $processId = $process.Id
                $startTimeUtc = $process.StartTime.ToUniversalTime()
                $process.BeginOutputReadLine()
                $process.BeginErrorReadLine()
                $process.WaitForExit()
            }
            catch {
                $monitoringFailureMessage = $_.Exception.Message
            }
        }
    }
    catch {
        if (-not $started -and [string]::IsNullOrWhiteSpace($startFailureMessage)) {
            $startFailureMessage = $_.Exception.Message
        }
        elseif ([string]::IsNullOrWhiteSpace($monitoringFailureMessage)) {
            $monitoringFailureMessage = $_.Exception.Message
        }
    }
    finally {
        try {
            if ($started) {
                $mustTerminate = -not [string]::IsNullOrWhiteSpace($monitoringFailureMessage) -or -not $process.HasExited
                if ($mustTerminate -and $null -ne $startTimeUtc) {
                    $cleanupConfirmed = Stop-MtpOwnedProcessTree -Process $process -StartTimeUtc $startTimeUtc -OwnedJob $null
                }
                $processExitConfirmed = $process.HasExited -or $process.WaitForExit($script:MtpExitConfirmationSeconds * 1000)
                $cleanupConfirmed = $cleanupConfirmed -and $processExitConfirmed
                if ($process.HasExited) {
                    $exitCode = $process.ExitCode
                }
                $drainConfirmed = $capture.WaitForCompletion($script:MtpOutputDrainSeconds * 1000)
            }
            if ($null -ne $capture) {
                try {
                    $capture.Detach($process)
                }
                finally {
                    $capture.Dispose()
                }
            }
        }
        finally {
            $process.Dispose()
        }
    }

    return [pscustomobject]@{
        ExitCode = $exitCode
        ProcessId = $processId
        Started = $started
        StartFailureMessage = $startFailureMessage
        MonitoringFailureMessage = $monitoringFailureMessage
        CleanupConfirmed = $cleanupConfirmed
        DrainConfirmed = $drainConfirmed
    }
}

function Invoke-MtpBuild {
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)][object[]]$Projects,
        [Parameter(Mandatory = $true)][string]$Configuration,
        [Parameter(Mandatory = $true)][string]$DotnetPath,
        [Parameter(Mandatory = $true)][string]$RunDirectory,
        [string]$StartupHookPath,
        [switch]$RequireManagedClosure
    )

    Import-Module (Join-Path $PSScriptRoot 'BuildAnalyzerArguments.psm1') -ErrorAction Stop
    $analyzerArguments = @(Get-BuildAnalyzerArguments)
    try {
        $fullRoot = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($RepositoryRoot))
        $pathRoot = [IO.Path]::GetPathRoot($fullRoot)
        if ($fullRoot.Length -gt $pathRoot.Length) {
            $fullRoot = $fullRoot.TrimEnd([char[]]@([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar))
        }
        $lockKey = $fullRoot
        $mutexPrefix = 'Mcg.MtpBuild.'
        if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) {
            $lockKey = $fullRoot.ToUpperInvariant()
            $mutexPrefix = "Global\$mutexPrefix"
        }
        $sha = [System.Security.Cryptography.SHA256]::Create()
        try {
            $hash = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($lockKey))).Replace('-', '')
            $mutexName = "$mutexPrefix$hash"
        }
        finally {
            $sha.Dispose()
        }
    }
    catch {
        Write-Host "BUILD FAILURE - could not prepare the worktree lock for '$RepositoryRoot': $($_.Exception.Message)"
        return $false
    }

    foreach ($project in $Projects) {
        $buildTarget = [System.IO.Path]::GetFullPath((Join-Path $RepositoryRoot ([string]$project.project)))
        $projectName = Get-MtpProjectName -Invocation $project
        $publishedDirectory = Get-MtpClosureDirectory -RunDirectory $RunDirectory -Invocation $project
        $closureParent = Split-Path -Parent $publishedDirectory
        [void](New-Item -ItemType Directory -Force -Path $closureParent)
        $outputDirectory = Join-Path $closureParent ".b-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
        $buildLogNameBudget = [Math]::Max(32, [Math]::Min(200, 240 - $RunDirectory.Length - 1))
        $buildLogName = Get-MtpBoundedFileName -Stem "build-$projectName" -Suffix '.log' -MaximumLength $buildLogNameBudget
        $buildLogPath = Join-Path $RunDirectory $buildLogName
        $captureLogName = Get-MtpBoundedFileName -Stem "build-$projectName-capture" -Suffix '.log' -MaximumLength $buildLogNameBudget
        $captureLogPath = Join-Path $RunDirectory $captureLogName
        Write-Host "Building test target: $buildTarget ($Configuration) -> $outputDirectory"
        Write-Host "Build output log: $buildLogPath"
        Write-Host "Build capture log: $captureLogPath"
        $arguments = [string[]]@(
            $DotnetPath,
            'build',
            $buildTarget,
            '--configuration',
            $Configuration,
            '--output',
            $outputDirectory,
            '--nologo',
            '--verbosity',
            'minimal',
            '-clp:ErrorsOnly;Summary',
            '-fl',
            "-flp:LogFile=$buildLogPath;Verbosity=Normal",
            '-nodeReuse:false',
            "-p:McgBuildReceiptProject=$buildTarget"
        )
        $arguments += $analyzerArguments
        $worktreeLock = $null
        $lockOwned = $false
        $lockWait = $null
        $retryStatus = 'not-attempted'
        try {
            try {
                $worktreeLock = [System.Threading.Mutex]::new($false, $mutexName)
                $lockOwned = $worktreeLock.WaitOne(0)
                if (-not $lockOwned) {
                    $lockWait = [System.Diagnostics.Stopwatch]::StartNew()
                    $lockOwned = $worktreeLock.WaitOne()
                }
            }
            catch [System.Threading.AbandonedMutexException] {
                $lockOwned = $true
            }
            catch {
                Write-Host "BUILD FAILURE - could not acquire the worktree lock for '$fullRoot': $($_.Exception.Message)"
                return $false
            }
            finally {
                if ($null -ne $lockWait) {
                    $lockWait.Stop()
                }
            }

            for ($attempt = 1; $attempt -le 2; $attempt++) {
                try {
                    # The file logger may never open its log on an early failure.
                    [IO.File]::Delete($buildLogPath)
                    [IO.File]::Delete($captureLogPath)
                }
                catch {
                    Write-Host "BUILD FAILURE - could not clear the build logs for '$buildTarget': $($_.Exception.Message)"
                    return $false
                }

                if ($attempt -eq 2) {
                    $retryStatus = 'failed'
                }
                $build = Invoke-MtpBuildProcess -Executable $DotnetPath -Arguments $arguments -OutputLog $captureLogPath -WorkingDirectory $RepositoryRoot -StartupHookPath $StartupHookPath
                if (-not $build.Started -or -not [string]::IsNullOrWhiteSpace([string]$build.StartFailureMessage)) {
                    Write-Host "BUILD FAILURE - could not start '$DotnetPath build': $($build.StartFailureMessage)"
                    return $false
                }
                if (-not [string]::IsNullOrWhiteSpace([string]$build.MonitoringFailureMessage)) {
                    Write-Host "BUILD MONITOR FAILURE - PID $($build.ProcessId) ('$DotnetPath build'): $($build.MonitoringFailureMessage)"
                    return $false
                }
                if (-not $build.CleanupConfirmed) {
                    Write-Host "BUILD CLEANUP FAILURE - exact owned process lifetime rooted at PID $($build.ProcessId) ('$DotnetPath build') was not fully terminated."
                    return $false
                }
                if (-not $build.DrainConfirmed) {
                    Write-Host "BUILD OUTPUT DRAIN INCOMPLETE - continuing with exit code $($build.ExitCode). Captured stderr/stdout: $captureLogPath"
                }
                if ($build.ExitCode -eq 0) {
                    if ($attempt -eq 2) {
                        $retryStatus = 'succeeded'
                    }
                    break
                }
                if ($attempt -eq 1) {
                    $attemptLogs = @($captureLogPath, $buildLogPath) | Where-Object { [IO.File]::Exists($_) }
                    if ($attemptLogs -and (Select-String -LiteralPath $attemptLogs -Pattern '\bCS2012\b' -Quiet -ErrorAction SilentlyContinue)) {
                        Start-Sleep -Milliseconds 500
                        continue
                    }
                }
                Write-Host "BUILD FAILURE - '$DotnetPath build' exited $($build.ExitCode). The managed MTP runner was not launched."
                return $false
            }

            if ($RequireManagedClosure) {
                try {
                    Complete-MtpClosurePublication -StagingDirectory $outputDirectory -PublishedDirectory $publishedDirectory -ManagedAssemblyLeaf "$projectName.dll" -ProjectName $projectName
                    $outputDirectory = $null
                }
                catch {
                    Write-Host "BUILD CLOSURE FAILURE - '$projectName' output was not published or executed: $($_.Exception.Message)"
                    return $false
                }
            }
        }
        finally {
            try {
                try {
                    if ($lockOwned) {
                        $worktreeLock.ReleaseMutex()
                    }
                }
                finally {
                    if ($null -ne $worktreeLock) {
                        $worktreeLock.Dispose()
                    }
                }
            }
            finally {
                if ($null -ne $lockWait -or $retryStatus -ne 'not-attempted') {
                    $waitMilliseconds = 0
                    if ($null -ne $lockWait) {
                        $waitMilliseconds = $lockWait.ElapsedMilliseconds
                    }
                    Write-Host "BUILD LOCK RECEIPT - worktree='$fullRoot' project='$buildTarget' waitMs=$waitMilliseconds retry=$retryStatus"
                }
                if ($null -ne $outputDirectory -and (Test-Path -LiteralPath $outputDirectory)) {
                    Remove-Item -LiteralPath $outputDirectory -Recurse -Force -ErrorAction SilentlyContinue
                }
            }
        }
    }
    Write-Host 'Build succeeded.'
    return $true
}

function Resolve-MtpAppHostPath {
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)]$Invocation,
        [Parameter(Mandatory = $true)][string]$Configuration
    )

    $projectPath = [System.IO.Path]::GetFullPath((Join-Path $RepositoryRoot ([string]$Invocation.project)))
    $template = [string]$Invocation.executablePathTemplate
    if ([string]::IsNullOrWhiteSpace($template)) {
        throw "Manifest MTP invocation for '$($Invocation.project)' has no executablePathTemplate."
    }

    $projectName = [System.IO.Path]::GetFileNameWithoutExtension($projectPath)
    $extension = if (Test-MtpWindows) { '.exe' } else { '' }
    $relativePath = $template.
        Replace('{projectName}', $projectName).
        Replace('{configuration}', $Configuration).
        Replace('{executableExtension}', $extension)
    $resolved = [System.IO.Path]::GetFullPath((Join-Path $RepositoryRoot $relativePath))
    $repositoryPrefix = [System.IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    if (-not $resolved.StartsWith($repositoryPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "MTP executable path for '$($Invocation.project)' escapes the repository: $resolved"
    }
    return $resolved
}

function Resolve-MtpManagedAssemblyPath {
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)]$Invocation,
        [Parameter(Mandatory = $true)][string]$Configuration
    )

    $projectPath = [System.IO.Path]::GetFullPath((Join-Path $RepositoryRoot ([string]$Invocation.project)))
    $template = [string]$Invocation.executablePathTemplate
    if ([string]::IsNullOrWhiteSpace($template) -or -not $template.Contains('{executableExtension}')) {
        throw "Manifest MTP invocation for '$($Invocation.project)' must include {executableExtension} in executablePathTemplate."
    }

    $projectName = [System.IO.Path]::GetFileNameWithoutExtension($projectPath)
    $relativePath = $template.
        Replace('{projectName}', $projectName).
        Replace('{configuration}', $Configuration).
        Replace('{executableExtension}', '.dll')
    $resolved = [System.IO.Path]::GetFullPath((Join-Path $RepositoryRoot $relativePath))
    $repositoryPrefix = [System.IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    if (-not $resolved.StartsWith($repositoryPrefix, [System.StringComparison]::OrdinalIgnoreCase) -or
        -not $resolved.EndsWith('.dll', [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "MTP managed assembly path for '$($Invocation.project)' is invalid: $resolved"
    }
    return $resolved
}

function Get-MtpBuildReceiptClosureDigest {
    param(
        [Parameter(Mandatory = $true)]$Receipt,
        [Parameter(Mandatory = $true)][string]$Directory
    )

    $root = [System.IO.Path]::GetFullPath($Directory).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    $entries = [System.Collections.Generic.List[string]]::new()
    foreach ($closureFile in @($Receipt.ClosureFiles)) {
        $path = [System.IO.Path]::GetFullPath([string]$closureFile.Path)
        if (-not $path.StartsWith($root, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "receipt closure file escapes its output directory while computing identity: path='$path' directory='$Directory'"
        }
        $entries.Add(($path.Substring($root.Length).Replace('\', '/') + ':' + [string]$closureFile.Sha256))
    }
    return Get-MtpSha256Text -Text (($entries | Sort-Object -Unique) -join "`n")
}

function Resolve-MtpEvaluatedTargetPath {
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)]$Invocation,
        [Parameter(Mandatory = $true)][string]$Configuration,
        [Parameter(Mandatory = $true)][string]$DotnetPath,
        [Parameter(Mandatory = $true)][string]$RunDirectory,
        [string]$WorkerArtifactsPath
    )

    $projectPath = [System.IO.Path]::GetFullPath((Join-Path $RepositoryRoot ([string]$Invocation.project)))
    $logPath = Join-Path $RunDirectory (Get-MtpBoundedFileName -Stem "msbuild-target-$([System.IO.Path]::GetFileNameWithoutExtension($projectPath))" -Suffix '.log' -MaximumLength 180)
    # -getResultOutputFile keeps the evaluation payload out of the capture log, which interleaves the
    # child's stdout and stderr. Parsing the shared log turns any MSBuild warning on stderr, or a
    # truncated drain, into an opaque "invalid result" instead of the real failure.
    $resultPath = Join-Path $RunDirectory (Get-MtpBoundedFileName -Stem "msbuild-identity-$([System.IO.Path]::GetFileNameWithoutExtension($projectPath))" -Suffix '.json' -MaximumLength 180)
    $arguments = [string[]]@($DotnetPath, 'msbuild', $projectPath, '--nologo', "-p:Configuration=$Configuration", '-getProperty:TargetPath,TargetFramework,RuntimeIdentifier', '-getItem:Compile', "-getResultOutputFile:$resultPath")
    if (-not [string]::IsNullOrWhiteSpace($WorkerArtifactsPath)) {
        $arguments += @('-p:UseArtifactsOutput=true', "-p:ArtifactsPath=$WorkerArtifactsPath", '-p:BuildInParallel=false')
    }
    $probe = Invoke-MtpBuildProcess -Executable $DotnetPath -Arguments $arguments -OutputLog $logPath -WorkingDirectory $RepositoryRoot
    if (-not $probe.Started -or -not [string]::IsNullOrWhiteSpace([string]$probe.StartFailureMessage) -or -not [string]::IsNullOrWhiteSpace([string]$probe.MonitoringFailureMessage) -or -not $probe.CleanupConfirmed -or -not $probe.DrainConfirmed -or $probe.ExitCode -ne 0) {
        throw "MSBuild target-path evaluation failed for '$projectPath'; started=$($probe.Started) exitCode=$($probe.ExitCode) cleanupConfirmed=$($probe.CleanupConfirmed) drainConfirmed=$($probe.DrainConfirmed); diagnostic log: $logPath"
    }
    if (-not (Test-Path -LiteralPath $resultPath -PathType Leaf)) {
        throw "MSBuild build-identity evaluation produced no result file for '$projectPath'; expected '$resultPath'; diagnostic log: $logPath"
    }
    try {
        $payload = Get-Content -LiteralPath $resultPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
        $properties = $payload.Properties
        if ($null -eq $properties -or
            [string]::IsNullOrWhiteSpace([string]$properties.TargetPath) -or
            [string]::IsNullOrWhiteSpace([string]$properties.TargetFramework) -or
            $null -eq $properties.PSObject.Properties['RuntimeIdentifier']) {
            throw 'TargetPath, TargetFramework, or RuntimeIdentifier is missing.'
        }
    }
    catch {
        throw "MSBuild build-identity evaluation returned an invalid result for '$projectPath'; result file: $resultPath; diagnostic log: $logPath; $($_.Exception.Message)"
    }
    $resolved = [System.IO.Path]::GetFullPath([string]$properties.TargetPath)
    $repositoryPrefix = [System.IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    $outputPrefix = if ([string]::IsNullOrWhiteSpace($WorkerArtifactsPath)) { $repositoryPrefix } else { $WorkerArtifactsPath.TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar }
    if (-not $resolved.StartsWith($outputPrefix, [System.StringComparison]::OrdinalIgnoreCase) -or -not $resolved.EndsWith('.dll', [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "MSBuild target-path evaluation escaped the repository or did not resolve a managed assembly: $resolved"
    }
    if (-not [string]::IsNullOrWhiteSpace($WorkerArtifactsPath)) {
        Assert-WorkerBuildPathNotRedirected -Path $resolved
    }
    $compilePaths = [System.Collections.Generic.List[string]]::new()
    try {
        $compileItems = @($payload.Items.Compile)
        if ($compileItems.Count -eq 0) {
            throw 'Compile items are missing.'
        }
        $projectDirectory = Split-Path -Parent $projectPath
        foreach ($item in $compileItems) {
            $identity = [string]$item.Identity
            if ([string]::IsNullOrWhiteSpace($identity)) {
                throw 'A Compile item has no identity.'
            }
            $compilePath = if ([System.IO.Path]::IsPathRooted($identity)) { [System.IO.Path]::GetFullPath($identity) } else { [System.IO.Path]::GetFullPath((Join-Path $projectDirectory $identity)) }
            $normalizedCompilePath = $compilePath.Replace('/', '\')
            $normalizedRepositoryRoot = $repositoryPrefix.Replace('/', '\')
            if ($normalizedCompilePath.StartsWith($normalizedRepositoryRoot, [System.StringComparison]::OrdinalIgnoreCase) -and
                $normalizedCompilePath.IndexOf('\obj\', [System.StringComparison]::OrdinalIgnoreCase) -lt 0) {
                $compilePaths.Add($compilePath)
            }
        }
        if ($compilePaths.Count -eq 0) {
            throw 'No worktree Compile items are available for source-set verification.'
        }
    }
    catch {
        throw "MSBuild build-identity evaluation returned invalid Compile items for '$projectPath'; result file: $resultPath; diagnostic log: $logPath; $($_.Exception.Message)"
    }
    return [pscustomobject]@{
        TargetPath = $resolved
        TargetFramework = [string]$properties.TargetFramework
        RuntimeIdentifier = [string]$properties.RuntimeIdentifier
        CompilePaths = $compilePaths.ToArray()
    }
}

function Assert-MtpWorkerScopeIdentity {
    param($Provenance)
    $metadataDigest = 'none'
    Assert-WorkerBuildPathNotRedirected -Path $Provenance.ScopeMetadataPath
    if (Test-Path -LiteralPath $Provenance.ScopeMetadataPath -PathType Leaf) {
        $metadataDigest = (Get-MtpSha256File -Path $Provenance.ScopeMetadataPath).ToLowerInvariant()
    }
    if ($metadataDigest -cne $Provenance.ScopeMetadataDigest) { throw 'Worker build scope metadata changed during no-build reuse.' }
}

function Read-MtpWorkerBuildProvenance {
    param([string]$RepositoryRoot, [string]$ProjectPath, [string]$Configuration, [string]$RunDirectory, [string]$WorkerRunRoot)
    if ([string]::IsNullOrWhiteSpace($WorkerRunRoot)) { $WorkerRunRoot = Get-WorkerBuildRunRoot -Root $RepositoryRoot }
    $path = Join-Path $WorkerRunRoot 'artifacts\worker-build-receipt.json'
    Assert-WorkerBuildPathNotRedirected -Path $path
    $hash = Get-MtpSha256File -Path $path
    $receipt = Get-Content -LiteralPath $path -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    if (($receipt.schemaVersion -isnot [int] -and $receipt.schemaVersion -isnot [long]) -or
        $receipt.schemaVersion -ne 1 -or $receipt.buildOutcome -cne 'success' -or $receipt.digestAlgorithm -cne 'wbc1:git-tree') {
        throw "Worker build receipt is incompatible or unsuccessful: $path"
    }
    $generatedAt = [DateTimeOffset]::MinValue
    if ($receipt.projects -isnot [array] -or @($receipt.projects).Count -eq 0 -or
        @($receipt.projects | Where-Object { $_ -isnot [string] -or [string]::IsNullOrWhiteSpace($_) }).Count -gt 0 -or
        $receipt.treeDigest -isnot [string] -or $receipt.treeDigest -notmatch '^wbc1:git-tree:[a-f0-9]{40}([a-f0-9]{24})?$' -or
        -not [DateTimeOffset]::TryParse([string]$receipt.generatedAtUtc, [ref]$generatedAt) -or
        -not [System.IO.Path]::IsPathRooted([string]$receipt.worktreeRoot)) {
        throw "Worker build receipt is malformed: $path"
    }
    $root = [System.IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\', '/')
    if (-not [System.IO.Path]::GetFullPath([string]$receipt.worktreeRoot).TrimEnd('\', '/').Equals($root, [StringComparison]::OrdinalIgnoreCase) -or
        -not ([string]$receipt.configuration).Equals($Configuration, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Worker build receipt worktree/configuration mismatch: $path"
    }
    $scopeMetadataPath = Join-Path $root '.orchestrator-context\worker-build-scope.json'
    $scopeMetadataDigest = if ($null -ne $receipt.PSObject.Properties['scopeMetadataDigest']) { [string]$receipt.scopeMetadataDigest } else { 'none' }
    $scopeProvenance = [pscustomobject]@{ ScopeMetadataPath = $scopeMetadataPath; ScopeMetadataDigest = $scopeMetadataDigest }
    Assert-MtpWorkerScopeIdentity -Provenance $scopeProvenance
    $covered = @($receipt.projects | ForEach-Object { [System.IO.Path]::GetFullPath((Join-Path $root ([string]$_))) })
    if ($ProjectPath -notin $covered) { throw "Worker build receipt does not cover requested project: $ProjectPath" }
    $artifacts = Assert-WorkerBuildArtifactsPath -Root $root -ArtifactsPath ([string]$receipt.artifactsPath) -RunRoot $WorkerRunRoot
    $properties = $receipt.buildProperties
    if (@($properties.PSObject.Properties).Count -ne 3 -or
        $properties.UseArtifactsOutput -cne 'true' -or $properties.BuildInParallel -cne 'false' -or
        -not ([string]$properties.ArtifactsPath).Equals($artifacts, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Worker build receipt has unsupported output properties: $path"
    }
    $digest = Get-WorktreeTreeDigest -Root $root -TemporaryRoot $RunDirectory
    if ([string]::IsNullOrWhiteSpace([string]$receipt.treeDigest) -or $receipt.treeDigest -cne $digest) {
        throw "Worker build receipt tree digest is stale: $path"
    }
    if ($hash -ne (Get-MtpSha256File -Path $path)) { throw "Worker build receipt changed during validation: $path" }
    Assert-MtpWorkerScopeIdentity -Provenance $scopeProvenance
    return [pscustomobject]@{ Path = $path; Sha256 = $hash; TreeDigest = $digest; ArtifactsPath = $artifacts; ScopeMetadataPath = $scopeMetadataPath; ScopeMetadataDigest = $scopeMetadataDigest }
}

function Select-MtpVerifiedBuildOutput {
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)]$Invocation,
        [Parameter(Mandatory = $true)][string]$Configuration,
        [Parameter(Mandatory = $true)][string]$DotnetPath,
        [Parameter(Mandatory = $true)][string]$RunDirectory,
        [string]$WorkerRunRoot
    )

    $projectName = Get-MtpProjectName -Invocation $Invocation
    $projectPath = [System.IO.Path]::GetFullPath((Join-Path $RepositoryRoot ([string]$Invocation.project)))
    # Identity verification is not free: it spawns an MSBuild evaluation per project and re-hashes the
    # Compile set plus the whole output closure per candidate. Measure both legs so the cost of the
    # binding is visible per run instead of being inferred from wall clock.
    $selectionStopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    $evaluationStopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    $evaluatedIdentity = Resolve-MtpEvaluatedTargetPath -RepositoryRoot $RepositoryRoot -Invocation $Invocation -Configuration $Configuration -DotnetPath $DotnetPath -RunDirectory $RunDirectory
    $evaluationStopwatch.Stop()
    $declaredAssembly = Resolve-MtpManagedAssemblyPath -RepositoryRoot $RepositoryRoot -Invocation $Invocation -Configuration $Configuration
    $declaredDirectory = Split-Path -Parent $declaredAssembly
    $evaluatedDirectory = Split-Path -Parent $evaluatedIdentity.TargetPath
    $repairCommand = "& `"$RepositoryRoot/scripts/Invoke-WorkerBuildCheck.ps1`" `"$projectPath`" -Configuration `"$Configuration`""
    $candidates = @(
        [pscustomobject]@{
            Label = 'declared artifact output'
            Directory = $declaredDirectory
            Repair = $repairCommand
            Identity = $evaluatedIdentity
            WorkerProvenance = $null
        },
        [pscustomobject]@{
            Label = 'evaluated standard output'
            Directory = $evaluatedDirectory
            Repair = $repairCommand
            Identity = $evaluatedIdentity
            WorkerProvenance = $null
        }
    )
    $rejections = [System.Collections.Generic.List[string]]::new()
    try {
        $provenance = Read-MtpWorkerBuildProvenance -RepositoryRoot $RepositoryRoot -ProjectPath $projectPath -Configuration $Configuration -RunDirectory $RunDirectory -WorkerRunRoot $WorkerRunRoot
        $evaluationStopwatch.Start()
        $workerIdentity = Resolve-MtpEvaluatedTargetPath -RepositoryRoot $RepositoryRoot -Invocation $Invocation -Configuration $Configuration -DotnetPath $DotnetPath -RunDirectory $RunDirectory -WorkerArtifactsPath $provenance.ArtifactsPath
        $evaluationStopwatch.Stop()
        $candidates += [pscustomobject]@{
            Label = 'sanctioned worker output'
            Directory = Split-Path -Parent $workerIdentity.TargetPath
            Repair = $repairCommand
            Identity = $workerIdentity
            WorkerProvenance = $provenance
        }
    }
    catch { $rejections.Add("sanctioned worker output: $($_.Exception.Message)") }
    $verified = [System.Collections.Generic.List[object]]::new()
    $verificationStopwatch = [System.Diagnostics.Stopwatch]::new()
    foreach ($candidate in $candidates) {
        if (@($verified | Where-Object { $_.Directory.Equals($candidate.Directory, [System.StringComparison]::OrdinalIgnoreCase) }).Count -gt 0) {
            continue
        }
        $verificationStopwatch.Start()
        try {
            if ($null -ne $candidate.WorkerProvenance) {
                Assert-WorkerBuildPathNotRedirected -Path $candidate.Directory -Recurse
            }
            $snapshot = Get-MtpClosureSnapshot -Path $candidate.Directory
            $receipt = Assert-MtpBuildReceipt -Directory $candidate.Directory -ManagedAssemblyLeaf "$projectName.dll" -RepositoryRoot $RepositoryRoot -ProjectPath $projectPath -Configuration $Configuration -TargetFramework $candidate.Identity.TargetFramework -RuntimeIdentifier $candidate.Identity.RuntimeIdentifier -ExpectedSourcePaths $candidate.Identity.CompilePaths -RepairCommand $candidate.Repair
            if ($snapshot.Digest -cne (Get-MtpClosureSnapshot -Path $candidate.Directory).Digest) { throw 'No-build closure changed during validation.' }
            if ($null -ne $candidate.WorkerProvenance -and (Get-MtpSha256File -Path $candidate.WorkerProvenance.Path) -cne $candidate.WorkerProvenance.Sha256) { throw 'Worker receipt changed during selection.' }
            if ($null -ne $candidate.WorkerProvenance) { Assert-MtpWorkerScopeIdentity -Provenance $candidate.WorkerProvenance }
            $verified.Add([pscustomobject]@{
                Label = $candidate.Label
                Directory = $candidate.Directory
                Receipt = $receipt
                ClosureSha256 = Get-MtpBuildReceiptClosureDigest -Receipt $receipt -Directory $candidate.Directory
                SnapshotDigest = $snapshot.Digest
                WorkerProvenance = $candidate.WorkerProvenance
            })
        }
        catch {
            $rejections.Add("$($candidate.Label) '$($candidate.Directory)': $($_.Exception.Message)")
        }
        finally {
            $verificationStopwatch.Stop()
        }
    }
    if ($verified.Count -eq 0) {
        throw "No verified no-build output exists for '$projectName'. $($rejections -join ' | ')`nSanctioned build: $repairCommand"
    }
    $closureHashes = @($verified | ForEach-Object { [string]$_.ClosureSha256 } | Sort-Object -Unique)
    if ($verified.Count -gt 1 -and $closureHashes.Count -gt 1) {
        $identities = @($verified | ForEach-Object { "path='$($_.Directory)' assemblySha256=$($_.Receipt.Headers['assemblySha256']) closureSha256=$($_.ClosureSha256)" })
        throw "Ambiguous verified no-build outputs for '$projectName'; refusing to select by path layout or timestamp. $($identities -join ' | '). Repair: $repairCommand"
    }
    $selected = @($verified | Where-Object { $_.Label -eq 'declared artifact output' } | Select-Object -First 1)
    if ($selected.Count -eq 0) {
        $selected = @($verified | Select-Object -First 1)
    }
    $rejected = @($rejections) + @($verified | Where-Object { $_.Directory -ne $selected[0].Directory } | ForEach-Object { "verified equivalent candidate path='$($_.Directory)' assemblySha256=$($_.Receipt.Headers['assemblySha256']) closureSha256=$($_.ClosureSha256)" })
    $selectionStopwatch.Stop()
    $identityCost = [ordered]@{
        totalMs = [int]$selectionStopwatch.ElapsedMilliseconds
        evaluateMs = [int]$evaluationStopwatch.ElapsedMilliseconds
        verifyMs = [int]$verificationStopwatch.ElapsedMilliseconds
        candidatesVerified = $verified.Count
    }
    Write-Host "NO-BUILD BUILD RECEIPT SELECTED - $($selected[0].Label) '$($selected[0].Directory)' assemblySha256=$($selected[0].Receipt.Headers['assemblySha256']) closureSha256=$($selected[0].ClosureSha256) identityCostMs total=$($identityCost.totalMs) evaluate=$($identityCost.evaluateMs) verify=$($identityCost.verifyMs) candidatesVerified=$($identityCost.candidatesVerified) rejected='$($rejected -join ' | ')'"
    return [pscustomobject]@{ Directory = $selected[0].Directory; Receipt = $selected[0].Receipt; Rejections = $rejected; IdentityCost = $identityCost; SnapshotDigest = $selected[0].SnapshotDigest; WorkerProvenance = $selected[0].WorkerProvenance }
}

function New-MtpRunnerArguments {
    param(
        [Parameter(Mandatory = $true)]$Invocation,
        [Parameter(Mandatory = $true)][string]$Executable,
        [Parameter(Mandatory = $true)][string]$ResultsDirectory,
        [Parameter(Mandatory = $true)][string]$TrxFileName,
        [ValidateRange(1, 86400)][int]$TestHostTimeoutSeconds = 780,
        [string]$Filter,
        [string[]]$FilterArguments
    )

    $arguments = [System.Collections.Generic.List[string]]::new()
    foreach ($template in @($Invocation.arguments)) {
        $argument = ([string]$template).
            Replace('{executable}', $Executable).
            Replace('{resultsDirectory}', $ResultsDirectory).
            Replace('{trxFileName}', $TrxFileName)
        $arguments.Add($argument)
    }
    if ($arguments.Count -eq 0 -or -not $arguments[0].Equals($Executable, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Manifest MTP invocation for '$($Invocation.project)' must put {executable} first."
    }
    if ($null -ne $FilterArguments) {
        $arguments.AddRange($FilterArguments)
    }
    elseif (-not [string]::IsNullOrWhiteSpace($Filter)) {
        $arguments.AddRange([string[]](ConvertTo-MtpFilterArguments -Filter $Filter))
    }
    $timeoutIndex = $arguments.IndexOf('--timeout')
    if ($timeoutIndex -lt 0) {
        $arguments.Add('--timeout')
        $arguments.Add("${TestHostTimeoutSeconds}s")
    }
    elseif (($timeoutIndex + 1) -ge $arguments.Count) {
        throw "Manifest MTP invocation for '$($Invocation.project)' has --timeout without a value."
    }
    else {
        $arguments[$timeoutIndex + 1] = "${TestHostTimeoutSeconds}s"
    }
    # Executor lanes launch the managed assembly directly through dotnet. Use MTP's
    # response-file support before the native command line can exceed Windows' limit.
    if ($Executable.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::IsPathRooted($ResultsDirectory) -and
        (@($arguments | ForEach-Object { $_.Length + 3 }) | Measure-Object -Sum).Sum -gt 4096) {
        $inline = [System.Collections.Generic.List[string]]::new()
        $spilled = [System.Collections.Generic.List[string]]::new()
        $filterOptions = @('--filter-class', '--filter-not-class', '--filter-method', '--filter-not-method', '--filter-trait', '--filter-not-trait')
        for ($index = 0; $index -lt $arguments.Count; $index++) {
            $value = $arguments[$index]
            if ($index -gt 0 -and $value -in $filterOptions -and $index + 1 -lt $arguments.Count) {
                $spilled.Add($value)
                $spilled.Add($arguments[++$index])
            }
            else { $inline.Add($value) }
        }
        if ($spilled.Count -gt 0) {
            foreach ($entry in $spilled) {
                if ($entry -match '\s|"' -or $entry.StartsWith('#') -or $entry.StartsWith('@')) {
                    throw "MTP response-file entry '$entry' cannot be represented losslessly."
                }
            }
            [void][IO.Directory]::CreateDirectory($ResultsDirectory)
            $path = Join-Path $ResultsDirectory ('filter-' + [Guid]::NewGuid().ToString('N') + '.rsp')
            [IO.File]::WriteAllText($path, ($spilled -join "`n"), [Text.UTF8Encoding]::new($false))
            $inline.Add('@' + $path)
            return $inline.ToArray()
        }
    }
    return $arguments.ToArray()
}

function ConvertTo-MtpCommandLineArgument {
    param(
        [AllowNull()][string]$Value,
        [switch]$QuoteCmdMetaCharacters
    )

    if ($null -eq $Value) {
        return '""'
    }
    $charactersRequiringQuotes = @(' ', "`t", "`n", "`r", '"')
    if ($QuoteCmdMetaCharacters) {
        $charactersRequiringQuotes += @('&', '|', '<', '>', '(', ')', '^', ';', '=')
    }
    $requiresQuotes = $Value.Length -eq 0 -or $Value.IndexOfAny([char[]]$charactersRequiringQuotes) -ge 0
    if (-not $requiresQuotes) {
        if ($QuoteCmdMetaCharacters) {
            return $Value.Replace('%', '^%')
        }
        return $Value
    }

    $quoted = [System.Text.StringBuilder]::new()
    [void]$quoted.Append('"')
    $backslashes = 0
    foreach ($character in $Value.ToCharArray()) {
        if ($character -eq '\') {
            $backslashes++
            continue
        }
        if ($character -eq '"') {
            [void]$quoted.Append('\', ($backslashes * 2) + 1)
            [void]$quoted.Append('"')
            $backslashes = 0
            continue
        }
        if ($backslashes -gt 0) {
            [void]$quoted.Append('\', $backslashes)
            $backslashes = 0
        }
        if ($QuoteCmdMetaCharacters -and $character -eq '%') {
            [void]$quoted.Append('^%')
            continue
        }
        [void]$quoted.Append($character)
    }
    if ($backslashes -gt 0) {
        [void]$quoted.Append('\', $backslashes * 2)
    }
    [void]$quoted.Append('"')
    return $quoted.ToString()
}

function Assert-MtpAttributionReplayInvocation {
    param([object[]]$Projects, [string[]]$Filters, [int]$Repeat, [string]$RunnerPath)
    $expectedFilter = 'FullyQualifiedName~ApparatusRedGateSourceIndexTests&Name~ActualCopiedCompletionRecordsOneFailedDecisionAndNextGoalCanAdvance'
    if ($Projects.Count -ne 1 -or
        [string]$Projects[0].project -ne 'tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj' -or
        $Filters.Count -ne 1 -or $Filters[0] -cne $expectedFilter -or $Repeat -ne 1 -or
        -not [string]::IsNullOrWhiteSpace($RunnerPath)) {
        throw "Actual-copy replay requires the Infrastructure.Tests managed host, one invocation, and exact filter '$expectedFilter'."
    }
}

function New-MtpAttributionReplayRequest {
    param([string]$InputPath, [string]$RepositoryRoot, [string]$ManagedAssembly, [string]$ResultPath)
    $root = [System.IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\', '/')
    $inputFile = Get-Item -LiteralPath $InputPath -ErrorAction Stop
    if ($inputFile.PSIsContainer -or $inputFile.Length -gt 1048576) { throw 'Replay input must be a bounded JSON file.' }
    $inputBytes = [System.IO.File]::ReadAllBytes($inputFile.FullName)
    $input = [System.Text.Encoding]::UTF8.GetString($inputBytes) | ConvertFrom-Json
    $gitRoot = @(& git -C $root rev-parse --show-toplevel)
    if ($LASTEXITCODE -ne 0 -or $gitRoot.Count -ne 1 -or
        [System.IO.Path]::GetFullPath($gitRoot[0]).TrimEnd('\', '/') -ine $root) { throw 'Replay source root is not the candidate worktree root.' }
    $head = @(& git -C $root rev-parse HEAD)
    if ($LASTEXITCODE -ne 0 -or $head.Count -ne 1 -or $head[0] -notmatch '^[a-fA-F0-9]{40}$') { throw 'Replay candidate HEAD is unavailable.' }
    $dirty = @(& git -C $root status --porcelain --untracked-files=no)
    if ($LASTEXITCODE -ne 0 -or $dirty.Count -ne 0) { throw 'Actual-copy replay requires a committed, clean tracked candidate.' }
    if ([string]::IsNullOrWhiteSpace([string]$input.sourceRoot) -or
        [System.IO.Path]::GetFullPath([string]$input.sourceRoot).TrimEnd('\', '/') -ine $root -or
        [string]$input.finalCandidateSha -ine $head[0]) { throw 'Replay input source root/final candidate does not match the executing candidate.' }
    $sources = @('src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceTestSourceResolver.cs',
        'src/Mcg.AgentOrchestrator.App/Orchestration/ApparatusRedGate.cs',
        'tests/Mcg.AgentOrchestrator.Infrastructure.Tests/AcceptanceAttributionReplayFixture.cs',
        'tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ApparatusRedGateSourceIndexTests.cs',
        'scripts/MtpTestRunner.psm1', 'scripts/Invoke-TestSummary.ps1') | ForEach-Object {
        [ordered]@{ file = $_; sha256 = Get-MtpSha256File -Path (Join-Path $root $_) }
    }
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $inputHash = [System.BitConverter]::ToString($sha.ComputeHash($inputBytes)).Replace('-', '') }
    finally { $sha.Dispose() }
    return ([ordered]@{ schemaVersion = 1; requestId = [Guid]::NewGuid().ToString('N'); replayKind = 'actual-copy'
        inputPath = $inputFile.FullName; inputSha256 = $inputHash; sourceRoot = $root; finalCandidateSha = $head[0]
        assemblySha256 = Get-MtpSha256File -Path $ManagedAssembly; sources = @($sources); resultPath = $ResultPath
    } | ConvertTo-Json -Depth 8 -Compress)
}

function Assert-MtpAttributionReplayResult {
    param([string]$Request, [string]$ResultPath, [string[]]$ExecutedTestNames)
    $requestObject = $Request | ConvertFrom-Json
    if (-not (Test-Path -LiteralPath $ResultPath -PathType Leaf) -or (Get-Item -LiteralPath $ResultPath).Length -gt 1048576) {
        throw 'Actual-copy replay did not publish its bounded result artifact; a normalized pass is insufficient.'
    }
    $result = Get-Content -LiteralPath $ResultPath -Raw | ConvertFrom-Json
    if ($ExecutedTestNames.Count -ne 1 -or $ExecutedTestNames[0] -cne 'ApparatusRedGateSourceIndexTests.ActualCopiedCompletionRecordsOneFailedDecisionAndNextGoalCanAdvance' -or
        $result.replayKind -cne 'actual-copy' -or
        ($result.request | ConvertTo-Json -Depth 8 -Compress) -cne ($requestObject | ConvertTo-Json -Depth 8 -Compress) -or
        [string]::IsNullOrWhiteSpace([string]$result.historicalAttemptId) -or
        [string]::IsNullOrWhiteSpace([string]$result.originalTrxRunId) -or
        [string]::IsNullOrWhiteSpace([string]$result.rerunTrxRunId) -or $result.originalTrxRunId -eq $result.rerunTrxRunId -or
        $result.receipt.failureDecisions -ne 1 -or $result.receipt.nextGoalAdvanced -ne $true -or
        $result.receipt.sourceEnumerations -ne 0 -or $result.receipt.sourceReads -ne 0) {
        throw 'Actual-copy replay result is missing, stale, normalized, or bound to a different invocation.'
    }
}

function New-MtpProcessStartInfo {
    param(
        [Parameter(Mandatory = $true)][string]$Executable,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [string]$StartupHookPath,
        [string]$BuildOutputRoot,
        [string]$AcceptanceAttributionReplayRequest,
        [string]$SlotTimingFile
    )

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $extension = [System.IO.Path]::GetExtension($Executable)
    if ($extension.Equals('.cmd', [System.StringComparison]::OrdinalIgnoreCase) -or
        $extension.Equals('.bat', [System.StringComparison]::OrdinalIgnoreCase)) {
        $cmdValues = @($Executable) + @($Arguments | Select-Object -Skip 1)
        $cmdTokens = [System.Collections.Generic.List[string]]::new()
        for ($index = 0; $index -lt $cmdValues.Count; $index++) {
            $value = [string]$cmdValues[$index]
            if ($value.Contains('%')) {
                $environmentName = "MCG_MTP_CMD_VALUE_$index"
                $startInfo.EnvironmentVariables[$environmentName] = $value
                $cmdTokens.Add('"%' + $environmentName + '%"')
            }
            else {
                $cmdTokens.Add((ConvertTo-MtpCommandLineArgument $value -QuoteCmdMetaCharacters))
            }
        }
        $commandInterpreter = $env:ComSpec
        if ([string]::IsNullOrWhiteSpace($commandInterpreter)) {
            $commandInterpreter = Join-Path $env:SystemRoot 'System32\cmd.exe'
        }
        $commandLine = $cmdTokens -join ' '
        $startInfo.FileName = $commandInterpreter
        $startInfo.Arguments = '/d /s /c "' + $commandLine + '"'
    }
    else {
        $argumentLine = (@($Arguments | Select-Object -Skip 1 | ForEach-Object {
            ConvertTo-MtpCommandLineArgument $_
        }) -join ' ')
        $startInfo.FileName = $Executable
        $startInfo.Arguments = $argumentLine
    }
    if (-not [string]::IsNullOrWhiteSpace($StartupHookPath)) {
        $existingHooks = if ($startInfo.EnvironmentVariables.ContainsKey('DOTNET_STARTUP_HOOKS')) {
            [string]$startInfo.EnvironmentVariables['DOTNET_STARTUP_HOOKS']
        }
        else {
            $null
        }
        $startInfo.EnvironmentVariables['DOTNET_STARTUP_HOOKS'] = if ([string]::IsNullOrWhiteSpace($existingHooks)) {
            $StartupHookPath
        }
        else {
            $existingHooks + [System.IO.Path]::PathSeparator + $StartupHookPath
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($BuildOutputRoot)) {
        $startInfo.EnvironmentVariables['MCG_TEST_BUILD_OUTPUT_ROOT'] = $BuildOutputRoot
    }
    if (-not [string]::IsNullOrWhiteSpace($SlotTimingFile)) {
        $startInfo.EnvironmentVariables['MCG_TEST_SLOT_TIMING_FILE'] = $SlotTimingFile
    }
    # A fixed, typed replay context belongs only to the selected test host. Never alter the
    # caller environment or the hermetic allowlist (build/discovery must not inherit it).
    if (-not [string]::IsNullOrWhiteSpace($AcceptanceAttributionReplayRequest)) {
        $startInfo.EnvironmentVariables['MCG_ACCEPTANCE_ATTRIBUTION_REPLAY_MODE'] = 'actual-copy'
        $startInfo.EnvironmentVariables['MCG_ACCEPTANCE_ATTRIBUTION_REPLAY_REQUEST'] = $AcceptanceAttributionReplayRequest
    }
    return $startInfo
}

function Stop-MtpOwnedProcessTree {
    param(
        [Parameter(Mandatory = $true)][System.Diagnostics.Process]$Process,
        [Parameter(Mandatory = $true)][datetime]$StartTimeUtc,
        [AllowNull()]$OwnedJob
    )

    try {
        if ($null -ne $OwnedJob) {
            if (-not $OwnedJob.TerminateAndWait($script:MtpExitConfirmationSeconds * 1000)) {
                Write-Host "CLEANUP FAILURE - owned process job rooted at PID $($Process.Id) did not become empty."
                return $false
            }
            return $true
        }
        if ($Process.HasExited) {
            if (Test-MtpWindows) {
                Write-Host "CLEANUP FAILURE - owned PID $($Process.Id) exited before exact descendant ownership was established."
                return $false
            }
            return $true
        }
        $candidate = [System.Diagnostics.Process]::GetProcessById($Process.Id)
        try {
            if ($candidate.StartTime.ToUniversalTime() -ne $StartTimeUtc) {
                Write-Host "CLEANUP FAILURE - owned PID $($Process.Id) no longer has the recorded start identity; refusing to terminate it."
                return $false
            }
        }
        finally {
            $candidate.Dispose()
        }

        if (Test-MtpWindows) {
            $taskkillPath = Join-Path $env:SystemRoot 'System32\taskkill.exe'
            $taskkillInfo = [System.Diagnostics.ProcessStartInfo]::new()
            $taskkillInfo.FileName = $taskkillPath
            $taskkillInfo.Arguments = "/PID $($Process.Id) /T /F"
            $taskkillInfo.UseShellExecute = $false
            $taskkillInfo.CreateNoWindow = $true
            $taskkillInfo.RedirectStandardOutput = $true
            $taskkillInfo.RedirectStandardError = $true
            $taskkill = [System.Diagnostics.Process]::new()
            $taskkill.StartInfo = $taskkillInfo
            try {
            if (-not [McgMtpSuppressedProcessStart]::Start($taskkill)) {
                    Write-Host "CLEANUP FAILURE - taskkill did not start for owned PID $($Process.Id)."
                    return $false
                }
                if (-not $taskkill.WaitForExit($script:MtpExitConfirmationSeconds * 1000)) {
                    $taskkill.Kill()
                    [void]$taskkill.WaitForExit($script:MtpExitConfirmationSeconds * 1000)
                    Write-Host "CLEANUP FAILURE - taskkill did not finish for owned PID $($Process.Id)."
                    return $false
                }
                $taskkillError = $taskkill.StandardError.ReadToEnd().Trim()
                if ($taskkill.ExitCode -ne 0 -and -not $Process.HasExited) {
                    Write-Host "CLEANUP FAILURE - taskkill exited $($taskkill.ExitCode) for owned PID $($Process.Id): $taskkillError"
                    return $false
                }
            }
            finally {
                $taskkill.Dispose()
            }
        }
        else {
            $Process.Kill()
        }

        return $Process.WaitForExit($script:MtpExitConfirmationSeconds * 1000)
    }
    catch [System.ArgumentException] {
        return $true
    }
    catch [System.InvalidOperationException] {
        return $true
    }
    catch {
        Write-Host "CLEANUP FAILURE - exact owned PID $($Process.Id) could not be terminated: $($_.Exception.Message)"
        return $false
    }
}

function Get-MtpTimeoutPolicy {
    param([ValidateRange(1, 86400)][int]$TestHostTimeoutSeconds)

    $gracefulExitSeconds = $script:MtpGracefulExitSeconds
    $graceOverride = [System.Environment]::GetEnvironmentVariable('MCG_MTP_TEST_GRACEFUL_EXIT_SECONDS')
    $parsedGrace = 0
    if (-not [string]::IsNullOrWhiteSpace($graceOverride) -and
        [int]::TryParse($graceOverride.Trim(), [System.Globalization.NumberStyles]::Integer,
            [System.Globalization.CultureInfo]::InvariantCulture, [ref]$parsedGrace) -and
        $parsedGrace -ge 0 -and $parsedGrace -le 15) {
        $gracefulExitSeconds = $parsedGrace
    }

    $signalPath = [System.Environment]::GetEnvironmentVariable('MCG_MTP_TEST_TIMEOUT_SIGNAL_PATH')
    if ([string]::IsNullOrWhiteSpace($signalPath)) {
        $signalPath = $null
    }
    return [pscustomobject]@{
        TimeoutMilliseconds = $TestHostTimeoutSeconds * 1000
        GracefulExitSeconds = $gracefulExitSeconds
        SignalPath = $signalPath
    }
}

function Invoke-MtpAppHost {
    param(
        [Parameter(Mandatory = $true)][string]$Executable,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [Parameter(Mandatory = $true)][string]$OutputLog,
        [string]$StartupHookPath,
        [string]$BuildOutputRoot,
        [string]$AcceptanceAttributionReplayRequest,
        [string]$SlotTimingFile,
        [switch]$AllowBreakaway,
        [ValidateRange(1, 86400)][int]$TestHostTimeoutSeconds = 780,
        [pscustomobject]$TimeoutPolicy
    )

    $process = $null
    $capture = $null
    $ownedJob = $null
    $processId = $null
    $startTimeUtc = $null
    $runnerExit = $script:ExitCodes.Runner
    $timedOut = $false
    $exitConfirmed = $false
    $processExitConfirmed = $false
    $streamsDrained = $false
    $processStarted = $false
    $runnerFailed = $false
    $cleanupDiagnostic = $null
    $captured = @()
    $jobAssigned = $false
    try {
        $capture = [McgMtpProcessOutputCapture]::new($OutputLog)
        if (Test-MtpWindows) {
            $ownedJob = [McgMtpOwnedJob]::new($AllowBreakaway.IsPresent)
        }
        $process = [System.Diagnostics.Process]::new()
        $process.StartInfo = New-MtpProcessStartInfo -Executable $Executable -Arguments $Arguments -StartupHookPath $StartupHookPath -BuildOutputRoot $BuildOutputRoot -AcceptanceAttributionReplayRequest $AcceptanceAttributionReplayRequest -SlotTimingFile $SlotTimingFile
        $capture.Attach($process)
        if (-not [McgMtpSuppressedProcessStart]::Start($process)) {
            throw "Process.Start returned false for '$Executable'."
        }
        $processStarted = $true
        $processId = $process.Id
        $startTimeUtc = $process.StartTime.ToUniversalTime()
        if ($null -ne $ownedJob) {
            $ownedJob.Assign($process)
            $jobAssigned = $true
        }
        $process.BeginOutputReadLine()
        $process.BeginErrorReadLine()

        if ($null -eq $TimeoutPolicy) {
            $TimeoutPolicy = Get-MtpTimeoutPolicy -TestHostTimeoutSeconds $TestHostTimeoutSeconds
        }
        $signaled = $false
        if ($null -eq $TimeoutPolicy.SignalPath) {
            $hostExited = $process.WaitForExit($TimeoutPolicy.TimeoutMilliseconds)
        }
        else {
            $deadline = [System.Diagnostics.Stopwatch]::StartNew()
            $hostExited = $false
            while (-not $process.HasExited -and $deadline.ElapsedMilliseconds -lt $TimeoutPolicy.TimeoutMilliseconds) {
                if (Test-Path -LiteralPath $TimeoutPolicy.SignalPath -PathType Leaf) {
                    $signaled = $true
                    break
                }
                $remaining = $TimeoutPolicy.TimeoutMilliseconds - $deadline.ElapsedMilliseconds
                [void]$process.WaitForExit([int][Math]::Min(250, $remaining))
            }
            $hostExited = $process.HasExited
            if (-not $hostExited -and -not $signaled -and
                (Test-Path -LiteralPath $TimeoutPolicy.SignalPath -PathType Leaf)) {
                $signaled = $true
            }
        }
        if (-not $hostExited) {
            $timedOut = $true
            if ($signaled) {
                Write-Host "TEST HOST TIMEOUT - owned PID $processId timeout signaled by test seam; allowing $($TimeoutPolicy.GracefulExitSeconds)s for MTP cancellation."
            }
            else {
                Write-Host "TEST HOST TIMEOUT - owned PID $processId exceeded ${TestHostTimeoutSeconds}s; allowing $($TimeoutPolicy.GracefulExitSeconds)s for MTP cancellation."
            }
            [void]$process.WaitForExit($TimeoutPolicy.GracefulExitSeconds * 1000)
        }
    }
    catch {
        $runnerFailed = $true
        $line = $_.Exception.Message
        Write-Host $line
        if ($null -eq $capture) {
            Set-Content -LiteralPath $OutputLog -Value $line
        }
    }
    finally {
        if ($null -ne $process -and $processStarted) {
            $mustTerminate = $timedOut -or $runnerFailed -or -not $process.HasExited
            if ($mustTerminate -and $null -ne $startTimeUtc) {
                Write-Host "PROCESS CLEANUP - terminating the exact owned process lifetime rooted at PID $processId."
                $cleanupJob = if ($jobAssigned) { $ownedJob } else { $null }
                if (-not (Stop-MtpOwnedProcessTree -Process $process -StartTimeUtc $startTimeUtc -OwnedJob $cleanupJob)) {
                    $cleanupDiagnostic = "CLEANUP FAILURE - exact owned process lifetime rooted at PID $processId could not be terminated."
                }
            }
            $processExitConfirmed = $process.HasExited -or $process.WaitForExit($script:MtpExitConfirmationSeconds * 1000)
        }
        if ($null -ne $capture) {
            if ($processStarted) {
                $streamsDrained = $capture.WaitForCompletion($script:MtpOutputDrainSeconds * 1000)
            }

            $jobExitConfirmed = $true
            if ($processStarted -and $jobAssigned) {
                try {
                    if (-not $ownedJob.IsEmpty) {
                        if (-not (Stop-MtpOwnedProcessTree -Process $process -StartTimeUtc $startTimeUtc -OwnedJob $ownedJob)) {
                            $cleanupDiagnostic = "CLEANUP FAILURE - exact owned process job rooted at PID $processId retained active descendants."
                        }
                        $processExitConfirmed = $process.HasExited -or $process.WaitForExit($script:MtpExitConfirmationSeconds * 1000)
                        if (-not $streamsDrained) {
                            $streamsDrained = $capture.WaitForCompletion($script:MtpOutputDrainSeconds * 1000)
                        }
                    }
                    $jobExitConfirmed = $ownedJob.IsEmpty
                }
                catch {
                    $jobExitConfirmed = $false
                    $cleanupDiagnostic = "CLEANUP FAILURE - owned process job rooted at PID $processId could not confirm descendant exit: $($_.Exception.Message)"
                }
            }

            $exitConfirmed = $processStarted -and $processExitConfirmed -and $jobExitConfirmed -and $streamsDrained
            $captured = @($capture.Snapshot())
            if ($null -ne $process) {
                $capture.Detach($process)
            }
            $capture.Dispose()
        }
        else {
            $captured = @()
        }
        if ($processStarted -and $null -ne $process -and $process.HasExited) {
            $runnerExit = $process.ExitCode
        }
        if ($processStarted -and -not $exitConfirmed -and [string]::IsNullOrWhiteSpace($cleanupDiagnostic)) {
            $cleanupDiagnostic = "CLEANUP FAILURE - owned PID $processId exit, descendant exit, or redirected-stream drain was not confirmed."
        }
        if (-not [string]::IsNullOrWhiteSpace($cleanupDiagnostic)) {
            Write-Host $cleanupDiagnostic
        }
        if ($null -ne $ownedJob) {
            $ownedJob.Dispose()
        }
        if ($null -ne $process) {
            $process.Dispose()
        }
    }

    return [pscustomobject]@{
        ExitCode = $runnerExit
        Output = @($captured)
        TimedOut = $timedOut
        OwnedProcessId = $processId
        ExitConfirmed = $exitConfirmed
        RunnerFailed = $runnerFailed
        CleanupDiagnostic = $cleanupDiagnostic
    }
}

function Read-MtpTrxResult {
    param([Parameter(Mandatory = $true)][string]$Path)

    try {
        [xml]$trx = Get-Content -LiteralPath $Path -Raw
        $counters = $trx.TestRun.ResultSummary.Counters
        if ($null -eq $counters) {
            throw 'ResultSummary/Counters is missing.'
        }
        return [pscustomobject]@{
            Total = [int]$counters.total
            Passed = [int]$counters.passed
            Failed = [int]$counters.failed
            Skipped = [int]$counters.notExecuted
            Document = $trx
        }
    }
    catch {
        throw "TRX '$Path' is unreadable: $($_.Exception.Message)"
    }
}

function New-MtpTerminalResult {
    param(
        [Parameter(Mandatory = $true)][ValidateSet('timed-out', 'failed', 'completed-with-missing-trx', 'completed')][string]$Outcome,
        [Parameter(Mandatory = $true)][int]$ExitCode,
        $RunnerExitCode = $null,
        [AllowNull()][string]$ResultsDirectory,
        [string[]]$RunnerLogPaths = @(),
        [string[]]$TrxPaths = @(),
        [string[]]$ExpectedTrxPaths = @(),
        $OwnedProcessId = $null,
        $ExitConfirmed = $null,
        [bool]$ArtifactsRetained = $false,
        [AllowNull()][string]$RetainedEvidenceDirectory,
        [string[]]$RequestedFilters = @(),
        [string[]]$ExecutedTestNames = @(),
        [string[]]$Diagnostics = @(),
        [string[]]$TestInputNames = @()
    )

    $terminalDiagnostics = @($Diagnostics | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) })
    if ($Outcome -eq 'timed-out' -and $ExitConfirmed -is [bool] -and -not [bool]$ExitConfirmed -and $terminalDiagnostics.Count -eq 0) {
        $terminalDiagnostics = @('CLEANUP FAILURE - timed-out test host exit or redirected-stream drain was not confirmed.')
    }

    return [pscustomobject][ordered]@{
        schemaVersion = 1
        outcome = $Outcome
        exitCode = $ExitCode
        runnerExitCode = $RunnerExitCode
        resultsDirectory = $ResultsDirectory
        runnerLogPaths = @($RunnerLogPaths)
        trxPaths = @($TrxPaths)
        expectedTrxPaths = @($ExpectedTrxPaths)
        ownedProcessId = $OwnedProcessId
        exitConfirmed = $ExitConfirmed
        artifactsRetained = $ArtifactsRetained
        retainedEvidenceDirectory = $RetainedEvidenceDirectory
        requestedFilters = @($RequestedFilters)
        executedTestNames = @($ExecutedTestNames)
        diagnostics = $terminalDiagnostics
        testInputNames = @($TestInputNames)
    }
}

function Write-MtpRunEvidenceReceipt {
    param(
        [Parameter(Mandatory = $true)][string]$RunDirectory,
        [Parameter(Mandatory = $true)][string]$RunLabel,
        [Parameter(Mandatory = $true)][string[]]$TrxPaths,
        [string[]]$RequestedFilters = @(),
        [string[]]$ExecutedTestNames = @(),
        [object[]]$BuildSelections = @(),
        [scriptblock]$OwnershipWriter,
        [string]$AttemptId,
        [string]$AcceptanceAttributionReplayResult
    )

    $resultsRoot = Split-Path -Parent $RunDirectory
    $evidenceDirectory = Join-Path $resultsRoot (Get-MtpBoundedFileName -Stem "$RunLabel-$([DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssfff'))-$([Guid]::NewGuid().ToString('N').Substring(0, 8))" -Suffix '' -MaximumLength 180)
    [void](New-Item -ItemType Directory -Path $evidenceDirectory -ErrorAction Stop)
    # Claim retention ownership before populating. A directory under the MTP results root with no
    # sidecar is undecidable to every sweep, so it must never exist in that state - not even for the
    # duration of the copies, and not if a later step throws.
    $ownershipWritten = if ($null -eq $OwnershipWriter) {
        Write-MtpRunOwnershipSidecar -ResultsDirectory $evidenceDirectory -RunLabel $RunLabel -AttemptId $AttemptId
    }
    else {
        & $OwnershipWriter $evidenceDirectory $RunLabel
    }
    if (-not $ownershipWritten) {
        $orphanWarning = Remove-MtpUnownedDirectory -Path $evidenceDirectory
        $removalOutcome = if ($null -eq $orphanWarning) { 'No unowned evidence directory was left behind' } else { $orphanWarning }
        throw "Could not write retention ownership sidecar for retained run evidence '$evidenceDirectory'. $removalOutcome; the original run directory remains available for diagnosis."
    }
    try {
        $replayEvidence = $null
        if (-not [string]::IsNullOrWhiteSpace($AcceptanceAttributionReplayResult)) {
            $replayHash = Get-MtpSha256File -Path $AcceptanceAttributionReplayResult
            $replayDestination = Join-Path $evidenceDirectory 'acceptance-attribution-replay.json'
            Copy-Item -LiteralPath $AcceptanceAttributionReplayResult -Destination $replayDestination -ErrorAction Stop
            if ((Get-MtpSha256File -Path $replayDestination) -ne $replayHash) { throw 'Replay result changed during retention.' }
            $replayEvidence = [ordered]@{ file = 'acceptance-attribution-replay.json'; sha256 = $replayHash }
        }
        $trxEvidence = [System.Collections.Generic.List[object]]::new()
        foreach ($trxPath in $TrxPaths) {
            $summary = Read-MtpTrxResult -Path $trxPath
            $leaf = [System.IO.Path]::GetFileName($trxPath)
            Copy-Item -LiteralPath $trxPath -Destination (Join-Path $evidenceDirectory $leaf) -Force -ErrorAction Stop
            $trxEvidence.Add([ordered]@{
                file = $leaf
                total = $summary.Total
                passed = $summary.Passed
                failed = $summary.Failed
                skipped = $summary.Skipped
                executedTestNames = @(if ($null -ne $summary.Document.TestRun.Results -and $null -ne $summary.Document.TestRun.Results.PSObject.Properties['UnitTestResult']) { $summary.Document.TestRun.Results.UnitTestResult | ForEach-Object { [string]$_.testName } | Sort-Object -Unique })
            })
        }
        $selectionEvidence = @($BuildSelections | ForEach-Object {
            $receipt = $_.Receipt
            $sources = @($receipt.Sources | ForEach-Object { "$($_.Path):$($_.Sha256)" } | Sort-Object)
            [ordered]@{
                project = $_.Project
                selectedDirectory = $_.Directory
                assemblySha256 = $receipt.Headers['assemblySha256']
                pdbSha256 = $receipt.Headers['pdbSha256']
                sourceSetDigest = Get-MtpSha256Text -Text ($sources -join "`n")
                receipt = $receipt.Path
                rejectedCandidates = @($_.Rejections)
                closureDirectory = $_.ClosureDirectory
                closureDigest = $_.ClosureDigest
                launchedAssembly = $_.LaunchedAssembly
                launchedAssemblySha256 = $_.LaunchedAssemblySha256
                identityCostMs = $_.IdentityCost
            }
        })
        $nestedEvidence = [System.Collections.Generic.List[object]]::new()
        $nestedRoot = Join-Path $RunDirectory 'nested-managed-projects'
        if (Test-Path -LiteralPath $nestedRoot) {
            # Only the bounded diagnostics layout is copied. Reject links and unexpected entries
            # rather than following a fixture path or silently losing its evidence during cleanup.
            $rows = @(Get-ChildItem -LiteralPath $nestedRoot -Force -ErrorAction Stop)
            if (((Get-Item -LiteralPath $nestedRoot -Force).Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'Nested managed-project diagnostics root is not a bounded owned subtree.'
            }
            foreach ($row in $rows) {
                if (-not $row.PSIsContainer -or $row.Name -notmatch '^p-[a-f0-9]{8}$' -or ($row.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                    throw "Invalid nested managed-project diagnostics row '$($row.FullName)'."
                }
                $files = @(Get-ChildItem -LiteralPath $row.FullName -Force -ErrorAction Stop)
                if (@($files | Where-Object { $_.PSIsContainer -or $_.Name -notin @('phases.jsonl', 'build.binlog', '.mtp-run-ownership.json') -or ($_.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0 }).Count -gt 0 -or
                    -not (Test-Path -LiteralPath (Join-Path $row.FullName 'phases.jsonl') -PathType Leaf)) {
                    throw "Invalid nested managed-project diagnostics files in '$($row.FullName)'."
                }
                $destination = Join-Path (Join-Path $evidenceDirectory 'nested-managed-projects') $row.Name
                [void](New-Item -ItemType Directory -Path $destination -Force -ErrorAction Stop)
                foreach ($file in $files) {
                    $target = Join-Path $destination $file.Name
                    Copy-Item -LiteralPath $file.FullName -Destination $target -ErrorAction Stop
                    $sourceHash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256 -ErrorAction Stop).Hash
                    if ((Get-FileHash -LiteralPath $target -Algorithm SHA256 -ErrorAction Stop).Hash -ne $sourceHash) {
                        throw "Nested managed-project diagnostics copy changed '$($file.FullName)'."
                    }
                    $nestedEvidence.Add([ordered]@{ file = "nested-managed-projects/$($row.Name)/$($file.Name)"; sha256 = $sourceHash; bytes = $file.Length })
                }
            }
        }
        $evidence = [ordered]@{
            schemaVersion = 1
            runLabel = $RunLabel
            createdAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
            requestedFilters = @($RequestedFilters)
            executedTestNames = @($ExecutedTestNames | Sort-Object -Unique)
            selections = $selectionEvidence
            trx = $trxEvidence.ToArray()
            nestedManagedProjects = $nestedEvidence.ToArray()
        }
        if ($null -ne $replayEvidence) { $evidence['acceptanceAttributionReplay'] = $replayEvidence }
        $evidence | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $evidenceDirectory 'run-identity.json') -Encoding UTF8 -ErrorAction Stop
    }
    catch {
        Remove-Item -LiteralPath $evidenceDirectory -Recurse -Force -ErrorAction SilentlyContinue
        throw
    }
    return $evidenceDirectory
}

function Write-MtpTerminalSummary {
    param([Parameter(Mandatory = $true)]$Result)

    Write-Host ('MTP_TERMINAL_SUMMARY ' + ($Result | ConvertTo-Json -Compress -Depth 4))
}

function Invoke-MtpTestRun {
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)]$Manifest,
        [Parameter(Mandatory = $true)][string]$Target,
        [string[]]$Filters = @(''),
        [Parameter(Mandatory = $true)][string]$RunLabel,
        [ValidateRange(1, 25)][int]$Repeat = 1,
        [string]$Configuration = 'Debug',
        [switch]$NoBuild,
        [string]$ResultsRoot,
        [string]$RunnerPath,
        [string]$DotnetPath = 'dotnet',
        [string]$AcceptanceAttributionReplayInput,
        [string[]]$TestInput = @(),
        [string]$TestSettingsFile,
        [string]$SlotTimingFile,
        [switch]$AllowBreakaway,
        [ValidateRange(1, 86400)][int]$TestHostTimeoutSeconds = 780,
        [scriptblock]$RetainedEvidenceOwnershipWriter
    )

    try {
        $projects = @(Get-MtpTargetProjects -Manifest $Manifest -RepositoryRoot $RepositoryRoot -Target $Target)
    }
    catch {
        Write-Host "TARGET FAILURE - $($_.Exception.Message)"
        return New-MtpTerminalResult -Outcome failed -ExitCode $script:ExitCodes.InvalidTarget -ResultsDirectory $null
    }
    $filterList = @($Filters)
    if ($filterList.Count -eq 0) {
        $filterList = @('')
    }
    $projectFilterArguments = @{}
    try {
        foreach ($project in $projects) {
            $projectPath = [string]$project.project
            $testSource = @{ Directory = Split-Path -Parent (Join-Path $RepositoryRoot $projectPath); Index = $null }
            $resolved = [System.Collections.Generic.Dictionary[string, string[]]]::new([StringComparer]::Ordinal)
            foreach ($filter in $filterList) {
                if (-not [string]::IsNullOrWhiteSpace($filter) -and -not $resolved.ContainsKey($filter)) {
                    $resolved.Add($filter, [string[]]@(ConvertTo-MtpFilterArguments -Filter $filter -TestSource $testSource))
                }
            }
            $projectFilterArguments[$projectPath] = $resolved
        }
        if (-not [string]::IsNullOrWhiteSpace($AcceptanceAttributionReplayInput)) {
            Assert-MtpAttributionReplayInvocation -Projects $projects -Filters $filterList -Repeat $Repeat -RunnerPath $RunnerPath
        }
    }
    catch {
        Write-Host "FILTER FAILURE - managed build/test processes were not launched: $($_.Exception.Message)"
        return New-MtpTerminalResult -Outcome failed -ExitCode $script:ExitCodes.Runner -ResultsDirectory $null -RequestedFilters $filterList
    }
    try {
        $testInputEnvironment = Assert-MtpTestInputEnvironment -TestInput $TestInput
        $testSettings = Read-MtpDeclaredTestSettingsFile -Path $TestSettingsFile
    }
    catch {
        $diagnostic = "TEST INPUT FAILURE - managed build/test processes were not launched: $($_.Exception.Message)"
        Write-Host $diagnostic
        return New-MtpTerminalResult -Outcome failed -ExitCode $script:ExitCodes.Runner -ResultsDirectory $null -RequestedFilters $filterList -Diagnostics @($diagnostic)
    }
    $appliedTestInputNames = @()
    try {
        $runDirectory = Initialize-MtpResultsDirectory -ResultsRoot $ResultsRoot -RunLabel $RunLabel
    }
    catch {
        Write-Host "RESULTS DIRECTORY FAILURE - $($_.Exception.Message)"
        return New-MtpTerminalResult -Outcome failed -ExitCode $script:ExitCodes.ResultsDirectory -ResultsDirectory $null
    }

    $runnerLogPaths = [System.Collections.Generic.List[string]]::new()
    $trxPaths = [System.Collections.Generic.List[string]]::new()
    $expectedTrxPaths = [System.Collections.Generic.List[string]]::new()
    $executedTestNames = [System.Collections.Generic.List[string]]::new()
    $buildSelections = [System.Collections.Generic.List[object]]::new()
    $buildOutputRoots = @{}
    $lastOwnedProcessId = $null
    $lastRunnerExitCode = $null
    $allExitsConfirmed = $true
    $replayRequest = $null
    $replayResultPath = $null
    $environmentSnapshot = Get-MtpEnvironmentSnapshot
    $timeoutPolicy = Get-MtpTimeoutPolicy -TestHostTimeoutSeconds $TestHostTimeoutSeconds
    # Captured before Set-MtpHermeticEnvironment strips it, so retained evidence written after the
    # strip still lands in the attributed retention lane instead of the 48h unattributed bound.
    $acceptanceAttemptId = [System.Environment]::GetEnvironmentVariable('MCG_ACCEPTANCE_GATE_ATTEMPT_ID')
    try {
        $startupHookPath = Resolve-MtpFaultDialogStartupHook
    }
    catch {
        Write-Host "STARTUP HOOK FAILURE - managed build/test processes were not launched: $($_.Exception.Message)"
        Write-Host "Retained diagnostic directory: $runDirectory"
        return New-MtpTerminalResult -Outcome failed -ExitCode $script:ExitCodes.StartupHook -ResultsDirectory $runDirectory -ArtifactsRetained $true
    }
    try {
        # Resolve the caller's build location before hermetic environment filtering; carry it as a typed value.
        $workerRunRoot = Get-WorkerBuildRunRoot -Root $RepositoryRoot
        Set-MtpHermeticEnvironment -RepositoryRoot $RepositoryRoot -WritableRoot $runDirectory -TestInputEnvironment $testInputEnvironment -TestSettings $testSettings
        $appliedTestInputNames = @($testInputEnvironment.Keys)
        Write-Host "Results directory: $runDirectory"
        if ($appliedTestInputNames.Count -gt 0) {
            Write-Host ('Test inputs passed: ' + ($appliedTestInputNames -join ', '))
        }
        $usesManagedAssembly = [string]::IsNullOrWhiteSpace($RunnerPath)
        if (-not $NoBuild) {
            if (-not (Invoke-MtpBuild -RepositoryRoot $RepositoryRoot -Projects $projects -Configuration $Configuration -DotnetPath $DotnetPath -RunDirectory $runDirectory -StartupHookPath $startupHookPath -RequireManagedClosure:$usesManagedAssembly)) {
                Write-Host "Retained diagnostic directory: $runDirectory"
                return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome failed -ExitCode $script:ExitCodes.Build -ResultsDirectory $runDirectory -ArtifactsRetained $true
            }
        }
        elseif ($usesManagedAssembly) {
            foreach ($project in $projects) {
                $projectName = Get-MtpProjectName -Invocation $project
                $publishedDirectory = Get-MtpClosureDirectory -RunDirectory $runDirectory -Invocation $project
                try {
                    $buildSelection = Select-MtpVerifiedBuildOutput -RepositoryRoot $RepositoryRoot -Invocation $project -Configuration $Configuration -DotnetPath $DotnetPath -RunDirectory $runDirectory -WorkerRunRoot $workerRunRoot
                    Copy-MtpStableNoBuildClosure -SourceDirectory $buildSelection.Directory -PublishedDirectory $publishedDirectory -ManagedAssemblyLeaf "$projectName.dll" -ProjectName $projectName -BuildSelection $buildSelection -RepositoryRoot $RepositoryRoot -RunDirectory $runDirectory
                    $buildOutputRoots[[string]$project.project] = [System.IO.Path]::GetFullPath(
                        [System.IO.Path]::Combine($buildSelection.Directory, '..', '..'))
                    $closureMarker = Get-Content -LiteralPath (Join-Path $publishedDirectory $script:MtpClosureMarkerName) -Raw | ConvertFrom-Json
                    $launchedAssembly = Join-Path $publishedDirectory "$projectName.dll"
                    $buildSelections.Add([pscustomobject]@{
                        Project = [string]$project.project
                        Directory = $buildSelection.Directory
                        Receipt = $buildSelection.Receipt
                        Rejections = $buildSelection.Rejections
                        ClosureDirectory = $publishedDirectory
                        ClosureDigest = [string]$closureMarker.digest
                        LaunchedAssembly = $launchedAssembly
                        LaunchedAssemblySha256 = Get-MtpSha256File -Path $launchedAssembly
                        IdentityCost = $buildSelection.IdentityCost
                    })
                }
                catch {
                    Write-Host "NO-BUILD CLOSURE FAILURE - '$projectName' shared output was not copied or executed: $($_.Exception.Message)"
                    Write-Host "Retained diagnostic directory: $runDirectory"
                    return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome failed -ExitCode $script:ExitCodes.MissingRunnerArtifact -ResultsDirectory $runDirectory -ArtifactsRetained $true
                }
            }
        }

        $invocationIndex = 0
        foreach ($project in $projects) {
            $projectName = Get-MtpProjectName -Invocation $project
            $managedAssembly = Get-MtpClosureManagedAssemblyPath -RunDirectory $runDirectory -Invocation $project
            $executable = if ($usesManagedAssembly) { $DotnetPath } else { [System.IO.Path]::GetFullPath($RunnerPath) }
            $requiredExecutable = if ($usesManagedAssembly) { $managedAssembly } else { $executable }
            if (-not (Test-Path -LiteralPath $requiredExecutable -PathType Leaf)) {
                $projectPath = Join-Path $RepositoryRoot ([string]$project.project)
                $missingArtifact = if ($usesManagedAssembly) { 'MANAGED ASSEMBLY' } else { 'RUNNER' }
                Write-Host "MISSING $missingArtifact - expected sealed run-local artifact '$requiredExecutable'. Build it with: & `"$RepositoryRoot/scripts/Invoke-WorkerBuildCheck.ps1`" `"$projectPath`" -Configuration `"$Configuration`""
                Write-Host "Retained diagnostic directory: $runDirectory"
                return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome failed -ExitCode $script:ExitCodes.MissingRunnerArtifact -ResultsDirectory $runDirectory -ArtifactsRetained $true
            }
            if ($usesManagedAssembly) {
                try {
                    Assert-MtpSealedClosure -Path (Split-Path -Parent $managedAssembly) -ManagedAssemblyLeaf "$projectName.dll" -ExpectedProject $projectName
                }
                catch {
                    Write-Host "RUNNER CLOSURE FAILURE - '$projectName' closure was not executed: $($_.Exception.Message)"
                    Write-Host "Retained diagnostic directory: $runDirectory"
                    return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome failed -ExitCode $script:ExitCodes.MissingRunnerArtifact -ResultsDirectory $runDirectory -ArtifactsRetained $true
                }
            }

            foreach ($filter in $filterList) {
                for ($attempt = 1; $attempt -le $Repeat; $attempt++) {
                $invocationIndex++
                $stem = "$RunLabel-$projectName-$invocationIndex-r$attempt-$filter"
                $fileNameBudget = [Math]::Min(200, 240 - $runDirectory.Length - 1)
                $trxFileName = Get-MtpBoundedFileName -Stem $stem -MaximumLength $fileNameBudget
                $trxPath = Join-Path $runDirectory $trxFileName
                $outputLog = Join-Path $runDirectory ([System.IO.Path]::ChangeExtension($trxFileName, '.runner.log'))
                $expectedTrxPaths.Add($trxPath)
                try {
                    $argumentExecutable = if ($usesManagedAssembly) { $managedAssembly } else { $executable }
                    $filterArguments = if (-not [string]::IsNullOrWhiteSpace($filter)) {
                        $projectFilterArguments[[string]$project.project][$filter]
                    }
                    $arguments = New-MtpRunnerArguments -Invocation $project -Executable $argumentExecutable -ResultsDirectory $runDirectory -TrxFileName $trxFileName -TestHostTimeoutSeconds $TestHostTimeoutSeconds -FilterArguments $filterArguments
                }
                catch {
                    Write-Host "RUNNER/TOOLING FAILURE - $($_.Exception.Message)"
                    Write-Host "Retained diagnostic directory: $runDirectory"
                    return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome failed -ExitCode $script:ExitCodes.Runner -ResultsDirectory $runDirectory -RunnerLogPaths $runnerLogPaths.ToArray() -TrxPaths $trxPaths.ToArray() -ExpectedTrxPaths $expectedTrxPaths.ToArray() -OwnedProcessId $lastOwnedProcessId -ExitConfirmed $allExitsConfirmed -ArtifactsRetained $true
                }

                Write-Host "Running MTP host: $executable $argumentExecutable"
                if (-not [string]::IsNullOrWhiteSpace($filter)) {
                    Write-Host "Filter: $filter"
                }
                Write-Host "Runner output log: $outputLog"
                $runnerLogPaths.Add($outputLog)
                if ($usesManagedAssembly) {
                    $arguments = @($executable) + @($arguments)
                }
                if (-not [string]::IsNullOrWhiteSpace($AcceptanceAttributionReplayInput)) {
                    try {
                        $replayResultPath = Join-Path $runDirectory 'acceptance-attribution-replay.json'
                        $replayRequest = New-MtpAttributionReplayRequest -InputPath $AcceptanceAttributionReplayInput -RepositoryRoot $RepositoryRoot -ManagedAssembly $managedAssembly -ResultPath $replayResultPath
                    }
                    catch {
                        Write-Host "REPLAY INPUT FAILURE - $($_.Exception.Message)"
                        return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome failed -ExitCode $script:ExitCodes.Runner -ResultsDirectory $runDirectory -ArtifactsRetained $true
                    }
                }
                $run = Invoke-MtpAppHost -Executable $executable -Arguments $arguments -OutputLog $outputLog -StartupHookPath $startupHookPath -BuildOutputRoot $buildOutputRoots[[string]$project.project] -AcceptanceAttributionReplayRequest $replayRequest -SlotTimingFile $SlotTimingFile -AllowBreakaway:$AllowBreakaway -TestHostTimeoutSeconds $TestHostTimeoutSeconds -TimeoutPolicy $timeoutPolicy
                $lastOwnedProcessId = $run.OwnedProcessId
                $lastRunnerExitCode = $run.ExitCode
                $allExitsConfirmed = $allExitsConfirmed -and [bool]$run.ExitConfirmed
                if (Test-Path -LiteralPath $trxPath -PathType Leaf) {
                    $trxPaths.Add($trxPath)
                }
                if ($run.TimedOut) {
                    Write-Host "TEST HOST TIMED OUT - managed MTP runner exceeded ${TestHostTimeoutSeconds}s. Captured stderr/stdout: $outputLog"
                    Write-Host "Retained diagnostic directory: $runDirectory"
                    return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome timed-out -ExitCode $script:ExitCodes.Timeout -RunnerExitCode $run.ExitCode -ResultsDirectory $runDirectory -RunnerLogPaths $runnerLogPaths.ToArray() -TrxPaths $trxPaths.ToArray() -ExpectedTrxPaths $expectedTrxPaths.ToArray() -OwnedProcessId $run.OwnedProcessId -ExitConfirmed ([bool]$run.ExitConfirmed) -ArtifactsRetained $true -Diagnostics @($run.CleanupDiagnostic)
                }
                if ($run.RunnerFailed) {
                    Write-Host "RUNNER/TOOLING FAILURE - managed MTP runner could not be started or monitored. Captured stderr/stdout: $outputLog"
                    Write-Host "Retained diagnostic directory: $runDirectory"
                    return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome failed -ExitCode $script:ExitCodes.Runner -RunnerExitCode $run.ExitCode -ResultsDirectory $runDirectory -RunnerLogPaths $runnerLogPaths.ToArray() -TrxPaths $trxPaths.ToArray() -ExpectedTrxPaths $expectedTrxPaths.ToArray() -OwnedProcessId $run.OwnedProcessId -ExitConfirmed ([bool]$run.ExitConfirmed) -ArtifactsRetained $true
                }
                if (-not $run.ExitConfirmed) {
                    Write-Host "CLEANUP FAILURE - owned PID $($run.OwnedProcessId) exit or output drain was not confirmed."
                    Write-Host "Retained diagnostic directory: $runDirectory"
                    return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome failed -ExitCode $script:ExitCodes.Cleanup -RunnerExitCode $run.ExitCode -ResultsDirectory $runDirectory -RunnerLogPaths $runnerLogPaths.ToArray() -TrxPaths $trxPaths.ToArray() -ExpectedTrxPaths $expectedTrxPaths.ToArray() -OwnedProcessId $run.OwnedProcessId -ExitConfirmed $false -ArtifactsRetained $true
                }
                if (-not (Test-Path -LiteralPath $trxPath -PathType Leaf)) {
                    Write-Host "COMPLETED WITH MISSING TRX - managed MTP runner exited $($run.ExitCode) without producing TRX '$trxPath'. Captured stderr/stdout: $outputLog"
                    Write-Host "Retained diagnostic directory: $runDirectory"
                    $exitCode = if ($run.ExitCode -ne 0) { $run.ExitCode } else { $script:ExitCodes.Runner }
                    return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome completed-with-missing-trx -ExitCode $exitCode -RunnerExitCode $run.ExitCode -ResultsDirectory $runDirectory -RunnerLogPaths $runnerLogPaths.ToArray() -TrxPaths $trxPaths.ToArray() -ExpectedTrxPaths $expectedTrxPaths.ToArray() -OwnedProcessId $run.OwnedProcessId -ExitConfirmed $true -ArtifactsRetained $true -RequestedFilters $filterList -ExecutedTestNames $executedTestNames.ToArray()
                }

                Write-Host "TRX: $trxPath"
                try {
                    $summary = Read-MtpTrxResult -Path $trxPath
                }
                catch {
                    Write-Host "RUNNER/TOOLING FAILURE - $($_.Exception.Message) Managed runner exit: $($run.ExitCode). Captured stderr/stdout: $outputLog"
                    Write-Host "Retained diagnostic directory: $runDirectory"
                    return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome failed -ExitCode $script:ExitCodes.Runner -RunnerExitCode $run.ExitCode -ResultsDirectory $runDirectory -RunnerLogPaths $runnerLogPaths.ToArray() -TrxPaths $trxPaths.ToArray() -ExpectedTrxPaths $expectedTrxPaths.ToArray() -OwnedProcessId $run.OwnedProcessId -ExitConfirmed $true -ArtifactsRetained $true -RequestedFilters $filterList -ExecutedTestNames $executedTestNames.ToArray()
                }
                Write-Host ("{0}: total={1} passed={2} failed={3} skipped={4}" -f $trxFileName, $summary.Total, $summary.Passed, $summary.Failed, $summary.Skipped)
                $unitTestResults = @(if ($null -ne $summary.Document.TestRun.Results -and $null -ne $summary.Document.TestRun.Results.PSObject.Properties['UnitTestResult']) { $summary.Document.TestRun.Results.UnitTestResult })
                foreach ($executedResult in $unitTestResults) {
                    if (-not [string]::IsNullOrWhiteSpace([string]$executedResult.testName)) {
                        $executedTestNames.Add([string]$executedResult.testName)
                    }
                }
                if ($summary.Total -le 0) {
                    Write-Host "ZERO TESTS - filter matched no tests. Managed runner exit: $($run.ExitCode). TRX: $trxPath"
                    Write-Host 'Try FullyQualifiedName=Class for an exact class or FullyQualifiedName=Class&Name~Method to filter by method name. See docs/operator-runbook.md#managed-test-filter-syntax.'
                    Write-Host "Retained diagnostic directory: $runDirectory"
                    return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome failed -ExitCode $script:ExitCodes.ZeroTests -RunnerExitCode $run.ExitCode -ResultsDirectory $runDirectory -RunnerLogPaths $runnerLogPaths.ToArray() -TrxPaths $trxPaths.ToArray() -ExpectedTrxPaths $expectedTrxPaths.ToArray() -OwnedProcessId $run.OwnedProcessId -ExitConfirmed $true -ArtifactsRetained $true -RequestedFilters $filterList -ExecutedTestNames $executedTestNames.ToArray()
                }
                if ($summary.Failed -gt 0) {
                    foreach ($failedResult in @($unitTestResults | Where-Object outcome -eq 'Failed')) {
                        Write-Host "  FAIL  $($failedResult.testName)"
                        $message = [string]$failedResult.Output.ErrorInfo.Message
                        if (-not [string]::IsNullOrWhiteSpace($message)) {
                            Write-Host "        $(($message -split "`r?`n" | Where-Object { $_.Trim() })[0])"
                        }
                    }
                    Write-Host "TEST FAILURES - $($summary.Failed) test(s) failed. TRX: $trxPath"
                    Write-Host "Retained diagnostic directory: $runDirectory"
                    $exitCode = if ($run.ExitCode -ne 0) { $run.ExitCode } else { 1 }
                    return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome failed -ExitCode $exitCode -RunnerExitCode $run.ExitCode -ResultsDirectory $runDirectory -RunnerLogPaths $runnerLogPaths.ToArray() -TrxPaths $trxPaths.ToArray() -ExpectedTrxPaths $expectedTrxPaths.ToArray() -OwnedProcessId $run.OwnedProcessId -ExitConfirmed $true -ArtifactsRetained $true -RequestedFilters $filterList -ExecutedTestNames $executedTestNames.ToArray()
                }
                if ($run.ExitCode -ne 0) {
                    Write-Host "RUNNER/TOOLING FAILURE - managed runner exited $($run.ExitCode) although its TRX contains no failing tests. This is not a compile failure. Captured stderr/stdout: $outputLog"
                    Write-Host "Retained diagnostic directory: $runDirectory"
                    return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome failed -ExitCode $run.ExitCode -RunnerExitCode $run.ExitCode -ResultsDirectory $runDirectory -RunnerLogPaths $runnerLogPaths.ToArray() -TrxPaths $trxPaths.ToArray() -ExpectedTrxPaths $expectedTrxPaths.ToArray() -OwnedProcessId $run.OwnedProcessId -ExitConfirmed $true -ArtifactsRetained $true -RequestedFilters $filterList -ExecutedTestNames $executedTestNames.ToArray()
                }
                }
            }
        }

        try {
            if ($null -ne $replayRequest) {
                Assert-MtpAttributionReplayResult -Request $replayRequest -ResultPath $replayResultPath -ExecutedTestNames $executedTestNames.ToArray()
            }
            $retainedEvidenceDirectory = Write-MtpRunEvidenceReceipt -RunDirectory $runDirectory -RunLabel $RunLabel -TrxPaths $trxPaths.ToArray() -RequestedFilters $filterList -ExecutedTestNames $executedTestNames.ToArray() -BuildSelections $buildSelections.ToArray() -OwnershipWriter $RetainedEvidenceOwnershipWriter -AttemptId $acceptanceAttemptId -AcceptanceAttributionReplayResult $replayResultPath
            Write-Host "Run identity and named TRX evidence retained: $retainedEvidenceDirectory"
        }
        catch {
            Write-Host "EVIDENCE RETENTION FAILURE - clean test identity could not be retained: $($_.Exception.Message)"
            Write-Host "Retained diagnostic directory: $runDirectory"
            return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome failed -ExitCode $script:ExitCodes.Cleanup -RunnerExitCode $lastRunnerExitCode -ResultsDirectory $runDirectory -RunnerLogPaths $runnerLogPaths.ToArray() -TrxPaths $trxPaths.ToArray() -ExpectedTrxPaths $expectedTrxPaths.ToArray() -OwnedProcessId $lastOwnedProcessId -ExitConfirmed $allExitsConfirmed -ArtifactsRetained $true
        }
        Write-Host "ALL GREEN - clean-run TRX receipts were under '$runDirectory' and will now be removed."
        try {
            Remove-Item -LiteralPath $runDirectory -Recurse -Force -ErrorAction Stop
        }
        catch {
            Write-Host "CLEANUP FAILURE - clean test receipts could not be removed from '$runDirectory': $($_.Exception.Message)"
            Write-Host "Retained diagnostic directory: $runDirectory"
            return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome failed -ExitCode $script:ExitCodes.Cleanup -RunnerExitCode $lastRunnerExitCode -ResultsDirectory $runDirectory -RunnerLogPaths $runnerLogPaths.ToArray() -TrxPaths $trxPaths.ToArray() -ExpectedTrxPaths $expectedTrxPaths.ToArray() -OwnedProcessId $lastOwnedProcessId -ExitConfirmed $allExitsConfirmed -ArtifactsRetained $true
        }
        return New-MtpTerminalResult -TestInputNames $appliedTestInputNames -Outcome completed -ExitCode 0 -RunnerExitCode $lastRunnerExitCode -ResultsDirectory $runDirectory -RunnerLogPaths $runnerLogPaths.ToArray() -TrxPaths $trxPaths.ToArray() -ExpectedTrxPaths $expectedTrxPaths.ToArray() -OwnedProcessId $lastOwnedProcessId -ExitConfirmed $allExitsConfirmed -ArtifactsRetained $false -RetainedEvidenceDirectory $retainedEvidenceDirectory -RequestedFilters $filterList -ExecutedTestNames $executedTestNames.ToArray()
    }
    finally {
        Restore-MtpEnvironment -Snapshot $environmentSnapshot
    }
}

Export-ModuleMember -Function @(
    'Get-MtpTimeoutPolicy',
    'Get-MtpTestExitCodes',
    'Read-MtpTestManifest',
    'Get-MtpLocalPartitions',
    'ConvertTo-MtpFilterArguments',
    'Get-MtpBoundedFileName',
    'Get-DefaultMtpResultsRoot',
    'Initialize-MtpResultsDirectory',
    'Get-MtpTargetProjects',
    'Get-MtpBuildReceiptPath',
    'Read-MtpBuildReceipt',
    'Assert-MtpBuildReceipt',
    'Resolve-MtpEvaluatedTargetPath',
    'Select-MtpVerifiedBuildOutput',
    'New-MtpRunnerArguments',
    'Read-MtpTrxResult',
    'New-MtpTerminalResult',
    'Write-MtpRunEvidenceReceipt',
    'Write-MtpTerminalSummary',
    'Invoke-MtpTestRun'
)
