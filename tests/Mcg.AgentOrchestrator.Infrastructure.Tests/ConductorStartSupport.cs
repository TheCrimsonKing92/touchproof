using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using System.Text.Json;

internal static class ConductorStartSupport
{
    internal static string ExpectedHost() =>
        Environment.GetEnvironmentVariable("MCG_ORCHESTRATOR_DOTNET_PATH") is { } host && !string.IsNullOrWhiteSpace(host)
            ? host : "dotnet";

    internal sealed class RecordingLauncher(Action? onLaunch = null) : IConductorProcessLauncher
    {
        internal List<ConductorLaunchRequest> Requests { get; } = [];
        public ConductorLaunchResult Launch(ConductorLaunchRequest request)
        {
            onLaunch?.Invoke();
            Requests.Add(request);
            return new(0, "{\"pid\":1234,\"stdoutPath\":\"stdout.log\"}", null);
        }
    }

    internal sealed class FixedProbe(int? owner) : IConductorLockProbe
    {
        public int? ActiveOwnerPid(OrchestratorWorkspace workspace) => owner;
    }

    internal sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "conductor-verb-" + Guid.NewGuid().ToString("N"));
        internal OrchestratorWorkspace Workspace { get; }
        internal Fixture()
        {
            Directory.CreateDirectory(_root);
            Workspace = OrchestratorWorkspace.ForDirectory(_root);
        }
        public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);
    }
}
