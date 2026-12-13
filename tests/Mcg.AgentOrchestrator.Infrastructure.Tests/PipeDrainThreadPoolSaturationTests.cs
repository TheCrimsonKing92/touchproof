using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

// Serialized: these facts launch probe processes that own their own bounded thread-pool capacity.
[Xunit.Collection("ProcessSpawningProcessLocal")]
[Xunit.Trait("Isolation", "ProcessSpawningProcessLocal")]
public sealed class PipeDrainThreadPoolSaturationTests
{
    [Xunit.Fact(DisplayName = "PipeDrain_reads_to_end_while_pool_dependent_async_read_is_starved")]
    public void PipeDrainReadsToEndWhilePoolDependentAsyncReadIsStarved()
    {
        var result = RunSaturationProbe(PipeDrainSaturationProbeChildTests.DedicatedReaderMode);

        Assert.True(result.ExitCode == 0, result.DescribeFailure());
        Assert.Equal("passed", result.Receipt.Outcome);
        Assert.Equal(PipeDrainSaturationProbeChildTests.DedicatedReaderMode, result.Receipt.Mode);
        Assert.Equal(0, result.Receipt.AvailableWorkersAfterBarrier);
        Assert.False(
            result.Receipt.PoolDependentReadCompletedAfterObservation,
            "Negative control completed within the two-second starvation observation window.");
        Assert.False(
            result.Receipt.PoolWorkItemExecutedDuringObservation,
            "Direct pool-work-item control unexpectedly ran during the starvation observation window.");
        AssertSaturationDiagnostics(result.Receipt);
    }

    [Xunit.Fact(DisplayName = "PipeDrain_reads_to_end_while_pool_dependent_async_read_is_starved_after_prior_pool_growth")]
    public void PipeDrainReadsToEndWhilePoolDependentAsyncReadIsStarvedAfterPriorPoolGrowth()
    {
        // The prior pool growth is established inside the probe process, so the warm-history arm proves
        // independence from shared-runner state instead of depending on the runner's own pool history.
        var result = RunSaturationProbe(PipeDrainSaturationProbeChildTests.WarmedDedicatedReaderMode);

        Assert.True(result.ExitCode == 0, result.DescribeFailure());
        Assert.Equal("passed", result.Receipt.Outcome);
        Assert.Equal(PipeDrainSaturationProbeChildTests.WarmedDedicatedReaderMode, result.Receipt.Mode);
        Assert.True(
            result.Receipt.WarmThreadCountPeak >= result.Receipt.WarmWorkerCount
                && result.Receipt.WarmWorkerCount > 0,
            $"Probe pool did not reach legacy-scale warm history: " +
            $"threadCountBeforeWarm={result.Receipt.ThreadCountBeforeWarm}; " +
            $"warmThreadCountPeak={result.Receipt.WarmThreadCountPeak}; " +
            $"warmWorkerCount={result.Receipt.WarmWorkerCount}.{Environment.NewLine}{result.DescribeFailure()}");
        Assert.True(
            result.Receipt.ThreadCountBefore > result.Receipt.WorkerBound,
            $"Probe pool was no longer grown beyond the bound when capacity was bounded: " +
            $"threadCountBefore={result.Receipt.ThreadCountBefore}; " +
            $"workerBound={result.Receipt.WorkerBound}.{Environment.NewLine}{result.DescribeFailure()}");
        Assert.Equal(0, result.Receipt.AvailableWorkersAfterBarrier);
        Assert.False(
            result.Receipt.PoolDependentReadCompletedAfterObservation,
            "Negative control completed within the two-second starvation observation window.");
        Assert.False(
            result.Receipt.PoolWorkItemExecutedDuringObservation,
            "Direct pool-work-item control unexpectedly ran during the starvation observation window.");
        AssertSaturationDiagnostics(result.Receipt);
    }

    [Xunit.Fact(DisplayName = "PipeDrain_saturation_probe_fails_when_dedicated_reader_is_replaced_by_pool_dependent_reading")]
    public void PipeDrainSaturationProbeFailsWhenDedicatedReaderIsReplacedByPoolDependentReading()
    {
        var result = RunSaturationProbe(PipeDrainSaturationProbeChildTests.PoolDependentReaderMode);

        Assert.True(result.ExitCode != 0, result.DescribeFailure());
        Assert.Equal("failed", result.Receipt.Outcome);
        Assert.Equal(PipeDrainSaturationProbeChildTests.PoolDependentReaderMode, result.Receipt.Mode);
        Assert.Equal(0, result.Receipt.AvailableWorkersAfterBarrier);
        Assert.False(
            result.Receipt.PoolDependentReadCompletedAfterObservation,
            "Pool-dependent substitute completed within the two-second starvation observation window.");
        Assert.False(
            result.Receipt.PoolWorkItemExecutedDuringObservation,
            "Direct pool-work-item control unexpectedly ran during the substitution observation window.");
        Assert.Equal("dedicated-reader-substitution-starved", result.Receipt.FailureKind);
        AssertSaturationDiagnostics(result.Receipt);
    }

    [Xunit.Fact]
    public void PipeDrainReadsToEndAfterPriorPoolGrowthWithHeldPoolWork()
    {
        var result = RunSaturationProbe(PipeDrainSaturationProbeChildTests.WarmedWithHeldPoolWorkMode);

        Assert.True(result.ExitCode == 0, result.DescribeFailure());
        Assert.Equal("passed", result.Receipt.Outcome);
        Assert.Equal(PipeDrainSaturationProbeChildTests.WarmedWithHeldPoolWorkMode, result.Receipt.Mode);
        Assert.True(
            result.Receipt.WarmThreadCountPeak >= result.Receipt.WarmWorkerCount
                && result.Receipt.WarmWorkerCount > 0,
            $"Probe pool did not reach legacy-scale warm history: " +
            $"threadCountBeforeWarm={result.Receipt.ThreadCountBeforeWarm}; " +
            $"warmThreadCountPeak={result.Receipt.WarmThreadCountPeak}; " +
            $"warmWorkerCount={result.Receipt.WarmWorkerCount}.{Environment.NewLine}{result.DescribeFailure()}");
        Assert.True(
            result.Receipt.ThreadCountBefore > result.Receipt.WorkerBound,
            $"Probe pool was no longer grown beyond the bound when capacity was bounded: " +
            $"threadCountBefore={result.Receipt.ThreadCountBefore}; " +
            $"workerBound={result.Receipt.WorkerBound}.{Environment.NewLine}{result.DescribeFailure()}");
        Assert.Equal(0, result.Receipt.AvailableWorkersAfterBarrier);
        Assert.False(
            result.Receipt.PoolDependentReadCompletedAfterObservation,
            "Negative control completed within the two-second starvation observation window.");
        Assert.False(
            result.Receipt.PoolWorkItemExecutedDuringObservation,
            "Direct pool-work-item control unexpectedly ran during the starvation observation window.");
        AssertSaturationDiagnostics(result.Receipt);
    }

    [Xunit.Fact]
    public void HeldWorkerReleasedAfterSample_StillSaturatesAndDrains()
    {
        var result = RunSaturationProbe(PipeDrainSaturationProbeChildTests.HeldWorkerReleasedAfterBarrierSampleMode);

        Assert.True(result.ExitCode == 0, result.DescribeFailure());
        Assert.Equal("passed", result.Receipt.Outcome);
        Assert.Equal(PipeDrainSaturationProbeChildTests.HeldWorkerReleasedAfterBarrierSampleMode, result.Receipt.Mode);
        Assert.True(result.Receipt.HeldWorkerWasHeldAtBarrierSample, result.DescribeFailure());
        Assert.True(result.Receipt.HeldWorkerReleasedAfterBarrierSample, result.DescribeFailure());
        Assert.True(result.Receipt.AvailableWorkersAfterHeldRelease > result.Receipt.BarrierCount,
            result.DescribeFailure());
        Assert.True(result.Receipt.BarrierCount < result.Receipt.WorkerBound, result.DescribeFailure());
        Assert.Equal(0, result.Receipt.AvailableWorkersAfterBarrier);
        Assert.True(result.Receipt.DedicatedReaderCompleted, result.DescribeFailure());
        Assert.False(result.Receipt.PoolDependentReadCompletedAfterObservation, result.DescribeFailure());
        Assert.False(result.Receipt.PoolWorkItemExecutedDuringObservation, result.DescribeFailure());
        AssertSaturationDiagnostics(result.Receipt);
    }

    [Xunit.Fact]
    public void SaturationNeverReached_FailsWithTerminalDiagnostics()
    {
        var result = RunSaturationProbe(PipeDrainSaturationProbeChildTests.SaturationNeverReachedMode);

        Assert.True(result.ExitCode != 0, result.DescribeFailure());
        Assert.Equal("failed", result.Receipt.Outcome);
        Assert.Equal(PipeDrainSaturationProbeChildTests.SaturationNeverReachedMode, result.Receipt.Mode);
        Assert.Equal("apparatus-or-probe-failure", result.Receipt.FailureKind);
        Assert.Contains("failureKind=not-saturated", result.Stdout);
        Assert.True(result.Receipt.AvailableWorkersAfterBarrier > 0, result.DescribeFailure());
        Assert.True(result.Receipt.AvailabilitySamples >= 1, result.DescribeFailure());
        AssertSaturationDiagnostics(result.Receipt);
        Assert.Contains($"remainingWorkers={result.Receipt.AvailableWorkersAfterBarrier}", result.Stdout);
        Assert.Contains($"workerBound={result.Receipt.WorkerBound}", result.Stdout);
        Assert.Contains($"barrierCount={result.Receipt.BarrierCount}", result.Stdout);
        Assert.Contains($"entrySignals={result.Receipt.EntrySignalsReceived}", result.Stdout);
        Assert.Contains($"threadCount={result.Receipt.ThreadCountAfterBarrier}", result.Stdout);
        Assert.Contains($"pendingWorkItems={result.Receipt.PendingWorkItemCountAfterBarrier}", result.Stdout);
        Assert.Contains($"availabilitySamples={result.Receipt.AvailabilitySamples}", result.Stdout);
        Assert.Contains(JsonSerializer.Serialize(result.Receipt), result.DescribeFailure());
    }

    private static void AssertSaturationDiagnostics(PipeDrainSaturationProbeReceipt receipt)
    {
        Assert.True(receipt.WorkerBound > 0);
        Assert.InRange(receipt.BarrierCount, 0, receipt.WorkerBound);
        Assert.Equal(receipt.BarrierCount, receipt.EntrySignalsReceived);
        Assert.True(receipt.ThreadCountAfterBarrier > 0);
        Assert.True(receipt.PendingWorkItemCountAfterBarrier >= 0);
        Assert.True(receipt.AvailabilitySamples >= 1);
    }

    [Xunit.Fact]
    public void WarmPoolHistoryFailsWhenWorkerGrowthIsCappedBelowTarget()
    {
        var result = RunSaturationProbe(PipeDrainSaturationProbeChildTests.WarmGrowthCappedBelowTargetMode);

        Assert.True(result.ExitCode != 0, result.DescribeFailure());
        Assert.Equal("failed", result.Receipt.Outcome);
        Assert.Equal(PipeDrainSaturationProbeChildTests.WarmGrowthCappedBelowTargetMode, result.Receipt.Mode);
        Assert.Equal("warm-history-not-established", result.Receipt.FailureKind);
        Assert.Contains("failureKind=warm-growth-not-observed", result.Stdout);
    }

    private static SaturationProbeProcessResult RunSaturationProbe(string mode)
    {
        var root = CreateTempDirectory();
        var receiptPath = Path.Combine(root, "receipt.json");
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ResolveDotnetHostPath(),
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.StartInfo.Environment[PipeDrainSaturationProbeChildTests.ModeVariable] = mode;
        process.StartInfo.Environment[PipeDrainSaturationProbeChildTests.ReceiptPathVariable] = receiptPath;
        process.StartInfo.ArgumentList.Add(typeof(PipeDrainSaturationProbeChildTests).Assembly.Location);
        process.StartInfo.ArgumentList.Add("--filter-class");
        process.StartInfo.ArgumentList.Add("*PipeDrainSaturationProbeChildTests*");

        try
        {
            Assert.True(process.Start(), "Failed to start the managed pipe-drain saturation probe.");
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit((int)(BoundedThreadPoolSaturationApparatus.PhaseWaitTimeout * 4 + TimeSpan.FromSeconds(4) + TimeSpan.FromSeconds(60)).TotalMilliseconds))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                throw new Xunit.Sdk.XunitException(
                    $"Pipe-drain saturation probe timed out. stdout:{Environment.NewLine}{stdout.GetAwaiter().GetResult()}" +
                    $"{Environment.NewLine}stderr:{Environment.NewLine}{stderr.GetAwaiter().GetResult()}");
            }

            var completedStdout = stdout.GetAwaiter().GetResult();
            var completedStderr = stderr.GetAwaiter().GetResult();
            var result = new SaturationProbeProcessResult(
                process.ExitCode,
                completedStdout,
                completedStderr,
                ReadSaturationProbeReceipt(receiptPath, completedStdout, completedStderr));
            return result;
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch
            {
                // The child receipt and process result are the test evidence; cleanup remains best effort.
            }
        }
    }

    private static PipeDrainSaturationProbeReceipt ReadSaturationProbeReceipt(
        string receiptPath,
        string stdout,
        string stderr)
    {
        if (!File.Exists(receiptPath))
        {
            throw new Xunit.Sdk.XunitException(
                $"Pipe-drain saturation probe did not write receipt '{receiptPath}'." +
                $"{Environment.NewLine}stdout:{Environment.NewLine}{stdout}" +
                $"{Environment.NewLine}stderr:{Environment.NewLine}{stderr}");
        }

        try
        {
            return JsonSerializer.Deserialize<PipeDrainSaturationProbeReceipt>(File.ReadAllText(receiptPath))
                ?? throw new Xunit.Sdk.XunitException($"Pipe-drain saturation probe receipt '{receiptPath}' was empty.");
        }
        catch (JsonException exception)
        {
            throw new Xunit.Sdk.XunitException(
                $"Pipe-drain saturation probe receipt '{receiptPath}' was malformed: {exception.Message}" +
                $"{Environment.NewLine}stdout:{Environment.NewLine}{stdout}" +
                $"{Environment.NewLine}stderr:{Environment.NewLine}{stderr}");
        }
    }

    private sealed record SaturationProbeProcessResult(
        int ExitCode,
        string Stdout,
        string Stderr,
        PipeDrainSaturationProbeReceipt Receipt)
    {
        internal string DescribeFailure() =>
            $"Pipe-drain saturation probe exited {ExitCode}." +
            $"{Environment.NewLine}stdout:{Environment.NewLine}{Stdout}" +
            $"{Environment.NewLine}stderr:{Environment.NewLine}{Stderr}" +
            $"{Environment.NewLine}receipt:{Environment.NewLine}{JsonSerializer.Serialize(Receipt)}";
    }

    internal static void RunWithSaturatedThreadPool(Action action)
    {
        var release = new ManualResetEventSlim(false);
        ThreadPool.GetMinThreads(out var minWorkerThreads, out _);
        var blockedItems = Math.Max(minWorkerThreads, Environment.ProcessorCount) * 2 + 32;
        var callbacksCompleted = new CountdownEvent(blockedItems);
        try
        {
            for (var i = 0; i < blockedItems; i++)
            {
                ThreadPool.UnsafeQueueUserWorkItem(
                    static state =>
                    {
                        var (releaseSignal, completionSignal) =
                            ((ManualResetEventSlim, CountdownEvent))state!;
                        try
                        {
                            releaseSignal.Wait();
                        }
                        finally
                        {
                            completionSignal.Signal();
                        }
                    },
                    (release, callbacksCompleted));
            }

            Thread.Sleep(250);
            action();
        }
        finally
        {
            release.Set();
            if (!callbacksCompleted.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException(
                    $"Thread-pool saturation callbacks did not complete after release; " +
                    $"remainingCallbacks={callbacksCompleted.CurrentCount}; " +
                    $"poolPendingWorkItems={ThreadPool.PendingWorkItemCount}.");
            }

            callbacksCompleted.Dispose();
            release.Dispose();
        }
    }

    internal sealed class SynchronousOnlyTextReader(string text) : TextReader
    {
        private int _position;

        public override int Read(char[] buffer, int index, int count)
        {
            var remaining = text.Length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            var copied = Math.Min(count, remaining);
            text.CopyTo(_position, buffer, index, copied);
            _position += copied;
            return copied;
        }
    }
}
