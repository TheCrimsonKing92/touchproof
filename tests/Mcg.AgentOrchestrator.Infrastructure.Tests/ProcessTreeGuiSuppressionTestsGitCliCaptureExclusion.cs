using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Mcg.AgentOrchestrator.Infrastructure;
using Support = ProcessTreeGuiSuppressionTestsHandleListSupport;

// The shared-policy native.out failures point to a child from another collection in the same test host
// when this class ran in parallel, most recently in IsolatedProcessSpawningShardE. A Process.Start
// without a handle list in the unlocked disk-capture window inherits both capture handles and keeps
// them open until that child exits. The ConsoleIoProbe control reproduces this overlap.
// The serial ProcessSpawning collection prevents other collections from running alongside this class.
[Xunit.Collection(TestCollections.ProcessSpawning)]
[Xunit.Trait("Isolation", "ProcessSpawningSerialized")]
public sealed class ProcessTreeGuiSuppressionTestsGitCliCaptureExclusion(ITestOutputHelper testOutput)
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Xunit.Theory(Skip = "Requires Windows inheritable capture handles.", SkipUnless = nameof(IsWindows))]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void NativeCapture_ConcurrentGitChildrenCannotRetainCapture(bool sharedPolicy)
    {
        // The bypass case is the negative control: the same live git commands retain the file.
        const int count = 3;
        var probeCommand = HoldProbeCommand();
        var root = ProcessTreeGuiSuppressionTestsProcessErrorMode.CreateRoot();
        var output = Path.Combine(root, "native.out");
        var error = Path.Combine(root, "native.err");
        var key = $"Local\\mcg-capture-{Guid.NewGuid():N}";
        var releaseName = key + "-release";
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, releaseName);
        using var attempts = new CountdownEvent(count);
        using var launched = new CountdownEvent(count);
        var ready = Enumerable.Range(0, count).Select(i =>
            new EventWaitHandle(false, EventResetMode.ManualReset, key + $"-ready-{i}")).ToArray();
        var children = new Process?[count];
        var results = new string?[count];
        var failures = new ConcurrentQueue<Exception>();
        var threads = Enumerable.Range(0, count).Select(index => new Thread(() =>
        {
            var previousObserver = GitCli.StartInfoObserver;
            try
            {
                GitCli.StartInfoObserver = start => Support.PinEnvironment(start, root);
                var alias = "!" + string.Join(" ", probeCommand.Select(path => ShellQuote(path.Replace('\\', '/')))) +
                    " --hold-for-event " + ShellQuote(key + $"-ready-{index}") + " " + ShellQuote(releaseName);
                string[] args = ["-c", "alias.mcg-capture-hold=" + alias, "mcg-capture-hold"];
                if (sharedPolicy)
                {
                    var result = GitCli.RunExecutable("git", root, 600_000, args, null,
                        null, child =>
                        {
                            children[index] = child.AttachProcess();
                            launched.Signal();
                            attempts.Signal();
                        });
                    results[index] = $"exit code={result.ExitCode}; stderr={result.Error}";
                    Assert.True(result.Succeeded, result.Error);
                }
                else
                {
                    // Deliberately bypass the policy to prove the exclusive-open oracle detects capture.
                    var result = InfrastructureTestSupport.RunGitProbe(root, args, startProcess: child =>
                    {
                        ProcessTreeGuiSuppressionTestsProcessErrorMode.PinEnvironment(child.StartInfo, root);
                        GitCli.ApplyLaunchSettings(child.StartInfo, readCommand: true);
                        var didStart = child.Start();
                        if (didStart)
                        {
                            children[index] = child;
                            launched.Signal();
                            attempts.Signal();
                        }
                        return didStart;
                    });
                    results[index] = $"exit code={result.ExitCode}; stderr={result.StandardError}";
                    Assert.True(result.Succeeded, result.ToString());
                }
            }
            catch (Exception ex) { failures.Enqueue(ex); }
            finally { GitCli.StartInfoObserver = previousObserver; }
        }) { IsBackground = true }).ToArray();
        var started = false;
        try
        {
            var nativeStart = ProcessTreeGuiSuppressionTestsProcessErrorMode.ExitCommand();
            ProcessTreeGuiSuppressionTestsProcessErrorMode.PinEnvironment(nativeStart, root);
            using (var native = OwnedProcessGroup.StartSuspendedWithFileCapture(
                nativeStart, output, error,
                inheritableWindowObserver: () =>
                {
                    foreach (var thread in threads) thread.Start();
                    started = true;
                    Assert.True(attempts.Wait(TimeSpan.FromSeconds(60)),
                        "Git attempts did not reach the native inheritable-handle window.");
                    if (sharedPolicy)
                        Assert.Equal(0, launched.CurrentCount); // Handle-list git launches finish creation inside the capture window.
                }))
            {
                native.Resume();
                Assert.True(native.WaitForOwnedExit(TimeSpan.FromSeconds(60)), "Native capture child did not exit.");
            }

            Assert.True(launched.Wait(TimeSpan.FromSeconds(60)), "Git children did not start after the window closed.");
            for (var index = 0; index < ready.Length; index++)
            {
                Assert.True(ready[index].WaitOne(TimeSpan.FromSeconds(60)),
                    $"Git alias probe {index} did not signal readiness. Command: {string.Join(" ", probeCommand)}. {ReadinessStatus(index)}");
            }

            string ReadinessStatus(int index)
            {
                // The launch thread owns the Git result and drains the alias's stderr.
                var finished = !threads[index].IsAlive;
                return (finished ? results[index] : "Git still running; exit code and stderr pending.") +
                    Environment.NewLine + string.Join(Environment.NewLine, failures);
            }
            Assert.Empty(failures);
            foreach (var child in children)
            {
                Assert.NotNull(child);
                Assert.False(child.HasExited, "Git child must still be alive during the exclusive-open check.");
            }
            foreach (var path in new[] { output, error })
            {
                var (holderPids, diagnostic) = ObserveCaptureHolders(path, $"sharedPolicy={sharedPolicy}");
                if (sharedPolicy)
                {
                    Assert.True(holderPids.Length == 0, diagnostic);
                    using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    Assert.True(exclusive.CanRead);
                }
                else
                {
                    Assert.All(children, child =>
                    {
                        var pid = child!.Id;
                        Assert.True(holderPids.Contains(pid), $"{diagnostic}; expected git pid={pid}");
                    });
                    Assert.Throws<IOException>(() =>
                    {
                        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    });
                }
            }
            Assert.All(children, child =>
                Assert.False(child!.HasExited, "Git child exited before the exclusive-open checks finished."));
        }
        finally
        {
            release.Set();
            if (started)
            {
                foreach (var thread in threads)
                {
                    Assert.True(thread.Join(TimeSpan.FromSeconds(60)) || KillChildrenAndJoin(thread),
                        "Git launch thread did not finish after release/cleanup.");
                }

                bool KillChildrenAndJoin(Thread thread)
                {
                    // Exact children captured at creation are the only permitted cleanup targets.
                    foreach (var child in children)
                    {
                        try { if (child is not null && !child.HasExited) child.Kill(entireProcessTree: true); }
                        catch (InvalidOperationException) { }
                    }
                    return thread.Join(TimeSpan.FromSeconds(60));
                }
            }
            foreach (var signal in ready) signal.Dispose();
            Directory.Delete(root, recursive: true);
        }
        Assert.Empty(failures);
    }

    [Xunit.Fact(Skip = "Requires Windows inheritable capture handles.", SkipUnless = nameof(IsWindows))]
    public async Task NativeCapture_UnrelatedLaunchInsideWindowHoldsCaptureUntilItExits()
    {
        var timeout = TimeSpan.FromSeconds(60);
        var key = $"Local\\mcg-capture-control-{Guid.NewGuid():N}";
        var insideReadyName = key + "-inside-ready";
        var insideReleaseName = key + "-inside-release";
        var afterReadyName = key + "-after-ready";
        var afterReleaseName = key + "-after-release";
        using var insideReady = new EventWaitHandle(false, EventResetMode.ManualReset, insideReadyName);
        using var insideRelease = new EventWaitHandle(false, EventResetMode.ManualReset, insideReleaseName);
        using var afterReady = new EventWaitHandle(false, EventResetMode.ManualReset, afterReadyName);
        using var afterRelease = new EventWaitHandle(false, EventResetMode.ManualReset, afterReleaseName);
        var probeCommand = HoldProbeCommand();
        var root = ProcessTreeGuiSuppressionTestsProcessErrorMode.CreateRoot();
        var output = Path.Combine(root, "native.out");
        var error = Path.Combine(root, "native.err");
        string[] paths = [output, error];
        Process? inside = null;
        Process? after = null;
        var stderr = new Dictionary<Process, Task<string>>();

        Process StartHoldProbe(string readyName, string releaseName)
        {
            var start = new ProcessStartInfo(probeCommand[0])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = root,
                RedirectStandardError = true
            };
            foreach (var argument in probeCommand.Skip(1)) start.ArgumentList.Add(argument);
            start.ArgumentList.Add("--hold-for-event");
            start.ArgumentList.Add(readyName);
            start.ArgumentList.Add(releaseName);
            ProcessTreeGuiSuppressionTestsProcessErrorMode.PinEnvironment(start, root);
            var probe = Process.Start(start) ?? throw new InvalidOperationException("Console I/O hold probe did not start.");
            stderr.Add(probe, probe.StandardError.ReadToEndAsync());
            return probe;
        }

        try
        {
            var nativeStart = ProcessTreeGuiSuppressionTestsProcessErrorMode.ExitCommand();
            ProcessTreeGuiSuppressionTestsProcessErrorMode.PinEnvironment(nativeStart, root);
            using (var native = OwnedProcessGroup.StartSuspendedWithFileCapture(
                nativeStart, output, error,
                inheritableWindowObserver: () => inside = StartHoldProbe(insideReadyName, insideReleaseName)))
            {
                native.Resume();
                Assert.True(native.WaitForOwnedExit(timeout), "Native capture child did not exit.");
            }

            after = StartHoldProbe(afterReadyName, afterReleaseName);
            Assert.NotNull(inside);
            await WaitForReady(insideReady, inside, "In-window probe");
            await WaitForReady(afterReady, after, "Probe launched after the window");
            Assert.False(inside.HasExited);
            Assert.False(after.HasExited);
            testOutput.WriteLine($"in-window-probe-pid={inside.Id}; after-window-probe-pid={after.Id}");

            foreach (var path in paths)
            {
                var (holderPids, diagnostic) = ObserveCaptureHolders(path, "both probes ready");
                Assert.True(holderPids.Contains(inside.Id), diagnostic);
                Assert.False(holderPids.Contains(after.Id), diagnostic);
                var sharingViolation = Assert.Throws<IOException>(() =>
                {
                    using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                });
                Assert.Equal(unchecked((int)0x80070020), sharingViolation.HResult);
            }

            insideRelease.Set();
            Assert.True(inside.WaitForExit(timeout), "In-window capture holder did not exit after release.");
            Assert.Equal(0, inside.ExitCode);

            foreach (var path in paths)
            {
                Assert.False(after.HasExited, "The probe launched after the window must still be alive.");
                var (holderPids, diagnostic) = ObserveCaptureHolders(path, "in-window probe exited");
                Assert.True(holderPids.Length == 0, diagnostic);
                using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                Assert.True(exclusive.CanRead);
            }
            Assert.False(after.HasExited, "The probe launched after the window exited before the exclusive-open checks finished.");
            afterRelease.Set();
            Assert.True(after.WaitForExit(timeout), "Probe launched after the window did not exit after release.");
            Assert.Equal(0, after.ExitCode);
        }
        finally
        {
            insideRelease.Set();
            afterRelease.Set();
            Assert.All(new[] { inside, after }, probe =>
            {
                using (probe)
                {
                    if (probe is null || probe.HasExited) return;
                    try { probe.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (probe.HasExited) { }
                    Assert.True(probe.WaitForExit(timeout), $"Console I/O probe {probe.Id} did not exit after cleanup.");
                }
            });
            Directory.Delete(root, recursive: true);
        }

        async Task WaitForReady(EventWaitHandle ready, Process probe, string label)
        {
            var signaled = ready.WaitOne(timeout);
            var status = !signaled && probe.HasExited
                ? $"exit code={probe.ExitCode}; stderr={await stderr[probe].WaitAsync(timeout)}"
                : "still running; exit code and stderr pending";
            Assert.True(signaled, $"{label} did not signal readiness. Command: {string.Join(" ", probeCommand)}; {status}");
        }

    }

    private static string[] HoldProbeCommand()
    {
        var apphost = ProcessTreeGuiSuppressionTestsProcessErrorMode.ProbeExecutable();
        var directory = Path.GetDirectoryName(apphost)!;
        if (!File.Exists(Path.Combine(directory, ".mcg-mtp-closure.json"))) return [apphost];

        // A Low-labelled closure apphost can lose access to the parent's named events.
        // Use the installed host for the same probe assembly and runtime as the test.
        var runtime = RuntimeEnvironment.GetRuntimeDirectory();
        var host = Path.GetFullPath(Path.Combine(runtime, "..", "..", "..", "dotnet.exe"));
        return [host, Path.ChangeExtension(apphost, ".dll")];
    }

    private (int[] Pids, string Diagnostic) ObserveCaptureHolders(string path, string phase)
    {
        var observation = FileHandleHolders.Read(path);
        var diagnostic = $"{phase}; path={path}; capture-holders={observation.Format()}";
        testOutput.WriteLine(diagnostic);
        Assert.True(observation.Failure is null, diagnostic);
        return (observation.Holders.Select(holder => holder.ProcessId).Where(pid => pid != Environment.ProcessId).ToArray(),
            diagnostic);
    }

    private static string ShellQuote(string text) => "'" + text.Replace("'", "'\\''") + "'";
}
