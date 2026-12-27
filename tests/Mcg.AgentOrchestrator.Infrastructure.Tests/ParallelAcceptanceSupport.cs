using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

internal static class ParallelAcceptanceSupport
{
    internal static EnvVarScope IsolatedDotnetRootScope() =>
        new EnvVarScope(
            DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable,
            Path.Combine(Path.GetTempPath(), $"{DotnetBuildEnvironmentManager.RootDirectoryName}-batch-loop-{Guid.NewGuid():N}"));

    internal sealed class EnvVarScope : IDisposable
    {
        private readonly string _name;
        private readonly string? _previousValue;
        private readonly string _value;
        private readonly PrivateOwnedRunRootBinding? _binding;

        public EnvVarScope(string name, string value)
        {
            _name = name;
            _value = value;
            if (name == DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable)
                _binding = PrivateOwnedRunRootBinding.Bind(new DotnetBuildStorageRoot(value), Path.Combine(value, ".orchestrator"));
            _previousValue = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public string Value => _value;

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(_name, _previousValue);
            _binding?.Dispose();
            ConductorBatchLoopTestsShared.TryDeleteDirectory(_value);
        }
    }

    internal static ConductorParallelAcceptanceAttemptCoordinator ThreadedAcceptanceAttemptCoordinator(
        string attemptRoot,
        out Action waitForAttempts,
        ConductorParallelAcceptanceTryRunPreSlot? tryRunPreSlot = null,
        TimeSpan? buildPermitBusyTimeout = null,
        Func<ConductorParallelAcceptanceAttempt, ConductorParallelAcceptanceCandidate, DotnetBuildEnvironmentLease?>? acquireStableSlotLease = null,
        Action<ConductorParallelAcceptanceAttempt, string>? heartbeatWritten = null,
        Action<ConductorParallelAcceptanceAttempt, string>? cleanupObservedForTests = null)
    {
        var nextPid = 8000;
        var alive = new ConcurrentDictionary<int, byte>();
        var threads = new ConcurrentBag<Thread>();
        waitForAttempts = () =>
        {
            var deadline = DateTime.UtcNow.Add(TestHangGuard.Bound);
            foreach (var thread in threads)
            {
                var remaining = deadline - DateTime.UtcNow;
                Assert.True(
                    remaining > TimeSpan.Zero && thread.Join(remaining),
                    $"acceptance attempt thread {thread.Name} did not finish before cleanup");
            }
        };

        return new ConductorParallelAcceptanceAttemptCoordinator(
            attemptRoot, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default,
            isProcessAlive: pid => alive.ContainsKey(pid),
            tryRunPreSlot: tryRunPreSlot,
            acquireStableSlotLease: acquireStableSlotLease,
            heartbeatWritten: heartbeatWritten,
            cleanupObservedForTests: cleanupObservedForTests,
            buildPermitBusyTimeout: buildPermitBusyTimeout,
            launchOwnedProcess: launch =>
            {
                var pid = Interlocked.Increment(ref nextPid);
                var thread = new Thread(() =>
                {
                    alive[pid] = 0;
                    try
                    {
                        launch.ExecuteInCurrentProcess(pid);
                    }
                    finally
                    {
                        alive.TryRemove(pid, out _);
                    }
                })
                {
                    IsBackground = true,
                    Name = $"acceptance-attempt-test-{pid}"
                };
                threads.Add(thread);
                thread.Start();
                return new ConductorParallelAcceptanceOwnedProcessLaunchResult(pid);
            });
    }
}
