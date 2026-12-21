using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

internal static class LaunchStrategyBenchmark
{
    private const string HelperName = "Mcg.AgentOrchestrator.LaunchBenchmarkHelper";
    private const int MeasuredLaunches = 512;
    internal const int SmokeLaunches = 8;
    private const double RequiredRatio = 1.5;
    private static readonly int[] Widths = [1, 2, 4, 8];
    private static readonly Strategy[] Strategies = Enum.GetValues<Strategy>();
    private static readonly Workload[] Workloads = Enum.GetValues<Workload>();

    internal enum Strategy { CurrentLock, SharedParentHelper, PerWorkerParentHelper, CreatorProcesses }
    internal enum Workload { SmallExe, Git }
    internal sealed record Launch(string Expected, LaunchBenchmarkNative.Result Result);

    internal sealed record Cell(Strategy Strategy, Workload Workload, int Width, Launch[] Returns, double ElapsedSeconds)
    {
        internal double ReturnsPerSecond => Returns.Length / ElapsedSeconds;

        internal double CreatePercentileMs(double percentile)
        {
            var ticks = Returns.Select(x => x.Result.CreateTicks).Order().ToArray();
            return ticks[(int)Math.Ceiling(percentile * ticks.Length) - 1] * 1000.0 / Stopwatch.Frequency;
        }
    }

    internal static IReadOnlyList<Cell> Run(Strategy strategy) => Run([strategy], SmokeLaunches, warmUp: false);

    // Called by the helper's standalone measure command.
    public static void WriteReceipt(string path, string commit)
    {
        var cells = Run(Strategies, MeasuredLaunches, warmUp: true);
        var baselines = cells.Where(x => x.Strategy == Strategy.CurrentLock && x.Width == 4)
            .ToDictionary(x => x.Workload, x => x.ReturnsPerSecond);
        var ratios = cells.Where(x => x.Strategy != Strategy.CurrentLock && x.Width == 4)
            .Select(x => new { strategy = Name(x.Strategy), workload = Name(x.Workload),
                ratio = x.ReturnsPerSecond / baselines[x.Workload] })
            .ToArray();
        var proceed = ratios.GroupBy(x => x.strategy).Any(group => group.All(x => x.ratio >= RequiredRatio));
        var receipt = new
        {
            schemaVersion = 1,
            measuredAtUtc = DateTimeOffset.UtcNow,
            commit,
            host = new
            {
                logicalCores = Environment.ProcessorCount,
                osDescription = RuntimeInformation.OSDescription,
                processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
                conditions = "Standalone benchmark with dedicated launch workers and discarded warm-up cells. Other host activity was not controlled."
            },
            launchesPerCell = MeasuredLaunches,
            smokeLaunchesPerCell = SmokeLaunches,
            widths = Widths,
            strategies = Strategies.Select(Name),
            workloads = Workloads.Select(Name),
            cellOrder = "Width, strategy, workload. Warm-up runs at width 1 with eight launches per strategy and workload.",
            cells = cells.Select(x => new
            {
                strategy = Name(x.Strategy),
                workload = Name(x.Workload),
                width = x.Width,
                launches = MeasuredLaunches,
                completed = x.Returns.Length,
                elapsedSeconds = x.ElapsedSeconds,
                returnsPerSecond = x.ReturnsPerSecond,
                createP50Ms = x.CreatePercentileMs(0.50),
                createP95Ms = x.CreatePercentileMs(0.95)
            }),
            decisionRule = "Proceed if one alternative reaches at least 1.5 times current-lock returns per second on both workloads at width 4.",
            width4Ratios = ratios,
            decision = proceed ? "proceed" : "stop",
            conclusion = proceed
                ? "At least one strategy clears the width-4 bar for both workloads."
                : "Treat the remaining limit as inside Windows for this decision and redirect to launch-count reduction (backlog item 6a44cf84)."
        };
        File.WriteAllText(path, JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    private static string Name(Strategy strategy) => strategy switch
    {
        Strategy.CurrentLock => "current-lock",
        Strategy.SharedParentHelper => "shared-parent-helper",
        Strategy.PerWorkerParentHelper => "per-worker-parent-helper",
        Strategy.CreatorProcesses => "creator-processes",
        _ => throw new ArgumentOutOfRangeException(nameof(strategy))
    };

    private static string Name(Workload workload) => workload == Workload.SmallExe ? "small-exe" : "git";

    private static IReadOnlyList<Cell> Run(Strategy[] strategies, int count, bool warmUp)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Launch benchmark requires Windows.");
        var files = new[] { HelperName + ".exe", HelperName + ".dll", HelperName + ".runtimeconfig.json" };
        var directory = FixtureProbeLocator.FindDirectory(typeof(LaunchStrategyBenchmark), HelperName, files)
            ?? throw new FileNotFoundException("Launch benchmark helper was not built. Searched: "
                + string.Join(", ", FixtureProbeLocator.TriedPaths(typeof(LaunchStrategyBenchmark), HelperName, files)));
        var helper = Path.Combine(directory, files[0]);
        var git = HandleListProcessLauncher.ResolveApplication("git");
        if (!File.Exists(git)) throw new FileNotFoundException("Launch benchmark requires git on PATH.", git);

        if (warmUp)
            foreach (var strategy in strategies)
            foreach (var workload in Workloads)
                _ = RunCell(strategy, workload, 1, SmokeLaunches, helper, git);

        var cells = new List<Cell>();
        foreach (var width in Widths)
        foreach (var strategy in strategies)
        foreach (var workload in Workloads)
            cells.Add(RunCell(strategy, workload, width, count, helper, git));
        return cells;
    }

    private static Cell RunCell(Strategy strategy, Workload workload, int width, int count, string helper, string git)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var cancellation = deadline.Token;
        using var job = strategy == Strategy.CurrentLock
            ? null : OwnedProcessGroup.WindowsJob.CreateKillOnCloseJob(allowBreakaway: false);
        var controllers = new List<Controller>();
        var context = $"{Name(strategy)}/{Name(workload)}/width-{width}";
        var returns = new Launch[count];
        var sampleId = Guid.NewGuid().ToString("N")[..8];
        var start = 0L;
        using var barrier = new Barrier(width + 1, _ => start = Stopwatch.GetTimestamp());
        var workers = new List<Task>();
        try
        {
            var controllerCount = strategy switch
            {
                Strategy.CurrentLock => 0,
                Strategy.SharedParentHelper => 1,
                _ => width
            };
            for (var index = 0; index < controllerCount; index++)
            {
                var controller = new Controller(helper, strategy == Strategy.CreatorProcesses ? "creator" : "parent", job!);
                controllers.Add(controller);
                controller.WaitForReady(cancellation);
            }

            for (var worker = 0; worker < width; worker++)
            {
                var workerIndex = worker;
                var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var thread = new Thread(() =>
                {
                    try
                    {
                        barrier.SignalAndWait(cancellation);
                        for (var index = workerIndex; index < count; index += width)
                        {
                            var token = $"lsb-{(int)strategy}-{(int)workload}-w{width}-t{workerIndex}-{index:D4}-{sampleId}";
                            var (info, expected) = BuildRequest(helper, git, workload, token);
                            LaunchBenchmarkNative.Result result;
                            try
                            {
                                result = strategy switch
                                {
                                    Strategy.CurrentLock => RunCurrent(info, cancellation),
                                    Strategy.CreatorProcesses => controllers[workerIndex].RunCreator(ToNative(info), cancellation),
                                    Strategy.SharedParentHelper => LaunchBenchmarkNative.Run(ToNative(info), controllers[0].Process.SafeHandle, cancellation),
                                    Strategy.PerWorkerParentHelper => LaunchBenchmarkNative.Run(ToNative(info), controllers[workerIndex].Process.SafeHandle, cancellation),
                                    _ => throw new ArgumentOutOfRangeException(nameof(strategy))
                                };
                            }
                            catch (Exception error) when (error is not OperationCanceledException)
                            {
                                throw new InvalidOperationException($"{context} launch {token} failed. {error.Message}", error);
                            }
                            returns[index] = new(expected, result);
                        }
                        completed.SetResult();
                    }
                    catch (Exception error) { completed.SetException(error); }
                }) { IsBackground = true, Name = $"Launch benchmark worker {workerIndex}" };
                thread.Start();
                workers.Add(completed.Task);
            }
            barrier.SignalAndWait(cancellation);
            Task.WhenAll(workers).GetAwaiter().GetResult();
            var elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
            foreach (var controller in controllers) controller.Finish(cancellation);
            foreach (var launch in returns)
                if (!OutputMatches(launch))
                    throw new InvalidDataException($"{context} expected {launch.Expected}, got exit {launch.Result.ExitCode}, "
                        + $"stdout {JsonSerializer.Serialize(launch.Result.Stdout)}, stderr {JsonSerializer.Serialize(launch.Result.Stderr)}.");
            return new(strategy, workload, width, returns, elapsed);
        }
        catch (OperationCanceledException error) when (cancellation.IsCancellationRequested)
        {
            throw new TimeoutException($"{context} never completed controller readiness, child exit or redirected output.", error);
        }
        finally
        {
            deadline.Cancel();
            // Kill the controller tree before disposing readers so blocked streams can reach EOF.
            job?.Dispose();
            try { Task.WhenAll(workers).GetAwaiter().GetResult(); }
            catch (Exception) { } // Any worker error has already been reported by the measured phase.
            foreach (var controller in controllers) controller.Dispose();
        }
    }

    internal static bool OutputMatches(Launch launch) =>
        launch.Result.ExitCode == 0 && launch.Result.Stderr.Length == 0
        && launch.Result.Stdout.Replace("\r\n", "\n", StringComparison.Ordinal) == launch.Expected + "\n";

    private static (ProcessStartInfo Info, string Expected) BuildRequest(
        string helper, string git, Workload workload, string token)
    {
        var smallExe = workload == Workload.SmallExe;
        var expected = smallExe ? token : "refs/heads/" + token;
        var info = StartInfo(smallExe ? helper : git, Path.GetDirectoryName(helper)!);
        string[] arguments = smallExe ? ["echo", expected] : ["check-ref-format", "--normalize", expected];
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return (info, expected);
    }

    private static ProcessStartInfo StartInfo(string application, string directory) => new(application)
    {
        WorkingDirectory = directory,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8
    };

    private static LaunchBenchmarkNative.Request ToNative(ProcessStartInfo info) =>
        new(info.FileName, HandleListProcessLauncher.CommandLine(info),
            HandleListProcessLauncher.EnvironmentBlock(info.Environment), info.WorkingDirectory);

    private static LaunchBenchmarkNative.Result RunCurrent(ProcessStartInfo info, CancellationToken cancellation)
    {
        using var capture = LaunchLockTelemetry.BeginCapture();
        using var process = HandleListProcessLauncher.Start(info);
        try
        {
            var (stdout, stderr) = LaunchBenchmarkNative.ReadOutput(process.StandardOutput, process.StandardError, cancellation);
            process.WaitForExitAsync(cancellation).GetAwaiter().GetResult();
            return new(capture.Samples.Single().CreateTicks, process.ExitCode, stdout, stderr);
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
    }

    private sealed class Controller : IDisposable
    {
        private readonly Task<string> stderr;
        internal HandleListLaunchedProcess Process { get; }

        internal Controller(string helper, string mode, SafeFileHandle job)
        {
            var info = StartInfo(helper, Path.GetDirectoryName(helper)!);
            info.ArgumentList.Add(mode);
            info.RedirectStandardInput = true;
            info.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            Process = HandleListProcessLauncher.Start(info, job: job);
            stderr = Process.StandardError.ReadToEndAsync();
        }

        internal void WaitForReady(CancellationToken cancellation)
        {
            if (ReadLine(cancellation) != "ready")
                throw new InvalidDataException("Launch controller sent an invalid readiness response.");
        }

        internal LaunchBenchmarkNative.Result RunCreator(LaunchBenchmarkNative.Request request, CancellationToken cancellation)
        {
            Process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), cancellation)
                .WaitAsync(cancellation).GetAwaiter().GetResult();
            return JsonSerializer.Deserialize<LaunchBenchmarkNative.Result>(ReadLine(cancellation))
                ?? throw new InvalidDataException("Creator returned an empty launch result.");
        }

        private string ReadLine(CancellationToken cancellation) =>
            Process.StandardOutput.ReadLineAsync(cancellation).AsTask().WaitAsync(cancellation).GetAwaiter().GetResult()
                ?? throw new EndOfStreamException("Launch controller closed stdout. " + ReadError(cancellation));

        private string ReadError(CancellationToken cancellation) =>
            stderr.WaitAsync(cancellation).GetAwaiter().GetResult();

        internal void Finish(CancellationToken cancellation)
        {
            Process.StandardInput.Dispose();
            Process.WaitForExitAsync(cancellation).GetAwaiter().GetResult();
            var error = ReadError(cancellation);
            if (Process.ExitCode != 0 || error.Length != 0)
                throw new InvalidOperationException($"Launch controller exited with {Process.ExitCode}. {error}");
        }

        public void Dispose() => Process.Dispose();
    }
}
