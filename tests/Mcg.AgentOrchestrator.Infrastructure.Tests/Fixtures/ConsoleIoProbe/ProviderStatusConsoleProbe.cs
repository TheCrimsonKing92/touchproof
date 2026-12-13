using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class ProviderStatusConsoleProbe
{
    internal const string NodeRelativePath = "provider-console-fixture/node.exe";

    internal static async Task<int> Run()
    {
        if (!FreeConsole() || GetConsoleProcessList(new int[1], 1) != 0)
            throw new InvalidOperationException("Unable to free the fixture launcher's console.");

        var directory = Environment.CurrentDirectory;
        var node = Path.GetFullPath(NodeRelativePath, AppContext.BaseDirectory);
        if (!File.Exists(node))
            throw new FileNotFoundException("The console probe output is missing its fixture Node runtime.", node);
        var dotnet = HandleListProcessLauncher.ResolveApplication("dotnet.exe");
        var observer = typeof(ProviderStatusConsoleProbe).Assembly.Location;
        var shim = Path.Combine(directory, "codex.ps1");
        var receiptPath = Path.Combine(directory, "node-console.json");
        var script = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "fixture package")).FullName, "codex.js");
        File.WriteAllText(shim, """
            $basedir=Split-Path $MyInvocation.MyCommand.Definition -Parent
            $exe=""
            if ($PSVersionTable.PSVersion -lt "6.0" -or $IsWindows) {
              $exe=".exe"
            }
            $ret=0
            if (Test-Path "$basedir/node$exe") {
              if ($MyInvocation.ExpectingInput) {
                $input | & "$basedir/node$exe"  "$basedir/fixture package/codex.js" $args
              } else {
                & "$basedir/node$exe"  "$basedir/fixture package/codex.js" $args
              }
              $ret=$LASTEXITCODE
            } else {
              if ($MyInvocation.ExpectingInput) {
                $input | & "node$exe"  "$basedir/fixture package/codex.js" $args
              } else {
                & "node$exe"  "$basedir/fixture package/codex.js" $args
              }
              $ret=$LASTEXITCODE
            }
            exit $ret
            """);
        File.WriteAllText(script, $$"""
            const { spawnSync } = require("node:child_process");
            const { writeFileSync } = require("node:fs");
            if (process.argv.slice(2).join(" ") !== "login status") throw new Error("Unexpected status arguments");
            // spawnSync keeps this Node process alive until the observer has sampled its console and windows.
            const sample = spawnSync({{JsonSerializer.Serialize(dotnet)}},
                [{{JsonSerializer.Serialize(observer)}}, "--observe-provider-console", String(process.pid)],
                { windowsHide: true, encoding: "utf8" });
            if (sample.status !== 0) throw new Error(sample.stderr || String(sample.error));
            writeFileSync({{JsonSerializer.Serialize(receiptPath)}}, sample.stdout);
            console.error("Logged in using ChatGPT");
            """);

        var before = VisibleWindows();
        uint nodeFlags = 0;
        string? legacyDetachReceipt = null;
        var adapter = new ProviderConnectionStatusAdapters(directory, async (request, token) =>
        {
            var isShell = request.FileName == WorkerShell.Executable;
            if (isShell)
            {
                var command = request.Arguments[^1];
                const string oldInvocation = "& $launcher login status";
                if (command.Contains(oldInvocation, StringComparison.Ordinal))
                {
                    // This injector runs only when the Tester restores the old adapter. Intercept the
                    // local Process.Start lock so pwsh has prepared its native call before detaching.
                    command = command.Replace(oldInvocation, DetachPowerShellBeforeNode + "\n" + oldInvocation,
                        StringComparison.Ordinal);
                }

                var setup = $$"""
                    $env:PATH = '{{(directory + ";" + Path.GetDirectoryName(node)).Replace("'", "''", StringComparison.Ordinal)}}'
                    if ((Get-Command codex).Path -ne '{{shim.Replace("'", "''", StringComparison.Ordinal)}}') {
                        throw 'Expected the fixture codex.ps1'
                    }
                    """;
                request = request with { Arguments = [.. request.Arguments.SkipLast(1), setup + "\n" + command] };
            }
            else if (!request.FileName.Equals(node, StringComparison.OrdinalIgnoreCase) ||
                     !request.Arguments.SequenceEqual([script, "login", "status"]))
            {
                throw new InvalidOperationException("The probe did not select the fixture Node command.");
            }

            var result = await WorkerProcessRunner.RunBoundedDirectAsync(request,
                ProviderConnectionStatusAdapters.MaximumCaptureBytes, token, TimeProvider.System, process =>
                {
                    if (!isShell) nodeFlags = process.EffectiveCreationFlags;
                    return Task.CompletedTask;
                }, null);
            if (isShell) legacyDetachReceipt = result.StandardError;
            return result;
        });

        var observation = await adapter.CheckAsync(WorkerProfileCatalog.Default().GetRequired("codex-cli"));
        if (!File.Exists(receiptPath))
            throw new InvalidOperationException($"Node did not report its console: {observation.Result}. {legacyDetachReceipt}");

        using var sample = JsonDocument.Parse(File.ReadAllText(receiptPath));
        var ownedWindows = sample.RootElement.GetProperty("windows").Deserialize<long[]>()!;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            consoleWindow = sample.RootElement.GetProperty("consoleWindow").GetInt64(),
            consoleVisible = sample.RootElement.GetProperty("consoleVisible").GetBoolean(),
            newOwnedWindows = ownedWindows.Except(before.Keys).ToArray(),
            nodeFlags,
            legacyDetachReceipt,
            result = observation.Result.ToString()
        }));
        return 0;
    }

    internal static int ObserveNode(string processId)
    {
        var pid = int.Parse(processId, CultureInfo.InvariantCulture);
        var output = Console.Out;
        if (!FreeConsole())
            throw new InvalidOperationException("Unable to free the console observer's own console.");
        const int noConsole = 6; // ERROR_INVALID_HANDLE
        if (!AttachConsole(pid) && Marshal.GetLastWin32Error() != noConsole)
            throw new InvalidOperationException($"Could not inspect the live Node console for PID {pid}.");

        var handle = GetConsoleWindow();
        var hosts = WindowsNativeProcessInspection.ReadByNames(["conhost", "OpenConsole"]);
        if (hosts.Failure is { } failure)
            throw new InvalidOperationException($"Could not enumerate Node console hosts: {failure}.");
        var owners = hosts.Records.Values
            .Where(record => record.ParentProcessId == pid).Select(record => record.ProcessId).ToHashSet();
        owners.Add(pid);
        var windows = VisibleWindows().Where(pair => owners.Contains(pair.Value)).Select(pair => pair.Key).ToArray();
        output.WriteLine(JsonSerializer.Serialize(new
        {
            consoleWindow = handle.ToInt64(),
            consoleVisible = handle != IntPtr.Zero && IsWindowVisible(handle),
            windows
        }));
        return 0;
    }

    private static Dictionary<long, int> VisibleWindows()
    {
        var windows = new Dictionary<long, int>();
        if (!EnumWindows((handle, _) =>
        {
            if (IsWindowVisible(handle))
            {
                GetWindowThreadProcessId(handle, out var pid);
                windows[handle.ToInt64()] = pid;
            }
            return true;
        }, IntPtr.Zero))
            throw new InvalidOperationException("Could not enumerate visible top-level windows.");
        return windows;
    }

    private const string DetachPowerShellBeforeNode = """
        Add-Type -TypeDefinition @'
        using System;
        using System.Diagnostics;
        using System.Reflection;
        using System.Runtime.InteropServices;
        using System.Threading;
        using System.Threading.Tasks;

        public static class FixtureConsoleGate
        {
            [DllImport("kernel32.dll")]
            private static extern bool FreeConsole();
            [DllImport("kernel32.dll")]
            private static extern uint GetConsoleProcessList(int[] pids, uint size);

            public static void Arm()
            {
                var gate = typeof(Process).GetField("s_createProcessLock", BindingFlags.Static | BindingFlags.NonPublic)
                    .GetValue(null);
                var ready = new TaskCompletionSource<bool>();
                new Thread(() =>
                {
                    lock (gate)
                    {
                        long before = Monitor.LockContentionCount;
                        ready.SetResult(true);
                        if (!SpinWait.SpinUntil(() => Monitor.LockContentionCount > before, TimeSpan.FromSeconds(4)) ||
                            !FreeConsole() || GetConsoleProcessList(new int[1], 1) != 0)
                            Environment.FailFast("Could not detach PowerShell at the Node creation gate.");
                        Console.Error.WriteLine("PowerShell console freed before Node creation.");
                    }
                }) { IsBackground = true }.Start();
                if (!ready.Task.Wait(TimeSpan.FromSeconds(4)))
                    throw new TimeoutException("PowerShell did not arm the Node creation gate.");
            }
        }
        '@
        [FixtureConsoleGate]::Arm()
        """;

    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr data);

    [DllImport("kernel32.dll")] private static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(int processId);
    [DllImport("kernel32.dll")] private static extern uint GetConsoleProcessList([Out] int[] processList, uint size);
    [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
}
