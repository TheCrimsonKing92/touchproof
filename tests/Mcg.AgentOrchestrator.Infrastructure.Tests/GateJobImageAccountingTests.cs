using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Mcg.AgentOrchestrator.Infrastructure;

// Each case owns its job, handles, child environment and temporary directory.
[Xunit.Trait("Isolation", "ProcessSpawning")]
public sealed class GateJobImageAccountingTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private readonly string _root = Directory.CreateTempSubdirectory("mcg-image-accounting-").FullName;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealJob_AttributesChildrenAndReconciles(bool includeUnopenable)
    {
        if (!OperatingSystem.IsWindows()) return;

        // Keep a Windows accounting tick small relative to the 5% CPU comparison in each mode.
        const string cpuWork = """
            $self = [Diagnostics.Process]::GetCurrentProcess()
            try {
                $userTarget = $self.UserProcessorTime.TotalSeconds + 2
                while ($self.UserProcessorTime.TotalSeconds -lt $userTarget) {
                    for ($i=0; $i -lt 10000; $i++) { [void][Math]::Sqrt($i) }
                }
                $kernelTarget = $self.PrivilegedProcessorTime.TotalSeconds + 2
                $directory = [Environment]::SystemDirectory
                while ($self.PrivilegedProcessorTime.TotalSeconds -lt $kernelTarget) {
                    for ($i=0; $i -lt 1000; $i++) { [void][IO.File]::GetAttributes($directory) }
                }
            } finally { $self.Dispose() }
            """;

        var opened = new ConcurrentDictionary<uint, TaskCompletionSource>();
        var accessRequests = new ConcurrentQueue<uint>();
        var attemptingGone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releasedGone = new ManualResetEventSlim();
        uint gonePid = 0;
        using var scope = GateJobImageAccounting.BeginScope(new(
            BeforeOpen: (pid, access) =>
            {
                accessRequests.Enqueue(access);
                if (pid != Volatile.Read(ref gonePid)) return;
                attemptingGone.TrySetResult();
                if (!releasedGone.Wait(HangGuard)) throw new TimeoutException("Test did not release the exited member's handles.");
            },
            Opened: pid => Opened(pid).TrySetResult()));
        using var job = OwnedProcessGroup.CreateContained();
        using var spinner = await StartReady(PowerShell($$"""
            $ErrorActionPreference = 'Stop'
            [Console]::WriteLine('ready')
            [void][Console]::ReadLine()
            {{cpuWork}}
            function Invoke-Member($image, $arguments, $inputLine) {
                $info = New-Object System.Diagnostics.ProcessStartInfo
                $info.FileName = [IO.Path]::Combine([Environment]::SystemDirectory, $image)
                $info.Arguments = $arguments
                $info.UseShellExecute = $false
                # Keep the console that was initialized before job assignment.
                $info.CreateNoWindow = $false
                $info.RedirectStandardInput = $true
                $info.RedirectStandardOutput = $true
                $child = [Diagnostics.Process]::Start($info)
                try {
                    $output = $child.StandardOutput.ReadToEndAsync()
                    [Console]::WriteLine($child.Id)
                    [void][Console]::ReadLine()
                    $child.StandardInput.WriteLine($inputLine)
                    $child.StandardInput.Close()
                    $child.WaitForExit()
                    if ($child.ExitCode -ne 0 -or !$output.GetAwaiter().GetResult().Contains($inputLine)) {
                        throw "$image did not process its input (exit $($child.ExitCode))"
                    }
                } finally { $child.Dispose() }
            }
            Invoke-Member 'sort.exe' '' 'short-lived'
            Invoke-Member 'findstr.exe' '/L hit' 'hit'
            """), job);
        var churn = StartInfo("cmd.exe");
        churn.Arguments = "/d /q /c \"echo ready& set /p go= & (for /L %i in (1,1,2000) do @echo data) > churn.txt & del churn.txt\"";
        using var churner = await StartReady(churn, job);
        var wait = StartInfo("cmd.exe");
        wait.Arguments = "/d /q /c \"echo ready& set /p go=\"";
        using var aliveAtClose = await StartReady(wait, job);

        await Task.WhenAll(new[] { spinner, churner, aliveAtClose }
            .Select(child => AwaitOpened((uint)child.Id)));
        await spinner.StandardInput.WriteLineAsync("begin");
        await churner.StandardInput.WriteLineAsync("begin");
        await ReleaseMember("sort.exe");
        await ReleaseMember("findstr.exe");
        await Task.WhenAll(new[] { spinner, churner }.Select(WaitForSuccess));

        long goneUserTicks = 0, goneKernelTicks = 0;
        if (includeUnopenable)
        {
            try
            {
                using var gone = Process.Start(PowerShell($$"""
                    $ErrorActionPreference = 'Stop'
                    [Console]::WriteLine('ready')
                    [void][Console]::ReadLine()
                    {{cpuWork}}
                    """))!;
                await AwaitFixtureReady(gone);
                Volatile.Write(ref gonePid, (uint)gone.Id);
                job.Add(gone);
                await attemptingGone.Task.WaitAsync(HangGuard);
                await gone.StandardInput.WriteLineAsync("exit-before-open");
                await WaitForSuccess(gone);
                goneUserTicks = gone.UserProcessorTime.Ticks;
                goneKernelTicks = gone.PrivilegedProcessorTime.Ticks;
                Assert.True(goneUserTicks > 0);
                Assert.True(goneKernelTicks > 0);
            }
            finally { releasedGone.Set(); }
        }

        Assert.False(aliveAtClose.HasExited, "The waiting member exited before job close.");
        job.Dispose();
        await aliveAtClose.WaitForExitAsync().WaitAsync(HangGuard);
        var result = Assert.IsType<GateJobImageAccounting.Result>(scope.Result);
        Assert.Null(result.UnavailableReason);
        var images = result.ByImage.ToDictionary(row => row.Image, row => row.Totals);
        Assert.Equal(new[] { ("cmd.exe", 2), ("findstr.exe", 1), ("powershell.exe", 1), ("sort.exe", 1) },
            result.ByImage.OrderBy(row => row.Image, StringComparer.Ordinal).Select(row => (row.Image, row.Totals.Processes)).ToArray());
        Assert.True(images["powershell.exe"].UserTicks > 0);
        Assert.True(images["cmd.exe"].IoBytes > 0);
        Assert.True(images["sort.exe"].IoOps > 0);
        Assert.True(images["findstr.exe"].IoOps > 0);
        Assert.Equal(1, Assert.Single(result.ByParentImage,
            row => row.Image == "findstr.exe" && row.Parent == "powershell.exe").Totals.Processes);
        Assert.Equal(5, images.Values.Sum(image => image.Processes));
        Assert.Equal(5 + (includeUnopenable ? 1 : 0), accessRequests.Count);
        Assert.All(accessRequests, access => Assert.Equal(0x1000u, access));

        var reconciliation = Assert.IsType<GateJobImageAccounting.Reconciliation>(result.Reconciliation);
        Assert.Equal(5, reconciliation.Attributed.Processes);
        Assert.Equal((uint)(5 + (includeUnopenable ? 1 : 0)), reconciliation.Job.Processes);
        Assert.True(reconciliation.ProcessCountExact);
        Assert.True(reconciliation.WithinTolerance, JsonSerializer.Serialize(reconciliation.ToReceiptField()));
        Assert.Equal(reconciliation.Job.UserTicks, images.Values.Sum(image => image.UserTicks) + reconciliation.ResidualUserTicks);
        Assert.Equal(reconciliation.Job.KernelTicks, images.Values.Sum(image => image.KernelTicks) + reconciliation.ResidualKernelTicks);
        Assert.Equal(reconciliation.Job.KernelTicks == 0 ? (double?)null :
            (double)reconciliation.Attributed.KernelTicks / reconciliation.Job.KernelTicks,
            reconciliation.AttributedKernelFraction);
        if (includeUnopenable)
        {
            Assert.Equal(1, Assert.Single(result.Unopened).Value);
            Assert.Equal(1, result.Unopened["exited"]);
            Assert.Equal(1, reconciliation.Unopened);
            Assert.InRange(Math.Abs((double)reconciliation.ResidualUserTicks - goneUserTicks), 0, goneUserTicks * .05);
            Assert.InRange(Math.Abs((double)reconciliation.ResidualKernelTicks - goneKernelTicks), 0, goneKernelTicks * .05);
        }
        else
        {
            Assert.Empty(result.Unopened);
            Assert.Equal(0, reconciliation.Unopened);
            Assert.Equal(0, reconciliation.Attributed.MissingTimes);
            Assert.InRange(Math.Abs((double)reconciliation.ResidualUserTicks), 0, reconciliation.Job.UserTicks * .05);
            Assert.InRange(Math.Abs((double)reconciliation.ResidualKernelTicks), 0, reconciliation.Job.KernelTicks * .05);
        }

        TaskCompletionSource Opened(uint pid) => opened.GetOrAdd(pid,
            static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        async Task ReleaseMember(string image)
        {
            var line = await ReadFixtureLine(spinner, $"the {image} PID");
            Assert.True(uint.TryParse(line, out var pid), $"Expected the {image} PID, got '{line}'.");
            await AwaitOpened(pid);
            await spinner.StandardInput.WriteLineAsync("release");
        }

        async Task AwaitOpened(uint pid)
        {
            try { await Opened(pid).Task.WaitAsync(HangGuard); }
            catch (TimeoutException error) { throw new TimeoutException($"Collector did not open member {pid}.", error); }
        }
    }

    [Fact]
    public void Reconciliation_MismatchedAggregate_PersistsSignedGapsAndMissingCount()
    {
        var reconciliation = GateJobImageAccounting.Reconcile(new(100, 200, 7), new(4, 120, 80), 0);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(reconciliation.ToReceiptField()));
        var field = document.RootElement;
        Assert.Equal(-.000002, field.GetProperty("residual_user_cpu_s").GetDouble());
        Assert.Equal(.000012, field.GetProperty("residual_kernel_cpu_s").GetDouble());
        Assert.Equal(.2, field.GetProperty("user_gap_ratio").GetDouble());
        Assert.Equal(.6, field.GetProperty("kernel_gap_ratio").GetDouble());
        Assert.False(field.GetProperty("process_count_exact").GetBoolean());
        Assert.Equal(3, field.GetProperty("unreported_processes").GetInt64());
        Assert.Equal(.4, field.GetProperty("attributed_kernel_fraction").GetDouble());
        Assert.False(field.GetProperty("within_tolerance").GetBoolean());
    }

    [Fact]
    public void Receipt_PreservesEveryImageAndParentPairBeyond64Groups()
    {
        var byImage = Enumerable.Range(1, 66).ToDictionary(
            index => $"image-{index}.exe", index => new GateJobImageAccounting.Totals(1, index, index, index, index * 10));
        var byParent = byImage.ToDictionary(pair => (Parent: $"parent-{pair.Key}", Image: pair.Key), pair => pair.Value);
        var result = new GateJobImageAccounting.Result(null, null,
            GateJobImageAccounting.Rows(byImage, static image => (null, image)),
            GateJobImageAccounting.Rows(byParent, static pair => (pair.Parent, pair.Image)),
            new Dictionary<string, int>(), null);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(result.ToReceiptField()));
        var field = document.RootElement;

        AssertRows("by_image");
        AssertRows("by_parent_image");

        void AssertRows(string fieldName)
        {
            var rows = field.GetProperty(fieldName).EnumerateArray().ToDictionary(row => row.GetProperty("image").GetString()!);
            Assert.Equal(byImage.Keys.Order().ToArray(), rows.Keys.Order().ToArray());
            foreach (var (image, totals) in byImage)
            {
                var row = rows[image];
                Assert.Equal(totals.Processes, row.GetProperty("processes").GetInt32());
                Assert.Equal((double)totals.UserTicks / TimeSpan.TicksPerSecond, row.GetProperty("user_cpu_s").GetDouble());
                Assert.Equal((double)totals.KernelTicks / TimeSpan.TicksPerSecond, row.GetProperty("kernel_cpu_s").GetDouble());
                Assert.Equal(totals.IoOps, row.GetProperty("io_ops").GetDecimal());
                Assert.Equal(totals.IoBytes, row.GetProperty("io_bytes").GetDecimal());
                if (fieldName == "by_parent_image") Assert.Equal($"parent-{image}", row.GetProperty("parent_image").GetString());
            }
        }
    }

    [Fact]
    public async Task Receipt_ManifestCommand_WritesImageTotalsAndReconciliation()
    {
        if (!OperatingSystem.IsWindows()) return;
        var eventName = $@"Local\mcg-image-accounting-{Guid.NewGuid():N}";
        using var opened = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
        using var scope = GateJobImageAccounting.BeginScope(new(Opened: _ => opened.Set()));
        var script = $$"""
            $opened = [Threading.EventWaitHandle]::OpenExisting('{{eventName}}')
            try {
                if (!$opened.WaitOne(60000)) { exit 92 }
                [Console]::WriteLine('image-accounting-probe')
            } finally { $opened.Dispose() }
            """;
        var info = PowerShell(script);
        var command = await RunManifestCommand([info.FileName, .. info.ArgumentList]);
        Assert.Equal(0, command.ExitCode);
        Assert.Contains("image-accounting-probe", command.Output);
        Assert.False(command.TimedOut);
        var check = Check(command);
        using var document = Record(check);
        var row = document.RootElement;
        Assert.Equal(30, row.EnumerateObject().Count());
        var field = row.GetProperty("image_accounting");
        Assert.Equal(JsonValueKind.Null, field.GetProperty("unavailable_reason").ValueKind);
        var image = Assert.Single(field.GetProperty("by_image").EnumerateArray(),
            item => item.GetProperty("image").GetString() == "powershell.exe");
        Assert.Equal(1, image.GetProperty("processes").GetInt32());
        Assert.True(field.GetProperty("reconciliation").GetProperty("process_count_exact").GetBoolean());
        using var second = Record(check);
        Assert.Equal("result-not-found", second.RootElement.GetProperty("image_accounting")
            .GetProperty("unavailable_detail").GetString());
    }

    [Theory]
    [InlineData(true, "job-port-in-use")]
    [InlineData(false, "collector-error")]
    public async Task Receipt_CollectorCannotAttach_KeepsGateResult(bool foreignPort, string reason)
    {
        if (!OperatingSystem.IsWindows()) return;
        string[] args = [SystemImage("hostname.exe")];
        var control = await RunManifestCommand(args);
        using var controlReceipt = Record(Check(control));
        Assert.Equal(0, control.ExitCode);
        Assert.False(control.TimedOut);
        using var port = foreignPort ? GateJobImageAccounting.CreatePort() : null;
        var foreignAttached = false;
        using var scope = GateJobImageAccounting.BeginScope(new(BeforeAttach: job =>
        {
            if (port is null) throw new InvalidOperationException("Injected collector failure.");
            foreignAttached = !port.IsInvalid && GateJobImageAccounting.AssociatePort(job, port);
        }));
        var command = await RunManifestCommand(args);
        Assert.Equal(foreignPort, foreignAttached);
        Assert.Equal((control.ExitCode, control.Output, control.TimedOut), (command.ExitCode, command.Output, command.TimedOut));
        using var receipt = Record(Check(command));
        var field = receipt.RootElement.GetProperty("image_accounting");
        Assert.Equal(reason, field.GetProperty("unavailable_reason").GetString());
        Assert.Equal(foreignPort ? "associate-port-87" : nameof(InvalidOperationException), field.GetProperty("unavailable_detail").GetString());
    }

    [Theory]
    [InlineData("remote")]
    [InlineData("reused")]
    [InlineData("no-child")]
    public void Receipt_NoCollector_WritesStableUnavailableField(string reason)
    {
        var check = new AcceptanceCheckResult("lane", true, 0, null,
            TestResultIsExplicitCrossAttemptReuse: reason == "reused",
            ChildProcessId: reason == "no-child" ? null : 1234);
        using var receipt = Record(check, remote: reason == "remote");
        using var template = JsonDocument.Parse(JsonSerializer.Serialize(
            new GateJobImageAccounting.Result(null, null, [], [], new Dictionary<string, int>(),
                GateJobImageAccounting.Reconcile(default, default, 0)).ToReceiptField()));
        var field = Assert.Single(receipt.RootElement.EnumerateObject(), property => property.Name == "image_accounting").Value;
        Assert.Equal(template.RootElement.EnumerateObject().Select(property => property.Name).Order().ToArray(),
            field.EnumerateObject().Select(property => property.Name).Order().ToArray());
        Assert.Equal(reason, field.GetProperty("unavailable_reason").GetString());
        Assert.Empty(field.GetProperty("by_image").EnumerateArray());
        Assert.Empty(field.GetProperty("by_parent_image").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, field.GetProperty("reconciliation").ValueKind);
    }

    [Fact]
    public void CollectorNativeSurface_OnlyOpensByPidAndReadsFromHandles()
    {
        const BindingFlags declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
            BindingFlags.Static | BindingFlags.DeclaredOnly;
        var methods = WithNestedTypes(typeof(GateJobImageAccounting)).SelectMany(type =>
            type.GetMethods(declared).Cast<MethodBase>().Concat(type.GetConstructors(declared))).ToArray();
        var imports = methods.Where(method => (method.Attributes & MethodAttributes.PinvokeImpl) != 0)
            .ToDictionary(method => method.GetCustomAttribute<DllImportAttribute>()?.EntryPoint ?? method.Name);
        string[] expected = ["CreateIoCompletionPort", "SetInformationJobObject", "GetQueuedCompletionStatus",
            "PostQueuedCompletionStatus", "OpenProcess", "IsProcessInJob", "QueryFullProcessImageNameW",
            "GetProcessTimes", "GetProcessIoCounters", "NtQueryInformationProcess"];
        Assert.Equal(expected.Order().ToArray(), imports.Keys.Order().ToArray());
        Assert.Equal("OpenProcess", Assert.Single(imports.Values,
            method => method.GetParameters().Any(parameter => string.Equals(parameter.Name, "pid", StringComparison.OrdinalIgnoreCase))).Name);
        foreach (var name in expected.Skip(5))
            Assert.Equal(typeof(SafeProcessHandle), imports[name].GetParameters()[0].ParameterType);

        foreach (var method in methods)
        {
            foreach (var called in Calls(method))
            {
                Assert.False(called.DeclaringType == typeof(Process) || called.DeclaringType == typeof(ProcessStartInfo) ||
                    called.Name.Contains("CreateProcess", StringComparison.Ordinal) ||
                    called.Name.Contains("Toolhelp", StringComparison.OrdinalIgnoreCase) ||
                    called.DeclaringType == typeof(OwnedProcessGroup) && called.Name != "TryReadBasicAccounting",
                    $"{method.DeclaringType}.{method.Name} calls {called.DeclaringType}.{called.Name}.");
            }
        }
    }

    private static IEnumerable<Type> WithNestedTypes(Type type)
    {
        yield return type;
        foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).SelectMany(WithNestedTypes))
            yield return nested;
    }

    private static readonly Dictionary<ushort, OpCode> Opcodes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (OpCode)field.GetValue(null)!).ToDictionary(code => unchecked((ushort)code.Value));

    private static IEnumerable<MethodBase> Calls(MethodBase method)
    {
        if (method.GetMethodBody()?.GetILAsByteArray() is not { } bytes) yield break;
        for (var offset = 0; offset < bytes.Length;)
        {
            var code = (ushort)bytes[offset++];
            if (code == 0xfe) code = (ushort)(0xfe00 | bytes[offset++]);
            var operand = Opcodes[code].OperandType;
            if (operand is OperandType.InlineMethod)
            {
                yield return method.Module.ResolveMethod(BitConverter.ToInt32(bytes, offset),
                    method.DeclaringType?.GetGenericArguments(), method.IsGenericMethod ? method.GetGenericArguments() : null)!;
            }
            offset += operand switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(bytes, offset),
                OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI or OperandType.InlineMethod
                    or OperandType.InlineSig or OperandType.InlineString or OperandType.InlineTok
                    or OperandType.InlineType or OperandType.ShortInlineR => 4,
                _ => throw new InvalidOperationException($"Unsupported IL operand {operand}.")
            };
        }
    }

    private Task<GoalAcceptanceVerifier.CommandResult> RunManifestCommand(string[] args) =>
        AcceptanceProcessTestContext.RunManifestCommandAsync(args, _root, HangGuard,
            new Dictionary<string, string?>(), false, CancellationToken.None);

    private static AcceptanceCheckResult Check(GoalAcceptanceVerifier.CommandResult result) =>
        new("lane", result.ExitCode == 0 && !result.TimedOut, result.ExitCode, result.Output,
            ChildProcessId: result.ChildProcessId, ChildProcessStartedAt: result.ChildProcessStartedAt);

    private JsonDocument Record(AcceptanceCheckResult result, bool remote = false)
    {
        var rows = new List<string>();
        void Capture(string path, string row)
        {
            if (Path.GetFileName(path) == GateLaneReceiptLedger.FileName) rows.Add(row);
        }
        if (remote)
            GateLaneReceiptLedger.RecordRemote(_root, "goal", "lane", result, "executor", TimeSpan.Zero, DateTimeOffset.UnixEpoch, appender: Capture);
        else
            GateLaneReceiptLedger.Record(_root, "goal", "lane", result, TimeSpan.Zero, DateTimeOffset.UnixEpoch, appender: Capture);
        return JsonDocument.Parse(Assert.Single(rows));
    }

    private ProcessStartInfo PowerShell(string script)
    {
        var info = StartInfo(@"WindowsPowerShell\v1.0\powershell.exe");
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
            info.ArgumentList.Add(argument);
        return info;
    }

    private ProcessStartInfo StartInfo(string image)
    {
        var info = new ProcessStartInfo(SystemImage(image))
        {
            WorkingDirectory = _root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.Environment.Clear();
        info.Environment["SystemRoot"] = Path.GetDirectoryName(Environment.SystemDirectory)!;
        info.Environment["PATH"] = Environment.SystemDirectory;
        info.Environment["TEMP"] = _root;
        info.Environment["TMP"] = _root;
        return info;
    }

    private static string SystemImage(string image) => Path.Combine(Environment.SystemDirectory, image);

    private static async Task<Process> StartReady(ProcessStartInfo info, OwnedProcessGroup job)
    {
        var process = Process.Start(info)!;
        try
        {
            // Start the private console outside the job. Descendants can share it.
            await AwaitFixtureReady(process);
            job.Add(process);
            return process;
        }
        catch
        {
            using (process) { if (!process.HasExited) process.Kill(); }
            throw;
        }
    }

    private static async Task AwaitFixtureReady(Process process) =>
        Assert.Equal("ready", await ReadFixtureLine(process, "console readiness"));

    private static async Task<string?> ReadFixtureLine(Process process, string expected)
    {
        try { return await process.StandardOutput.ReadLineAsync().WaitAsync(HangGuard); }
        catch (TimeoutException error) { throw new TimeoutException($"{process.StartInfo.FileName} did not report {expected}.", error); }
    }

    private static async Task WaitForSuccess(Process child)
    {
        try { await child.WaitForExitAsync().WaitAsync(HangGuard); }
        catch (TimeoutException error) { throw new TimeoutException($"{child.StartInfo.FileName} did not exit.", error); }
        Assert.True(child.ExitCode == 0, $"{child.StartInfo.FileName} exited {child.ExitCode}: {await child.StandardError.ReadToEndAsync()}");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
