using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
public abstract class ConductorBatchLoopTests : ConductorBatchLoopTestsShared
{
    private protected readonly ITestOutputHelper _output;

    private protected ConductorBatchLoopTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private protected sealed class TestWakeSignal : IConductorWakeSignal
    {
        private readonly Func<int, bool>? _wait;
        private int _waits;

        public TestWakeSignal(Action? onFirstWait = null)
            : this(onFirstWait is null
                ? null
                : waitNumber =>
                {
                    if (waitNumber == 1)
                    {
                        onFirstWait();
                        return true;
                    }

                    return false;
                })
        {
        }

        public TestWakeSignal(Func<int, bool>? wait)
        {
            _wait = wait;
        }

        public List<TimeSpan> Timeouts { get; } = [];

        public List<IReadOnlyList<string>> TrackedExitCodePathUpdates { get; } = [];

        public int SignaledWaits { get; private set; }

        public void UpdateTrackedExitArtifacts(IReadOnlyCollection<string> exitCodePaths)
        {
            TrackedExitCodePathUpdates.Add(exitCodePaths.ToArray());
        }

        public bool Wait(TimeSpan timeout)
        {
            Timeouts.Add(timeout);
            var signaled = _wait?.Invoke(++_waits) ?? false;
            if (signaled)
            {
                SignaledWaits++;
            }

            return signaled;
        }

        public void Dispose()
        {
        }
    }
}
