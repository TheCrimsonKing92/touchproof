using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using static Mcg.AgentOrchestrator.Infrastructure.WindowsNativeProcessInspection;

public sealed class KnownProcessReaderTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);
    private const string HeldCommand = "/d /q /c echo ready & set /p release= & exit /b 17";

    [Fact]
    public void ReadPidList_TakesNoSnapshot()
    {
        RequireWindows();
        using var count = KnownProcessReader.BeginSnapshotCount();
        var pid = Environment.ProcessId;
        var result = Read([0, pid, pid, -1]);

        Assert.Null(result.Failure);
        var record = Assert.Single(result.Records).Value;
        Assert.Equal(ProcessInspectionStatus.Available, record.Status);
        Assert.Equal(pid, record.ProcessId);
        Assert.Equal(0, count.Count);
    }

    [Fact]
    public void ReadEmptyPidList_TakesNoSnapshot()
    {
        RequireWindows();
        using var count = KnownProcessReader.BeginSnapshotCount();

        Assert.Empty(Read([]).Records);
        Assert.Equal(0, count.Count);
    }

    [Fact]
    public void SnapshotSeam_CountsDeliberateSnapshotReads()
    {
        RequireWindows();
        using var count = KnownProcessReader.BeginSnapshotCount();

        Assert.Null(Read().Failure);
        Assert.Equal(1, count.Count);
        using (var nested = KnownProcessReader.BeginSnapshotCount())
        {
            Assert.Null(ReadByNames(["cmd"]).Failure);
            Assert.Equal(1, nested.Count);
        }

        Assert.Equal(1, count.Count);
        Assert.True(ReadParentProcessId(Environment.ProcessId).ParentProcessId > 0);
        Assert.Equal(2, count.Count);
    }

    [Fact]
    public async Task StaleIdentity_MatchesSnapshotRecyclingAndPreservesHandleFields()
    {
        RequireWindows();
        using var group = OwnedProcessGroup.CreateContained();
        using var child = await StartHeldCommand(group);
        int pid = child.Id;
        const string staleName = "previous-process";
        var snapshot = ReadRequested([pid],
            () => ProcessEnumerationResult.Success([new(pid, Environment.ProcessId, staleName)]), ReadOne);
        var expected = new Dictionary<int, KnownProcessIdentity> { [pid] = new(ImageName: staleName) };

        var recycled = Read([pid], expected).Records[pid];
        Assert.Equal(ProcessInspectionStatus.DeadOrRecycled, recycled.Status);
        Assert.Null(recycled.CommandLine);
        Assert.Equal(snapshot.Records[pid], recycled);

        var available = Read([pid]).Records[pid];
        Assert.Equal(ProcessInspectionStatus.Available, available.Status);
        Assert.NotNull(available.StartedAt);
        Assert.NotNull(available.CommandLine);
        var start = available.StartedAt.Value;
        expected[pid] = new(ImageName: "CMD.EXE", StartedAt: start.ToOffset(TimeSpan.FromHours(1)));
        Assert.Equal(available, Read([pid], expected).Records[pid]);
        expected[pid] = new(ImageName: "CMD.EXE", StartedAt: start.AddTicks(-1));
        Assert.Equal(recycled, Read([pid], expected).Records[pid]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExitedPid_MatchesSnapshotWithOrWithoutRetainedHandle(bool retainHandle)
    {
        RequireWindows();
        using var group = OwnedProcessGroup.CreateContained();
        using var child = StartRedirected(group, CmdPath(), "/d /q /c exit 0");
        int pid = child.Id;
        Assert.True(child.WaitForExit(HangGuard), "The exited-PID fixture did not exit.");
        if (!retainHandle)
            child.Dispose();

        AssertUnavailableParity(ProcessInspectionStatus.Exited, ReadSnapshot(pid),
            Read([pid], StaleIdentity(pid)).Records[pid]);
    }

    [Fact]
    public void AccessDeniedPid_MatchesSnapshot()
    {
        RequireWindows();
        var snapshot = BeginOperation();
        var system = snapshot.ReadRequested([4]);
        Assert.Null(system.Failure);
        var denied = system.Records[4].Status == ProcessInspectionStatus.AccessDenied
            ? system.Records[4]
            : snapshot.ReadByNames(new HashSet<string>(["csrss", "smss", "wininit"], StringComparer.OrdinalIgnoreCase))
                .Records.Values.FirstOrDefault(record => record.Status == ProcessInspectionStatus.AccessDenied);
        Assert.SkipWhen(denied is null, "No protected Windows process candidate denied inspection access.");
        Assert.NotNull(denied);

        AssertUnavailableParity(ProcessInspectionStatus.AccessDenied, denied,
            Read([denied.ProcessId], StaleIdentity(denied.ProcessId)).Records[denied.ProcessId]);
    }

    [Fact]
    public async Task UnreadableCommandLine_MatchesSnapshotAndPreservesHandleFields()
    {
        RequireWindows();
        using var group = OwnedProcessGroup.CreateContained();
        using var child = await StartHeldCommand(group);
        var normal = ReadSnapshot(child.Id);

        var snapshot = ReadRequested([child.Id], EnumerateProcesses, ReadWithUnreadableCommandLine);
        Assert.Null(snapshot.Failure);
        var targeted = KnownProcessReader.Read([child.Id], ReadWithUnreadableCommandLine, StaleIdentity(child.Id))
            .Records[child.Id];

        Assert.Equal(ProcessInspectionStatus.Available, normal.Status);
        Assert.NotNull(normal.CommandLine);
        Assert.Equal(normal with { CommandLine = null, Status = ProcessInspectionStatus.PartialRead }, targeted);
        Assert.Equal(snapshot.Records[child.Id], targeted);

        static ProcessInspectionRecord ReadWithUnreadableCommandLine(ProcessInspectionSeed seed) =>
            ReadOne(seed, OpenForInspection, handle =>
            {
                var opened = ReadOpenedProcess(handle);
                Assert.Equal(ProcessInspectionStatus.Available, opened.Status);
                return opened with { CommandLine = null, Status = ProcessInspectionStatus.PartialRead };
            }, CloseInspectionHandle);
    }

    [Fact]
    public async Task RapidExitAfterSnapshotSeed_MatchesTargetedRead()
    {
        RequireWindows();
        using var group = OwnedProcessGroup.CreateContained();
        using var child = await StartHeldCommand(group);
        var enumeration = EnumerateProcesses();
        Assert.Null(enumeration.Failure);
        Assert.Contains(enumeration.Processes, seed => seed.ProcessId == child.Id);
        var whileAlive = Read([child.Id]).Records[child.Id];
        Assert.Equal(ProcessInspectionStatus.Available, whileAlive.Status);
        Assert.NotNull(whileAlive.ExecutablePath);
        Assert.NotNull(whileAlive.StartedAt);

        // Gate the exit between the snapshot seed and the handle read.
        child.StandardInput.WriteLine("exit");
        Assert.True(child.WaitForExit(HangGuard), "The rapid-exit fixture did not exit after release.");
        var snapshot = ReadRequested([child.Id], () => enumeration, ReadOne);
        AssertUnavailableParity(ProcessInspectionStatus.Exited, snapshot.Records[child.Id],
            Read([child.Id]).Records[child.Id]);
    }

    [Fact]
    public async Task JobOwnedChildren_PreserveConsoleExclusionAndOrderWithoutSnapshots()
    {
        RequireWindows();
        using var group = OwnedProcessGroup.CreateContained();
        using var parent = StartConsoleParent(group);
        using var worker = parent.AttachProcess();
        Assert.Equal("ready", await ReadFixtureLine(parent, "parent readiness"));
        var consoleMembers = ActiveMembers(group);
        int consolePid = Assert.Single(consoleMembers, pid => pid != parent.Id);
        var console = ReadSnapshot(consolePid);
        Assert.Equal(ProcessInspectionStatus.Available, console.Status);
        Assert.True(ProcessObservationRoles.IsWindowsConsoleInfrastructure(console.ExecutablePath));
        Assert.Equal(console, Read([consolePid]).Records[consolePid]);
        Assert.Empty(ProcessObservationRoles.CommandCandidates([consolePid],
            new Dictionary<int, ProcessInspectionRecord> { [consolePid] = console }));

        using var count = KnownProcessReader.BeginSnapshotCount();
        Assert.Null(WorkerProcessJobs.TryReadDirectChildIdentity(parent.Id, group));
        Assert.Equal(parent.Id, DispatchProcessHost.SelectHeartbeatChildPid(worker, [consolePid, parent.Id]));
        Assert.Null(DispatchProcessHost.SelectHeartbeatChildPid(worker: null, [consolePid]));

        await parent.StandardInput.WriteLineAsync("spawn");
        int firstPid = await ReadChildPid(parent, "first child readiness");
        int secondPid = await ReadChildPid(parent, "second child readiness");
        Assert.Contains(firstPid, ActiveMembers(group));
        Assert.Contains(secondPid, ActiveMembers(group));
        using var first = Process.GetProcessById(firstPid);
        using var second = Process.GetProcessById(secondPid);
        Assert.True(first.StartTime <= second.StartTime, "The fixture starts the first child before the second child.");
        var earlier = first.StartTime == second.StartTime && secondPid < firstPid ? second : first;
        var later = earlier == first ? second : first;
        var selected = WorkerProcessJobs.TryReadDirectChildIdentity(parent.Id, group);
        Assert.NotNull(selected);
        Assert.Equal(earlier.Id, selected.ProcessId);
        Assert.Equal(earlier.StartTime.ToUniversalTime(), selected.StartedAt.UtcDateTime);
        await parent.StandardInput.WriteLineAsync(earlier.Id.ToString(CultureInfo.InvariantCulture));
        Assert.True(earlier.WaitForExit((int)HangGuard.TotalMilliseconds),
            "The selected child did not exit after release.");
        Assert.Equal(later.Id, WorkerProcessJobs.TryReadDirectChildIdentity(parent.Id, group)?.ProcessId);
        Assert.Equal(later.Id, DispatchProcessHost.SelectHeartbeatChildPid(worker, [consolePid, parent.Id, later.Id]));
        Assert.Equal(0, count.Count);
    }

    [Fact]
    public void DispatchHost_RetainsSelectedChildForExitRecord()
    {
        RequireWindows();
        var directory = ExecutionTestSupport.CreateTempDirectory();
        try
        {
            var readyPath = Path.Combine(directory, "child-ready");
            var readyEventName = $"mcg-known-reader-{Guid.NewGuid():N}";
            using var childReady = new EventWaitHandle(false, EventResetMode.ManualReset, readyEventName);
            var command = $$"""
                $ErrorActionPreference = 'Stop'
                {{StartHeldCommandScript}}
                $child = Start-HeldCommand
                try {
                    [IO.File]::WriteAllText('{{readyPath.Replace("'", "''", StringComparison.Ordinal)}}', [string]$child.Id)
                    $ready = [Threading.EventWaitHandle]::OpenExisting('{{readyEventName}}')
                    try { [void]$ready.Set() } finally { $ready.Dispose() }
                    [void][Console]::ReadLine()
                    $child.StandardInput.WriteLine('exit')
                    $child.WaitForExit()
                } finally { $child.Dispose() }
                exit 0
                """;
            var gatePath = Path.Combine(directory, "start-gate");
            File.WriteAllText(gatePath, "release");
            var childExitPath = Path.Combine(directory, "child-exit.json");
            var parameters = new DispatchProcessHost.DispatchRunParameters(
                command, directory, Path.Combine(directory, "out.log"), Path.Combine(directory, "err.log"),
                Path.Combine(directory, "exit.txt"), Path.Combine(directory, "heartbeat.json"),
                DisableSharedCompilation: false, Provider: WorkerSandboxProvider.Claude,
                ChildExitRecordPath: childExitPath, StartGatePath: gatePath);

            int expectedPid = 0;
            int firstObservedPid = 0;
            // The launched heartbeat runs after the ready hook and before the host closes stdin.
            var exitCode = DispatchProcessHost.RunWithHeartbeatHooksForTests(parameters, new()
            {
                AfterTaskIntentAdmission = _ =>
                {
                    Assert.True(childReady.WaitOne(HangGuard), "The dispatch child did not signal readiness.");
                    expectedPid = int.Parse(File.ReadAllText(readyPath), CultureInfo.InvariantCulture);
                },
                ObserveSelectedChild = pid =>
                {
                    if (expectedPid > 0)
                        Interlocked.CompareExchange(ref firstObservedPid, pid.GetValueOrDefault(-1), 0);
                }
            });

            Assert.Equal(0, exitCode);
            Assert.True(expectedPid > 0);
            Assert.Equal(expectedPid, firstObservedPid);
            using var exitRecord = JsonDocument.Parse(File.ReadAllText(childExitPath));
            Assert.Equal(expectedPid, exitRecord.RootElement.GetProperty("processId").GetInt32());
            Assert.Equal("exited", exitRecord.RootElement.GetProperty("state").GetString());
            Assert.Equal(17, exitRecord.RootElement.GetProperty("exitCode").GetInt32());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static IReadOnlyList<int> ActiveMembers(OwnedProcessGroup group)
    {
        Assert.True(group.TryGetActiveProcessIds(out var members), "Fixture job membership was unavailable.");
        return members;
    }

    private static ProcessInspectionRecord ReadSnapshot(int pid)
    {
        var snapshot = BeginOperation().ReadRequested([pid]);
        Assert.Null(snapshot.Failure);
        return snapshot.Records[pid];
    }

    private static void AssertUnavailableParity(
        ProcessInspectionStatus status, ProcessInspectionRecord snapshot, ProcessInspectionRecord targeted)
    {
        Assert.Equal(status, snapshot.Status);
        Assert.Equal(status, targeted.Status);
        Assert.Equal(snapshot.ProcessId, targeted.ProcessId);
        Assert.Null(targeted.CommandLine);
    }

    private static Dictionary<int, KnownProcessIdentity> StaleIdentity(int pid) =>
        new() { [pid] = new("previous-process", DateTimeOffset.UnixEpoch) };

    private static async Task<HandleListLaunchedProcess> StartHeldCommand(OwnedProcessGroup group)
    {
        var child = StartRedirected(group, CmdPath(), HeldCommand);
        try
        {
            Assert.Equal("ready", (await ReadFixtureLine(child, "cmd readiness"))?.Trim());
            return child;
        }
        catch
        {
            child.Dispose();
            throw;
        }
    }

    private const string StartHeldCommandScript = """
        function Start-HeldCommand {
            $info = [Diagnostics.ProcessStartInfo]::new(
                [IO.Path]::Combine([Environment]::SystemDirectory, 'cmd.exe'))
            $info.Arguments = '/d /q /c echo ready & set /p release= & exit /b 17'
            $info.UseShellExecute = $false
            $info.CreateNoWindow = $true
            $info.RedirectStandardInput = $true
            $info.RedirectStandardOutput = $true
            $info.RedirectStandardError = $true
            $child = [Diagnostics.Process]::Start($info)
            $child.BeginErrorReadLine()
            if ($child.StandardOutput.ReadLine().Trim() -ne 'ready') { throw 'cmd readiness missing' }
            return $child
        }
        """;

    private static HandleListLaunchedProcess StartConsoleParent(OwnedProcessGroup group)
    {
        const string script = $$"""
            $ErrorActionPreference = 'Stop'
            [Console]::WriteLine('ready')
            if ([Console]::ReadLine() -ne 'spawn') { exit 1 }
            {{StartHeldCommandScript}}
            $first = Start-HeldCommand
            [Console]::WriteLine($first.Id)
            $second = Start-HeldCommand
            [Console]::WriteLine($second.Id)
            $selected = [int][Console]::ReadLine()
            if ($first.Id -eq $selected) { $first.StandardInput.WriteLine('exit') }
            elseif ($second.Id -eq $selected) { $second.StandardInput.WriteLine('exit') }
            else { throw 'Unknown child PID' }
            [void][Console]::ReadLine()
            """;
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        string powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        return StartRedirected(group, powershell, "-NoProfile -NonInteractive -EncodedCommand " + encoded);
    }

    private static HandleListLaunchedProcess StartRedirected(OwnedProcessGroup group, string executable, string arguments)
    {
        var process = group.StartRedirectedDirect(new ProcessStartInfo(executable, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }, requireWindowlessConsole: true);
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task<int> ReadChildPid(HandleListLaunchedProcess parent, string readiness)
    {
        Assert.True(int.TryParse(await ReadFixtureLine(parent, readiness), out var pid), readiness);
        return pid;
    }

    private static async Task<string?> ReadFixtureLine(HandleListLaunchedProcess process, string readiness)
    {
        try
        {
            return await process.StandardOutput.ReadLineAsync()
                .WaitAsync(HangGuard, TestContext.Current.CancellationToken);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"The fixture did not signal {readiness}.", ex);
        }
    }

    private static string CmdPath() => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static void RequireWindows() =>
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Native process inspection requires Windows.");
}
