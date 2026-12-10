using System.Diagnostics;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Text;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Win32.SafeHandles;
using static DotnetBuildEnvironmentManagerTests;

[Xunit.Collection(TestCollections.DotnetBuildEnvironmentManagerStaticHooks)]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class DotnetBuildEnvironmentManagerTestsStableSlotArtifacts : DotnetBuildEnvironmentManagerRootedTestBase
{
    [Xunit.Fact]
    public void StableSlotLayoutAndValidationFollowArtifactRootCapacity()
    {
        const int capacity = DotnetBuildEnvironmentManager.ArtifactRootCapacity;
        Assert.InRange(DotnetBuildEnvironmentManager.BuildThrottleLimit, 1, capacity);
        Assert.Equal(DotnetBuildEnvironmentManager.BuildConcurrencySlotCount, DotnetBuildEnvironmentManager.BuildThrottleLimit);

        foreach (var index in new[] { 0, 1 })
        {
            var environment = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, index);
            var expectedRoot = Path.Combine(StorageRoot.RootPath, "runs", $"p{Environment.ProcessId}-build-{index}");

            Assert.Equal(expectedRoot, environment.RootPath);
            Assert.Equal(Path.Combine(expectedRoot, "artifacts"), environment.ArtifactsPath);
            Assert.Equal(Path.Combine(StorageRoot.RootPath, "build-slots", $"build-{index}.lock"), environment.ExecutionLockPath);
            Assert.Equal(index, environment.BuildPermitIndex);
        }

        for (var index = 0; index < capacity; index++)
        {
            Assert.True(RootedDotnetBuildEnvironmentManager.IsStableSlotExecutionLeaseAvailable(StorageRoot, index));
        }

        Assert.Throws<ArgumentOutOfRangeException>("slotIndex", () =>
            RootedDotnetBuildEnvironmentManager.IsStableSlotExecutionLeaseAvailable(StorageRoot, capacity));
        Assert.Throws<ArgumentOutOfRangeException>("slotIndex", () =>
            RootedDotnetBuildEnvironmentManager.IsStableSlotExecutionLeaseAvailable(StorageRoot, -1));
    }

    [Xunit.Fact(DisplayName = "DotnetBuildEnvironmentManager_concurrent_stable_slot_acquirers_get_different_slots")]
    public async Task DotnetBuildEnvironmentManagerConcurrentStableSlotAcquirersGetDifferentSlots()
    {
        var tasks = new[]
        {
            Task.Run(() => RootedDotnetBuildEnvironmentManager.AcquireFirstAvailableStableSlotExecutionLock(StorageRoot, TimeSpan.FromSeconds(2))),
            Task.Run(() => RootedDotnetBuildEnvironmentManager.AcquireFirstAvailableStableSlotExecutionLock(StorageRoot, TimeSpan.FromSeconds(2)))
        };

        var leases = await Task.WhenAll(tasks);
        try
        {
            Assert.NotEqual(leases[0].Environment.SlotOwnerToken, leases[1].Environment.SlotOwnerToken);
        }
        finally
        {
            foreach (var lease in leases)
            {
                lease.Dispose();
            }
        }
    }

    [Xunit.Fact(DisplayName = "DotnetBuildEnvironmentManager_killed_holder_releases_handle_backed_execution_lease")]
    public void DotnetBuildEnvironmentManagerKilledHolderReleasesHandleBackedExecutionLease()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var slot0 = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 0);
        var readyPath = Path.Combine(Path.GetDirectoryName(slot0.ExecutionLockPath)!, $"holder-ready-{Guid.NewGuid():N}.txt");
        var script = $$"""
            $stream = [System.IO.File]::Open('{{EscapePowerShell(slot0.ExecutionLockPath)}}', [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::ReadWrite)
            $stream.Lock(0, 1)
            Set-Content -LiteralPath '{{EscapePowerShell(readyPath)}}' -Value ([string]$PID)
            try { Start-Sleep -Seconds 30 } finally { $stream.Unlock(0, 1); $stream.Dispose() }
            """;
        using var holder = Process.Start(new ProcessStartInfo
        {
            FileName = WorkerShell.Executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList =
            {
                "-NoProfile",
                "-NonInteractive",
                "-EncodedCommand",
                EncodePowerShell(script)
            }
        }) ?? throw new InvalidOperationException("Failed to start lease holder process.");

        try
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (!File.Exists(readyPath) && DateTimeOffset.UtcNow < deadline)
            {
                Thread.Sleep(25);
            }

            Assert.True(File.Exists(readyPath), "Lease holder did not signal readiness.");
            Assert.Throws<DotnetBuildSlotsBusyException>(() =>
                DotnetBuildEnvironmentManager.AcquireLeaseExecutionLock(slot0, TimeSpan.FromMilliseconds(100)));

            holder.Kill(entireProcessTree: true);
            Assert.True(holder.WaitForExit(5000), "Lease holder did not exit after kill.");

            using var reacquired = DotnetBuildEnvironmentManager.AcquireLeaseExecutionLock(slot0, TimeSpan.FromSeconds(2));
            Assert.Equal(slot0.ExecutionLockPath, reacquired.Name);
        }
        finally
        {
            if (!holder.HasExited)
            {
                holder.Kill(entireProcessTree: true);
                holder.WaitForExit(5000);
            }
        }
    }

    [Xunit.Fact(DisplayName = "DotnetBuildEnvironmentManager_all_stable_slots_leased_returns_slots_busy")]
    public void DotnetBuildEnvironmentManagerAllStableSlotsLeasedReturnsSlotsBusy()
    {
        var locks = new List<FileStream>();
        try
        {
            for (var slot = 0; slot < DotnetBuildEnvironmentManager.BuildConcurrencySlotCount; slot++)
            {
                var environment = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, slot);
                locks.Add(DotnetBuildEnvironmentManager.AcquireLeaseExecutionLock(environment));
                Thread.Sleep(5);
            }

            var waits = new List<DotnetBuildStableSlotWait>();
            var clock = new RecordingTimeProvider();
            var delays = new List<TimeSpan>();
            DotnetBuildLeaseAcquisition? result = null;
            LockAttribution.AttributeForTests = (path, _) => new BuildLockAttribution(path, [], "test");
            var output = AsyncLocalConsoleRouter.Capture(() =>
            {
                result = RootedDotnetBuildEnvironmentManager.TryAcquireFirstAvailableStableSlotExecutionLock(StorageRoot,
                    TimeSpan.FromSeconds(2),
                    waits.Add,
                    timeProvider: clock,
                    sleep: delay =>
                    {
                        delays.Add(delay);
                        clock.Advance(delay);
                    });
            });

            var busy = Assert.IsType<DotnetBuildLeaseAcquisition.SlotsBusy>(result);
            Assert.Equal("first-available-stable-slot", busy.WantedBy);
            Assert.Equal(DotnetBuildEnvironmentManager.StableSlotCount, busy.BusySlots.Count);
            Assert.All(busy.BusySlots, slot => Assert.Equal(Environment.ProcessId, slot.OwnerProcessId));
            var wait = Assert.Single(waits);
            Assert.Equal(0, wait.SlotIndex);
            Assert.Equal(Environment.ProcessId, wait.OwnerProcessId);
            Assert.True(delays.Count >= 2, "Expected the bounded acquisition to retry.");
            Assert.All(delays, delay => Assert.Equal(TimeSpan.FromMilliseconds(100), delay));
            Assert.Equal(TimeSpan.FromSeconds(2), TimeSpan.FromTicks(delays.Sum(delay => delay.Ticks)));
            Assert.Contains("SLOTS_BUSY", output);
            Assert.Contains("wantedBy=first-available-stable-slot", output);
        }
        finally
        {
            foreach (var lease in locks)
            {
                lease.Dispose();
            }

            LockAttribution.AttributeForTests = null;
        }
    }

    [Xunit.Fact(DisplayName = "DotnetBuildEnvironmentManager_gate_held_lease_blocks_script_byte_range_lock_not_open")]
    public void DotnetBuildEnvironmentManagerGateHeldLeaseBlocksScriptByteRangeLockNotOpen()
    {
        var slot0 = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 0);
        using var gateLease = DotnetBuildEnvironmentManager.AcquireLeaseExecutionLock(slot0);
        var script = $$"""
            $stream = [System.IO.File]::Open('{{EscapePowerShell(slot0.ExecutionLockPath)}}', [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::ReadWrite)
            try {
                $stream.Lock(0, 1)
                try { Write-Output 'acquired' } finally { $stream.Unlock(0, 1) }
                exit 2
            }
            catch [System.IO.IOException] {
                Write-Output 'busy'
                exit 0
            }
            finally {
                $stream.Dispose()
            }
            """;
        var startInfo = new ProcessStartInfo
        {
            FileName = WorkerShell.Executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList =
            {
                "-NoProfile",
                "-NonInteractive",
                "-EncodedCommand",
                EncodePowerShell(script)
            }
        };

        var result = TestChildProcessCapture.Run(startInfo);
        var stdout = result.Stdout;
        var stderr = result.Stderr;
        Assert.True(
            result.ExitCode == 0,
            $"Script lease probe exited {result.ExitCode}.{Environment.NewLine}stdout:{Environment.NewLine}{stdout}{Environment.NewLine}stderr:{Environment.NewLine}{stderr}");
        Assert.Contains("busy", stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Xunit.Fact(DisplayName = "DotnetBuildEnvironmentManager_classifies_unleased_active_testhost_slot_as_busy")]
    public void DotnetBuildEnvironmentManagerClassifiesUnleasedActiveTesthostSlotAsBusy()
    {
        var slot0 = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 0);
        using var sleeper = StartSleepProcess();
        using var processCommandLineSnapshotScope = DotnetBuildEnvironmentManager.UseProcessCommandLineSnapshot(() => new ProcessCommandLineSnapshot(
            new Dictionary<int, string>
            {
                [sleeper.Id] = $"testhost.exe --artifacts-path \"{slot0.ArtifactsPath}\""
            }));

        try
        {
            var output = AsyncLocalConsoleRouter.Capture(() =>
            {
                var ex = Assert.Throws<DotnetBuildSlotsBusyException>(() =>
                    DotnetBuildEnvironmentManager.AcquireLeaseExecutionLock(slot0, TimeSpan.Zero));
                Assert.Contains(ex.SlotsBusy.BusySlots, slot => slot.SlotIndex == 0 && slot.OwnerProcessId == sleeper.Id);
            });

            Assert.Contains("SLOTS_BUSY ", output, StringComparison.Ordinal);
            Assert.Contains($"slot-0:pid-{sleeper.Id}", output, StringComparison.Ordinal);
        }
        finally
        {
            StopProcess(sleeper);
        }
    }

    [Xunit.Fact]
    public void SlotCandidate_UnavailableInspection_IsNotAttributedToSlot()
    {
        var slot = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 0);
        const int candidateProcessId = 424242;
        var snapshot = new ProcessCommandLineSnapshot(
            new Dictionary<int, ProcessInspectionRecord>
            {
                [candidateProcessId] = new(
                    candidateProcessId,
                    1,
                    "testhost",
                    null,
                    null,
                    null,
                    ProcessInspectionStatus.AccessDenied)
            });

        var holder = DotnetBuildLockAttribution.TryFindActiveSlotArtifactConsumer(slot, snapshot);

        Assert.Null(holder);
    }

    [Xunit.Fact]
    public void SlotCandidate_UnrelatedUnavailable_DoesNotMaskMatchingConsumer()
    {
        var slot = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 0);
        using var sleeper = StartSleepProcess();
        const int unavailableProcessId = 424242;
        var snapshot = new ProcessCommandLineSnapshot(
            new Dictionary<int, ProcessInspectionRecord>
            {
                [unavailableProcessId] = new(
                    unavailableProcessId,
                    1,
                    "dotnet",
                    null,
                    null,
                    null,
                    ProcessInspectionStatus.AccessDenied),
                [sleeper.Id] = new(
                    sleeper.Id,
                    1,
                    "testhost",
                    null,
                    null,
                    $"testhost.exe --artifacts-path \"{slot.ArtifactsPath}\"",
                    ProcessInspectionStatus.Available)
            });

        try
        {
            var holder = Assert.IsType<BuildLockHolder>(
                DotnetBuildLockAttribution.TryFindActiveSlotArtifactConsumer(slot, snapshot));

            Assert.Equal(sleeper.Id, holder.ProcessId);
        }
        finally
        {
            StopProcess(sleeper);
        }
    }

    [Xunit.Fact]
    public void UnrelatedCommandLine_SkipsLivenessQuery()
    {
        var slot = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 0);
        const int candidateProcessId = 424242;
        var livenessQueries = 0;
        var snapshot = new ProcessCommandLineSnapshot(
            new Dictionary<int, string>
            {
                [candidateProcessId] = "dotnet build unrelated.csproj"
            });

        var holder = DotnetBuildLockAttribution.TryFindActiveSlotArtifactConsumer(
            slot,
            snapshot,
            _ =>
            {
                livenessQueries++;
                return true;
            });

        Assert.Null(holder);
        Assert.Equal(0, livenessQueries);
    }

    [Xunit.Fact]
    public void MatchingCommandLine_RevalidatesLivenessOnce()
    {
        var slot = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 0);
        const int candidateProcessId = 424242;
        var livenessQueries = 0;
        var snapshot = CreateMatchingSlotCandidateSnapshot(slot, candidateProcessId);

        var holder = Assert.IsType<BuildLockHolder>(
            DotnetBuildLockAttribution.TryFindActiveSlotArtifactConsumer(
                slot,
                snapshot,
                processId =>
                {
                    Assert.Equal(candidateProcessId, processId);
                    livenessQueries++;
                    return true;
                }));

        Assert.Equal(candidateProcessId, holder.ProcessId);
        Assert.Equal(1, livenessQueries);
    }

    [Xunit.Fact]
    public void MatchingExitedProcess_IsNotAttributed()
    {
        var slot = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 0);
        const int candidateProcessId = 424242;
        var livenessQueries = 0;
        var snapshot = CreateMatchingSlotCandidateSnapshot(slot, candidateProcessId);

        var holder = DotnetBuildLockAttribution.TryFindActiveSlotArtifactConsumer(
            slot,
            snapshot,
            _ =>
            {
                livenessQueries++;
                return false;
            });

        Assert.Null(holder);
        Assert.Equal(1, livenessQueries);
    }

    [Xunit.Fact]
    public void MatchingUnreadableProcess_RemainsConservativelyAttributed()
    {
        var slot = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 0);
        const int candidateProcessId = 424242;
        var livenessQueries = 0;
        var snapshot = CreateMatchingSlotCandidateSnapshot(slot, candidateProcessId);

        var holder = Assert.IsType<BuildLockHolder>(
            DotnetBuildLockAttribution.TryFindActiveSlotArtifactConsumer(
                slot,
                snapshot,
                _ =>
                {
                    livenessQueries++;
                    throw new System.ComponentModel.Win32Exception("query unavailable");
                }));

        Assert.Equal(candidateProcessId, holder.ProcessId);
        Assert.Equal(1, livenessQueries);
    }

    [Xunit.Fact]
    public void StableSlotPoll_UnattributableUnavailableCandidate_DoesNotBlockEverySlot()
    {
        const int unavailableProcessId = 424242;
        var snapshotCalls = 0;
        using var processCommandLineSnapshotScope = DotnetBuildEnvironmentManager.UseProcessCommandLineSnapshot(() =>
        {
            snapshotCalls++;
            return new ProcessCommandLineSnapshot(
                new Dictionary<int, ProcessInspectionRecord>
                {
                    [unavailableProcessId] = new(
                        unavailableProcessId,
                        1,
                        "dotnet",
                        null,
                        null,
                        null,
                        ProcessInspectionStatus.AccessDenied)
                });
        });

        {
            var result = RootedDotnetBuildEnvironmentManager.TryAcquireFirstAvailableStableSlotExecutionLock(StorageRoot,
                TimeSpan.Zero,
                slotCount: DotnetBuildEnvironmentManager.BuildConcurrencySlotCount,
                timeProvider: new RecordingTimeProvider(),
                sleep: _ => throw new InvalidOperationException("A zero-timeout poll must not sleep."));

            using var acquired = Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(result).Lease;
            Assert.Equal(1, snapshotCalls);
        }
    }

    private static ProcessCommandLineSnapshot CreateMatchingSlotCandidateSnapshot(
        DotnetBuildEnvironment slot,
        int candidateProcessId) =>
        new(new Dictionary<int, string>
        {
            [candidateProcessId] = $"testhost.exe --artifacts-path \"{slot.ArtifactsPath}\""
        });

    [Xunit.Fact]
    public void StableSlotPoll_AttributedUnavailableCandidate_BlocksOnlyOwnedSlot()
    {
        var slot0 = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 0);
        using var holder = StartSleepProcess();
        var ownerArtifactsPath = Path.Combine(
            Path.GetDirectoryName(Path.GetDirectoryName(slot0.ArtifactsPath))!,
            $"p{holder.Id}-build-0",
            "artifacts");
        Directory.CreateDirectory(Path.GetDirectoryName(slot0.ExecutionLockPath)!);
        using var heldSlotLock = new FileStream(
            slot0.ExecutionLockPath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite);
        heldSlotLock.Lock(0, 1);

        try
        {
            File.WriteAllText(
                slot0.ExecutionLockPath + ".owner.json",
                JsonSerializer.Serialize(
                    new
                    {
                        Version = 1,
                        slot0.LeaseId,
                        slot0.SlotOwnerToken,
                        ArtifactsPath = ownerArtifactsPath,
                        OwnerProcessId = holder.Id,
                        MachineName = Environment.MachineName,
                        AcquiredAt = DateTimeOffset.UtcNow
                    },
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

            var snapshotCalls = 0;
            using var processCommandLineSnapshotScope = DotnetBuildEnvironmentManager.UseProcessCommandLineSnapshot(() =>
            {
                snapshotCalls++;
                return new ProcessCommandLineSnapshot(
                    new Dictionary<int, ProcessInspectionRecord>
                    {
                        [holder.Id] = new(
                            holder.Id,
                            Environment.ProcessId,
                            "testhost",
                            null,
                            null,
                            null,
                            ProcessInspectionStatus.AccessDenied)
                    });
            });

            var blocked = Assert.IsType<DotnetBuildLeaseAcquisition.SlotsBusy>(
                RootedDotnetBuildEnvironmentManager.TryAcquireFirstAvailableStableSlotExecutionLock(StorageRoot,
                    TimeSpan.Zero,
                    slotCount: 1,
                    timeProvider: new RecordingTimeProvider(),
                    sleep: _ => throw new InvalidOperationException("A zero-timeout poll must not sleep.")));
            var blockedSlot = Assert.Single(blocked.BusySlots);
            Assert.Equal(holder.Id, blockedSlot.OwnerProcessId);
            Assert.Equal(holder.Id, blockedSlot.UnavailableProcessId);
            Assert.Equal(ProcessInspectionStatus.AccessDenied, blockedSlot.UnavailableStatus);
            Assert.Equal(1, snapshotCalls);

            var result = RootedDotnetBuildEnvironmentManager.TryAcquireFirstAvailableStableSlotExecutionLock(StorageRoot,
                TimeSpan.Zero,
                slotCount: DotnetBuildEnvironmentManager.BuildConcurrencySlotCount,
                timeProvider: new RecordingTimeProvider(),
                sleep: _ => throw new InvalidOperationException("A zero-timeout poll must not sleep."));
            using var acquired = Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(result).Lease;
            Assert.NotEqual(slot0.ExecutionLockPath, acquired.Environment.ExecutionLockPath);
            Assert.Equal(2, snapshotCalls);
        }
        finally
        {
            heldSlotLock.Unlock(0, 1);
            StopProcess(holder);
        }
    }

    [Xunit.Fact]
    public void StableSlotPoll_AttributedUnavailableCandidateWithoutHeldLease_BlocksOwnedSlot()
    {
        var slot0 = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 0);
        using var holder = StartSleepProcess();
        var ownerArtifactsPath = Path.Combine(
            Path.GetDirectoryName(Path.GetDirectoryName(slot0.ArtifactsPath))!,
            $"p{holder.Id}-build-0",
            "artifacts");
        Directory.CreateDirectory(Path.GetDirectoryName(slot0.ExecutionLockPath)!);
        File.WriteAllText(
            slot0.ExecutionLockPath + ".owner.json",
            JsonSerializer.Serialize(
                new
                {
                    Version = 1,
                    slot0.LeaseId,
                    slot0.SlotOwnerToken,
                    ArtifactsPath = ownerArtifactsPath,
                    OwnerProcessId = holder.Id,
                    MachineName = Environment.MachineName,
                    AcquiredAt = DateTimeOffset.UtcNow
                },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        using var processCommandLineSnapshotScope = DotnetBuildEnvironmentManager.UseProcessCommandLineSnapshot(() =>
            new ProcessCommandLineSnapshot(
                new Dictionary<int, ProcessInspectionRecord>
                {
                    [holder.Id] = new(
                        holder.Id,
                        Environment.ProcessId,
                        "testhost",
                        null,
                        null,
                        null,
                        ProcessInspectionStatus.AccessDenied)
                }));

        try
        {
            var result = RootedDotnetBuildEnvironmentManager.TryAcquireFirstAvailableStableSlotExecutionLock(StorageRoot,
                TimeSpan.Zero,
                slotCount: 1,
                timeProvider: new RecordingTimeProvider(),
                sleep: _ => throw new InvalidOperationException("A zero-timeout poll must not sleep."));
            if (result is DotnetBuildLeaseAcquisition.Acquired acquired)
            {
                acquired.Lease.Dispose();
            }

            var blocked = Assert.IsType<DotnetBuildLeaseAcquisition.SlotsBusy>(result);
            var blockedSlot = Assert.Single(blocked.BusySlots);
            Assert.Equal(holder.Id, blockedSlot.UnavailableProcessId);
            Assert.Equal(ProcessInspectionStatus.AccessDenied, blockedSlot.UnavailableStatus);
        }
        finally
        {
            StopProcess(holder);
        }
    }

    [Xunit.Fact]
    public void StableSlotPoll_EnumerationFailure_BlocksWithTypedNativeCause()
    {
        var failure = new ProcessInspectionFailure(
            ProcessInspectionStatus.NativeFailure,
            24,
            "CreateToolhelp32Snapshot");
        using var processCommandLineSnapshotScope = DotnetBuildEnvironmentManager.UseProcessCommandLineSnapshot(() =>
            new ProcessCommandLineSnapshot(
                new Dictionary<int, ProcessInspectionRecord>(),
                failure));

        {
            DotnetBuildLeaseAcquisition? result = null;
            var output = AsyncLocalConsoleRouter.Capture(() =>
                result = RootedDotnetBuildEnvironmentManager.TryAcquireFirstAvailableStableSlotExecutionLock(StorageRoot,
                    TimeSpan.Zero,
                    slotCount: DotnetBuildEnvironmentManager.BuildConcurrencySlotCount,
                    timeProvider: new RecordingTimeProvider(),
                    sleep: _ => throw new InvalidOperationException("A zero-timeout poll must not sleep.")));

            var busy = Assert.IsType<DotnetBuildLeaseAcquisition.SlotsBusy>(result);
            Assert.All(busy.BusySlots, slot =>
            {
                Assert.Null(slot.OwnerProcessId);
                Assert.Null(slot.UnavailableProcessId);
                Assert.Equal(ProcessInspectionStatus.NativeFailure, slot.UnavailableStatus);
                Assert.Equal(24, slot.NativeError);
                Assert.Equal("CreateToolhelp32Snapshot", slot.FailureOperation);
            });
            Assert.Contains(
                "pid-unknown:status-NativeFailure:native-error-24:operation-CreateToolhelp32Snapshot",
                output,
                StringComparison.Ordinal);
        }
    }

    [Xunit.Fact]
    public void SlotCandidate_DefaultSnapshotFactory_IsCalledOnce()
    {
        var slot = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 0);
        var snapshotCalls = 0;
        using var processCommandLineSnapshotScope = DotnetBuildEnvironmentManager.UseProcessCommandLineSnapshot(() =>
        {
            snapshotCalls++;
            return ProcessCommandLineSnapshot.Empty;
        });

        {
            Assert.Null(DotnetBuildLockAttribution.TryFindActiveSlotArtifactConsumer(slot));
            Assert.Equal(1, snapshotCalls);
        }
    }

    [Xunit.Fact(DisplayName = "DotnetBuildEnvironmentManager_unleased_slot_consumer_racing_artifact_prep_returns_slots_busy")]
    public void DotnetBuildEnvironmentManagerUnleasedSlotConsumerRacingArtifactPrepReturnsSlotsBusy()
    {
        var slot0 = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 0);
        var lockedPath = Path.Combine(slot0.ArtifactsPath, "bin", "Mcg.AgentOrchestrator.Infrastructure.Tests", "debug_net10.0", "testhost.exe");
        using var sleeper = StartSleepProcess();
        var snapshotCalls = 0;
        using var processCommandLineSnapshotScope = DotnetBuildEnvironmentManager.UseProcessCommandLineSnapshot(() =>
        {
            var call = Interlocked.Increment(ref snapshotCalls);
            return new ProcessCommandLineSnapshot(call == 1
                ? new Dictionary<int, string>()
                : new Dictionary<int, string>
                {
                    [sleeper.Id] = $"vstest.console.exe --artifacts-path \"{slot0.ArtifactsPath}\""
                });
        });
        using var prepareArtifactsDirectoryScope = DotnetBuildEnvironmentManager.UsePrepareArtifactsDirectory(current =>
        {
            if (current.ExecutionLockPath == slot0.ExecutionLockPath)
            {
                throw new IOException($"The process cannot access the file '{lockedPath}' because it is being used by another process.");
            }
        });
        LockAttribution.AttributeForTests = (path, _) => new BuildLockAttribution(
            path,
            [new BuildLockHolder(sleeper.Id, "vstest.console", $"vstest.console.exe --artifacts-path \"{slot0.ArtifactsPath}\"", true)],
            "test");

        try
        {
            DotnetBuildLeaseAcquisition? result = null;
            var output = AsyncLocalConsoleRouter.Capture(() =>
                result = DotnetBuildEnvironmentManager.TryAcquireLeaseExecutionLock(slot0, TimeSpan.FromSeconds(1)));

            var busy = Assert.IsType<DotnetBuildLeaseAcquisition.SlotsBusy>(result);
            Assert.Equal(slot0.LeaseId, busy.WantedBy);
            Assert.Contains(busy.BusySlots, slot => slot.SlotIndex == 0 && slot.OwnerProcessId == sleeper.Id);
            Assert.Contains("LOCK ", output, StringComparison.Ordinal);
            Assert.Contains($"path=\"{lockedPath}\"", output, StringComparison.Ordinal);
            Assert.Contains("SLOTS_BUSY ", output, StringComparison.Ordinal);
            Assert.DoesNotContain("BUILD_LOCK_BLOCKED ", output, StringComparison.Ordinal);
        }
        finally
        {
            LockAttribution.AttributeForTests = null;
            StopProcess(sleeper);
        }
    }

    [Xunit.Fact(DisplayName = "DotnetBuildEnvironmentManager_reused_goal_does_not_move_artifacts_for_unleased_test_process")]
    public void DotnetBuildEnvironmentManagerReusedGoalDoesNotMoveArtifactsForUnleasedTestProcess()
    {
        var gateGoalId = new GoalId("92000000920000009200000092000000");
        var first = RootedDotnetBuildEnvironmentManager.CreateAttempt(StorageRoot, gateGoalId, "first");
        using var sleeper = StartSleepProcess();
        using var processCommandLineSnapshotScope = DotnetBuildEnvironmentManager.UseProcessCommandLineSnapshot(() => new ProcessCommandLineSnapshot(
            new Dictionary<int, string>
            {
                [sleeper.Id] = $"vstest.console.exe --artifacts-path \"{first.ArtifactsPath}\""
            }));

        try
        {
            var reused = RootedDotnetBuildEnvironmentManager.CreateAttempt(StorageRoot, gateGoalId, "gate");

            Assert.True(reused.ReusedGoalLease);
            Assert.Equal(first.ExecutionLockPath, reused.ExecutionLockPath);
            Assert.Equal(first.ArtifactsPath, reused.ArtifactsPath);
        }
        finally
        {
            StopProcess(sleeper);
            RootedDotnetBuildEnvironmentManager.TryDeleteGoalArtifacts(StorageRoot, gateGoalId);
        }
    }

    [Xunit.Fact(DisplayName = "DotnetBuildEnvironmentManager_reuses_artifacts_for_same_goal_slot")]
    public void DotnetBuildEnvironmentManagerReusesArtifactsForSameGoalSlot()
    {
        var goalId = new GoalId("10293847102938471029384710293847");
        try
        {
            var first = RootedDotnetBuildEnvironmentManager.CreateAttempt(StorageRoot, goalId, "first");
            using (DotnetBuildEnvironmentManager.AcquireLeaseExecutionLock(first))
            {
                File.WriteAllText(Path.Combine(first.ArtifactsPath, "warm-cache.txt"), "keep");
                Directory.CreateDirectory(Path.Combine(first.ArtifactsPath, "obj"));
                File.WriteAllText(Path.Combine(first.ArtifactsPath, "obj", "stale-cache.txt"), "delete");
                Directory.CreateDirectory(Path.Combine(first.ArtifactsPath, "bin"));
                File.WriteAllText(Path.Combine(first.ArtifactsPath, "bin", "stale.dll"), "delete");
            }

            var second = RootedDotnetBuildEnvironmentManager.CreateAttempt(StorageRoot, goalId, "second");
            using (DotnetBuildEnvironmentManager.AcquireLeaseExecutionLock(second))
            {
                Assert.True(File.Exists(Path.Combine(second.ArtifactsPath, "warm-cache.txt")));
            }

            File.WriteAllText(Path.Combine(second.RootPath, "lease", "lease.lock"), "999999");
            var stale = RootedDotnetBuildEnvironmentManager.CreateAttempt(StorageRoot, goalId, "stale-owner");
            using (DotnetBuildEnvironmentManager.AcquireLeaseExecutionLock(stale))
            {
                Assert.True(File.Exists(Path.Combine(stale.ArtifactsPath, "warm-cache.txt")));
                Assert.True(File.Exists(Path.Combine(stale.ArtifactsPath, "obj", "stale-cache.txt")));
                Assert.True(File.Exists(Path.Combine(stale.ArtifactsPath, "bin", "stale.dll")));
            }
        }
        finally
        {
            RootedDotnetBuildEnvironmentManager.TryDeleteGoalArtifacts(StorageRoot, goalId);
        }
    }

    [Xunit.Fact(DisplayName = "DotnetBuildEnvironmentManager_goal_artifacts_are_per_goal_and_build_lock_is_not_an_artifact_root")]
    public void DotnetBuildEnvironmentManagerGoalArtifactsArePerGoalAndBuildLockIsNotAnArtifactRoot()
    {
        var firstGoal = new GoalId("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        var secondGoal = new GoalId("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        try
        {
            var first = RootedDotnetBuildEnvironmentManager.CreateAttempt(StorageRoot, firstGoal, "gate");
            var second = RootedDotnetBuildEnvironmentManager.CreateAttempt(StorageRoot, secondGoal, "gate");
            Assert.Equal(Path.Combine(first.RootPath, "artifacts"), first.ArtifactsPath);
            Assert.Equal(Path.Combine(second.RootPath, "artifacts"), second.ArtifactsPath);
            Assert.NotEqual(first.ArtifactsPath, second.ArtifactsPath);
            Assert.DoesNotContain(
                $"{Path.DirectorySeparatorChar}slots{Path.DirectorySeparatorChar}",
                first.ArtifactsPath,
                StringComparison.OrdinalIgnoreCase);
            Assert.Contains(
                $"{Path.DirectorySeparatorChar}build-slots{Path.DirectorySeparatorChar}",
                first.ExecutionLockPath,
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            RootedDotnetBuildEnvironmentManager.TryDeleteGoalArtifacts(StorageRoot, firstGoal);
            RootedDotnetBuildEnvironmentManager.TryDeleteGoalArtifacts(StorageRoot, secondGoal);
        }
    }

    [Xunit.Fact(DisplayName = "DotnetBuildEnvironment_derived_artifacts_path_keeps_arguments_consistent")]
    public void DotnetBuildEnvironmentDerivedArtifactsPathKeepsArgumentsConsistent()
    {
        var original = RootedDotnetBuildEnvironmentManager.CreateAttempt(StorageRoot, null, "derive-artifacts");
        var derivedPath = Path.Combine(original.ArtifactsPath, "main-coverage-baseline");

        var derived = original.DeriveArtifactsPath(derivedPath);

        Assert.Equal(derivedPath, derived.ArtifactsPath);
        Assert.Equal(original.ArtifactsPath, original.Arguments[Array.IndexOf(original.Arguments.ToArray(), "--artifacts-path") + 1]);
        var switches = derived.Arguments
            .Select((argument, index) => (argument, index))
            .Where(item => item.argument.Equals("--artifacts-path", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var artifactSwitch = Assert.Single(switches);
        Assert.Equal(derivedPath, derived.Arguments[artifactSwitch.index + 1]);
    }

    [Xunit.Fact(DisplayName = "DotnetBuildEnvironmentManager_caps_msbuild_parallelism_per_slot")]
    public void DotnetBuildEnvironmentManagerCapsMsbuildParallelismPerSlot()
    {
        using var gateScope = EnvVarScope.ForVariable(DotnetBuildEnvironmentManager.GateBuildMaxCpuCountVariable, null);
        using var defaultScope = EnvVarScope.ForVariable(DotnetBuildEnvironmentManager.BuildMaxCpuCountVariable, null);
        var defaultArguments = RootedDotnetBuildEnvironmentManager.CreateAttempt(StorageRoot, null, "default-cpu").Arguments;
        var expectedDefault = Math.Max(2, Environment.ProcessorCount / DotnetBuildEnvironmentManager.BuildConcurrencySlotCount);

        Assert.Equal($"-maxcpucount:{expectedDefault}", MaxCpuCountArgument(defaultArguments));
        Assert.NotEqual("-maxcpucount:1", MaxCpuCountArgument(defaultArguments));
        Assert.Contains("-p:BuildInParallel=false", defaultArguments);

        using var configuredScope = EnvVarScope.ForVariable(DotnetBuildEnvironmentManager.BuildMaxCpuCountVariable, "7");
        var configuredArguments = RootedDotnetBuildEnvironmentManager.CreateAttempt(StorageRoot, null, "configured-cpu").Arguments;

        Assert.Equal("-maxcpucount:7", MaxCpuCountArgument(configuredArguments));
        Assert.Contains("-p:BuildInParallel=false", configuredArguments);
    }

}
