using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection("IsolatedProcessSpawningShardD")]
public sealed class ProcessTreeGuiSuppressionTestsBelowNormalInheritance
{
    [Fact]
    public async Task OwnedGrandchildInheritsBelowNormalWhileUnchangedLaunchInheritsHostClass()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var host = Process.GetCurrentProcess();
        var hostClass = host.PriorityClass;
        await CheckInheritance(lowerPriority: true, ExpectedLoweredClass(hostClass));
        await CheckInheritance(lowerPriority: false, hostClass);
    }

    internal static ProcessPriorityClass ExpectedLoweredClass(ProcessPriorityClass hostClass) =>
        hostClass == ProcessPriorityClass.Idle ? ProcessPriorityClass.Idle : ProcessPriorityClass.BelowNormal;

    [Theory]
    [InlineData(ProcessPriorityClass.Normal, ProcessPriorityClass.BelowNormal)]
    [InlineData(ProcessPriorityClass.AboveNormal, ProcessPriorityClass.BelowNormal)]
    [InlineData(ProcessPriorityClass.High, ProcessPriorityClass.BelowNormal)]
    [InlineData(ProcessPriorityClass.BelowNormal, ProcessPriorityClass.BelowNormal)]
    [InlineData(ProcessPriorityClass.Idle, ProcessPriorityClass.Idle)]
    public void LoweredLaunchExpectationFollowsHostClass(ProcessPriorityClass hostClass, ProcessPriorityClass expectedClass)
    {
        var result = ExpectedLoweredClass(hostClass);
        if (hostClass == ProcessPriorityClass.Normal)
        {
            Assert.NotEqual(ProcessPriorityClass.Normal, result);
        }

        Assert.Equal(expectedClass, result);
    }

    [Fact]
    public async Task ReadinessWaitFailsAtOnceWhenProbeExitsWithoutPublishing()
    {
        if (!OperatingSystem.IsWindows()) return;

        var directory = Directory.CreateTempSubdirectory("mcg-no-priority-");
        try
        {
            var receiptPath = Path.Combine(directory.FullName, "priority.json");
            // ConsoleIoProbe's stdin mode exits cleanly without writing a priority receipt.
            using var probe = StartProbe("--repeat", "0");
            try
            {
                var readiness = WaitForProbeReadinessAsync(probe, receiptPath);
                probe.StandardInput.WriteLine("negative-control");
                probe.StandardInput.Close();
                var error = await Assert.ThrowsAsync<Xunit.Sdk.XunitException>(() => readiness);
                Assert.Contains("exit=True exitCode=0", error.Message);
                Assert.Contains("STDIN:negative-control", error.Message);
                Assert.Contains("EMARK:after", error.Message);
            }
            finally
            {
                if (!probe.HasExited) probe.Kill(entireProcessTree: true);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ProbeFailureFormatter_NamesEarlyExitCodeAndStderr()
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = ProcessTreeGuiSuppressionTestsProcessErrorMode.CreateRoot();
        HandleListLaunchedProcess? child = null;
        try
        {
            child = HandleListProcessLauncher.Start(ProcessTreeGuiSuppressionTestsHandleListSupport.Probe(root, "exit"));
            var message = ProcessTreeGuiSuppressionTestsHandleListSupport.DescribeProbeChild(child);
            Assert.Contains("0x00000003", message);
            Assert.Contains("(3)", message);
            Assert.Contains("probe-error", message);
            Assert.Contains("0xE0434352", ProcessTreeGuiSuppressionTestsHandleListSupport.FormatProbeExit(-532462766, "crash"));
        }
        finally
        {
            ProcessTreeGuiSuppressionTestsHandleListSupport.Stop(child);
            Directory.Delete(root, true);
        }
    }

    private static Process StartProbe(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(ResolveProbeAssembly());
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        ProcessTreeGuiSuppressionTestsProcessErrorMode.PinDotnetHost(startInfo.Environment);
        ProcessTreeGuiSuppressionTestsProcessErrorMode.AssertPinnedHost(startInfo);
        return ProcessTreeGuiSuppression.Start(startInfo)
            ?? throw new InvalidOperationException("The priority probe did not start.");
    }

    private static async Task WaitForProbeReadinessAsync(Process probe, string receiptPath)
    {
        var stdout = probe.StandardOutput.ReadToEndAsync();
        var stderr = probe.StandardError.ReadToEndAsync();
        // Like RealProcessShardProbe's ShardProbeSynchronization.WaitForSignalAsync, watch the
        // atomic move into place and check for publication after subscribing.
        using var watcher = new FileSystemWatcher(Path.GetDirectoryName(receiptPath)!, Path.GetFileName(receiptPath));
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Created += (_, _) => published.TrySetResult();
        watcher.Renamed += (_, _) => published.TrySetResult();
        watcher.Error += (_, error) => published.TrySetException(error.GetException());
        watcher.EnableRaisingEvents = true;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var exit = probe.WaitForExitAsync(cancellation.Token);
        try
        {
            if (File.Exists(receiptPath)) return;
            var winner = await TestHangGuard.WaitAsync(Task.WhenAny(published.Task, exit),
                $"Priority probe pid={probe.Id} readiness or exit");
            await winner;
            if (File.Exists(receiptPath)) return;

            var output = await TestHangGuard.WaitAsync(stdout, "Priority probe stdout");
            var errors = await TestHangGuard.WaitAsync(stderr, "Priority probe stderr");
            throw new Xunit.Sdk.XunitException(
                $"Priority probe did not publish readiness. exit={probe.HasExited} exitCode={probe.ExitCode} stdout={output} stderr={errors}");
        }
        finally
        {
            await cancellation.CancelAsync();
        }
    }

    private static async Task CheckInheritance(bool lowerPriority, ProcessPriorityClass expectedClass)
    {
        var directory = Path.Combine(Path.GetTempPath(), "mcg-priority-probe", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(directory);
        Process? parent = null;
        Process? grandchild = null;
        try
        {
            var receiptPath = Path.Combine(directory, "priority.json");
            parent = StartProbe("--priority-grandchild", lowerPriority.ToString(), receiptPath);
            await WaitForProbeReadinessAsync(parent, receiptPath);
            using var document = JsonDocument.Parse(File.ReadAllText(receiptPath));
            var receipt = document.RootElement;
            grandchild = Process.GetProcessById(receipt.GetProperty("GrandchildPid").GetInt32());
            Assert.Equal(expectedClass.ToString(), receipt.GetProperty("ParentClass").GetString());
            Assert.Equal(expectedClass.ToString(), receipt.GetProperty("GrandchildClass").GetString());
            Assert.Equal(expectedClass, grandchild.PriorityClass);

            parent.StandardInput.Close();
            await TestHangGuard.WaitAsync(parent.WaitForExitAsync(TestContext.Current.CancellationToken), "Priority probe exit");
            Assert.Equal(0, parent.ExitCode);
        }
        finally
        {
            if (parent is not null)
            {
                try { parent.StandardInput.Close(); } catch { }
                try { if (!parent.HasExited) parent.Kill(entireProcessTree: true); } catch { }
                parent.Dispose();
            }
            if (grandchild is not null)
            {
                try { if (!grandchild.HasExited) grandchild.Kill(entireProcessTree: true); } catch { }
                grandchild.Dispose();
            }
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private static string ResolveProbeAssembly()
    {
        const string name = "Mcg.AgentOrchestrator.ConsoleIoProbe.dll";
        var outputDirectory = new DirectoryInfo(Path.GetDirectoryName(typeof(ProcessTreeGuiSuppressionTestsBelowNormalInheritance).Assembly.Location)!);
        var parent = outputDirectory.Parent;
        var candidates = new List<string> { Path.Combine(outputDirectory.FullName, name) };
        if (parent?.Parent?.Parent is { } projectDirectory)
        {
            candidates.Add(Path.Combine(projectDirectory.FullName, "Fixtures", "ConsoleIoProbe", "bin",
                parent.Name, outputDirectory.Name, name));
        }
        if (parent?.Parent is { } artifactsDirectory)
        {
            candidates.Add(Path.Combine(artifactsDirectory.FullName, "Mcg.AgentOrchestrator.ConsoleIoProbe",
                outputDirectory.Name, name));
        }
        var probe = candidates.FirstOrDefault(File.Exists);
        if (probe is not null) return probe;
        if (FixtureProbeLocator.FindDirectory(typeof(ProcessTreeGuiSuppressionTestsBelowNormalInheritance),
            "Mcg.AgentOrchestrator.ConsoleIoProbe", name) is { } directory)
            return Path.Combine(directory, name);
        throw new FileNotFoundException($"Console I/O probe was not built: {string.Join("; ", candidates)}. Locator tried: {string.Join("; ", FixtureProbeLocator.TriedPaths(typeof(ProcessTreeGuiSuppressionTestsBelowNormalInheritance), "Mcg.AgentOrchestrator.ConsoleIoProbe", name))}");
    }
}
